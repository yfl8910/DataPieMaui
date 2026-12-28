using System.Diagnostics;
using DataPieCore;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

public sealed class WorkspaceOperationRunner(WorkspaceState State, WorkspaceDialogs Dialogs)
{
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private int readers;
    public bool IsReadRunning => Volatile.Read(ref readers) > 0;
    public bool IsRunning => operationGate.CurrentCount == 0 || IsReadRunning;
    internal event Action? ReadCompleted;
    private CancellationTokenSource? cancellation;
    /// <summary>Whether the running operation can be stopped now.</summary>
    public bool CanCancel => cancellation is { IsCancellationRequested: false };
    public void Cancel()
    {
        if (!CanCancel) return;
        cancellation!.Cancel();
        State.SetStatus("Canceling…", "正在取消…");
    }
    /// <summary>Whether the operation that can be stopped is a backup.</summary>
    public bool IsBackingUp { get; private set; }

    /// <summary>What the button that stops the operation says.</summary>
    public (string English, string Chinese) CancelText { get; private set; } = ExecutionCancelText;
    private static readonly (string, string) ExecutionCancelText = ("Cancel execution", "取消执行");

    /// <summary>Copies the database. Canceling also cancels the rest of the operation.</summary>
    internal async Task<string> BackupAsync(string connectionString)
    {
        IsBackingUp = true;
        try
        {
            return await RunWithProgressAsync((report, cancellation) => SQLiteBackup.Create(connectionString, DateTime.Now, report, cancellation),
                "Backing up the database…", "正在备份数据库…", "Checking the backup…", "正在检查备份…", ("Cancel backup", "取消备份"));
        }
        catch (OperationCanceledException ex) { throw new BackupCanceledException(ex); }
        finally { IsBackingUp = false; }
    }

    /// <summary>Like <see cref="RunCancelableAsync"/>, and shows the reported percentage.</summary>
    internal async Task<T> RunWithProgressAsync<T>(Func<Action<int>, CancellationToken, T> step, string status, string chineseStatus, string finishing, string chineseFinishing, (string, string) cancelText)
    {
        var gate = new object();
        bool finished = false;
        long shown = 0;
        try
        {
            return await RunCancelableAsync(cancellation => step(percent =>
            {
                lock (gate)
                {
                    if (finished || cancellation.IsCancellationRequested || percent < 100 && Environment.TickCount64 - shown < 250) return;
                    shown = Environment.TickCount64;
                    if (percent == 100) State.SetStatus(finishing, chineseFinishing);
                    else State.SetStatus($"{status} {percent}%", $"{chineseStatus} {percent}%");
                }
            }, cancellation), status, chineseStatus, cancelText);
        }
        finally { lock (gate) finished = true; }
    }

    /// <summary>Runs one step of an operation in the background and lets the user stop it.</summary>
    internal async Task<T> RunCancelableAsync<T>(Func<CancellationToken, T> step, string status, string chineseStatus, (string, string)? cancelText = null)
    {
        using var source = new CancellationTokenSource();
        CancelText = cancelText ?? ExecutionCancelText;
        cancellation = source;
        State.SetStatus(status, chineseStatus);
        try { return await Task.Run(() => step(source.Token)); }
        finally { if (ReferenceEquals(cancellation, source)) cancellation = null; }
    }

    /// <summary>Reads files, which changes nothing. <paramref name="stopped"/> is reported when the user stops it.</summary>
    internal async Task<T> ReadFilesAsync<T>(Func<CancellationToken, T> read, string status, string chineseStatus, (string English, string Chinese) stopped)
    {
        try { return await RunCancelableAsync(read, status, chineseStatus, ("Cancel reading", "取消读取")); }
        catch (OperationCanceledException ex) { throw new StoppedException(stopped.English, stopped.Chinese, ex); }
    }

    /// <summary>Writes files that are published only after everything has been written.</summary>
    internal async Task ExportAsync(Action<CancellationToken> write, string status = "Exporting…", string chineseStatus = "正在导出…")
    {
        State.ExportNote = null;
        var times = ShortenedTimes.Collect();
        try { await RunCancelableAsync(cancellation => { write(cancellation); return true; }, status, chineseStatus, ("Cancel export", "取消导出")); }
        catch (OperationCanceledException ex) { throw new StoppedException("Export canceled. No file was written.", "已取消导出，没有写入文件。", ex); }
        State.ExportNote = times;
    }

