using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>One run in batches, from its settings to its result. It keeps running when the page is drawn again.</summary>
public sealed class BatchedChangeSession(string database, BatchedPlan plan, Func<int, int, Action<BatchedProgress>, CancellationToken, BatchedOutcome> execute) : IDialogForm, IDialogTask
{
    public string Title => "Run in batches · " + Database;
    public string ChineseTitle => "分批执行 · " + Database;
    private readonly CancellationTokenSource cancellation = new();
    private long shown;
    public string Database { get; } = database;
    public BatchedPlan Plan { get; } = plan;
    public int Rows { get; set; } = BatchedChange.DefaultRows;
    public int Pause { get; set; }
    /// <summary>Whether closing the window before the start goes back to where the statement was chosen.</summary>
    public bool CanReturn { get; init; }
    public bool Valid => Rows is >= 1 and <= BatchedChange.MaximumRows && Pause is >= 0 and <= BatchedChange.MaximumPause;
    public bool Running { get; private set; }
    public bool Stopping => Running && cancellation.IsCancellationRequested;
    public BatchedProgress? Progress { get; private set; }
    public BatchedOutcome? Outcome { get; private set; }
    /// <summary>The condition that leaves out the finished rows of an unfinished update.</summary>
    public string? RemainingCondition => Plan.Statement.IsDelete || Outcome?.LastKey is not { } key ? null
        : $"{Plan.Key[0]} > " + (decimal.TryParse(key, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) ? key : SqlQueryBuilder.TextValue(key));
    public event Action? Changed;
    public event Action? BecameIdle;

    public async Task StartAsync()
    {
        if (Running || Outcome != null || !Valid || Plan.Rows == 0) return;
        Running = true; Changed?.Invoke();
        try { Outcome = await Task.Run(() => execute(Rows, Pause, Report, cancellation.Token)); Progress = Outcome.Progress; }
        catch (Exception ex) { Outcome = new(Progress ?? new(Plan.Rows, 0, 0, 0, 0, TimeSpan.Zero, 0, 0), false, ex, null); }
        finally { Running = false; Changed?.Invoke(); BecameIdle?.Invoke(); }
    }
    public void Stop() { if (Running) { cancellation.Cancel(); Changed?.Invoke(); } }

    private void Report(BatchedProgress progress)
    {
        Progress = progress;
        if (Environment.TickCount64 - shown < 250) return;
        shown = Environment.TickCount64;
        Changed?.Invoke();
    }
}

/// <summary>Runs a large DELETE or UPDATE in batches.</summary>
public sealed class BatchedChangeService(WorkspaceContext context)
{
    /// <summary>Runs the SQL of the editor.</summary>
    public Task RunAsync(string sql, Func<string, string, string> text) => context.Operations.RunAsync("Run in batches", _ => RunAsync(sql, text, canReturn: false));

    /// <summary>Runs a saved statement. Called inside the shared operation gate. Returns false to choose again: nothing was run, and the reason was shown.</summary>
    internal async Task<bool> RunSavedAsync(string sql, Func<string, string, string> text)
    {
        try { return await RunAsync(sql, text, canReturn: true); }
        catch (OperationCanceledException) { context.State.SetStatus("Canceled. Nothing was changed.", "已取消，未修改任何数据。"); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("Run in batches failed: {0}", ex);
            context.State.SetStatus("Batches were not started. Nothing was changed.", "未开始分批执行，没有修改任何数据。");
            await context.Dialogs.AlertAsync("Run in batches", ex.Message, "分批执行", ex.Chinese());
        }
        return false;
    }

    private async Task<bool> RunAsync(string sql, Func<string, string, string> text, bool canReturn)
    {
        var query = context.SqlWorkbench.Queries.Active;
        var database = context.Database;
        database.EnsureWritable();
        string connection = database.Connection!.ConnectionString;
        var plan = await context.Operations.RunCancelableAsync(cancellation => BatchedChange.Prepare(connection, sql, cancellation), "Counting the rows…", "正在统计行数…", ("Cancel", "取消"));
        bool delete = plan.Statement.IsDelete;
        if (plan.Rows == 0)
        {
            context.State.SetStatus("No rows match the condition. Nothing was changed.", "没有符合条件的行，未修改任何数据。");
            await context.Dialogs.AlertAsync("Run in batches", "No rows match the condition. Nothing was changed.", "分批执行", "没有符合条件的行，未修改任何数据。");
            return false;
        }
        var session = new BatchedChangeSession(context.State.Connection, plan, (rows, pause, report, cancellation) => BatchedChange.Run(connection, plan, rows, pause, report, cancellation)) { CanReturn = canReturn };
        context.State.SetStatus("Run in batches…", "分批执行…");
        await context.Dialogs.ShowAsync(session);
        if (session.Outcome is not { } outcome) { context.State.SetStatus("Canceled. Nothing was changed.", "已取消，未修改任何数据。"); return false; }

        var progress = outcome.Progress;
        string english = (outcome.Error != null ? "Batches failed" : outcome.Stopped ? "Batches stopped" : "Batches completed") + $": {Plural.Of(progress.Affected, "row")} {(delete ? "deleted" : "updated")}.";
        string chinese = (outcome.Error != null ? "分批执行出错" : outcome.Stopped ? "分批执行已停止" : "分批执行完成") + $"：已{(delete ? "删除" : "更新")} {progress.Affected:N0} 行。";
        if (session.RemainingCondition is { } remaining)
        {
            english += $" To continue with the remaining rows, add this condition: {remaining}";
            chinese += $"如需继续处理剩下的行，请加上条件：{remaining}";
        }
        query.Error = outcome.Error == null ? null : text(outcome.Error.Message, outcome.Error.Chinese());
        query.Tab = "messages"; query.Message = text(english, chinese);
        context.State.SetStatus(english, chinese);
        await context.SqlHistory.AddAsync(sql, (long)progress.Elapsed.TotalMilliseconds, progress.Affected, outcome.Error == null ? SqlHistoryEntry.Changed : SqlHistoryEntry.Failed);
        return true;
    }
}
