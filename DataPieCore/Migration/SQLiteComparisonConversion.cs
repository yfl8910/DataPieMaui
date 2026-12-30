using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DataPieCore;

/// <summary>
/// Comparisons. SQL Server ignores the case and trailing spaces of texts, and converts texts that are compared with numbers.
/// SQLite does neither: the columns of converted tables ignore the case of A to Z, and everything else says so in the comparison.
/// </summary>
internal sealed partial class SQLiteExpressionConversion
{
    private const int MostPadding = 200;

    /// <summary>Notes the case-sensitive columns of the next value only. Returns whether there were some before.</summary>
    private bool StartValue()
    {
        bool before = caseSensitive;
        caseSensitive = false;
        return before;
    }

    /// <summary>Makes the comparison of this value ignore the case, unless it is a column that does so already.</summary>
    private Value WithCollation(Value value, Value? other = null)
    {
        bool text = value.Kind == ValueKind.Text || value.Kind == ValueKind.Unknown && other?.Kind == ValueKind.Text && value.Tokens.Count > 0 && !value.MayBeDate;
        // Without another value, the texts are sorted or combined, and a constant does not matter.
        if (!text || value.IsStored || caseSensitive || types.IsCaseSensitive || other == null && (value.Constant != null || value.Kind != ValueKind.Text)) return value;
        if (other != null && value.Kind == ValueKind.Unknown && !value.Tokens.All(token => token == "." || SqlTokens.IsName(token))) return value;
        bool simple = value.IsName || value.Tokens is [var token] && (SqlTokens.IsText(token) || SqlTokens.IsVariable(token) || IsEnclosed(token));
        return value with { Tokens = [simple ? value.Sql : "(" + value.Sql + ")", "COLLATE", "NOCASE"] };
    }

    // Whether the first parenthesis is closed by the last one.
    private static bool IsEnclosed(string sql)
    {
        if (sql[0] != '(') return false;
        int depth = 0;
        bool quoted = false;
        for (int i = 0; i < sql.Length; i++)
        {
            if (sql[i] == '\'') quoted = !quoted;
            else if (quoted) continue;
            else if (sql[i] == '(') depth++;
            else if (sql[i] == ')' && --depth == 0) return i == sql.Length - 1;
        }
        return false;
    }

