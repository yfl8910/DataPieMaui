using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>
/// Where a script failed, as shown with the message. <paramref name="Statement"/> is 0 when only the line is known, <paramref name="Batch"/> is 0 without GO.
/// For a <paramref name="WholeBatch"/>, the line is where the batch begins.
/// <paramref name="Start"/> is the place in the text area, or null when the SQL did not come from the editor.
/// </summary>
public sealed record SqlErrorPlace(string EditorSql, int? Start, int Length, int Statement, int Line, string Preview, bool KeepsEarlier, int Batch = 0, bool WholeBatch = false)
{
    private const int PreviewLength = 300;

    /// <summary>Whether the editor still has the text that failed.</summary>
    public bool IsIn(string editorSql) => Start != null && EditorSql == editorSql;

    /// <param name="selectionStart">Where <paramref name="sql"/> begins in the text area, or null when it is not from the editor.</param>
    internal static SqlErrorPlace? Find(Exception ex, string sql, string editorSql, int? selectionStart)
    {
        if (SqlErrorLocation.Of(ex) is not { } at) return null;
        // A text area counts every line break as one character.
        int start = Lines(sql[..at.Start]).Length;
        string failed = Lines(sql.Substring(at.Start, at.Length)), before = Lines(sql)[..start];
        if (selectionStart is { } from)
        {
            string editor = Lines(editorSql);
            start += from;
            // The selection was read just before the editor's text.
            if (start + failed.Length > editor.Length || !editor.AsSpan(start).StartsWith(failed)) selectionStart = null;
            else before = editor[..start];
        }
        return new(editorSql, selectionStart == null ? null : start, failed.Length, at.Statement, before.Count(c => c == '\n') + 1,
            at.Statement == 0 && !at.WholeBatch ? "" : Short(failed), (at.Statement > 1 || at.Batch > 1) && !SqlRisk.ReadsOnly(sql), at.Batch, at.WholeBatch);
    }

    private static string Lines(string text) => text.Replace("\r\n", "\n");
    private static string Short(string sql) => string.Join(' ', sql[..Math.Min(sql.Length, PreviewLength)].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) + (sql.Length > PreviewLength ? "…" : "");
}
