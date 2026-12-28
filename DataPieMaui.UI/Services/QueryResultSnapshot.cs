using DataPieCore;

namespace DataPieMaui.Services;

public sealed class QueryResultSnapshot : IDisposable
{
    private readonly QueryPreviewResult data;
    private readonly QueryResultArchive? archive;
    private Action? cancelCapture;
    internal Func<QueryResultSnapshot, Task>? LoadFullResult { get; }
    public int RowCount => data.RowCount;
    public int ColumnCount => data.ColumnCount;
    public int TotalColumns => data.TotalColumns;
    public bool ValuesShortened => data.ValuesShortened;
    internal bool IsLimited => data.IsLimited;
    public bool Truncated => data.Truncated;
    public bool HasFullResult => archive != null || !data.IsLimited;
    public bool IsCapturing => cancelCapture != null;
    public void CancelCapture() => cancelCapture?.Invoke();
    public long TotalRows => archive?.RowCount ?? data.RowCount;
    public string Connection { get; }
    public string Source { get; }
    public DateTimeOffset? ExecutedAt { get; }
    internal QueryCaptureTiming? Timing { get; init; }
    internal int SearchColumnCount => archive?.ColumnCount ?? ColumnCount;
    internal string SearchColumnName(int column) => archive?.ColumnName(column) ?? data.GetColumnName(column);
    internal Type SearchColumnType(int column) => archive?.ColumnType(column) ?? data.GetColumnType(column);
    internal bool SearchIsTimeText(int column) => archive?.IsTimeText(column) ?? data.IsTimeText(column);
    public string GetColumnName(int column) => data.GetColumnName(column);
    public Type GetColumnType(int column) => data.GetColumnType(column);
    public bool IsTimeText(int column) => data.IsTimeText(column);
    public bool IsNull(int row, int column) => data.IsNull(row, column);
    public object GetValue(int row, int column) => data.GetValue(row, column);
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
        if (archive == null) throw new Shared.UserException("The full query result is not available. Run the query again to enable full-result search.", "完整查询结果不可用，请重新查询后再搜索完整结果。");
        return new QueryResultSnapshot(archive.SearchPreview(matcher, limit: 100, matchColumns: matchColumns, cancellation: cancellation),
            Connection, Source, archive, executedAt: ExecutedAt) { Timing = Timing };
    }
    public bool HasArchive => archive != null;
    /// <summary>Whether every row is here, saved or in memory. A statement without columns has nothing to export.</summary>
    public bool CanExport => HasFullResult && ColumnCount > 0;
    public void Export(string path, bool csv, ExcelStyle? style = null, CancellationToken cancellation = default)
    {
        if (!CanExport) throw new Shared.UserException("The full query result is unavailable.", "完整查询结果不可用，请重新查询。");
        if (archive != null) { archive.Export(path, csv, style, cancellation); return; }
        using var small = QueryResultArchive.FromPreview(data);
        small.Export(path, csv, style, cancellation);
    }
    internal bool SharesPreviewWith(QueryResultSnapshot other) => ReferenceEquals(data, other.data);
    public void Dispose()
    {
        cancelCapture = null;
        archive?.Dispose();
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
    private QueryResultSnapshot[] items = [];
    /// <summary>The results of the SQL that ran last, in order.</summary>
    public IReadOnlyList<QueryResultSnapshot> Items => items;
    /// <summary>The result shown now.</summary>
    public QueryResultSnapshot? Current { get; private set; }
    /// <summary>How many further results were not kept.</summary>
    public int Omitted { get; private set; }
    /// <summary>How many rows the SQL changed, or null when it only read or the database did not count them.</summary>
    public long? Affected { get; private set; }
    /// <summary>Whether the SQL ran without returning a table.</summary>
    public bool OnlyChanged => items is [{ ColumnCount: 0 }];
    public event Action? Changed;
    public void Set(QueryResultSnapshot? snapshot) => Set(snapshot == null ? [] : [snapshot]);
    public void Set(QueryResultSnapshot[] snapshots, int omitted = 0, long? affected = null)
    {
        Omitted = omitted;
        Affected = affected;
        Update(snapshots, snapshots.FirstOrDefault());
    }
    public bool Contains(QueryResultSnapshot snapshot) => Array.IndexOf(items, snapshot) >= 0;
    public void Show(QueryResultSnapshot snapshot)
    {
        if (Contains(snapshot) && !ReferenceEquals(snapshot, Current)) Update(items, snapshot);
    }
    /// <summary>Replaces one result and keeps the others. Does nothing when it is no longer here.</summary>
    internal bool Replace(QueryResultSnapshot old, QueryResultSnapshot snapshot)
    {
        if (!Contains(old)) return false;
        Update(items.Select(item => ReferenceEquals(item, old) ? snapshot : item).ToArray(), ReferenceEquals(Current, old) ? snapshot : Current);
        return true;
    }
    private void Update(QueryResultSnapshot[] snapshots, QueryResultSnapshot? current)
    {
        var previous = items; items = snapshots; Current = current;
        try { Changed?.Invoke(); }
        finally { foreach (var item in previous) if (!snapshots.Contains(item)) item.Dispose(); }
    }
}
