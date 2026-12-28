using System.Data.SQLite;

namespace DataPieMaui.Services.Shared;

/// <summary>Keeps the SQL of all open queries for each database, also after the app closes unless saving on this computer is turned off.</summary>
public sealed class SqlDraftService
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(800);
    private readonly WorkspaceContext context;
    private readonly Dictionary<string, SqlDraft[]> drafts = [];
    private readonly Lock pendingLock = new(), saveLock = new();
    private readonly Timer timer;
    // By database. Drafts stay here until they are saved.
    private readonly Dictionary<string, SqlDraft[]> pending = [];
    private string key = "";
    private bool opening;
    /// <summary>Why the drafts could not be saved. They are tried again with the next change and before the window closes.</summary>
    public Exception? Error { get; private set; }
    private SqlQueryTabs Queries => context.SqlWorkbench.Queries;

    public SqlDraftService(WorkspaceContext context)
    {
        this.context = context;
        timer = new Timer(_ => Flush());
        Queries.SqlChanged += Remember;
        Queries.Changed += Remember;
    }

    // Typing is saved after a short pause.
    private void Remember()
    {
        if (key.Length == 0 || opening) return;
        var current = drafts[key] = Queries.ToDrafts();
        lock (pendingLock) pending[key] = current;
        timer.Change(Delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Saves outstanding changes now, for example before the window closes.</summary>
    public void Flush()
    {
        // The latest text is taken inside the lock, so an older one can never be written after it.
        lock (saveLock)
        {
            KeyValuePair<string, SqlDraft[]>[] latest;
            lock (pendingLock) latest = pending.ToArray();
            if (latest.Length == 0) return;
            Exception? error = null;
            try
            {
                foreach (var (database, changed) in latest)
                {
                    new SqlHistoryStore(context.StorePath).SaveDrafts(database, changed.Where(draft => draft.Sql.Trim().Length > 0).ToArray());
                    // Text typed meanwhile is still to be saved.
                    lock (pendingLock) if (ReferenceEquals(pending[database], changed)) pending.Remove(database);
                }
            }
            // The text stays in the editor. A locked or unwritable file must not interrupt work.
            catch (Exception ex) when (ex is SQLiteException or IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceError("SQL drafts were not saved: {0}", ex);
                error = ex;
            }
            bool shown = Error != null || error != null;
            Error = error;
            if (shown) Queries.OnResultsChanged();
        }
    }

    /// <summary>Shows the queries of the database that was just connected.</summary>
    public async Task OpenAsync()
    {
        string next = context.Database.Connection!.Key;
        var stored = await Task.Run(() =>
        {
            Flush();
            if (drafts.TryGetValue(next, out var current)) return current;
            try { return File.Exists(context.StorePath) ? new SqlHistoryStore(context.StorePath).LoadDrafts(next) : []; }
            catch (Exception ex) when (ex is SQLiteException or IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceError("SQL drafts were not read: {0}", ex); return []; }
        });
        opening = true;
        try { key = next; Queries.Load(stored); drafts[next] = Queries.ToDrafts(); }
        finally { opening = false; }
    }

    internal Task SaveCurrentAsync() { Remember(); return Task.Run(Flush); }
}
