using System.Diagnostics;
using DataPieCore;
using DataPieMaui.ViewModels;
using DBUtil;

namespace DataPieMaui.Services.Shared;

public sealed class QueryPreviewService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private const int PreviewLimit = 100;
    private CancellationTokenSource? activeCapture;
    public bool IsRunning => activeCapture != null;
    /// <summary>The results being read.</summary>
    public QueryResultSession? Running { get; private set; }
    public bool CanCancel => activeCapture is { IsCancellationRequested: false };
    public void Cancel()
    {
        activeCapture?.Cancel();
        Context.Notify();
    }
    public Task PreviewObjectAsync(DefinitionObject target) => RunAsync("Query data", async watch =>
    {
        if (target.Kind != "View" || !Database.Schema!.DefinitionObjects.Any(o => o.Kind == target.Kind && o.Schema == target.Schema && o.Name == target.Name))
            throw new UserException("The view is no longer available. Refresh the schema.", "此视图已不存在，请刷新对象列表。");
        await PreviewObjectAsync(target.Name, target.Schema, "View · " + TableSelection.Label(target, Database.Connection!.DatabaseType), watch);
    });
    internal Task PreviewObjectAsync(SelectableObject item) => RunAsync("Query data", async watch =>
    {
        if (!Context.Exports.Contains(item)) throw new UserException("The table is no longer available. Refresh the schema.", "此表已不存在，请刷新对象列表。");
        await PreviewObjectAsync(item.Name, item.Schema, item.Kind + " · " + item.DisplayName, watch);
    });

    private Task PreviewObjectAsync(string name, string? schema, string source, Stopwatch watch)
    {
        var connection = Database.Connection!;
        string sql = TableSelection.SelectAll(name, schema, connection.DatabaseType);
        string previewSql = TableSelection.SelectAll(name, schema, connection.DatabaseType, PreviewLimit + 1);
        return LoadAsync(Context.ObjectResults, previewSql, source, watch, fullSql: sql);
    }

    private Func<QueryResultSnapshot, Task> CreateFullResultAction(QueryResultSession results, DatabaseConnectionInfo connection, string source, string sql, int resultIndex)
        => snapshot => Context.Operations.RunReadAsync("Load full result", async watch =>
        {
            bool IsCurrent() => results.Contains(snapshot) && ReferenceEquals(connection, Database.Connection);
            if (IsRunning || Dialogs.Current != null || !IsCurrent()) return;
            string details = $"{snapshot.Connection} · {source}";
            if (!await Dialogs.ConfirmAsync("Load full result",
                "Run this query again? Source data may have changed.\n\n" + details, "Load",
                "读取完整结果", "重新执行以下查询？源数据可能已变化。\n\n" + details, "读取", sql: sql) || !IsCurrent()) return;
            await RunAsync(results, watch, (started, cancellation) => CaptureAsync(results, snapshot, connection, sql, source, watch, cancellation, started, resultIndex));
        });

    internal Task ExportAsync(QueryResultSession results, QueryResultSnapshot snapshot, bool csv) => RunAsync("Export preview", async watch =>
    {
        if (!results.Contains(snapshot) || !snapshot.CanExport) return;
        var path = await Desktop.SaveAsync("Query preview", csv ? ".csv" : ".xlsx");
        if (path == null) return;
        watch.Start();
        var style = Context.Form.ExportStyle;
        await Context.Operations.ExportAsync(cancellation => snapshot.Export(path, csv, style, cancellation));
        State.SetStatus($"Exported to {path}" + State.ExportNote?.English, $"已导出到 {path}" + State.ExportNote?.Chinese, [Path.GetFullPath(path)]);
    });

    // Called inside the shared operation gate; do not acquire the gate a second time.
    internal Task LoadAsync(QueryResultSession results, string sql, string source, Stopwatch watch, bool openResults = true, string? fullSql = null)
        => RunAsync(results, watch, async (started, cancellation) =>
        {
            var connection = Database.Connection!;
            var batch = await Task.Run(() => QueryBatch.Load(connection.ConnectionString, connection.DatabaseType, sql, PreviewLimit, cancellation.Token, bounded: true));
            results.Set(batch.Items.Select(item => new QueryResultSnapshot(item.Data, State.Connection, source,
                loadFullResult: CreateFullResultAction(results, connection, source, fullSql ?? item.Sql, item.Index), executedAt: started)).ToArray(), batch.Omitted, batch.Affected);
            // The results before a failed statement stay visible.
            if (batch.Error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(batch.Error);
            watch.Stop();
            var (english, chinese) = Summary(results);
            State.SetStatus(english, chinese);
            if (openResults) await Desktop.ShowTablePreviewAsync(results);
        });

    /// <summary>Describes how much was read.</summary>
    internal static (string English, string Chinese) Summary(QueryResultSession results)
    {
        if (results.OnlyChanged)
            return results.Affected is { } changed ? ($"Completed: {Plural.Of(changed, "row")} affected.", $"执行完成，影响 {changed:N0} 行。") : ("Completed.", "执行完成。");
        if (results.Affected is > 0 and var also)
        {
            var (english, chinese) = Results(results);
            return ($"{english.TrimEnd('.')}. {Plural.Of(also, "row")} affected.", $"{chinese.TrimEnd('。')}。影响 {also:N0} 行。");
        }
        return Results(results);
    }
    private static (string English, string Chinese) Results(QueryResultSession results)
    {
        if (results.Items.Count <= 1)
        {
            if (results.Current is not { HasFullResult: false } preview)
                return (Plural.Of(results.Current?.TotalRows ?? 0, "row"), $"{results.Current?.TotalRows ?? 0:N0} 行");
            return preview.Truncated
                ? ($"Showing the first {preview.RowCount:N0} rows. Full result has not been loaded.", $"已显示前 {preview.RowCount:N0} 行，完整结果尚未读取。")
                : ($"Showing a limited preview ({Plural.Of(preview.RowCount, "row")}). Full result has not been loaded.", $"已预览 {preview.RowCount:N0} 行，完整结果尚未读取。");
        }
        string english = Plural.Of(results.Items.Count, "result"), chinese = $"共 {results.Items.Count} 个结果";
        if (results.Items.Any(item => item.IsLimited)) { english += ", with limited previews"; chinese += "，部分结果仅显示预览"; }
        if (results.Omitted > 0) { english += $". {results.Omitted} more were not kept"; chinese += $"。另有 {results.Omitted} 个结果未保留，最多显示 {QueryBatch.MaxResults} 个"; }
        return (english + ".", chinese + "。");
    }

    private async Task RunAsync(QueryResultSession results, Stopwatch watch, Func<DateTimeOffset, CancellationTokenSource, Task> read)
    {
        if (activeCapture != null) return;
        watch.Start();
        using var cancellation = new CancellationTokenSource();
        activeCapture = cancellation;
        Running = results;
        try
        {
            Context.Notify();
            await read(DateTimeOffset.Now, cancellation);
        }
        finally
        {
            activeCapture = null;
            Running = null;
            Context.Notify();
        }
    }

    private async Task CaptureAsync(QueryResultSession results, QueryResultSnapshot shown, DatabaseConnectionInfo info, string sql, string source, Stopwatch watch,
        CancellationTokenSource cancellation, DateTimeOffset started, int resultIndex)
    {
        var loadFullResult = shown.LoadFullResult;
        string connection = State.Connection;
        var timing = new QueryCaptureTiming();
        var firstPage = new TaskCompletionSource<QueryPreviewResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = Task.Run(() =>
        {
            try
            {
                return QueryPreview.LoadFull(info.ConnectionString, info.DatabaseType, sql, PreviewLimit,
                    data =>
                    {
                        timing.FirstPreview = watch.Elapsed;
                        firstPage.TrySetResult(data);
                    }, cancellation.Token, resultIndex, timing);
            }
            finally { firstPage.TrySetResult(null); }
        });

        var preview = await firstPage.Task;
        QueryResultSnapshot? pending = null;
        void Restore() => results.Replace(pending!, new QueryResultSnapshot(preview!, connection, source, loadFullResult: loadFullResult, executedAt: started));
        if (preview != null)
        {
            pending = new QueryResultSnapshot(preview, connection, source, cancelCapture: Cancel, executedAt: started);
            string summary = $"{source} · Preview ready in {timing.FirstPreview.TotalSeconds:F2} s · Saving full result…";
            State.SetStatus(summary, $"{source} · 预览用时 {timing.FirstPreview.TotalSeconds:F2} 秒 · 正在保存完整结果…");
            try
            {
                results.Replace(shown, pending);
            }
            catch
            {
                cancellation.Cancel();
                try { (await capture).Archive.Dispose(); }
                catch (Exception ex) { Trace.TraceError("Query capture failed: {0}", ex); }
                Restore();
                throw;
            }
        }

        QueryResultSnapshot result;
        try
        {
            var (data, archive) = await capture;
            watch.Stop();
            timing.Total = watch.Elapsed;
            if (timing.FirstPreview == TimeSpan.Zero) timing.FirstPreview = timing.Total;
            result = new QueryResultSnapshot(data, connection, source, archive: archive, executedAt: started) { Timing = timing };
        }
        catch (Exception ex)
        {
            if (pending != null)
            {
                Restore();
                if (ex is OperationCanceledException) State.SetStatus("Loading the full result was canceled.", "已取消读取完整结果。");
                else State.SetStatus("Loading the full result failed: " + ex.Message, "读取完整结果失败：" + ex.Chinese());
            }
            throw;
        }
        if (cancellation.IsCancellationRequested || !results.Contains(pending ?? shown))
        {
            result.Dispose();
            if (pending != null) Restore();
            cancellation.Token.ThrowIfCancellationRequested();
            return;
        }
        results.Replace(pending ?? shown, result);
        string completedSummary = $"{source} · {Plural.Of(result.TotalRows, "row")} / {Plural.Of(result.TotalColumns, "column")}";
        string chineseSummary = $"{source} · {result.TotalRows:N0} 行 / {result.TotalColumns} 列";
        State.SetStatus($"Query completed in {watch.Elapsed.TotalSeconds:F1} s: " + completedSummary,
            $"查询完成，耗时 {watch.Elapsed.TotalSeconds:F1} 秒。{chineseSummary}");
    }
}
