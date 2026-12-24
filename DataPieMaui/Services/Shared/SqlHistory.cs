using System.Data.SQLite;

namespace DataPieMaui.Services.Shared;

/// <summary>Query history of the connected database, kept beside the saved connections unless the user turns that off.</summary>
public sealed class SqlHistoryService(WorkspaceContext context)
{
    private readonly HashSet<string> loaded = [];
    private readonly SemaphoreSlim gate = new(1, 1);
    public bool IsSaved { get; private set; } = true;
    /// <summary>Why the history could not be read or saved. Queries work without it.</summary>
    public string? Error { get; private set; }
    private SqlHistoryStore Store => new(context.StorePath);
    private string Key => context.Database.Connection is { } connection ? ExportPlanStore.DatabaseKey(connection) : "";
    private List<SqlHistoryEntry> All => context.SqlWorkbench.History;
    public IReadOnlyList<SqlHistoryEntry> Items { get { string key = Key; return All.Where(item => item.Connection == key).ToArray(); } }

    public Task LoadAsync() => UseAsync(Key, null);

    public Task AddAsync(string sql, long elapsed, long rows, string outcome = SqlHistoryEntry.Read)
    {
        string key = Key;
        return UseAsync(key, () =>
        {
            context.SqlWorkbench.Remember(key, sql, elapsed, rows, outcome);
            return IsSaved && All.FirstOrDefault() is { } entry && entry.Connection == key && entry.Sql == sql ? store => store.Add(entry) : null;
        });
    }

    // The history is loaded first, so a new entry never hides the saved ones.
    private async Task UseAsync(string key, Func<Action<SqlHistoryStore>?>? change)
    {
        if (key.Length == 0) return;
        await gate.WaitAsync();
        try
        {
            Action<SqlHistoryStore>? save = null; bool changed = false;
            try
            {
                if (!loaded.Contains(key))
                {
                    var (saved, entries) = await Task.Run(() => (Store.IsSaved(), Store.Load(key)));
                    IsSaved = saved; loaded.Add(key);
                    All.AddRange(entries.Where(entry => !All.Any(item => item.Connection == key && item.Sql == entry.Sql)));
                }
                save = change?.Invoke(); changed = true;
                if (save != null) await Task.Run(() => save(Store));
                Error = null;
            }
            catch (Exception ex) when (ex is SQLiteException or IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceError("Query history failed: {0}", ex);
                if (!changed) change?.Invoke();
                Error = ex.Message;
            }
        }
        finally { gate.Release(); }
    }

    public Task ClearAsync() => context.Operations.RunAsync("Clear history", async watch =>
    {
        string key = Key; int count = Items.Count;
        if (count == 0 || !await context.Dialogs.ConfirmAsync("Clear history", $"Delete the {count} history entries of {context.State.Connection}? This cannot be undone.", "Clear",
            "清空历史", $"将删除 {context.State.Connection} 的 {count} 条查询历史，无法恢复。", "清空", danger: true)) return;
        watch.Start();
        await Task.Run(() => Store.Clear(key));
        All.RemoveAll(item => item.Connection == key);
    });

    public Task SetSavedAsync(bool saved) => context.Operations.RunAsync("Change history setting", async watch =>
    {
        if (saved == IsSaved) return;
        if (!saved && !await context.Dialogs.ConfirmAsync("Stop saving history", "This deletes the saved query history and SQL drafts of all databases from this computer. The history and SQL shown now stay until you close the app.", "Stop and delete",
            "不再保存历史", "将删除本机保存的所有数据库的查询历史和 SQL 草稿。当前的历史和 SQL 会保留到退出程序。", "停止并删除", danger: true)) return;
        watch.Start();
        // Oldest first, so the saved order matches the list.
        var entries = All.AsEnumerable().Reverse().ToArray();
        await Task.Run(() => Store.SetSaved(saved, entries));
        IsSaved = saved;
        if (saved) await context.SqlDrafts.SaveCurrentAsync();
    });
}

internal sealed class SqlHistoryStore(string path)
{
    private readonly string connectionString = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();

    private T Use<T>(Func<SQLiteConnection, T> action)
    {
        using var connection = new SQLiteConnection(connectionString);
        connection.Open();
        // Deleted SQL must not stay readable in the file.
        Run(connection, "PRAGMA secure_delete=ON; CREATE TABLE IF NOT EXISTS SqlHistory(Id INTEGER PRIMARY KEY AUTOINCREMENT, DatabaseKey TEXT NOT NULL, Sql TEXT NOT NULL, Outcome TEXT NOT NULL, "
            + "RowTotal INTEGER NOT NULL, Milliseconds INTEGER NOT NULL, ExecutedAt TEXT NOT NULL, UNIQUE(DatabaseKey, Sql)); CREATE TABLE IF NOT EXISTS SqlDraft(DatabaseKey TEXT PRIMARY KEY, Sql TEXT NOT NULL); "
            + "CREATE TABLE IF NOT EXISTS SqlDraftTab(DatabaseKey TEXT NOT NULL, Number INTEGER NOT NULL, Position INTEGER NOT NULL, FileName TEXT NOT NULL, Sql TEXT NOT NULL, Active INTEGER NOT NULL, PRIMARY KEY(DatabaseKey, Number)); CREATE TABLE IF NOT EXISTS WorkspaceSetting(Name TEXT PRIMARY KEY, Value TEXT NOT NULL)");
        return action(connection);
    }
    private static object? Run(SQLiteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SQLiteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command.ExecuteScalar();
    }

