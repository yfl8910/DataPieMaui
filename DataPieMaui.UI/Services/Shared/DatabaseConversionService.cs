using DataPieCore;
using System.Diagnostics;

namespace DataPieMaui.Services.Shared;

/// <summary>Owns conversion progress and cancellation independently of the page lifetime.</summary>
public sealed class DatabaseConversionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private CancellationTokenSource? activeConversion;
    public string? OutputPath { get; private set; }
    /// <summary>The result of the last conversion, unless it failed or was canceled.</summary>
    public MigrationReport? Report { get; private set; }
    /// <summary>Why the last conversion wrote no file.</summary>
    public string? Summary { get; private set; }
    public string? ChineseSummary { get; private set; }

    internal void Reset()
    {
        OutputPath = Summary = ChineseSummary = null;
        Report = null;
    }

    internal async Task ConvertAsync(string path, Stopwatch watch)
    {
        if (activeConversion != null) return;
        Reset();
        OutputPath = Path.GetFullPath(path);
        watch.Start();
        using var cancellation = new CancellationTokenSource();
        activeConversion = cancellation;
        State.Converting = true;
        SQLiteMigrationProgress? latest = null;
        using var progressCancellation = new CancellationTokenSource();
        var progress = UpdateConversionProgressAsync(() => Volatile.Read(ref latest), cancellation.Token, progressCancellation.Token);
        SQLiteConversion result;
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
        string seconds = watch.Elapsed.TotalSeconds.ToString("F1");
        await ShowResultAsync(new(Context.Desktop, "Conversion completed", "转换完成",
            $"Copied {Plural.Of(result.Tables, "table")} with {Plural.Of(result.Rows, "row")} and created {Plural.Of(result.Indexes, "index", "indexes")} in {seconds} s.",
            $"已复制 {result.Tables:N0} 张表、{result.Rows:N0} 行，创建 {result.Indexes:N0} 个索引，用时 {seconds} 秒。", path, result.Issues));
    }

    internal async Task ShowResultAsync(MigrationReport report)
    {
        Report = report;
        OutputPath = Path.GetFullPath(report.Path);
        State.SetStatus(Report.Line, Report.ChineseLine);
        await Dialogs.ShowAsync(Report);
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
                State.SetStatus($"{(cancellation.IsCancellationRequested ? "Canceling" : "Converting")} · {step} · {Plural.Of(rows, "row")} copied",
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
