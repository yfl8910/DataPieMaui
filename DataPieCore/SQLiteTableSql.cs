#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataPieCore;

/// <summary>Edits one column inside a stored CREATE TABLE statement and leaves every other character unchanged.</summary>
internal static class SQLiteTableSql
{
    internal readonly record struct Token(int Start, int End, string Text)
    {
        public bool Is(string word) => Text.Equals(word, StringComparison.OrdinalIgnoreCase);
        public bool Quoted => Text[0] is '"' or '`' or '[' or '\'';
    }

    private static readonly HashSet<string> ConstraintWords = new(StringComparer.OrdinalIgnoreCase)
        { "CONSTRAINT", "PRIMARY", "NOT", "NULL", "UNIQUE", "CHECK", "DEFAULT", "COLLATE", "REFERENCES", "GENERATED", "AS" };

    internal static List<Token> Tokenize(string sql, bool sqlServer = false)
    {
        var tokens = new List<Token>();
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                int line = sql.IndexOf('\n', i);
                i = line < 0 ? sql.Length : line + 1;
                continue;
            }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                int close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                // SQL Server comments can be nested.
                for (int inner = sqlServer ? sql.IndexOf("/*", i + 2, StringComparison.Ordinal) : -1; inner >= 0 && close >= 0 && inner < close;
                     inner = sql.IndexOf("/*", inner + 2, StringComparison.Ordinal))
                    close = sql.IndexOf("*/", close + 2, StringComparison.Ordinal);

                if (close < 0) throw new FormatException("Unterminated comment.");
                i = close + 2;
                continue;
            }
            int start = i;
            if ((c is 'x' or 'X' or 'n' or 'N') && i + 1 < sql.Length && sql[i + 1] == '\'') c = sql[++i];
            if (c is '\'' or '"' or '`' or '[')
            {
                char end = c == '[' ? ']' : c;
                for (i++; ; i++)
                {
                    if (i >= sql.Length) throw new FormatException("Unterminated quoted text.");
                    if (sql[i] != end) continue;
                    if ((end != ']' || sqlServer) && i + 1 < sql.Length && sql[i + 1] == end) { i++; continue; }
                    break;
                }
                i++;
            }
            else if (Word(c)) { while (i < sql.Length && Word(sql[i])) i++; }
            else i++;
            tokens.Add(new(start, i, sql[start..i]));
        }
        return tokens;
        static bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '.' || c > 127;
    }

    internal static string Unquote(string text) => text[0] switch
    {
        '"' or '`' or '\'' => text[1..^1].Replace(new string(text[0], 2), text[..1]),
        '[' => text[1..^1],
        _ => text
    };

    private static int Close(List<Token> tokens, int open)
    {
        for (int i = open, depth = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Text == "(") depth++;
            else if (tokens[i].Text == ")" && --depth == 0) return i;
        }
        throw new FormatException("Unbalanced parentheses.");
    }

    /// <summary>Returns the statement with the table renamed and the column's type, nullability and default replaced. Null keeps a part.</summary>
    internal static string Rewrite(string sql, string newTable, string column, string? type, bool? nullable, string? defaultValue)
    {
        var tokens = Tokenize(sql);
        int name = tokens.FindIndex(t => t.Is("TABLE")) + 1;
        if (name <= 1 && !(tokens.Count > 1 && tokens[0].Is("CREATE") && tokens[1].Is("TABLE")) || tokens[1].Is("VIRTUAL"))
            throw new NotSupportedException("Only ordinary SQLite tables can be changed.");
        int open = tokens.FindIndex(t => t.Text == "(");
        if (open <= name) throw new NotSupportedException("The table definition could not be read.");
        int close = Close(tokens, open);
        var edits = new List<(int Start, int End, string Text)> { (tokens[name].Start, tokens[open - 1].End, SqlQueryBuilder.SQLiteName(newTable)) };

        int first = open + 1, last = -1;
        for (int i = open + 1, depth = 0; i <= close; i++)
        {
            if (tokens[i].Text == "(") depth++;
            else if (tokens[i].Text == ")" && i < close) depth--;
            if (i != close && (depth != 0 || tokens[i].Text != ",")) continue;
            if (i > first && Unquote(tokens[first].Text).Equals(column, StringComparison.OrdinalIgnoreCase)) { last = i; break; }
            first = i + 1;
        }
        if (last < 0) throw new InvalidOperationException("The column was not found in the table definition.");

        int constraints = first + 1;
        while (constraints < last && (tokens[constraints].Quoted || !ConstraintWords.Contains(tokens[constraints].Text)))
            constraints = tokens[constraints].Text == "(" ? Close(tokens, constraints) + 1 : constraints + 1;
        int afterType = tokens[constraints - 1].End;
        string insert = "";
        if (type != null)
        {
            if (constraints > first + 1) edits.Add((tokens[first + 1].Start, afterType, type));
            else insert = " " + type;
        }

        for (int i = constraints; i < last; i++)
        {
            var token = tokens[i];
            if (token.Text == "(") { i = Close(tokens, i); continue; }
            // A constraint may be named. Its name goes with it.
            int from = i >= constraints + 2 && tokens[i - 2].Is("CONSTRAINT") ? i - 2 : i;
            bool afterSet = i > constraints && tokens[i - 1].Is("SET");
            if (nullable != null && !afterSet && (token.Is("NULL") || token.Is("NOT") && i + 1 < last && tokens[i + 1].Is("NULL")))
            {
                int to = token.Is("NOT") ? i + 1 : i;
                if (to + 3 < last && tokens[to + 1].Is("ON") && tokens[to + 2].Is("CONFLICT")) to += 3;
                else if (to + 3 == last && tokens[to + 1].Is("ON") && tokens[to + 2].Is("CONFLICT")) to += 3;
                to = Math.Min(to, last - 1);
                edits.Add((Before(from), tokens[to].End, ""));
                i = to;
            }
            else if (token.Is("DEFAULT") && !afterSet)
            {
                int to = i + 1;
                if (to < last && tokens[to].Text is "+" or "-") to++;
                if (to < last && tokens[to].Text == "(") to = Close(tokens, to);
                if (to >= last) throw new FormatException("The column default could not be read.");
                if (defaultValue != null) edits.Add((Before(from), tokens[to].End, ""));
                i = to;
            }
        }
        if (nullable == false) insert += " NOT NULL";
        if (!string.IsNullOrEmpty(defaultValue)) insert += " DEFAULT " + defaultValue;
        if (insert.Length > 0) edits.Add((afterType, afterType, insert));

        // Apply from the end. An insertion at the end of the type must land after the replaced type.
        foreach (var edit in edits.OrderByDescending(e => e.Start).ThenByDescending(e => e.End))
            sql = sql[..edit.Start] + edit.Text + sql[edit.End..];
        return sql;

        int Before(int index) => tokens[index - 1].End;
    }
}
