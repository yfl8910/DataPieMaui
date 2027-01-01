#nullable enable
using System;

namespace DataPie.SQLite.Procedures;

/// <summary>
/// Finds where comments, texts and quoted names end. Every place that reads SQL shares these rules; each keeps its own words and errors.
/// An end is the position after the last character, or -1 when the text stops first.
/// </summary>
public static class SqlText
{
    /// <summary>Tests for -- at a valid character position.</summary>
    public static bool StartsLineComment(string sql, int at) => sql[at] == '-' && at + 1 < sql.Length && sql[at + 1] == '-';
    /// <summary>Tests for a block comment opener at a valid character position.</summary>
    public static bool StartsBlockComment(string sql, int at) => sql[at] == '/' && at + 1 < sql.Length && sql[at + 1] == '*';

    /// <summary>The position of the line break that ends a -- comment, or the end of the SQL.</summary>
    public static int LineEnd(string sql, int at)
    {
        int end = sql.IndexOf('\n', at);
        return end < 0 ? sql.Length : end;
    }

    /// <summary>SQL Server comments can be nested. SQLite comments end at the first */.</summary>
    public static int BlockCommentEnd(string sql, int start, bool nested)
    {
        int depth = 1;
        for (int i = start + 2; i + 1 < sql.Length;)
        {
            if (sql[i] == '*' && sql[i + 1] == '/') { i += 2; if (--depth == 0) return i; }
            else if (nested && sql[i] == '/' && sql[i + 1] == '*') { i += 2; depth++; }
            else i++;
        }
        return -1;
    }

    /// <summary>The end of the text or name whose opening quote is at <paramref name="start"/>. A doubled closing quote stands for one; SQLite has no ]] in names.</summary>
    public static int QuoteEnd(string sql, int start, bool bracketEscape)
    {
        char close = Close(sql[start]);
        for (int i = start + 1; i < sql.Length; i++)
        {
            if (sql[i] != close) continue;
            if ((close != ']' || bracketEscape) && i + 1 < sql.Length && sql[i + 1] == close) i++;
            else return i + 1;
        }
        return -1;
    }

    /// <summary>The text between the quotes. Text without quotes is returned as it is.</summary>
    internal static string Unquote(string text, bool bracketEscape)
    {
        if (text.Length < 2 || text[0] is not ('[' or '"' or '`' or '\'')) return text;
        char close = Close(text[0]);
        string inner = text[1..^1];
        return close == ']' && !bracketEscape ? inner : inner.Replace(new string(close, 2), close.ToString());
    }

    /// <summary>The name in a SQL Server name token. A text in single quotes is not a name and keeps its quotes.</summary>
    internal static string Name(string token) => token.StartsWith('\'') ? token : Unquote(token, bracketEscape: true);

    private static char Close(char open) => open == '[' ? ']' : open;
}
