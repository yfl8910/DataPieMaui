#nullable enable
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>
/// Splits SQL Server scripts at GO. The server does not know GO: tools such as SSMS send the batches between the separators
/// one after another on the same connection. "GO 5" runs the batch before it five times.
/// </summary>
internal static class SqlServerScript
{
    private static readonly Regex Separator = new(@"\GGO(?:[ \t]+(?<count>[0-9]{1,9}))?[ \t]*(?:--[^\n]*)?\r?(?=\n|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Finds a separator at a position outside comments and quotes. It stands alone on its line.</summary>
    internal static bool IsSeparator(string sql, int at, out int end, out int count)
    {
        end = at; count = 1;
        if (sql[at] is not ('G' or 'g')) return false;
        for (int i = at - 1; i >= 0 && sql[i] != '\n'; i--) if (!char.IsWhiteSpace(sql[i])) return false;
        var match = Separator.Match(sql, at);
        if (!match.Success) return false;
        end = at + match.Length;
        if (match.Groups["count"] is { Success: true } times) count = int.Parse(times.Value);
        return true;
    }

    /// <summary>Returns the batches, or the text itself when it has no separator. Batches without statements are left out.</summary>
    internal static IReadOnlyList<SqlPart> Parts(string sql)
    {
        var batches = new List<SqlPart>();
        // The first word of the batch, or -1 before it.
        int start = 0, first = -1;
        bool separated = false;
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (SqlText.StartsLineComment(sql, i)) { i = SqlText.LineEnd(sql, i); continue; }
            if (SqlText.StartsBlockComment(sql, i))
            {
                i = SqlText.BlockCommentEnd(sql, i, nested: true);
                if (i < 0) break;
                continue;
            }
            if (IsSeparator(sql, i, out int end, out int count))
            {
                separated = true;
                if (first >= 0 && count > 0) batches.Add(new(sql[start..i], first, i - first, count));
                // The next batch begins on the next line, so that its line numbers are right.
                i = start = Math.Min(end + 1, sql.Length); first = -1;
                continue;
            }
            if (first < 0) first = i;
            if (c is '\'' or '"' or '[')
            {
                i = SqlText.QuoteEnd(sql, i, bracketEscape: true);
                // The database reports text without an end.
                if (i < 0) break;
            }
            else i++;
        }
        if (first >= 0 && separated) batches.Add(new(sql[start..], first, sql.Length - first));
        return batches.Count == 0 && !separated ? [new(sql, 0, sql.Length)] : batches;
    }
}
