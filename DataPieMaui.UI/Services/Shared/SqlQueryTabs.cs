namespace DataPieMaui.Services.Shared;

/// <summary>One query in the SQL editor with its own text, results and messages.</summary>
public sealed class SqlQueryTab
{
    private readonly Action sqlChanged;
    internal SqlQueryTab(SqlQueryTabs owner, int number)
    {
        Number = number;
        sqlChanged = owner.OnSqlChanged;
        Results.Changed += owner.OnResultsChanged;
    }
    public int Number { get; }
    public string Sql { get; set { if (field == value) return; field = value; sqlChanged(); } } = "";
    /// <summary>Name of the SQL file opened or saved last. It names the query and is offered when saving.</summary>
    public string FileName { get; set { if (field == value) return; field = value; sqlChanged(); } } = "";
    public QueryResultSession Results { get; } = new();
    public string Tab { get; set; } = "results";
    public string Message { get; set; } = "";
    public string? Error { get; set { field = value; ErrorPlace = null; } }
    /// <summary>Where <see cref="Error"/> happened, when that is known. A new error text clears it.</summary>
    public SqlErrorPlace? ErrorPlace { get; internal set; }
    /// <summary>The execution plan shown last, until its tab is closed.</summary>
    public IReadOnlyList<DataPieCore.QueryPlanStatement>? Plan { get; set; }
    /// <summary>The SQL that a history entry replaced in the editor.</summary>
    public (string Placed, string Previous)? Replaced { get; set; }
    /// <summary>Whether its SQL is being executed without reading a result.</summary>
    internal bool Executing { get; set; }
    internal bool IsBlank => string.IsNullOrWhiteSpace(Sql);
    internal void ClearResults()
    {
        foreach (var result in Results.Items) result.CancelCapture();
        Results.Set(null);
        ClosePlan();
    }
    internal void ClosePlan()
    {
        Plan = null;
        if (Tab == "plan") Tab = "results";
    }
}

public sealed class TooManyQueriesException() : InvalidOperationException($"Up to {SqlQueryTabs.Limit} queries can be open. Close one first."), DataPieCore.ILocalizedError
{
    public string ChineseMessage => $"最多打开 {SqlQueryTabs.Limit} 个查询，请先关闭一个。";
}

/// <summary>The open queries of the connected database. There is always at least one.</summary>
public sealed class SqlQueryTabs
{
    public const int Limit = 10;
    private readonly List<SqlQueryTab> items = [];
    private (SqlQueryTab Tab, int Index)? closed;
    public IReadOnlyList<SqlQueryTab> Items => items;
    public SqlQueryTab Active { get; private set; }
    public bool IsFull => items.Count >= Limit;
    /// <summary>The query closed last, until another one is opened.</summary>
    public SqlQueryTab? Closed => closed?.Tab;
    internal int ClosedStatusVersion { get; set; }
    public event Action? Changed;
    public event Action? SqlChanged;
    public event Action? ResultsChanged;

    public SqlQueryTabs() => items.Add(Active = new(this, 1));
    internal void OnSqlChanged() => SqlChanged?.Invoke();
    internal void OnResultsChanged() => ResultsChanged?.Invoke();

    public SqlQueryTab Add(string sql = "")
    {
        if (IsFull) throw new TooManyQueriesException();
        ForgetClosed();
        var tab = new SqlQueryTab(this, Enumerable.Range(1, Limit).First(number => items.All(item => item.Number != number)));
        items.Add(tab);
        Active = tab;
        tab.Sql = sql;
        Changed?.Invoke();
        return tab;
    }

    /// <summary>Shows the SQL without replacing other text: in the query that already has it, in an empty one, or in a new one.</summary>
    public SqlQueryTab Open(string sql)
    {
        if (Active.Sql != sql && items.Find(item => item.Sql == sql) is { } same) Activate(same);
        else if (Active.IsBlank) Active.Sql = sql;
        else if (Active.Sql != sql) return Add(sql);
        return Active;
    }

    public void Activate(SqlQueryTab tab)
    {
        if (ReferenceEquals(Active, tab) || !items.Contains(tab)) return;
        Active = tab;
        Changed?.Invoke();
    }

    /// <summary>Closes a query and keeps it for <see cref="Restore"/> unless there is nothing to restore. The last one stays open.</summary>
    public bool Close(SqlQueryTab tab)
    {
        int index = items.IndexOf(tab);
        if (index < 0 || items.Count == 1) return false;
        items.RemoveAt(index);
        if (ReferenceEquals(Active, tab)) Active = items[Math.Min(index, items.Count - 1)];
        if (!tab.IsBlank || tab.Results.Current != null)
        {
            ForgetClosed();
            closed = (tab, index);
        }
        Changed?.Invoke();
        return true;
    }

    public void Restore()
    {
        if (closed is not { } last) return;
        closed = null;
        items.Insert(Math.Min(last.Index, items.Count), last.Tab);
        Active = last.Tab;
        Changed?.Invoke();
    }

    internal void ClearResults()
    {
        foreach (var tab in items) { tab.Results.Set(null); tab.ClosePlan(); }
        closed?.Tab.Results.Set(null);
        closed?.Tab.ClosePlan();
    }

    internal SqlDraft[] ToDrafts() => items.Select(tab => new SqlDraft(tab.Number, tab.FileName, tab.Sql, ReferenceEquals(tab, Active))).ToArray();

    /// <summary>Replaces all queries, for example after connecting to another database.</summary>
    internal void Load(IReadOnlyList<SqlDraft> drafts)
    {
        ForgetClosed();
        foreach (var tab in items) tab.ClearResults();
        items.Clear();
        foreach (var draft in drafts.Take(Limit)) items.Add(new(this, draft.Number) { Sql = draft.Sql, FileName = draft.FileName });
        if (items.Count == 0) items.Add(new(this, 1));
        int active = drafts.Take(Limit).ToList().FindIndex(draft => draft.Active);
        Active = items[Math.Max(active, 0)];
        Changed?.Invoke();
    }

    private void ForgetClosed()
    {
        var last = closed; closed = null;
        last?.Tab.ClearResults();
    }
}

internal sealed record SqlDraft(int Number, string FileName, string Sql, bool Active);
