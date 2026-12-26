using DataPieCore;
using System.Diagnostics;

namespace DataPieMaui.Services.Shared;

/// <summary>Owns conversion progress and cancellation independently of the page lifetime.</summary>
public sealed class DatabaseConversionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private CancellationTokenSource? activeConversion;
    public string? OutputPath { get; private set; }
    public string? Summary { get; private set; }
    public string? ChineseSummary { get; private set; }

    internal async Task ConvertAsync(string path, Stopwatch watch)
    {
        if (activeConversion != null) return;
        OutputPath = Path.GetFullPath(path);
        Summary = ChineseSummary = null;
        watch.Start();
        using var cancellation = new CancellationTokenSource();
        activeConversion = cancellation;
        State.Converting = true;
        SQLiteMigrationProgress? latest = null;
        using var progressCancellation = new CancellationTokenSource();
        var progress = UpdateConversionProgressAsync(() => Volatile.Read(ref latest), cancellation.Token, progressCancellation.Token);
        string result;
        try
        {
            result = await Task.Run(() => Database.ConvertToSqlite(path, cancellation.Token,
                update => Volatile.Write(ref latest, update)));
        }
        catch
        {
            Summary = cancellation.IsCancellationRequested ? "Conversion canceled. No file was written." : "Conversion failed. See the error for details.";
            ChineseSummary = cancellation.IsCancellationRequested ? "已取消转换，没有写入文件。" : "转换失败，请查看错误详情。";
            throw;
        }
        finally
        {
            activeConversion = null;
            progressCancellation.Cancel();
            await progress;
            watch.Stop();
        }
        State.Converting = false;
        string english = $"Conversion completed in {watch.Elapsed.TotalSeconds:F1} s. " + result;
        string chinese = $"转换完成，耗时 {watch.Elapsed.TotalSeconds:F1} 秒。 " + result;
        Summary = english;
        ChineseSummary = chinese;
        State.SetStatus(english, chinese);
        await Dialogs.AlertAsync("Conversion results", english, "转换结果", chinese);
        State.SetStatus(english + " · File: " + Path.GetFullPath(path), chinese + " · 文件：" + Path.GetFullPath(path));
    }
    private async Task UpdateConversionProgressAsync(Func<SQLiteMigrationProgress?> readProgress, CancellationToken cancellation,
        CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token))
            {
                var progress = readProgress();
                long rows = progress?.RowsCopied ?? 0;
                var (step, chineseStep) = progress switch
                {
                    null => ("Reading schema", "读取数据库结构"),
                    { Index: { } index } => ("Creating index " + index, "创建索引 " + index),
                    _ => (progress.Table, progress.Table)
                };
                State.SetStatus($"{(cancellation.IsCancellationRequested ? "Canceling" : "Converting")} · {step} · {rows:N0} rows copied",
                    $"{(cancellation.IsCancellationRequested ? "正在取消" : "正在转换")} · {chineseStep} · 已复制 {rows:N0} 行");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    public async Task CancelConversion()
    {
        if (activeConversion is not { IsCancellationRequested: false } cancellation) return;
        State.SetStatus("Cancellation requested. Waiting for the current database operation to finish…", "已请求取消，正在等待当前数据库操作结束…");
        await cancellation.CancelAsync();
    }
}
