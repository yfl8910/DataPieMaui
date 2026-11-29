namespace DataPieMaui.Services.Shared;

// Query text and history outlive the rendered page. Results stay in the existing disk-backed session.
public sealed class SqlWorkbenchState
{
    public bool Collapsed { get; set; }
    public string ObjectKind { get; set; } = "Table";
    public string Search { get; set; } = "";
    public string SelectedObject { get; set; } = "";
    public string Tab { get; set; } = "results";
    public string ResultSql { get; set; } = "";
    public string Message { get; set; } = "";
    public string? Error { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public bool DesignerOpen { get; set; }
    public SqlQueryDesign Design { get; set; } = new();
    internal DBUtil.DbSchema? DesignSchema { get; set; }
    public List<SqlHistoryEntry> History { get; } = [];
    public void Remember(string connection, string sql, long elapsed, long rows)
    {
        if (sql.Length > 100_000) return;
        History.RemoveAll(item => item.Connection == connection && item.Sql == sql);
        History.Insert(0, new(connection, sql, elapsed, rows, DateTimeOffset.Now));
        if (History.Count > 20) History.RemoveRange(20, History.Count - 20);
    }
}
public sealed record SqlHistoryEntry(string Connection, string Sql, long Milliseconds, long Rows, DateTimeOffset At);
