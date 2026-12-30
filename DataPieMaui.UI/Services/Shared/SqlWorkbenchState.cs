namespace DataPieMaui.Services.Shared;

// Query text and history outlive the rendered page. Results stay in the existing disk-backed session.
public sealed class SqlWorkbenchState
{
    public string ObjectKind { get; set; } = "Table";
    public string Search { get; set; } = "";
    public string SelectedObject { get; set; } = "";
    /// <summary>The open queries. The members below belong to the one shown.</summary>
    public SqlQueryTabs Queries { get; } = new();
    public string Tab { get => Queries.Active.Tab; set => Queries.Active.Tab = value; }
    public string Message { get => Queries.Active.Message; set => Queries.Active.Message = value; }
    public string? Error { get => Queries.Active.Error; set => Queries.Active.Error = value; }
    public bool DesignerOpen { get; set; }
    /// <summary>Whether the designer shows the results below its canvas. A preview opens them.</summary>
    public bool DesignResults { get; set; }
    public SqlQueryDesign Design { get; set; } = new();
    internal DBUtil.DbSchema? DesignSchema { get; set; }
    internal void ResetDesign(DBUtil.DbSchema? schema)
    {
        if (ReferenceEquals(DesignSchema, schema)) return;
        Design = new();
        DesignSchema = schema;
        DesignerOpen = false;
        DesignResults = false;
    }
    public List<SqlHistoryEntry> History { get; } = [];
    /// <summary>History entries kept for each database.</summary>
    public const int HistoryLimit = 20;
    public string HistorySearch { get; set; } = "";
    public void Remember(string connection, string sql, long elapsed, long rows, string outcome = SqlHistoryEntry.Read)
    {
        if (sql.Length > 100_000) return;
        History.RemoveAll(item => item.Connection == connection && item.Sql == sql);
        History.Insert(0, new(connection, sql, elapsed, rows, DateTimeOffset.Now, outcome));
        foreach (var item in History.Where(item => item.Connection == connection).Skip(HistoryLimit).ToArray()) History.Remove(item);
    }
}
/// <summary>Connection identifies the database without credentials.</summary>
public sealed record SqlHistoryEntry(string Connection, string Sql, long Milliseconds, long Rows, DateTimeOffset At, string Outcome = SqlHistoryEntry.Read)
{
    public const string Read = "Read", Changed = "Changed", Failed = "Failed";
}
