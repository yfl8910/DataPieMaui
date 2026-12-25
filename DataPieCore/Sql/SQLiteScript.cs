#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataPieCore;

/// <summary>
/// Splits SQLite scripts, which must run one statement at a time. Given a whole script, the database libraries
/// process the remaining text again for every statement, which makes long scripts very slow. After a query they also
/// go on when a statement fails: one library runs the statements behind it, the other does not even report the error.
/// </summary>
internal static class SQLiteScript
{
    // The rules of sqlite3_complete: the statements inside CREATE TRIGGER belong to it, up to ";END;".
    private enum State { Start, Normal, Explain, Create, Trigger, TriggerSemicolon, TriggerEnd }

    /// <summary>Returns the statements, or the text itself when it has none.</summary>
    internal static IReadOnlyList<string> Split(string sql) => Parts(sql).Select(part => part.Text).ToArray();

    internal static IReadOnlyList<SqlPart> Parts(string sql)
    {
        var statements = new List<SqlPart>();
        var state = State.Start;
        // The first word of the statement, or -1 before it.
        int start = 0, first = -1;
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (SqlText.StartsLineComment(sql, i)) { i = SqlText.LineEnd(sql, i); continue; }
            if (SqlText.StartsBlockComment(sql, i))
            {
                i = SqlText.BlockCommentEnd(sql, i, nested: false);
                if (i < 0) break;
                continue;
            }
            if (c == ';')
            {
                i++;
                state = state is State.Trigger or State.TriggerSemicolon ? State.TriggerSemicolon : State.Start;
                if (state != State.Start) continue;
                if (first >= 0) statements.Add(new(sql[start..i], first, i - first));
                start = i; first = -1;
                continue;
            }
            if (first < 0) first = i;
            int from = i;
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SqlText.QuoteEnd(sql, i, bracketEscape: false);
                // The database reports text without an end.
                if (i < 0) break;
            }
            else if (IsWord(c)) { while (i < sql.Length && IsWord(sql[i])) i++; }
            else i++;
            state = Next(state, sql.AsSpan(from, i - from));
        }
        if (first >= 0) statements.Add(new(sql[start..], first, sql.Length - first));
        return statements.Count == 0 ? [new(sql, 0, sql.Length)] : statements;
    }

    private static State Next(State state, ReadOnlySpan<char> token)
    {
        bool Is(ReadOnlySpan<char> token, string word) => token.Equals(word, StringComparison.OrdinalIgnoreCase);
        return state switch
        {
            State.Start when Is(token, "EXPLAIN") => State.Explain,
            State.Start or State.Explain when Is(token, "CREATE") => State.Create,
            // EXPLAIN QUERY PLAN
            State.Explain when Is(token, "QUERY") || Is(token, "PLAN") => State.Explain,
            State.Create when Is(token, "TEMP") || Is(token, "TEMPORARY") => State.Create,
            State.Create when Is(token, "TRIGGER") => State.Trigger,
            State.TriggerSemicolon when Is(token, "END") => State.TriggerEnd,
            State.Trigger or State.TriggerSemicolon or State.TriggerEnd => State.Trigger,
            _ => State.Normal
        };
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' || c > 127;
}
