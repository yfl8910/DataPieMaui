using System.Net;
using System.Text;
using Microsoft.AspNetCore.Components;

namespace DataPieMaui.Components.Shared;

/// <summary>
/// Colours SQL for the query editor: keywords, functions, strings, numbers, comments and quoted names. The result is drawn
/// under a transparent text area with the same font, so typing stays a plain text box and every character keeps its place.
/// It only colours; it never changes or checks the SQL.
/// </summary>
public static class SqlHighlighter
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "IS", "NULL", "AS", "ON", "JOIN", "INNER", "LEFT", "RIGHT", "FULL",
        "OUTER", "CROSS", "APPLY", "GROUP", "BY", "ORDER", "HAVING", "ASC", "DESC", "DISTINCT", "TOP", "LIMIT", "OFFSET", "FETCH",
        "NEXT", "ROWS", "ROW", "ONLY", "UNION", "ALL", "EXCEPT", "INTERSECT", "CASE", "WHEN", "THEN", "ELSE", "END", "LIKE",
        "BETWEEN", "EXISTS", "WITH", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE", "CREATE", "VIEW", "TABLE", "DROP",
        "ALTER", "OVER", "PARTITION", "TRUE", "FALSE", "PERCENT", "ESCAPE", "COLLATE", "RECURSIVE", "NULLS", "FIRST", "LAST"
    };

    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "COUNT_BIG", "CAST", "CONVERT", "COALESCE", "ISNULL", "IFNULL", "NULLIF", "IIF",
        "ROUND", "ABS", "FLOOR", "CEILING", "UPPER", "LOWER", "TRIM", "LTRIM", "RTRIM", "LEN", "LENGTH", "SUBSTRING", "SUBSTR",
        "REPLACE", "CONCAT", "DATEADD", "DATEDIFF", "DATEPART", "DATENAME", "YEAR", "MONTH", "DAY", "GETDATE", "SYSDATETIME",
        "STRFTIME", "DATE", "DATETIME", "JULIANDAY", "FORMAT", "ROW_NUMBER", "RANK", "DENSE_RANK", "LAG", "LEAD", "STRING_AGG",
        "GROUP_CONCAT", "TRY_CAST", "TRY_CONVERT", "EOMONTH"
    };

    public static bool IsKeyword(string word) => Keywords.Contains(word);

    /// <summary>The SQL as escaped HTML with coloured spans. A trailing newline gets a space so the last empty line keeps its height.</summary>
    public static MarkupString Render(string? sql) => new(Html(sql ?? ""));

    public static string Html(string sql)
    {
        var html = new StringBuilder(sql.Length * 2);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var start = i;
            string? kind = null;
            if (c == '-' && Next(sql, i) == '-') { i = IndexOrEnd(sql, '\n', i); kind = "comment"; }
            else if (c == '/' && Next(sql, i) == '*') { var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal); i = end < 0 ? sql.Length : end + 2; kind = "comment"; }
            else if (c == '\'' || (c is 'N' or 'n') && Next(sql, i) == '\'') { i = Quoted(sql, c == '\'' ? i : i + 1, '\'', '\''); kind = "string"; }
            else if (c == '[') { i = Quoted(sql, i, '[', ']'); kind = "name"; }
            else if (c is '"' or '`') { i = Quoted(sql, i, c, c); kind = "name"; }
            else if (c == '@' || c == ':' && char.IsLetter(Next(sql, i))) { i++; while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++; kind = i - start > 1 ? "param" : null; }
            else if (char.IsDigit(c) && !PartOfWord(sql, i)) { while (i < sql.Length && (char.IsDigit(sql[i]) || sql[i] == '.')) i++; kind = "number"; }
            else if (char.IsLetter(c) || c == '_')
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$')) i++;
                var word = sql[start..i];
                kind = Keywords.Contains(word) ? "keyword" : Functions.Contains(word) && NextNonSpace(sql, i) == '(' ? "function" : null;
            }
            else i++;

            var text = WebUtility.HtmlEncode(sql[start..i]);
            if (kind == null) html.Append(text);
            else html.Append("<span class=\"sql-").Append(kind).Append("\">").Append(text).Append("</span>");
        }
        if (sql.Length == 0 || sql[^1] == '\n') html.Append(' ');
        return html.ToString();
    }

    private static char Next(string sql, int i) => i + 1 < sql.Length ? sql[i + 1] : '\0';
    private static int IndexOrEnd(string sql, char value, int from) { var at = sql.IndexOf(value, from); return at < 0 ? sql.Length : at; }
    private static bool PartOfWord(string sql, int i) => i > 0 && (char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] == '_');

    private static char NextNonSpace(string sql, int i)
    {
        while (i < sql.Length && char.IsWhiteSpace(sql[i])) i++;
        return i < sql.Length ? sql[i] : '\0';
    }

    // Reads to the closing quote; a doubled closing quote is an escaped one. An unclosed quote runs to the end.
    private static int Quoted(string sql, int i, char _, char close)
    {
        i++;
        while (i < sql.Length)
        {
            if (sql[i] == close)
            {
                if (i + 1 < sql.Length && sql[i + 1] == close) { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        return sql.Length;
    }
}

