using System.Globalization;
using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>The search and sorting of one query result, kept while another one is shown.</summary>
internal sealed class ResultView(QueryResultSnapshot? snapshot)
{
    private Func<Func<string, object>, bool>? matcher;
    /// <summary>The rows shown: the result itself, or what a search of the full result found.</summary>
    public QueryResultSnapshot? Snapshot { get; private set; } = snapshot;
    /// <summary>The rows of the snapshot in the order they are shown.</summary>
    public int[] Order { get; private set; } = Rows(snapshot);
    public int SortColumn { get; private set; } = -1;
    public bool Descending { get; private set; }
    public AnalysisFilterConfig? Filters { get; private set; }
    public bool HasFilter => Filters?.Groups.Any(group => group.Rules.Count > 0) ?? false;

    /// <summary>Continues with a later snapshot that has the same rows.</summary>
    public void Update(QueryResultSnapshot later) => Snapshot = later;

    /// <summary>Shows what a search found. The matcher is null when the snapshot has only matching rows.</summary>
    public void Search(QueryResultSnapshot? found, AnalysisFilterConfig? filters, Func<Func<string, object>, bool>? matching)
    {
        (Snapshot, Filters, matcher) = (found, filters, matching);
        Arrange();
    }

    public void Sort(int column)
    {
        Descending = SortColumn == column && !Descending;
        SortColumn = column;
        Arrange();
    }

    private void Arrange()
    {
        if (Snapshot is not { } rows) return;
        Order = SortColumn >= 0 ? rows.Sort(SortColumn, Descending) : Rows(rows);
        if (matcher is { } matches) Order = Order.Where(row => matches(name => rows.GetValue(row, int.Parse(name, CultureInfo.InvariantCulture)))).ToArray();
    }

    private static int[] Rows(QueryResultSnapshot? snapshot) => Enumerable.Range(0, snapshot?.RowCount ?? 0).ToArray();
}