    /// <summary>Imports in one or more transactions. <paramref name="kept"/> says what stays in the table when the user stops it.</summary>
    internal async Task ImportAsync(Action<CancellationToken> import, Func<(string English, string Chinese)>? kept = null)
    {
        try { await RunCancelableAsync(cancellation => { import(cancellation); return true; }, "Importing…", "正在导入…", ("Cancel import", "取消导入")); }
        catch (OperationCanceledException ex)
        {
            var (english, chinese) = kept?.Invoke() ?? ImportStopped;
            throw new StoppedException(english, chinese, ex);
        }
    }
    internal static readonly (string English, string Chinese) ImportStopped = ("Import canceled. No data was added.", "已取消导入，没有写入数据。");

    // Actions start the watch once the user's choices are made. An action that returns without starting it is reported as canceled.
    public async Task RunReadAsync(string title, Func<Stopwatch, Task> action, Action<Exception>? reportFailure = null)
    {
        if (!await operationGate.WaitAsync(0)) return;
        Interlocked.Increment(ref readers);
        operationGate.Release();
        var watch = new Stopwatch();
        State.SetStatus(title + "…", "正在读取…");
        int initialVersion = State.StatusVersion;
        try
        {
            await action(watch);
            if (State.StatusVersion == initialVersion)
                State.SetStatus(title + (watch.IsRunning || watch.ElapsedTicks > 0 ? " completed." : " canceled."),
                    watch.IsRunning || watch.ElapsedTicks > 0 ? "操作已完成。" : "操作已取消。");
        }
        catch (StoppedException ex) { State.SetStatus(ex.Message, ex.ChineseMessage); }
        catch (OperationCanceledException)
        {
            if (State.StatusVersion == initialVersion) State.SetStatus(title + " canceled.", "操作已取消。");
        }
        catch (Exception ex)
        {
            Trace.TraceError("{0} failed: {1}", title, ex);
            reportFailure?.Invoke(ex);
            if (State.StatusVersion == initialVersion)
            {
                if (reportFailure == null && Dialogs.Current == null) await Dialogs.AlertAsync(title + " failed", ex.Message, "操作失败", ex.Chinese());
                else State.SetStatus(title + " failed: " + ex.Message, "读取失败：" + ex.Chinese());
            }
        }
        finally
        {
            watch.Stop();
            Interlocked.Decrement(ref readers);
            ReadCompleted?.Invoke();
        }
    }

    public async Task RunAsync(string title, Func<Stopwatch, Task> action)
    {
        // Guard the operation itself, including its confirmation, not just the buttons.
        if (!await operationGate.WaitAsync(0)) return;
        if (IsReadRunning)
        {
            operationGate.Release();
            State.SetStatus("A read operation is running. Try this action again when it finishes.", "读取任务正在运行，请在完成后执行此操作。");
            return;
        }
        var watch = new Stopwatch();
        State.Busy = true;
        State.SetStatus(title + "…", "正在处理…");
        int initialStatusVersion = State.StatusVersion;
        try
        {
            await action(watch);
            bool started = watch.IsRunning || watch.ElapsedTicks > 0;
            watch.Stop();
            if (State.StatusVersion == initialStatusVersion)
                State.SetStatus(started ? $"{title} completed in {watch.Elapsed.TotalSeconds:F1} s" : title + " canceled.",
                    started ? $"操作已完成，耗时 {watch.Elapsed.TotalSeconds:F1} 秒。" : "操作已取消。");
        }
        catch (StoppedException ex) { State.SetStatus(ex.Message, ex.ChineseMessage); }
        catch (OperationCanceledException)
        {
            if (State.Converting) SetConversionCanceled();
            else State.SetStatus(title + " canceled.", "操作已取消。");
        }
        catch (Exception ex)
        {
            watch.Stop();
            Trace.TraceError("{0} failed: {1}", title, ex);
            State.SetStatus(title + " failed.", "操作失败，请查看提示。");
            await Dialogs.AlertAsync(title + " failed", ex.Message, "操作失败", ex.Chinese());
        }
        finally
        {
            watch.Stop();
            State.Converting = false;
            operationGate.Release();
            State.Busy = false;
        }
    }

    private void SetConversionCanceled() => State.SetStatus(
        "Conversion canceled. No file was written.",
        "已取消转换，没有写入文件。");
}

/// <summary>The user stopped an operation. The message says what was kept.</summary>
internal class StoppedException(string message, string chineseMessage, Exception inner) : OperationCanceledException(message, inner), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

internal sealed class BackupCanceledException(Exception inner)
    : StoppedException("Backup canceled. No backup was kept and nothing else was changed.", "已取消备份，未保留备份文件，也没有执行后续操作。", inner);
