using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>Text, number and conversion functions.</summary>
internal sealed partial class SQLiteExpressionConversion
{
    // SQLite has no function that fails, so an overflow reports arguments that SQL Server refuses, too.
    private const string Failure = "abs(-9223372036854775808)";

    /// <summary>Converts the function at the current position. Returns null if it is written the same way in SQLite, or is not known.</summary>
    private Value? ReadFunction(string name)
    {
        int start = position++;
        var raw = ReadArguments();
        if (raw is [{ Count: 0 }]) raw.Clear();
        if (ConvertFunction(name, raw) is not { } value) { position = start; return null; }
        // A window belongs to the function.
        if (At("OVER") && position + 1 < tokens.Count && tokens[position + 1] == "(")
        {
            if (name is not ("SUM" or "MIN" or "MAX" or "AVG" or "COUNT")) throw new NotSupportedException("Unsupported OVER clause.");
            position++;
            string window = " OVER (" + ReadAll(ReadGroup()).Sql + ")";
            return name == "AVG" ? Average(raw[0], window) : value with { Tokens = [value.Sql + window] };
        }
        return value;
    }

    private Value? ConvertFunction(string name, List<List<string>> raw)
    {
        void Expect(int minimum, int maximum)
        {
            if (raw.Count < minimum || raw.Count > maximum || raw.Any(argument => argument.Count == 0))
                throw new NotSupportedException($"Invalid {name} function arguments.");
        }
        switch (name)
        {
            case "CAST": return ConvertCast(raw);
            case "CONVERT": return ConvertConvert(raw);
            case "TRY_CONVERT" when raw is [[var type], _] && type.Equals("DATETIME2", StringComparison.OrdinalIgnoreCase):
            {
                var input = ReadAll(raw[1]);
                if (input.IsDate || input.Kind == ValueKind.Null) return input;
                if (input.Constant is { } literal && Regex.IsMatch(literal, @"^\d{4}-\d{2}-\d{2}(?:[ T]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?)?$"))
                    return DateTime.TryParseExact(literal, ConstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                        ? Constant(date) : new Value("NULL", ValueKind.Null);
                throw new NotSupportedException("TRY_CONVERT requires a typed date or an ISO date literal.");
            }
            case "DATEADD": Expect(3, 3); return StartOfUnit(raw) ?? AddDate(raw[0], ReadAll(raw[1]), ReadAll(raw[2]));
            case "DATEDIFF": Expect(3, 3); return DateDifference(raw[0], ReadAll(raw[1]), ReadAll(raw[2]));
            case "DATEPART": Expect(2, 2); return DatePart(raw[0], ReadAll(raw[1]));
            case "GETDATE" or "SYSDATETIME" or "GETUTCDATE" or "SYSUTCDATETIME": Expect(0, 0); return Now(name.Contains("UTC"));
            // These exist in SQLite, but mean something else there.
            case "LOG": throw new NotSupportedException("LOG is not supported.");
        }
        if (!Known.Contains(name)) return null;
        // COUNT(DISTINCT x)
        string distinct = name is "COUNT" or "SUM" or "AVG" or "MIN" or "MAX" && raw is [[var word, _, ..]] && word.ToUpperInvariant() is "DISTINCT" or "ALL" ? word + " " : "";
        if (name == "AVG") { Expect(1, 1); return Average(raw[0], ""); }
        bool earlier = StartValue();
        var values = raw.Select(argument => ReadAll(distinct == "" ? argument : argument.Skip(1).ToList())).ToList();
        if (name == "NULLIF" && values.Count == 2)
        {
            values = MatchCompared(values);
            values[0] = WithCollation(values[0], values[1]);
        }
        else if (distinct != "") values[0] = WithCollation(values[0]);
        try { return ConvertKnown(name, values, distinct, Expect); }
        finally { caseSensitive |= earlier; }
    }

    // SQL Server drops the decimals of the average of integers, and all but four of money.
    private Value Average(List<string> argument, string window)
    {
        string distinct = argument[0].ToUpperInvariant() is "DISTINCT" or "ALL" ? argument[0] + " " : "";
        var value = ReadAll(distinct == "" ? argument : argument.Skip(1).ToList());
        string average = $"AVG({distinct}{value.Sql}){window}";
        return value.Kind switch
        {
            ValueKind.Integer or ValueKind.Bit => new($"CAST({average} AS INTEGER)", ValueKind.Integer),
            ValueKind.Money => new($"({FourDecimals(average)})", ValueKind.Money),
            _ => new(average, value.Kind)
        };
    }

    private Value ConvertKnown(string name, List<Value> values, string distinct, Action<int, int> Expect)
    {
        string Text(int index) => AsText(values[index]).Sql;
        switch (name)
        {
            case "YEAR" or "MONTH" or "DAY":
                Expect(1, 1);
                string format = name == "YEAR" ? "%Y" : name == "MONTH" ? "%m" : "%d";
                return new($"(CAST(strftime('{format}', ({(values[0].Kind == ValueKind.Unknown ? values[0] : ToDate(values[0])).Sql})) AS INTEGER))", ValueKind.Integer);
            case "EOMONTH":
                Expect(1, 2);
                return EndOfMonth(ToDate(values[0]), values.Count == 2 ? values[1] : null);
            case "FORMAT": Expect(2, 2); return FormatDate(values[0], values[1].Constant);
            case "ISNULL": Expect(2, 2); return IfNull(values);
            case "COALESCE" or "NULLIF" or "IIF":
                Expect(name == "IIF" ? 3 : 2, name == "COALESCE" ? int.MaxValue : name == "IIF" ? 3 : 2);
                var kind = Match(values, Enumerable.Range(name == "IIF" ? 1 : 0, name == "IIF" ? 2 : values.Count).ToList());
                if (name == "IIF") return new($"CASE WHEN {values[0].Sql} THEN {values[1].Sql} ELSE {values[2].Sql} END", kind);
                return new($"{name}({string.Join(", ", values.Select(value => value.Sql))})", name == "NULLIF" ? values[0].Kind : kind);
            case "LEN": Expect(1, 1); return new($"(length(rtrim(({Text(0)}), ' ')))", ValueKind.Integer);
            case "LEFT": Expect(2, 2); return Left(Text(0), values[1]);
            case "RIGHT":
                Expect(2, 2);
                return new(values[1].Number is { } last and > 0 ? $"substr({Text(0)}, -{last})"
                    : $"substr({Text(0)}, max(1, length({Text(0)}) - ({Count(values[1])}) + 1))", ValueKind.Text) { MaxLength = MostCharacters(values[1]) };
            case "SUBSTRING": Expect(3, 3); return Substring(Text(0), values[1], values[2]);
            case "CHARINDEX": Expect(2, 3); return CharIndex(AsText(values[0]), Text(1), values.Count == 3 ? values[2] : null);
            case "REPLICATE": Expect(2, 2); return new($"replace(hex(zeroblob({Count(values[1])})), '00', {Text(0)})", ValueKind.Text);
            case "SPACE": Expect(1, 1); return new($"replace(hex(zeroblob({Count(values[0])})), '00', ' ')", ValueKind.Text);
            case "CONCAT":
                Expect(2, int.MaxValue);
                return new("(" + string.Join(" || ", values.Select(value => value.Constant != null ? value.Sql : value.Kind == ValueKind.Null ? "''" : $"IFNULL({AsText(value).Sql}, '')")) + ")", ValueKind.Text);
            case "NCHAR": Expect(1, 1); return new($"char({values[0].Sql})", ValueKind.Text);
            case "REPLACE": Expect(3, 3); return Replace(values[0], values[1], values[2]);
            case "UPPER" or "LOWER" or "LTRIM" or "RTRIM" or "CHAR":
                return new($"{name}({string.Join(", ", name == "CHAR" ? values.Select(value => value.Sql) : values.Select((_, index) => Text(index)))})", ValueKind.Text);
            case "ROUND":
                Expect(2, 2);
                if (values[1].Number is not (>= 0 and var decimals)) throw new NotSupportedException("ROUND requires a nonnegative number of decimals.");
                if (values[0].Kind is ValueKind.Integer or ValueKind.Bit) return new($"({values[0].Sql})", ValueKind.Integer);
                return new(Round(values[0].Sql, decimals), values[0].Kind);
            case "COUNT": Expect(1, 1); return new($"COUNT({distinct}{values[0].Sql})", ValueKind.Integer);
            default:
                Expect(1, 1);
                return new($"{name}({distinct}{values[0].Sql})", values[0].Kind == ValueKind.Bit && name is not ("MIN" or "MAX") ? ValueKind.Decimal : values[0].Kind) { MayBeDate = values[0].MayBeDate };
        }
    }

    private static readonly HashSet<string> Known = [ "YEAR", "MONTH", "DAY", "EOMONTH", "FORMAT", "ISNULL", "COALESCE", "NULLIF", "IIF", "LEN", "LEFT", "RIGHT", "SUBSTRING",
        "CHARINDEX", "REPLICATE", "SPACE", "CONCAT", "NCHAR", "UPPER", "LOWER", "LTRIM", "RTRIM", "REPLACE", "CHAR", "ROUND", "COUNT", "AVG", "SUM", "MIN", "MAX", "ABS" ];

    private static Value IfNull(List<Value> values)
    {
        // The result has the kind of the first value.
        if (values[0].IsNumber && values[1].Kind == ValueKind.Text) values[1] = ToNumber(values[1], values[0].Kind is ValueKind.Integer or ValueKind.Bit);
        if (values[0].IsDate) values[1] = ToDate(values[1]);
        var kind = values[0].Kind == ValueKind.Null ? values[1].Kind : values[0].Kind == ValueKind.Integer && values[1].Kind == ValueKind.Unknown ? ValueKind.Unknown : values[0].Kind;
        if (values[0].Kind == ValueKind.Integer && values[1].IsNumber) values[1] = values[1].Kind is ValueKind.Integer or ValueKind.Bit ? values[1] : ChangeType(values[1], "bigint", null);
        if (values[0].Kind == ValueKind.Bit && values[1].IsNumber) values[1] = ChangeType(values[1], "bit", null);
        if (values[0].Kind == ValueKind.Text && values[1].Kind != ValueKind.Unknown)
        {
            values[1] = AsText(values[1]);
            // It also has the length of the first value.
            if (values[0].MaxLength is { } length && values[1].Kind == ValueKind.Text)
            {
                if (values[0].Padded) values[1] = Pad(values[1].Sql, length);
                else if (!((values[1].Constant?.Length ?? values[1].MaxLength) <= length)) values[1] = new($"substr({values[1].Sql}, 1, {length})", ValueKind.Text);
            }
        }
        return new($"(IFNULL(({values[0].Sql}), ({values[1].Sql})))", kind) { MayBeDate = values[0].MayBeDate, MaxLength = values[0].MaxLength, Padded = values[0].Padded };
    }

    // SQLite stores 25.025 as 25.02499..., which SQL Server rounds up. The factor is too small to change other results.
    private static string Round(string sql, int scale) => $"round(({sql}) * 1.0000000000001, {scale})";

    private static Value Pad(string text, int length)
        => new($"substr({text} || '{new string(' ', length)}', 1, {length})", ValueKind.Text) { MaxLength = length, Padded = true };

    private static int? MostCharacters(Value count) => count.Number is { } number ? Math.Max(1, number) : null;

    private static Value Left(string text, Value count) => new(count.Number is >= 0 ? $"(substr(({text}), 1, {count.Sql}))"
        : $"(CASE WHEN ({text}) IS NULL OR ({count.Sql}) IS NULL THEN NULL WHEN ({count.Sql}) < 0 THEN {Failure} ELSE substr(({text}), 1, ({count.Sql})) END)", ValueKind.Text) { MaxLength = MostCharacters(count) };

    private static Value Substring(string text, Value start, Value length)
    {
        if (start.Number is > 0 && length.Number is >= 0) return new($"(substr(({text}), {start.Sql}, {length.Sql}))", ValueKind.Text) { MaxLength = MostCharacters(length) };
        // Common suffix extraction: exclude trailing spaces like SQL Server LEN.
        // SQLite returns empty text for an input shorter than the removed prefix.
        if (start.Number is > 0 and { } first && length.Sql == $"(length(rtrim(({text}), ' '))) - {first - 1}")
            return new($"(substr(rtrim(({text}), ' '), {first}))", ValueKind.Text);
        // SQLite's negative lengths have different semantics; force a runtime error instead.
        return new($"(CASE WHEN ({text}) IS NULL OR ({start.Sql}) IS NULL OR ({length.Sql}) IS NULL THEN NULL WHEN ({length.Sql}) < 0 THEN {Failure} " +
            $"ELSE substr(({text}), max(1, ({start.Sql})), max(0, ({length.Sql}) + min(0, ({start.Sql}) - 1))) END)", ValueKind.Text);
    }

    // SQL Server usually ignores the case when it searches.
    private static Value CharIndex(Value search, string text, Value? start)
    {
        bool letters = search.Constant?.Any(char.IsLetter) != false;
        string wanted = letters ? $"lower({search.Sql})" : search.Sql, source = letters ? $"lower({text})" : text;
        string? first = start == null ? null : $"max(1, {Count(start)})";
        string found = start == null ? $"instr({source}, {wanted})"
            : $"CASE WHEN instr(substr({source}, {first}), {wanted}) = 0 THEN 0 ELSE instr(substr({source}, {first}), {wanted}) + {first} - 1 END";
        if (string.IsNullOrEmpty(search.Constant)) found = $"CASE WHEN {search.Sql} = '' THEN 0 * length({text}) ELSE {found} END";
        return new("(" + found + ")", ValueKind.Integer);
    }

    private static string Count(Value value) => value.Kind is ValueKind.Integer or ValueKind.Bit or ValueKind.Unknown && !value.MayBeDate ? value.Sql
        : throw new NotSupportedException("An integer is required instead of " + value.Sql);

    /// <summary>The value as SQL Server writes it when it becomes text. Values of unknown kind stay as they are.</summary>
    private static Value AsText(Value value) => value.Kind is ValueKind.Unknown && !value.MayBeDate ? value : AsKnownText(value);

    private static Value AsKnownText(Value value) => value.Kind switch
    {
        ValueKind.Text or ValueKind.Null => value,
        ValueKind.Integer or ValueKind.Bit => new($"CAST({value.Sql} AS TEXT)", ValueKind.Text),
        ValueKind.Decimal when value.Scale is { } scale => new($"(CASE WHEN {value.Sql} IS NULL THEN NULL ELSE printf('%.{scale}f', {value.Sql}) END)", ValueKind.Text),
        _ => throw new NotSupportedException("Cannot tell how to write this value as text: " + value.Sql)
    };

    private Value ConvertCast(List<List<string>> raw)
    {
        int at = -1, depth = 0;
        for (int i = 0; raw.Count > 0 && i < raw[0].Count; i++)
        {
            if (raw[0][i] == "(") depth++;
            else if (raw[0][i] == ")") depth--;
            else if (depth == 0 && raw[0][i].Equals("AS", StringComparison.OrdinalIgnoreCase)) at = i;
        }
        if (at < 1) throw new NotSupportedException("Invalid CAST function arguments.");
        return ChangeType(ReadAll(raw[0].Take(at).ToList()), string.Concat(raw[0].Skip(at + 1)), null);
    }

    private Value ConvertConvert(List<List<string>> raw)
    {
        if (raw.Count is < 2 or > 3 || raw.Any(argument => argument.Count == 0)) throw new NotSupportedException("Invalid CONVERT function arguments.");
        int? style = raw.Count == 2 ? null : ReadAll(raw[2]).Number ?? throw new NotSupportedException("The style of CONVERT must be a number.");
        return ChangeType(ReadAll(raw[1]), string.Concat(raw[0]), style);
    }

    private static Value ChangeType(Value value, string type, int? style)
    {
        var parts = Regex.Match(type.Replace("[", "").Replace("]", "").ToLowerInvariant(), @"^(\w+)(?:\((\w+)(?:,(\d+))?\))?$");
        string name = parts.Groups[1].Value, size = parts.Groups[2].Value;
        NotSupportedException Refuse() => new($"Unsupported conversion to {type}: {value.Sql}");
        if (!parts.Success) throw Refuse();
        if (value.Kind == ValueKind.Null) return value with { Kind = SQLiteExpressionTypes.KindOf(name) };
        switch (name)
        {
            case "tinyint" or "smallint" or "int" or "bigint":
                if (value.IsDate || value.Kind == ValueKind.Other || value.MayBeDate) throw Refuse();
                // Decimals are cut, but money is rounded.
                return new(value.Kind == ValueKind.Money ? $"CAST(round({value.Sql}) AS INTEGER)" : $"CAST({value.Sql} AS INTEGER)", ValueKind.Integer);
            case "bit" when value.Kind == ValueKind.Bit: return value;
            case "bit" when value.Number is 0 or 1: return value with { Kind = ValueKind.Bit };
            case "bit" when value.IsNumber: return new($"({value.Sql} <> 0)", ValueKind.Bit);
            case "float" or "real":
                if (value.IsDate || value.Kind == ValueKind.Other || value.MayBeDate) throw Refuse();
                return new($"CAST({value.Sql} AS REAL)", ValueKind.Decimal);
            case "decimal" or "numeric" or "money" or "smallmoney":
                if (value.IsDate || value.Kind == ValueKind.Other || value.MayBeDate) throw Refuse();
                int scale = name.EndsWith("money") ? 4 : parts.Groups[3].Success ? int.Parse(parts.Groups[3].Value) : 0;
                return new([value.IsNumber ? Round(value.Sql, scale) : $"round(CAST({value.Sql} AS REAL), {scale})"], SQLiteExpressionTypes.KindOf(name), name.EndsWith("money") ? null : scale);
            case "date" when value.Kind == ValueKind.Date: return value;
            case "date" when value.Constant != null:
                return new(DateConstant(DateTime.Parse(ToDate(value).Sql.Trim('\''), CultureInfo.InvariantCulture).Date), ValueKind.Date) { WholeSeconds = true };
            case "date" when value.Kind is ValueKind.Text or ValueKind.DateTime:
                return new($"datetime({Seconds(ToDate(value))}, 'start of day')", ValueKind.Date) { WholeSeconds = true };
            case "datetime" or "datetime2" when value.Kind != ValueKind.Unknown: return ToDate(value) with { Kind = ValueKind.DateTime };
            case "char" or "varchar" or "nchar" or "nvarchar":
                int? length = size == "max" ? null : size.Length == 0 ? 30 : int.TryParse(size, out int characters) ? characters : throw Refuse();
                bool padded = name is "char" or "nchar";
                if (padded && length is null or > 200) throw Refuse();
                string text;
                if (value.IsDate) text = FormatStyle(value, style);
                else if (value.Kind == ValueKind.Text)
                {
                    // varchar counts bytes, of which Chinese characters take two.
                    bool ascii = value.Constant?.All(char.IsAscii) == true;
                    bool fits = length == null || value.MaxLength * (ascii || name[0] == 'n' ? 1 : 2) <= length || value.Constant?.Length * (ascii || name[0] == 'n' ? 1 : 2) <= length;
                    if (!fits && !ascii && name is "char" or "varchar") throw Refuse();
                    if (fits && !padded) return value with { MaxLength = length, Padded = false };
                    text = value.Sql;
                }
                else if (value.IsNumber)
                {
                    text = AsKnownText(value).Sql;
                    // Numbers that do not fit are not cut.
                    if (length < 20) text = $"CASE WHEN length({text}) > {length} THEN '*' ELSE {text} END";
                }
                else throw Refuse();
                if (padded) return Pad(text, length!.Value);
                return new(length == null ? text : $"substr({text}, 1, {length})", ValueKind.Text) { MaxLength = length };
            default: throw Refuse();
        }
    }
}
