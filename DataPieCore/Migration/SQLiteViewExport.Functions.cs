#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataPieCore;

/// <summary>Reads the functions of the query: texts, dates, conversions, totals and window functions.</summary>
internal sealed partial class SQLiteViewExport
{
    // SQL Server needs at least one value whose type is known.
    private static SqlKind Typed(IEnumerable<Value> values) => Combine(values.Select(value => value.Kind)) is var kind && kind != SqlKind.Null ? kind : throw Unsupported("NULL");

    private Value ReadFunction(string token)
    {
        string name = token.ToUpperInvariant();
        if (name == "CAST") return ReadCast();
        bool star = Is("*") && IsNext(")"), distinct = !star && Accept("DISTINCT");
        if (star) _at++;
        var a = new List<Value>();
        if (!star && !Is(")")) do a.Add(Plain(ReadExpression())); while (Accept(","));
        Expect(")");
        int count = a.Count;
        bool aggregate = star || name is "COUNT" or "SUM" or "AVG" || name is "MIN" or "MAX" && count == 1;
        if (aggregate || name is "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "LAG" or "LEAD") return ReadAggregate(name, star, distinct, a);
        if (distinct) throw Unsupported("DISTINCT");
        Value F(string sql, SqlKind kind) => Make(sql, kind, Level.Primary, [.. a]);
        Value Text(int i) => a[i].Kind is SqlKind.Text or SqlKind.Null ? AsText(a[i]) : throw Mixed();
        switch (name)
        {
            case "COALESCE" or "IFNULL" when count > 1: return F($"COALESCE({string.Join(", ", a.Select(value => value.Sql))})", Typed(a));
            case "NULLIF" when count == 2: Compare(a[0], "=", a[1]); if (a[0].Kind is SqlKind.Date or SqlKind.Null) throw Mixed(); return F($"NULLIF({a[0].Sql}, {a[1].Sql})", a[0].Kind);
            case "IIF" when count == 3: { var condition = Condition(a[0]); return F($"CASE WHEN {condition.Sql} THEN {a[1].Sql} ELSE {a[2].Sql} END", Typed(a.Skip(1))); }
            case "MAX" or "MIN" when count == 2:
            {
                var kind = Combine(a.Select(value => value.Kind));
                if (kind is SqlKind.Null or SqlKind.Binary) throw Mixed();
                string x = Wrap(a[0], Level.Sum), y = Wrap(a[1], Level.Sum);
                return F($"CASE WHEN {x} IS NULL OR {y} IS NULL THEN NULL WHEN {x} {(name == "MAX" ? ">=" : "<=")} {y} THEN {x} ELSE {y} END", kind);
            }
            case "ABS" when count == 1: { var value = AsNumber(a[0]); return F($"ABS({value.Sql})", value.Kind); }
            case "ROUND" when count is 1 or 2:
            {
                if (count == 2 && a[1].Number is null or < 0 or > 15) throw Unsupported("ROUND()");
                var value = AsNumber(a[0]);
                return F($"ROUND({(value.Kind == SqlKind.Integer ? $"CAST({value.Sql} AS FLOAT)" : value.Sql)}, {(count == 2 ? a[1].Number : 0)})", SqlKind.Real);
            }
            case "UPPER" or "LOWER" when count == 1: return F($"{name}({Text(0).Sql})", SqlKind.Text);
            case "TRIM" or "LTRIM" or "RTRIM" when count == 1 || count == 2 && a[1].Text == " ":
                return F(name == "TRIM" ? $"LTRIM(RTRIM({Text(0).Sql}))" : $"{name}({Text(0).Sql})", SqlKind.Text);
            // SQLite returns the text when nothing is searched for, SQL Server returns NULL if the new text is NULL.
            case "REPLACE" when count == 3 && a[1].Text == "": Text(2); return Text(0);
            case "REPLACE" when count == 3 && (a[1].Text ?? a[2].Text) != null: return F($"REPLACE({Text(0).Sql}, {Text(1).Sql}, {Text(2).Sql})", SqlKind.Text);
            case "LENGTH" when count == 1: return F($"(LEN(CAST({AsText(a[0]).Sql} AS NVARCHAR(MAX)) + N'#') - 1)", SqlKind.Integer);
            case "INSTR" when count == 2 && a[1].Text is { Length: > 0 }: return F($"CHARINDEX({a[1].Sql}, {Text(0).Sql})", SqlKind.Integer);
            case "SUBSTR" or "SUBSTRING" when count is 2 or 3: return F(Substring(AsText(a[0]).Sql, a), SqlKind.Text);
            case "DATE" or "DATETIME" or "STRFTIME": return ReadDate(name, a);
            default: throw Unsupported(token + "()");
        }
    }

    private static string Substring(string text, List<Value> a)
    {
        Value start = a[1];
        if (start.Kind != SqlKind.Integer || a.Count == 3 && a[2].Kind != SqlKind.Integer) throw Mixed();
        if (a.Count == 2) return start.Number < 0 ? $"RIGHT({text}, {-start.Number})" : start.Number > 0 ? $"SUBSTRING({text}, {start.Sql}, 2147483647)"
            : $"CASE WHEN {Wrap(start, Level.Sum)} < 0 THEN RIGHT({text}, ABS({start.Sql})) ELSE SUBSTRING({text}, {start.Sql}, 2147483647) END";
        if (start.Number is null or <= 0) throw Unsupported("SUBSTR()");
        if (a[2].Number >= 0) return $"SUBSTRING({text}, {start.Sql}, {a[2].Sql})";
        // A negative length returns the characters before the start: none for the first one.
        return start.Number == 1 ? $"SUBSTRING({text}, 1, CASE WHEN {Wrap(a[2], Level.Sum)} < 0 THEN 0 ELSE {a[2].Sql} END)" : throw Unsupported("SUBSTR()");
    }

    private Value ReadDate(string name, List<Value> a)
    {
        string format = name switch { "DATE" => "%Y-%m-%d", "DATETIME" => DateFormat, _ => a.Count > 0 && a[0].Text is { } text ? text : throw Unsupported("STRFTIME()") };
        if (name == "STRFTIME") a = a[1..];
        bool now = a.Count > 0 && a[0].Text == "now", local = a.Count == 2 && a[1].Text == "localtime";
        int start = format.StartsWith('%') ? DateFormat.IndexOf(format, StringComparison.Ordinal) : -1;
        if (start < 0 || format.EndsWith('%') || a.Count == 0 || a.Count > 1 && !(now && local)) throw Unsupported(name + "()");
        var value = a[0];
        if (!now && value.Kind == SqlKind.Text) _datesCompared = true;
        string date = now ? local ? "GETDATE()" : "GETUTCDATE()" : value.Kind switch
        {
            SqlKind.Date => value.Sql,
            SqlKind.Text => $"TRY_CONVERT(DATETIME2, {value.Sql})",
            _ => throw Mixed()
        };
        int from = TextPosition(start), length = TextPosition(start + format.Length) - from;
        string sql = from == 0 ? $"CONVERT(NVARCHAR({length}), {date}, 120)" : $"SUBSTRING(CONVERT(NVARCHAR({DateText.Length}), {date}, 120), {from + 1}, {length})";
        return Make(sql, SqlKind.Text, Level.Primary, [.. a]) with { IsDateText = from == 0 && length >= 10, IsDigits = format.Length == 2 };
    }

    // %Y stands for four characters, every other code for two.
    private static int TextPosition(int formatPosition) => DateFormat[..formatPosition].Replace("%Y", "yyyy").Length;

    private Value ReadCast()
    {
        var value = Plain(ReadExpression());
        Expect("AS");
        string type = "";
        while (Token != "" && !Is(")") && !Is("(")) type += _tokens[_at++].ToUpperInvariant();
        if (Is("(")) SkipParentheses();
        Expect(")");
        if (type.Contains("INT"))
        {
            if (value.Kind == SqlKind.Text && !value.IsDigits) throw Unsupported("CAST(text AS " + type + ")");
            return IsNumber(value.Kind) || value.IsDigits ? Make($"CAST({value.Sql} AS BIGINT)", SqlKind.Integer, Level.Primary, value) : throw Mixed();
        }
        if (type is "REAL" or "FLOAT" or "DOUBLE") return IsNumber(value.Kind) ? Make($"CAST({value.Sql} AS FLOAT)", SqlKind.Real, Level.Primary, value) : throw Unsupported("CAST(text AS " + type + ")");
        if (type.Contains("CHAR") || type == "TEXT") return AsText(value);
        throw Unsupported("CAST AS " + type);
    }

    private Value ReadAggregate(string name, bool star, bool distinct, List<Value> a)
    {
        bool window = Is("OVER"), ranking = name is "ROW_NUMBER" or "RANK" or "DENSE_RANK", moving = name is "LAG" or "LEAD";
        if (Is("FILTER") || star && name != "COUNT" || !star && !ranking && !moving && a.Count != 1 || ranking && a.Count > 0 || (ranking || moving) && !window) throw Unsupported(name + (Is("FILTER") ? "() FILTER" : "()"));
        string sql; SqlKind kind;
        string unique = distinct ? "DISTINCT " : "";
        if (star) (sql, kind) = ("COUNT_BIG(*)", SqlKind.Integer);
        else if (ranking) (sql, kind) = (name + "()", SqlKind.Integer);
        else if (moving)
        {
            if (a.Count is 0 or > 3 || a.Count > 1 && a[1].Number == null) throw Unsupported(name + "()");
            (sql, kind) = ($"{name}({string.Join(", ", a.Select(value => value.Sql))})", Typed(a.Where((_, i) => i != 1)));
            // The type of the first value decides; another one would be rounded or cut.
            if (a.Count == 3 && a[2].Kind != a[0].Kind) throw Mixed();
        }
        else if (name == "COUNT") (sql, kind) = ($"COUNT_BIG({unique}{(a[0].Kind == SqlKind.Null ? AsText(a[0]) : a[0]).Sql})", SqlKind.Integer);
        else if (name == "AVG") { if (!IsNumber(a[0].Kind)) throw Mixed(); (sql, kind) = ($"AVG({unique}CAST({a[0].Sql} AS FLOAT))", SqlKind.Real); }
        else
        {
            var value = a[0].Kind == SqlKind.Bit ? AsNumber(a[0]) : a[0];
            if (value.Kind is SqlKind.Null or SqlKind.Binary || name == "SUM" && !IsNumber(value.Kind)) throw Mixed();
            (sql, kind) = ($"{name}({unique}{value.Sql})", value.Kind);
        }
        if (!window)
        {
            if (a.Any(value => value.HasAggregate || value.HasQuery)) throw Unsupported(name + "((SELECT ...))");
            return Make(sql, kind, Level.Primary, [.. a]) with { HasAggregate = true, Columns = a.SelectMany(value => value.Columns).Where(column => column.Scope != _scope).ToArray() };
        }

        _at++; Expect("(");
        var parts = new List<Value>(a);
        string over = "";
        if (Accept("PARTITION")) { Expect("BY"); over = "PARTITION BY " + ReadWindowTerms(parts, false); }
        if (Accept("ORDER")) { Expect("BY"); over += (over == "" ? "" : " ") + "ORDER BY " + ReadWindowTerms(parts, true); }
        else if (ranking || moving) throw Unsupported(name + "() OVER ()");
        if (!Is(")")) throw Unexpected();
        _at++;
        return Make($"{sql} OVER ({over})", kind, Level.Primary, [.. parts]);
    }

    private string ReadWindowTerms(List<Value> parts, bool order)
    {
        var terms = new List<string>();
        do
        {
            var value = Plain(ReadExpression());
            if (!value.HasColumn && !value.HasAggregate) throw Unsupported("OVER (ORDER BY 1)");
            parts.Add(value);
            string direction = !order ? "" : Accept("DESC") ? " DESC" : Accept("ASC") ? "" : "";
            if (!terms.Contains(value.Sql) && !terms.Contains(value.Sql + " DESC")) terms.Add(value.Sql + direction);
        } while (Accept(","));
        return string.Join(", ", terms);
    }
}
