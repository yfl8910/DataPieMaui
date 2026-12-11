using DataPieCore;
using System.Text;

namespace DataPieMaui.Services;

public sealed class QueryResultSnapshot : IDisposable
{
    private readonly QueryPreviewResult data;
    private readonly QueryResultArchive? archive;
    private Action? cancelCapture;
    internal Func<QueryResultSnapshot, Task>? LoadFullResult { get; }
    public int RowCount => data.RowCount;
    public int ColumnCount => data.ColumnCount;
    public bool Truncated => data.Truncated;
    public bool HasFullResult => archive != null || !data.Truncated;
    public bool IsCapturing => cancelCapture != null;
    public void CancelCapture() => cancelCapture?.Invoke();
    public long TotalRows => archive?.RowCount ?? data.RowCount;
    public string Connection { get; }
    public string Source { get; }
    public DateTimeOffset? ExecutedAt { get; }
    public string GetColumnName(int column) => data.GetColumnName(column);
    public Type GetColumnType(int column) => data.GetColumnType(column);
    public bool IsNull(int row, int column) => data.IsNull(row, column);
    public object GetValue(int row, int column) => data.GetValue(row, column);
    public string FormatCell(int row, int column) => data.FormatDisplayCell(row, column);
    public string FormatGridCell(int row, int column) => data.FormatGridCell(row, column);

    // The immutable result is shared, without copying rows or binary buffers.
    public QueryResultSnapshot(QueryPreviewResult data, string connection, string source = "SQL query", QueryResultArchive? archive = null, Action? cancelCapture = null, Func<QueryResultSnapshot, Task>? loadFullResult = null, DateTimeOffset? executedAt = null)
    {
        this.data = data;
        this.archive = archive;
        this.cancelCapture = cancelCapture;
        LoadFullResult = loadFullResult;
        Connection = connection;
        Source = source;
        ExecutedAt = executedAt;
    }
    public QueryResultSnapshot SearchFull(Func<Func<string, object>, bool> matcher, IReadOnlyCollection<int>? matchColumns = null,
        CancellationToken cancellation = default)
    {
        if (archive == null) throw new InvalidOperationException("The full query result is not available. Run the query again to enable full-result search.");
        return new QueryResultSnapshot(archive.Search(matcher, limit: 100, matchColumns: matchColumns, cancellation: cancellation), Connection, Source, archive, executedAt: ExecutedAt);
    }
    public bool HasArchive => archive != null;
    public void Export(string path, bool csv)
    {
        if (archive == null) throw new InvalidOperationException("The full query result is unavailable.");
        archive.Export(path, csv);
    }
    internal bool SharesPreviewWith(QueryResultSnapshot other) => ReferenceEquals(data, other.data);
    public void Dispose()
    {
        cancelCapture = null;
        archive?.Dispose();
    }

    public string CopyText(IEnumerable<int> indices)
    {
        static string Escape(string text) => text.IndexOfAny(['\t', '\r', '\n', '"']) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
        var output = new StringBuilder();
        output.AppendLine(string.Join('\t', Enumerable.Range(0, ColumnCount).Select(c => Escape(GetColumnName(c)))));
        foreach (int index in indices)
            output.AppendLine(string.Join('\t', Enumerable.Range(0, ColumnCount).Select(c => Escape(data.FormatCell(index, c)))));
        return output.ToString();
    }

    public int[] Sort(int column, bool descending)
    {
        var indices = Enumerable.Range(0, RowCount);
        if (GetColumnType(column) == typeof(byte[])) return indices.ToArray();
        var comparer = Comparer<int>.Create((a, b) => data.Compare(a, b, column));
        return (descending ? indices.OrderByDescending(i => i, comparer) : indices.OrderBy(i => i, comparer)).ToArray();
    }
}

public sealed class QueryResultSession
{
    public QueryResultSnapshot? Current { get; private set; }
    public event Action? Changed;
    public void Set(QueryResultSnapshot? snapshot)
    {
        var previous = Current; Current = snapshot;
        try { Changed?.Invoke(); }
        finally { if (!ReferenceEquals(previous, snapshot)) previous?.Dispose(); }
    }
}
