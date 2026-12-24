using System.Data.SQLite;

namespace DataPieMaui.Services.Shared;

/// <summary>Keeps the text of the SQL editor for each database, also after the app closes unless saving on this computer is turned off.</summary>
public sealed class SqlDraftService
{
    private const int MaxSavedLength = 1_000_000;
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(800);
    private readonly WorkspaceContext context;
    private readonly Dictionary<string, string> drafts = [];
    private readonly Lock pendingLock = new(), saveLock = new();
    private readonly Timer timer;
    private (string Key, string Sql)? pending;
    private string key = "";
    private bool opening;

    public SqlDraftService(WorkspaceContext context)
    {
        this.context = context;
        timer = new Timer(_ => Flush());
        context.Form.SqlChanged += Remember;
    }

    // Typing is saved after a short pause.
    private void Remember()
    {
        if (key.Length == 0 || opening) return;
        drafts[key] = context.Form.Sql;
        lock (pendingLock) pending = (key, context.Form.Sql);
        timer.Change(Delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Saves outstanding changes now, for example before the window closes.</summary>
    public void Flush()
    {
        // The latest text is taken inside the lock, so an older one can never be written after it.
        lock (saveLock)
        {
            (string Key, string Sql)? draft;
            lock (pendingLock) { draft = pending; pending = null; }
            if (draft is not { } value) return;
            try { new SqlHistoryStore(context.StorePath).SaveDraft(value.Key, value.Sql.Length > MaxSavedLength ? "" : value.Sql); }
            // The text stays in the editor. A locked or unwritable file must not interrupt work.
            catch (Exception ex) when (ex is SQLiteException or IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceError("SQL draft was not saved: {0}", ex); }
        }
    }

    /// <summary>Shows the draft of the database that was just connected.</summary>
    public async Task OpenAsync()
    {
        string next = ExportPlanStore.DatabaseKey(context.Database.Connection!);
        string? sql = await Task.Run(() =>
        {
            Flush();
            if (drafts.TryGetValue(next, out var current)) return current;
            try { return File.Exists(context.StorePath) ? new SqlHistoryStore(context.StorePath).LoadDraft(next) : null; }
            catch (Exception ex) when (ex is SQLiteException or IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceError("SQL draft was not read: {0}", ex); return null; }
        });
        opening = true;
        try { key = next; context.Form.Sql = drafts[next] = sql ?? ""; }
        finally { opening = false; }
        context.SqlWorkbench.FileName = "";
        context.SqlWorkbench.Replaced = null;
    }

    internal Task SaveCurrentAsync() { Remember(); return Task.Run(Flush); }
}
