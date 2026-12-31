using System.Net;
using System.Text;
using DataPieCore;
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
        "ALTER", "OVER", "PARTITION", "TRUE", "FALSE", "PERCENT", "ESCAPE", "COLLATE", "RECURSIVE", "NULLS", "FIRST", "LAST",
        "PROCEDURE", "PROC", "FUNCTION", "TRIGGER", "INDEX", "DATABASE", "SCHEMA", "COLUMN", "ADD", "TRUNCATE", "MERGE", "USING", "MATCHED", "REPLACE",
        "PRIMARY", "FOREIGN", "KEY", "REFERENCES", "UNIQUE", "CONSTRAINT", "DEFAULT", "CHECK", "CASCADE", "IDENTITY", "AUTOINCREMENT",
        "EXEC", "EXECUTE", "DECLARE", "BEGIN", "IF", "WHILE", "BREAK", "CONTINUE", "RETURN", "RETURNS", "PRINT", "TRY", "CATCH", "THROW",
        "RAISE", "RAISERROR", "WAITFOR", "CURSOR", "OUTPUT", "NOCOUNT", "TRANSACTION", "TRAN", "COMMIT", "ROLLBACK", "SAVEPOINT", "USE", "GRANT", "REVOKE", "DENY",
        "FOR", "AFTER", "BEFORE", "INSTEAD", "OF", "ANY", "PIVOT", "UNPIVOT", "GLOB", "PRAGMA", "EXPLAIN", "VACUUM", "REINDEX", "CONFLICT", "RETURNING"
    };

    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "COUNT_BIG", "CAST", "CONVERT", "COALESCE", "ISNULL", "IFNULL", "NULLIF", "IIF",
        "ROUND", "ABS", "FLOOR", "CEILING", "UPPER", "LOWER", "TRIM", "LTRIM", "RTRIM", "LEN", "LENGTH", "SUBSTRING", "SUBSTR",
        "REPLACE", "CONCAT", "DATEADD", "DATEDIFF", "DATEPART", "DATENAME", "YEAR", "MONTH", "DAY", "GETDATE", "SYSDATETIME",
        "STRFTIME", "DATE", "DATETIME", "JULIANDAY", "FORMAT", "ROW_NUMBER", "RANK", "DENSE_RANK", "LAG", "LEAD", "STRING_AGG",
        "GROUP_CONCAT", "TRY_CAST", "TRY_CONVERT", "EOMONTH"
    };


    /// <summary>
    /// The coloured lines of the SQL, each with its line break. <see cref="SqlLines"/> draws them one by one, because
    /// the page needs seconds to replace the thousands of spans of a long text at once.
    /// </summary>
    public static IEnumerable<MarkupString> Lines(string sql)
    {
        string html = Html(sql);
        for (int start = 0; start < html.Length;)
        {
            int end = html.IndexOf('\n', start) + 1;
            if (end == 0) end = html.Length;
            yield return new(html[start..end]);
            start = end;
        }
    }

    /// <summary>The SQL as escaped HTML with coloured spans that end on their line. A trailing newline gets a space so the last empty line keeps its height.</summary>
    public static string Html(string sql)
    {
        var html = new StringBuilder(sql.Length * 2);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var start = i;
            string? kind = null;
            if (SqlText.StartsLineComment(sql, i)) { i = SqlText.LineEnd(sql, i); kind = "comment"; }
            else if (SqlText.StartsBlockComment(sql, i)) { i = OrEnd(sql, SqlText.BlockCommentEnd(sql, i, nested: false)); kind = "comment"; }
            else if (c == '\'' || (c is 'N' or 'n') && Next(sql, i) == '\'') { i = OrEnd(sql, SqlText.QuoteEnd(sql, c == '\'' ? i : i + 1, bracketEscape: true)); kind = "string"; }
            else if (c is '[' or '"' or '`') { i = OrEnd(sql, SqlText.QuoteEnd(sql, i, bracketEscape: true)); kind = "name"; }
            else if (c == '@' || c == ':' && char.IsLetter(Next(sql, i))) { i++; while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++; kind = i - start > 1 ? "param" : null; }
            else if (char.IsDigit(c) && !PartOfWord(sql, i)) { while (i < sql.Length && (char.IsDigit(sql[i]) || sql[i] == '.')) i++; kind = "number"; }
            else if (char.IsLetter(c) || c == '_')
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$')) i++;
                var word = sql[start..i];
                // A name after a dot is a column or an object, for example o.Key.
                kind = start > 0 && sql[start - 1] == '.' ? null
                    : Functions.Contains(word) && NextNonSpace(sql, i) == '(' ? "function"
                    : Keywords.Contains(word) || SqlServerScript.IsSeparator(sql, start, out _, out _) ? "keyword" : null;
            }
            else i++;

            var text = WebUtility.HtmlEncode(sql[start..i]);
            if (kind == null) html.Append(text);
            else
            {
                string open = $"<span class=\"sql-{kind}\">";
                html.Append(open).Append(text.Replace("\n", "</span>\n" + open)).Append("</span>");
            }
        }
        if (sql.Length == 0 || sql[^1] == '\n') html.Append(' ');
        return html.ToString();
    }

    private static char Next(string sql, int i) => i + 1 < sql.Length ? sql[i + 1] : '\0';
    // An unfinished comment or quote runs to the end.
    private static int OrEnd(string sql, int end) => end < 0 ? sql.Length : end;
    private static bool PartOfWord(string sql, int i) => i > 0 && (char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] == '_');

    private static char NextNonSpace(string sql, int i)
    {
        while (i < sql.Length && char.IsWhiteSpace(sql[i])) i++;
        return i < sql.Length ? sql[i] : '\0';
    }
}