    public bool IsSaved() => Use(connection => Run(connection, "SELECT Value FROM WorkspaceSetting WHERE Name='SaveSqlHistory'") as string != "0");

    public List<SqlHistoryEntry> Load(string database) => Use(connection =>
    {
        using var command = new SQLiteCommand("SELECT Sql, Milliseconds, RowTotal, ExecutedAt, Outcome FROM SqlHistory WHERE DatabaseKey=@database ORDER BY Id DESC LIMIT " + SqlWorkbenchState.HistoryLimit, connection);
        command.Parameters.AddWithValue("@database", database);
        using var reader = command.ExecuteReader();
        var entries = new List<SqlHistoryEntry>();
        while (reader.Read())
            entries.Add(new(database, reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture), reader.GetString(4)));
        return entries;
    });

    public void Add(SqlHistoryEntry entry) => Use(connection =>
    {
        using var transaction = connection.BeginTransaction();
        // Another window may have turned saving off.
        if (Run(connection, "SELECT Value FROM WorkspaceSetting WHERE Name='SaveSqlHistory'") as string != "0") Insert(connection, entry);
        transaction.Commit();
        return true;
    });
    private static void Insert(SQLiteConnection connection, SqlHistoryEntry entry) => Run(connection,
        "DELETE FROM SqlHistory WHERE DatabaseKey=@database AND Sql=@sql; INSERT INTO SqlHistory(DatabaseKey, Sql, Outcome, RowTotal, Milliseconds, ExecutedAt) VALUES(@database, @sql, @outcome, @rows, @elapsed, @at); "
        + "DELETE FROM SqlHistory WHERE DatabaseKey=@database AND Id NOT IN (SELECT Id FROM SqlHistory WHERE DatabaseKey=@database ORDER BY Id DESC LIMIT " + SqlWorkbenchState.HistoryLimit + ")",
        ("@database", entry.Connection), ("@sql", entry.Sql), ("@outcome", entry.Outcome), ("@rows", entry.Rows), ("@elapsed", entry.Milliseconds), ("@at", entry.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));

    public SqlDraft[] LoadDrafts(string database) => Use(connection =>
    {
        // Earlier versions kept a single draft in SqlDraft.
        using var command = new SQLiteCommand("SELECT Number, FileName, Sql, Active, Position FROM SqlDraftTab WHERE DatabaseKey=@database UNION ALL "
            + "SELECT 1, '', Sql, 1, 0 FROM SqlDraft WHERE DatabaseKey=@database AND NOT EXISTS (SELECT 1 FROM SqlDraftTab WHERE DatabaseKey=@database) ORDER BY 5", connection);
        command.Parameters.AddWithValue("@database", database);
        using var reader = command.ExecuteReader();
        var drafts = new List<SqlDraft>();
        while (reader.Read()) drafts.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3) != 0));
        return drafts.ToArray();
    });

    /// <summary>Replaces the drafts of a database.</summary>
    public void SaveDrafts(string database, IReadOnlyList<SqlDraft> drafts) => Use(connection =>
    {
        using var transaction = connection.BeginTransaction();
        Run(connection, "DELETE FROM SqlDraft WHERE DatabaseKey=@database; DELETE FROM SqlDraftTab WHERE DatabaseKey=@database", ("@database", database));
        if (Run(connection, "SELECT Value FROM WorkspaceSetting WHERE Name='SaveSqlHistory'") as string != "0")
            for (int i = 0; i < drafts.Count; i++)
                Run(connection, "INSERT INTO SqlDraftTab(DatabaseKey, Number, Position, FileName, Sql, Active) VALUES(@database, @number, @position, @file, @sql, @active)",
                    ("@database", database), ("@number", drafts[i].Number), ("@position", i), ("@file", drafts[i].FileName), ("@sql", drafts[i].Sql), ("@active", drafts[i].Active ? 1 : 0));
        transaction.Commit();
        return true;
    });

    public void Clear(string database) => Use(connection => Run(connection, "DELETE FROM SqlHistory WHERE DatabaseKey=@database", ("@database", database)));

    public void SetSaved(bool saved, IReadOnlyList<SqlHistoryEntry> entries) => Use(connection =>
    {
        using var transaction = connection.BeginTransaction();
        Run(connection, "INSERT INTO WorkspaceSetting(Name, Value) VALUES('SaveSqlHistory', @value) ON CONFLICT(Name) DO UPDATE SET Value=excluded.Value", ("@value", saved ? "1" : "0"));
        if (saved) foreach (var entry in entries) Insert(connection, entry);
        else Run(connection, "DELETE FROM SqlHistory; DELETE FROM SqlDraft; DELETE FROM SqlDraftTab");
        transaction.Commit();
        return true;
    });
}
