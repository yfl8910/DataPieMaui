#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using DataPieCore;

namespace DBUtil;

/// <summary>What a procedure prints and returns while it runs. Everything received before a failure is kept.
/// Long results are saved completely in temporary files until this is disposed.</summary>
public sealed class ProcedureOutput : IDisposable
{
    public const int MaxRows = 100;
    internal const int MaxResults = 20;
    internal const int MaxMessages = 1000;
    private readonly List<string> messages = [];
    private readonly List<QueryPreviewResult> results = [];
    private readonly Dictionary<QueryPreviewResult, QueryResultArchive> saved = [];
    /// <summary>How many bytes of results are saved for the export.</summary>
    internal long SpaceLeft { get; set; } = 512L * 1024 * 1024;

    public IReadOnlyList<string> Messages => messages;
    /// <summary>The first rows of each result set.</summary>
    public IReadOnlyList<QueryPreviewResult> Results => results;
    public int OmittedMessages { get; private set; }
    public int OmittedResults { get; private set; }
    public bool IsEmpty => messages.Count == 0 && results.Count == 0;

    /// <summary>The number of rows the procedure returned, or null when not all were saved.</summary>
    public long? TotalRows(QueryPreviewResult result) => saved.TryGetValue(result, out var archive) ? archive.RowCount : result.Truncated ? null : result.RowCount;
    public bool CanExport(QueryPreviewResult result) => result.ColumnCount > 0 && (saved.ContainsKey(result) || !result.IsLimited);

    /// <summary>Writes each complete result to its own sheet, named by the number of the result.</summary>
    public void Export(string path, Func<int, string> sheetName, ExcelStyle? style = null, CancellationToken cancellation = default)
    {
        using var workbook = new ExcelExporter(path);
        for (int i = 0; i < results.Count; i++)
        {
            if (!CanExport(results[i])) continue;
            using var small = saved.ContainsKey(results[i]) ? null : QueryResultArchive.FromPreview(results[i]);
            (small ?? saved[results[i]]).WriteSheet(workbook, sheetName(i + 1), style, cancellation);
        }
        cancellation.ThrowIfCancellationRequested();
        workbook.Complete();
    }

    public void Dispose()
    {
        foreach (var archive in saved.Values) archive.Dispose();
        saved.Clear();
    }

    internal void AddMessage(string message)
    {
        if (messages.Count < MaxMessages) messages.Add(message); else OmittedMessages++;
    }

    /// <summary>Reads every result to its end. Stopping early would stop the procedure as well.</summary>
    internal void ReadAll(IDataReader reader)
    {
        do if (reader.FieldCount > 0) Add(reader); while (reader.NextResult());
    }

    internal void Add(IDataReader reader)
    {
        if (results.Count == MaxResults) { OmittedResults++; return; }
        QueryPreviewResult? first = null;
        try
        {
            var archive = QueryResultArchive.Capture(SqlServerValueReader.Wrap(reader), MaxRows, preview => first = preview, CancellationToken.None, out var all, bounded: true, SpaceLeft);
            first = all!;
            if (!first.IsLimited) { archive.Dispose(); return; }
            saved.Add(first, archive);
            SpaceLeft -= archive.SavedBytes;
        }
        // Only the export needs the file, so a full disk does not stop the procedure.
        catch (Exception ex) when (ex is ResultTooLargeException or IOException or UnauthorizedAccessException) { }
        // Rows received before an error are kept.
        finally { if (first != null) results.Add(first); else OmittedResults++; }
    }
}