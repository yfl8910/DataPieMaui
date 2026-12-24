namespace DataPieMaui.Services.Shared;

// Query text and history outlive the rendered page. Results stay in the existing disk-backed session.
public sealed class SqlWorkbenchState
{
    public bool Collapsed { get; set; }
    public string ObjectKind { get; set; } = "Table";
    public string Search { get; set; } = "";
    public string SelectedObject { get; set; } = "";
    public string Tab { get; set; } = "results";
    public string Message { get; set; } = "";
    public string? Error { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public bool DesignerOpen { get; set; }
    public SqlQueryDesign Design { get; set; } = new();
    internal DBUtil.DbSchema? DesignSchema { get; set; }
    public List<SqlHistoryEntry> History { get; } = [];
    /// <summary>History entries kept for each database.</summary>
    public const int HistoryLimit = 20;
    /// <summary>Name of the SQL file opened or saved last, offered when saving.</summary>
    public string FileName { get; set; } = "";
    public string HistorySearch { get; set; } = "";
    /// <summary>The SQL that a history entry replaced in the editor.</summary>
    public (string Placed, string Previous)? Replaced { get; set; }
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
