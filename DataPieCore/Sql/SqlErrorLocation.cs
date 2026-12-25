#nullable enable
using System;
using System.Linq;

namespace DataPieCore;

/// <summary>One statement of a script. Its text may begin with comments; <paramref name="Start"/> is the first word, as a position in the script.</summary>
internal readonly record struct SqlPart(string Text, int Start, int Length);

/// <summary>
/// The place in a script where the database reported an error, kept with the exception.
/// <paramref name="Statement"/> counts from 1, or is 0 when only the line is known.
/// </summary>
internal sealed record SqlErrorLocation(int Start, int Length, int Statement)
{
    private const string Key = "DataPie.SqlErrorLocation";

    internal static SqlErrorLocation? Of(Exception ex) => ex.Data[Key] as SqlErrorLocation;

    /// <summary>For an exception filter: remembers the failing statement and never catches the exception. A script of one statement needs no place.</summary>
    internal static bool Mark(Exception ex, SqlPart part, int index, int count)
    {
        if (count > 1) ex.Data[Key] = new SqlErrorLocation(part.Start, part.Length, index + 1);
        return false;
    }

    /// <summary>The same for SQL Server, which reports a line of the command that begins at <paramref name="start"/>.</summary>
    internal static bool MarkLine(Exception ex, string sql, int start = 0)
    {
        // Inside procedures, triggers and dynamic SQL the line belongs to another text.
        if (ex is not Microsoft.Data.SqlClient.SqlException { LineNumber: > 0 } error || !string.IsNullOrEmpty(error.Procedure)
            || !sql.AsSpan().Trim().Contains('\n') || RunsText(sql)) return false;
        int from = start == 0 ? 0 : sql.LastIndexOf('\n', start - 1) + 1;
        for (int line = 1; line < error.LineNumber; line++)
        {
            from = sql.IndexOf('\n', from) + 1;
            if (from == 0) return false;
        }
        int end = SqlText.LineEnd(sql, from);
        while (from < end && char.IsWhiteSpace(sql[from])) from++;
        while (end > from && char.IsWhiteSpace(sql[end - 1])) end--;
        if (end > from) ex.Data[Key] = new SqlErrorLocation(from, end - from, 0);
        return false;
    }

    private static bool RunsText(string sql)
    {
        try
        {
            var tokens = SQLiteTableSql.Tokenize(sql, sqlServer: true);
            return tokens.Where((token, i) => token.Is("sp_executesql") || (token.Is("EXEC") || token.Is("EXECUTE")) && i + 1 < tokens.Count && tokens[i + 1].Text == "(").Any();
        }
        catch (FormatException) { return false; }
    }
}
