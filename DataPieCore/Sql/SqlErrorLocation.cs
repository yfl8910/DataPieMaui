#nullable enable
using System;
using System.Linq;

namespace DataPieCore;

/// <summary>One statement or batch of a script. Its text may begin with comments; <paramref name="Start"/> is the first word, as a position in the script.</summary>
internal readonly record struct SqlPart(string Text, int Start, int Length, int Repeat = 1)
{
    /// <summary>Where <see cref="Text"/> begins in the script.</summary>
    internal int TextStart => Start + Length - Text.Length;
}

/// <summary>
/// The place in a script where the database reported an error, kept with the exception.
/// <paramref name="Statement"/> counts from 1, or is 0 for SQL Server, which reports a line.
/// <paramref name="Batch"/> counts the parts between GO from 1, or is 0 without GO. <paramref name="WholeBatch"/> means that the line is not known.
/// </summary>
internal sealed record SqlErrorLocation(int Start, int Length, int Statement, int Batch = 0, bool WholeBatch = false)
{
    private const string Key = "DataPie.SqlErrorLocation";

    internal static SqlErrorLocation? Of(Exception ex) => ex.Data[Key] as SqlErrorLocation;

    /// <summary>For an exception filter: remembers the failing statement and never catches the exception. A script of one statement needs no place.</summary>
    internal static bool Mark(Exception ex, SqlPart part, int index, int count)
    {
        if (count > 1) ex.Data[Key] = new SqlErrorLocation(part.Start, part.Length, index + 1);
        return false;
    }

    /// <summary>The same for SQL Server, which reports a line of the command.</summary>
    /// <param name="batch">The number of the batch that contains the command, from 1.</param>
    internal static bool MarkLine(Exception ex, string sql, SqlPart command, int batch, int batches)
    {
        if (ex is not Microsoft.Data.SqlClient.SqlException error) return false;
        if (batches == 1) batch = 0;
        if (Line(error, sql, command) is { } line) ex.Data[Key] = new SqlErrorLocation(line.Start, line.Length, 0, batch);
        else if (batch > 0) ex.Data[Key] = new SqlErrorLocation(command.Start, command.Length, 0, batch, WholeBatch: true);
        return false;
    }

    private static (int Start, int Length)? Line(Microsoft.Data.SqlClient.SqlException error, string sql, SqlPart command)
    {
        // Inside procedures, triggers and dynamic SQL the line belongs to another text.
        if (error.LineNumber < 1 || !sql.AsSpan().Trim().Contains('\n')
            || (Defines(command.Text) is { } defines ? !defines && !string.IsNullOrEmpty(error.Procedure) : true)) return null;
        int from = command.TextStart == 0 ? 0 : sql.LastIndexOf('\n', command.TextStart - 1) + 1;
        for (int line = 1; line < error.LineNumber; line++)
        {
            from = sql.IndexOf('\n', from) + 1;
            if (from == 0) return null;
        }
        int end = SqlText.LineEnd(sql, from);
        while (from < end && char.IsWhiteSpace(sql[from])) from++;
        while (end > from && char.IsWhiteSpace(sql[end - 1])) end--;
        return end > from && from < command.Start + command.Length ? (from, end - from) : null;
    }

    /// <summary>Whether the batch creates a procedure or similar, whose name then comes with errors in the batch itself. Null when it runs dynamic SQL.</summary>
    private static bool? Defines(string sql)
    {
        try
        {
            var tokens = SQLiteTableSql.Tokenize(sql, sqlServer: true);
            int kind = tokens.Count > 3 && tokens[0].Is("CREATE") && tokens[1].Is("OR") && tokens[2].Is("ALTER") ? 3 : 1;
            if (tokens.Count > kind && (tokens[0].Is("CREATE") || tokens[0].Is("ALTER"))
                && (tokens[kind].Is("PROC") || tokens[kind].Is("PROCEDURE") || tokens[kind].Is("FUNCTION") || tokens[kind].Is("TRIGGER") || tokens[kind].Is("VIEW"))) return true;
            bool dynamic = tokens.Where((token, i) => token.Is("sp_executesql") || (token.Is("EXEC") || token.Is("EXECUTE")) && i + 1 < tokens.Count && tokens[i + 1].Text == "(").Any();
            return dynamic ? null : false;
        }
        catch (FormatException) { return false; }
    }
}
