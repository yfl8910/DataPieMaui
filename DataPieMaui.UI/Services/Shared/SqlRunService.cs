using System.Data.SQLite;
using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>
/// Runs the SQL of the query page: asks before changes, offers a backup, and records the result, messages and history.
/// Each action runs the selected SQL, or the whole editor when nothing is selected.
/// The page passes its language as <c>text</c>, because messages are kept with the query.
/// </summary>
public sealed class SqlRunService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private SqlQueryTabs Queries => Context.SqlWorkbench.Queries;

    /// <summary>Runs the SQL and shows its results. <paramref name="start"/> is the place of the selection in the editor, or null for other SQL.</summary>
    public Task QueryAsync(string? selection, Func<string, string, string> text, int? start = null) => Context.Operations.RunReadAsync("Query", async watch =>
    {
        if (Context.Preview.IsRunning) return;
        // Another query may be shown before this one finishes.
        var query = Queries.Active;
        if (selection == null && string.IsNullOrWhiteSpace(query.Sql)) await Context.SqlObjects.GenerateTableAsync("SELECT", query);
        var before = query.Sql;
        var sql = selection ?? before;
        // Running a query executes whatever was selected or the editor contains.
        var warnings = Database.IsReadOnly ? [] : SqlRisk.Analyze(sql, Type);
        string? saved = null;
        // A read-only connection refuses changes by itself.
        bool changes = warnings.Count > 0 || !Database.IsReadOnly && SqlRisk.MayChange(sql, Type);
        if (changes)
        {
            if (Dialogs.Current != null) return;
            var backup = Context.Structure.OfferBackup();
            if (!await ConfirmAsync(warnings, backup, sql, "Run changes", $"This SQL may change data or structure in {State.Connection}. Run it?",
                "运行修改语句", $"这段 SQL 可能修改 {State.Connection} 的数据或结构。要运行吗？", "运行")) return;
            if (query.Sql != before) return;
            saved = await Context.Structure.BackupAsync(backup);
            State.SetStatus("Running SQL…", "正在执行…");
        }
        query.Error = null; query.Message = ""; query.Tab = "results";
        var results = query.Results;
        var previous = results.Current;
        // The results read before a failure or cancellation are shown.
        string Kept() => ReferenceEquals(previous, results.Current) || results.Current == null ? ""
            : text($" Results read before that are kept: {results.Items.Count}.", $"已保留之前读取的 {results.Items.Count} 个结果。");
        try
        {
            await Context.Preview.LoadAsync(results, sql, "SQL query", watch, openResults: false);
            var (english, chinese) = QueryPreviewService.Summary(results);
            string timedEnglish = $"{english} Elapsed: {watch.Elapsed.TotalSeconds:F1} s.";
            string timedChinese = $"{chinese}耗时 {watch.Elapsed.TotalSeconds:F1} 秒。";
            query.Message = results.OnlyChanged
                ? text(timedEnglish, timedChinese)
                : text(english, chinese);
            // Without a table, the message is the only result.
            if (results.OnlyChanged) query.Tab = "messages";
            if (saved != null)
                State.SetStatus($"Query completed in {watch.Elapsed.TotalSeconds:F1} s. Backup: " + saved,
                    $"查询已完成，耗时 {watch.Elapsed.TotalSeconds:F1} 秒。备份：" + saved);
            else if (results.OnlyChanged)
                State.SetStatus(timedEnglish, timedChinese);
            if (results is { OnlyChanged: true, Affected: { } affected }) await Context.SqlHistory.AddAsync(sql, watch.ElapsedMilliseconds, affected, SqlHistoryEntry.Changed);
            else await Context.SqlHistory.AddAsync(sql, watch.ElapsedMilliseconds, results.Items.Sum(item => item.TotalRows));
            await RefreshObjectsAsync(sql);
        }
        catch (OperationCanceledException)
        {
            var (canceled, chineseCanceled) = changes ? ("Execution canceled.", "执行已取消。") : ("Query canceled.", "查询已取消。");
            query.Message = text(canceled, chineseCanceled) + Kept();
            State.SetStatus(canceled, chineseCanceled);
            await RefreshObjectsAsync(sql);
        }
        catch (Exception ex)
        {
            query.Tab = "messages"; query.Message = Kept().Trim();
            await FailAsync(query, sql, watch, ex, text, SqlErrorPlace.Find(ex, sql, before, selection == null ? 0 : start),
                changes ? "SQL execution failed." : "Query failed.", changes ? "执行失败，请查看消息。" : "查询失败，请查看消息。");
        }
    });

    /// <summary>Runs the SQL of the designer, which only reads.</summary>
    public Task PreviewDesignAsync(string sql, Func<string, string, string> text) => Context.Operations.RunReadAsync("Preview designed SQL", async watch =>
    {
        if (Context.Preview.IsRunning) return;
        var query = Queries.Active;
        query.Error = null; query.Tab = "results";
        Context.SqlWorkbench.DesignResults = true;
        try
        {
            await Context.Preview.LoadAsync(query.Results, sql, "SQL designer", watch, openResults: false);
            await Context.SqlHistory.AddAsync(sql, watch.ElapsedMilliseconds, query.Results.Current?.TotalRows ?? 0);
        }
        catch (OperationCanceledException) { State.SetStatus("Query canceled.", "查询已取消。"); }
        catch (Exception ex) { await FailAsync(query, sql, watch, ex, text, null, "Query failed.", "查询失败。"); }
    });

    /// <summary>Shows how the database would run the SQL.</summary>
    public Task ExplainAsync(string? selection, Func<string, string, string> text) => RunAsync("Execution plan", async watch =>
    {
        var query = Queries.Active;
        var sql = selection ?? Required(query.Sql, "Enter SQL.", "请输入 SQL。");
        var connection = Database.Connection!;
        watch.Start();
        try
        {
            query.Plan = await Context.Operations.RunCancelableAsync(cancellation => QueryPlan.Explain(connection.ConnectionString, connection.DatabaseType, sql, cancellation),
                "Reading the execution plan…", "正在读取执行计划…", ("Cancel", "取消"));
            query.Error = null; query.Tab = "plan";
            State.SetStatus("Execution plan ready. The SQL was not run.", "已显示执行计划，没有执行 SQL。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            query.Error = ErrorText(ex, text); query.Message = ""; query.Tab = "messages";
            State.SetStatus("The execution plan could not be read.", "无法读取执行计划，请查看消息。");
        }
    });

    /// <summary>Runs the SQL without reading results. <paramref name="start"/> is the place of the selection in the editor.</summary>
    public Task ExecuteAsync(string? selection, Func<string, string, string> text, int? start = null) => RunAsync("Run SQL", async watch =>
    {
        var query = Queries.Active;
        var before = query.Sql;
        var sql = selection ?? Required(before, "Enter SQL.", "请输入 SQL。");
        Database.EnsureWritable();
        var backup = Context.Structure.OfferBackup();
        if (!await ConfirmAsync(SqlRisk.Analyze(sql, Type), backup, sql,
            "Run SQL", selection == null ? "Run the SQL in the editor against the current database?" : "Run the selected SQL against the current database?",
            "执行 SQL", selection == null ? "在当前数据库执行编辑器中的 SQL 吗？" : "在当前数据库执行选中的 SQL 吗？", "执行")) return;
        watch.Start();
        string? saved = await Context.Structure.BackupAsync(backup);
        watch.Restart();
        int count;
        query.Executing = true; Queries.OnResultsChanged();
        try
        {
            count = await Context.Operations.RunCancelableAsync(cancellation =>
            {
                using var access = Database.OpenAccess();
                return access.ExecuteSql(sql, cancellation);
            }, "Running SQL…", "正在执行 SQL…");
        }
        catch (OperationCanceledException)
        {
            query.Error = null; query.Tab = "messages";
            query.Message = text("Execution canceled. Unfinished changes were rolled back; statements committed before that are kept.", "执行已取消。未完成的修改已回滚，之前已提交的语句不会撤销。");
            var (note, chineseNote) = BackupNote(saved);
            State.SetStatus("SQL execution canceled." + note, "SQL 执行已取消。" + chineseNote);
            await RefreshObjectsAsync(sql);
            return;
        }
        catch (Exception ex)
        {
            query.Tab = "messages"; query.Message = "";
            await FailAsync(query, sql, watch, ex, text, SqlErrorPlace.Find(ex, sql, before, selection == null ? 0 : start), "SQL execution failed.", "SQL 执行失败，请查看消息。");
            return;
        }
        finally { query.Executing = false; }
        watch.Stop();
        query.Error = null; query.Tab = "messages";
        query.Message = text($"Affected rows: {count:N0}. Elapsed: {watch.Elapsed.TotalSeconds:F1} s.",
            $"受影响行数：{count:N0}。耗时 {watch.Elapsed.TotalSeconds:F1} 秒。");
        await Context.SqlHistory.AddAsync(sql, watch.ElapsedMilliseconds, Math.Max(count, 0), SqlHistoryEntry.Changed);
        var (kept, chineseKept) = BackupNote(saved, ". Backup: ");
        State.SetStatus($"SQL completed in {watch.Elapsed.TotalSeconds:F1} s: {Plural.Of(count, "row")} affected{kept}",
            $"SQL 执行完成，耗时 {watch.Elapsed.TotalSeconds:F1} 秒，影响 {count:N0} 行。{chineseKept}");
        await RefreshObjectsAsync(sql);
    });

    /// <summary>Records SQL that failed.</summary>
    private async Task FailAsync(SqlQueryTab query, string sql, System.Diagnostics.Stopwatch watch, Exception ex, Func<string, string, string> text,
        SqlErrorPlace? place, string status, string chineseStatus)
    {
        query.Error = ErrorText(ex, text);
        query.ErrorPlace = place;
        State.SetStatus(status, chineseStatus);
        await Context.SqlHistory.AddAsync(sql, watch.ElapsedMilliseconds, 0, SqlHistoryEntry.Failed);
        await RefreshObjectsAsync(sql, ex);
    }

    /// <summary>Shows new and removed objects on the other pages. After an error or cancellation, statements that ran before it may have changed some.</summary>
    private async Task RefreshObjectsAsync(string sql, Exception? error = null)
    {
        // Reading the objects again would wait for a lost connection.
        if (error is not (null or SQLiteException or Microsoft.Data.SqlClient.SqlException { Class: < 20 }) || !SqlRisk.MayChangeSchema(sql, Type)) return;
        try { await Context.RefreshSchemaAsync(afterChange: true); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("The objects were not read again after running SQL: {0}", ex); }
    }

    /// <summary>Asks before running the SQL. Warnings replace the ordinary question.</summary>
    private Task<bool> ConfirmAsync(IReadOnlyList<SqlWarning> warnings, BackupOption? backup, string sql,
        string title, string message, string chineseTitle, string chineseMessage, string chineseAccept) => warnings.Count == 0
        ? Dialogs.ConfirmAsync(title, message, "Run", chineseTitle, chineseMessage, chineseAccept, sql: sql, backup: backup)
        : Dialogs.ConfirmAsync("Risky SQL",
            $"In {State.Connection}:\n" + string.Join("\n", warnings.Select(w => "• " + w.English)) + "\n\nThis cannot be undone here.", "Run anyway",
            "危险操作", $"将在 {State.Connection} 中执行：\n" + string.Join("\n", warnings.Select(w => "• " + w.Chinese)) + "\n\n执行后无法在程序中撤销。", "仍要执行",
            sql: sql, backup: backup, danger: true);

    internal string ErrorText(Exception ex, Func<string, string, string> text)
    {
        // SQLite reports its own message when a query tries to write.
        if (Database.IsReadOnly && ex is SQLiteException { ResultCode: SQLiteErrorCode.ReadOnly }) ex = new ReadOnlyConnectionException();
        return text(ex.Message, ex.Chinese());
    }
}
