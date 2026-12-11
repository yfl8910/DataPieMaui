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
    public bool CanCancel => activeCapture is { IsCancellationRequested: false };
    public void Cancel()
    {
        activeCapture?.Cancel();
        Notify();
    }
    public Task PreviewObjectAsync(DefinitionObject target) => RunAsync("Query data", async watch =>
    {
        if (target.Kind != "View" || !Database.Schema!.DefinitionObjects.Any(o => o.Kind == target.Kind && o.Schema == target.Schema && o.Name == target.Name))
            throw new InvalidOperationException("The view is no longer available. Refresh the schema.");
        await PreviewObjectAsync(target.Name, target.Schema, "View · " + target.DisplayName, watch);
    });
    public Task PreviewObjectAsync(string name) => RunAsync("Query data", async watch =>
    {
        Required(name, "Select a table or view.");
        var item = Exports.FirstOrDefault(x => x.Name == name)
            ?? throw new InvalidOperationException("The table or view is not in the current database. Reconnect to refresh the schema.");
        await PreviewObjectAsync(item.Name, item.Schema, item.Kind + " · " + name, watch);
    });
    internal Task PreviewObjectAsync(SelectableObject item) => RunAsync("Query data", async watch =>
    {
        if (!Exports.Contains(item)) throw new InvalidOperationException("The table is no longer available. Refresh the schema.");
        await PreviewObjectAsync(item.Name, item.Schema, item.Kind + " · " + item.DisplayName, watch);
    });

    private Task PreviewObjectAsync(string name, string? schema, string source, Stopwatch watch)
    {
        var connection = Database.Connection!;
        string sql = TableSelection.SelectAll(name, schema, connection.DatabaseType);
        string previewSql = TableSelection.SelectAll(name, schema, connection.DatabaseType, PreviewLimit + 1);
        return LoadAsync(previewSql, source, watch, quick: true, fullSql: sql);
    }

    private Func<QueryResultSnapshot, Task> CreateFullResultAction(DatabaseConnectionInfo connection, string source, string sql)
        => snapshot => Context.Operations.RunReadAsync("Load full result", async watch =>
        {
            bool IsCurrent() => ReferenceEquals(snapshot, Results.Current) && ReferenceEquals(connection, Database.Connection);
            if (IsRunning || Dialogs.Current != null || !IsCurrent()) return;
            string details = $"{snapshot.Connection} · {source}";
            if (!await Dialogs.ConfirmAsync("Load full result",
                "Run this query again? Source data may have changed.\n\n" + details, "Load",
                "读取完整结果", "重新执行以下查询？源数据可能已变化。\n\n" + details, "读取", sql: sql) || !IsCurrent()) return;
            await LoadAsync(sql, source, watch, openResults: false);
        });

    internal Task ExportAsync(QueryResultSnapshot snapshot, bool csv) => RunAsync("Export preview", async watch =>
    {
        if (!ReferenceEquals(snapshot, Results.Current) || !snapshot.HasArchive) return;
        var path = await Desktop.SaveAsync("Query preview", csv ? ".csv" : ".xlsx");
        if (path == null) return;
        watch.Start();
        await Task.Run(() => snapshot.Export(path, csv));
        State.SetStatus($"Exported to {path}", $"已导出到 {path}");
    });

    // Called inside the shared operation gate; do not acquire the gate a second time.
    internal async Task LoadAsync(string sql, string source, Stopwatch watch, bool openResults = true, bool quick = false,
        string? fullSql = null)
    {
        if (activeCapture != null) return;
        var connection = Database.Connection!;
        var started = DateTimeOffset.Now;
        watch.Start();
        using var cancellation = new CancellationTokenSource();
        activeCapture = cancellation;
        try
        {
            Notify();
            if (quick)
            {
                var info = connection;
                var data = await Task.Run(() =>
                {
                    using var access = DBUtil.DbAccessFactory.Create(info.ConnectionString, info.DatabaseType);
                    return QueryPreview.Load(access, sql, PreviewLimit, cancellation.Token);
                });
                string sqlToReload = fullSql ?? sql;
                var loadFullResult = CreateFullResultAction(connection, source, sqlToReload);
                Results.Set(new QueryResultSnapshot(data, State.Connection, source, loadFullResult: loadFullResult, executedAt: started));
                watch.Stop();
                QuerySummary = data.Truncated ? "Showing the first 100 rows. Full result has not been loaded." : $"{data.RowCount:N0} rows";
                State.SetStatus(QuerySummary, data.Truncated ? "已显示前 100 行，完整结果尚未读取。" : $"{data.RowCount:N0} 行");
                if (openResults) await Desktop.ShowTablePreviewAsync(Results);
            }
            else await CaptureAsync(sql, source, watch, cancellation, openResults, started,
                CreateFullResultAction(connection, source, sql));
        }
        finally
        {
            activeCapture = null;
            Notify();
        }
    }

    private async Task CaptureAsync(string sql, string source, Stopwatch watch, CancellationTokenSource cancellation, bool openResults, DateTimeOffset started,
        Func<QueryResultSnapshot, Task>? loadFullResult)
    {
        string connection = State.Connection;
        var firstPage = new TaskCompletionSource<QueryPreviewResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = Task.Run(() =>
        {
            try
            {
                return Database.CaptureQuery(sql, PreviewLimit, data => firstPage.TrySetResult(data), cancellation.Token);
            }
            finally { firstPage.TrySetResult(null); }
        });

        var preview = await firstPage.Task;
        QueryResultSnapshot? pending = null;
        if (preview != null)
        {
            pending = new QueryResultSnapshot(preview, connection, source, cancelCapture: Cancel, executedAt: started);
            QuerySummary = $"{source} · Showing the first 100 rows · Saving full result…";
            State.SetStatus(QuerySummary, $"{source} · 正在保存完整结果，已显示前 100 行…");
            try
            {
                Results.Set(pending);
                if (openResults) await Desktop.ShowTablePreviewAsync(Results);
            }
            catch
            {
                cancellation.Cancel();
                try { (await capture).Archive.Dispose(); }
                catch (Exception ex) { Trace.TraceError("Query capture failed: {0}", ex); }
                if (ReferenceEquals(Results.Current, pending)) Results.Set(new QueryResultSnapshot(preview, connection, source, loadFullResult: loadFullResult, executedAt: started));
                throw;
            }
        }

        QueryResultSnapshot result;
        try
        {
            var (data, archive) = await capture;
            result = new QueryResultSnapshot(data, connection, source, archive: archive, executedAt: started);
        }
        catch
        {
            if (preview != null && ReferenceEquals(Results.Current, pending))
            {
                Results.Set(new QueryResultSnapshot(preview, connection, source, loadFullResult: loadFullResult, executedAt: started));
                QuerySummary = $"{source} · Showing the first 100 rows · Full result unavailable";
            }
            throw;
        }
        watch.Stop();
        Results.Set(result);
        QuerySummary = $"{source} · {result.TotalRows:N0} rows / {result.ColumnCount} columns" + (result.Truncated ? " · Showing the first 100 rows; search covers the full result." : "");
        if (pending == null && openResults) await Desktop.ShowTablePreviewAsync(Results);
        string chineseSummary = $"{source} · {result.TotalRows:N0} 行 / {result.ColumnCount} 列";
        if (result.Truncated) chineseSummary += " · 显示前 100 行，可搜索完整结果。";
        State.SetStatus($"Query completed in {watch.Elapsed.TotalSeconds:F1} s: " + QuerySummary,
            $"查询完成，耗时 {watch.Elapsed.TotalSeconds:F1} 秒。{chineseSummary}");
    }
}
