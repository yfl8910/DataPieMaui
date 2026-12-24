using System.Diagnostics;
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
    /// <summary>Runs one step of an operation in the background and lets the user stop it.</summary>
    internal async Task<T> RunCancelableAsync<T>(Func<CancellationToken, T> step, string status, string chineseStatus)
    {
        using var source = new CancellationTokenSource();
        cancellation = source;
        State.SetStatus(status, chineseStatus);
        try { return await Task.Run(() => step(source.Token)); }
        finally { cancellation = null; }
    }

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
                if (reportFailure == null && Dialogs.Current == null) await Dialogs.AlertAsync(title + " failed", ex.Message, "操作失败");
                else State.SetStatus(title + " failed: " + ex.Message, "读取失败：" + ex.Message);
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
            await Dialogs.AlertAsync(title + " failed", ex.Message, "操作失败", (ex as BatchImportException)?.ChineseMessage ?? (ex as DataPieCore.ILocalizedError)?.ChineseMessage);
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
        "Conversion canceled before publishing.",
        "转换已取消，尚未发布输出。");
}