    /// <summary>Gives values that are compared with each other the same form.</summary>
    private static List<Value> MatchCompared(List<Value> values)
    {
        if (values.Any(value => value.IsDate)) return MatchDates(values);
        if (values.FirstOrDefault(value => value.Kind == ValueKind.Other && value.Type != null) is { } stored)
            return values.Select(value => value.Constant != null ? AsStored(value, stored.Type!) : value).ToList();
        if (values.Any(value => value.IsNumber))
        {
            bool bit = values.Any(value => value.Kind == ValueKind.Bit);
            return values.Select(value => value.Kind != ValueKind.Text ? value
                : bit && value.Constant?.Trim().ToLowerInvariant() is "true" or "false" ? new(value.Constant.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) ? "1" : "0", ValueKind.Integer)
                : AsNumber(value) ?? (value.Constant != null ? value : new($"CAST({value.Sql} AS NUMERIC)", ValueKind.Decimal))).ToList();
        }
        // The values of char columns are filled with spaces. With constants, an index on the column can still be used.
        var padded = values.Where(value => value.Padded).ToList();
        if (padded.Count == 0) return values;
        if (padded[0].MaxLength is { } length and <= MostPadding && padded.All(value => value.MaxLength == length) &&
            values.All(value => value.Padded || value.Kind == ValueKind.Null || value.Constant?.All(char.IsAscii) == true))
            return values.Select(value => PadTo(value, length)).ToList();
        return values.Select(WithoutSpaces).ToList();
    }

    /// <summary>Gives the left side of IN (SELECT ...) the form of the column that the subquery returns, or changes both.</summary>
    private Value ReadInQuery(Value left, string not)
    {
        var query = ReadGroup();
        SQLiteViewMigration.ConvertTop(query);
        bool earlier = StartValue();
        string sql = ReadAll(query).Sql;
        caseSensitive = earlier;
        if (Describe(query, types) is [{ Type: not null } column])
        {
            string type = column.Type.Split('(')[0].Trim().ToLowerInvariant();
            var kind = SQLiteExpressionTypes.KindOf(type);
            if (left.Kind == ValueKind.Text && kind is ValueKind.Bit or ValueKind.Integer or ValueKind.Decimal or ValueKind.Money) left = MatchCompared([left, new("0", kind)])[0];
            else if (left.Kind == ValueKind.Text && kind == ValueKind.Text)
            {
                bool padded = type is "char" or "nchar";
                int length = type.StartsWith('n') ? column.MaxLength / 2 : column.MaxLength;
                if (!padded || !left.Padded || left.MaxLength != length) left = WithoutSpaces(left);
                if (padded && !left.Padded && column.Name.Length > 0) sql = $"SELECT rtrim({SqlQueryBuilder.SQLiteName(column.Name)}, ' ') FROM ({sql})";
            }
        }
        if (left.Kind == ValueKind.Text) left = WithCollation(left, left);
        return new([.. left.Tokens, not + "IN", $"({sql})"], ValueKind.Unknown);
    }

    private static Value WithoutSpaces(Value value) => value.Constant is { } text && text.EndsWith(' ') ? value with { Tokens = ["'" + text.TrimEnd(' ').Replace("'", "''") + "'"] }
        : value.Padded ? new($"rtrim({value.Sql}, ' ')", ValueKind.Text) { MaxLength = value.MaxLength, InBytes = value.InBytes } : value;

    /// <summary>Fills a text with spaces up to this length, as char columns do. Chinese characters take two bytes in char, but not in nchar.</summary>
    private static Value PadTo(Value value, int length, bool inBytes = false)
    {
        if (length <= 0 || value.Kind != ValueKind.Text || value.Padded && value.MaxLength >= length) return value;
        var result = new Value(value.Sql, ValueKind.Text) { MaxLength = length, Padded = true, InBytes = inBytes };
        if (value.Constant is { } text)
        {
            int missing = length - (inBytes ? text.Sum(letter => char.IsAscii(letter) ? 1 : 2) : text.Length);
            return missing <= 0 ? result : result with { Tokens = ["'" + (text + new string(' ', missing)).Replace("'", "''") + "'"] };
        }
        if (length > MostPadding) return value;
        return result with { Tokens = [$"({value.Sql} || substr('{new string(' ', length)}', length({value.Sql}) + 1))"] };
    }

    /// <summary>A text constant as a number, or null.</summary>
    private static Value? AsNumber(Value value)
    {
        if (value.Constant == null) return null;
        try { return ToNumber(value, integer: value.Constant.Trim().Length == 0); }
        catch (NotSupportedException) { return null; }
    }

    // Times are stored as text such as 09:00:00, and unique identifiers as bytes.
    private static Value AsStored(Value value, string type)
    {
        if (type == "time" && TimeSpan.TryParseExact(value.Constant!.Trim(), [@"h\:m", @"h\:m\:s", @"h\:m\:s\.FFFFFFF"], CultureInfo.InvariantCulture, out var time))
            return new("'" + time.ToString("c", CultureInfo.InvariantCulture) + "'", ValueKind.Text);
        if (type == "uniqueidentifier" && Guid.TryParse(value.Constant, out var id))
            return new("X'" + System.Convert.ToHexString(id.ToByteArray()) + "'", ValueKind.Other) { Type = type };
        return value;
    }

    private Value ReadLike(Value left, string not)
    {
        int start = position;
        var pattern = ReadSum() ?? throw new NotSupportedException("Unsupported LIKE condition.");
        string escape = "";
        if (At("ESCAPE") && position + 1 < tokens.Count)
        {
            escape = " ESCAPE " + tokens[position + 1];
            position += 2;
        }
        if (tokens.GetRange(start, position - start).Any(token => SqlTokens.IsText(token) && token.Contains('[')))
            pattern = WithoutBrackets(pattern, ref escape);
        // The spaces at the end of a char column do not matter.
        if (left.InBytes && !(pattern.Constant?.EndsWith('%') == true)) left = WithoutSpaces(left);
        return new($"{left.Sql} {not}LIKE {pattern.Sql}{escape}", ValueKind.Unknown);
    }

    // SQLite does not know [a-z]. A single character in brackets, such as [%], stands for itself.
    private static Value WithoutBrackets(Value pattern, ref string escape)
    {
        NotSupportedException Refuse() => new("LIKE with [ ] is not supported: " + pattern.Sql);
        if (pattern.Constant is not { } text) throw Refuse();
        char? given = escape.Length == 0 ? null : escape.Trim('\'')[^1];
        var result = new System.Text.StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            char letter = text[i];
            if (letter == given && i + 1 < text.Length) result.Append('\\').Append(text[++i]);
            else if (letter == '[')
            {
                if (i + 2 >= text.Length || text[i + 2] != ']' || text[i + 1] is '^') throw Refuse();
                result.Append('\\').Append(text[i + 1]);
                i += 2;
            }
            else result.Append(letter == '\\' ? @"\\" : letter);
        }
        escape = @" ESCAPE '\'";
        return new("'" + result.Replace("'", "''") + "'", ValueKind.Text);
    }

    private static string FourDecimals(string sql) => $"CAST(({sql}) * 10000 * 1.0000000000001 AS INTEGER) / 10000.0";

    /// <summary>REPLACE also finds the text in upper and lower case, which SQLite can only do for one letter.</summary>
    private Value Replace(Value text, Value search, Value replacement)
    {
        string sql = AsText(text).Sql, with = AsText(replacement).Sql;
        if (!caseSensitive && !types.IsCaseSensitive && search.Constant?.Any(char.IsLetter) != false)
        {
            if (search.Constant is [var letter] && char.IsAsciiLetter(letter) && replacement.Constant?.Contains(letter, StringComparison.OrdinalIgnoreCase) == false)
                return new($"REPLACE(REPLACE({sql}, '{char.ToLowerInvariant(letter)}', {with}), '{char.ToUpperInvariant(letter)}', {with})", ValueKind.Text);
            if (search.Constant?.Any(character => char.ToUpperInvariant(character) != char.ToLowerInvariant(character)) != false)
            {
                const string note = "REPLACE only finds texts with the same upper and lower case in SQLite";
                if (notes?.Contains(note) == false) notes.Add(note);
            }
        }
        return new($"REPLACE({sql}, {AsText(search).Sql}, {with})", ValueKind.Text);
    }
}
