using DataPieCore;
using DBUtil;
using System.Diagnostics;

namespace DataPieMaui.Services.Shared;

internal sealed class BatchImportException(string message, string chineseMessage, string file, Exception cause)
    : InvalidOperationException(message, cause), DataPieCore.ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
    /// <summary>The name of the file that failed.</summary>
    public string File { get; } = file;
}

internal readonly record struct BatchImportTiming(TimeSpan Current, TimeSpan Previous, bool IsRetry)
{
    public TimeSpan Total => Previous + Current;
    public (string English, string Chinese) Details => !IsRetry
        ? ($"{Current.TotalSeconds:F1} s", $"耗时 {Current.TotalSeconds:F1} 秒")
        : ($"This attempt {Current.TotalSeconds:F1} s · Total {Total.TotalSeconds:F1} s",
           $"本次耗时 {Current.TotalSeconds:F1} 秒 · 累计耗时 {Total.TotalSeconds:F1} 秒");
}

internal readonly record struct BatchImportTarget(string Connection, string Provider, string Table);
internal readonly record struct BatchImportResult(int Files, long Rows, BatchImportTiming Timing);

/// <summary>Shares pending batches between the import page, object browser and editor tabs in one workspace.</summary>
internal sealed class BatchImportSessions
{
    private readonly object gate = new();
    private readonly Dictionary<(BatchImportTarget Target, string Folder), BatchImportProgress> batches = new();

    public bool HasPending(BatchImportTarget target, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return false;
        try { lock (gate) return batches.ContainsKey((target, FolderKey(folder))); }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    public BatchImportAttempt Begin(BatchImportTarget target, string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var key = (target, FolderKey(folder));
        lock (gate)
            if (batches.TryGetValue(key, out var existing)) return Claim(existing);

        var opened = BatchImportProgress.Open(folder);
        lock (gate)
        {
            if (!batches.TryGetValue(key, out var existing)) batches.Add(key, existing = opened);
            return Claim(existing);
        }

        BatchImportAttempt Claim(BatchImportProgress progress)
        {
            if (progress.InUse) throw new UserException("This folder is already being imported into the selected table.", "此文件夹正在导入所选的表。");
            progress.InUse = true;
            return new(target, progress, completed =>
            {
                lock (gate)
                {
                    if (completed || progress.Invalidated) batches.Remove(key);
                    progress.InUse = false;
                }
            });
        }
    }

    public void Forget(BatchImportTarget target) => Forget(target.Connection, target.Provider, target.Table);

    public void Forget(string connection, string provider, string? table = null)
    {
        lock (gate)
        {
            var matches = batches.Where(entry => entry.Key.Target.Connection == connection && entry.Key.Target.Provider == provider
                && (table == null || entry.Key.Target.Table == table)).ToArray();
            foreach (var (key, progress) in matches)
            {
                if (progress.InUse) progress.Invalidated = true;
                else batches.Remove(key);
            }
        }
    }

    private static string FolderKey(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant();
}

/// <summary>Times the import work for one submission, including a continuation after a missing-column confirmation.</summary>
internal sealed class BatchImportAttempt(BatchImportTarget target, BatchImportProgress batch, Action<bool> release) : IDisposable
{
    private readonly Stopwatch watch = new();
    private bool completed, disposed;

    public (string English, string Chinese) Stopped => batch.Stopped;

    public void Run(string sourceTable, bool validateLengths, ImportReadOptions options, CancellationToken cancellation,
        Action<int, int, string>? progress = null)
    {
        watch.Start();
        try
        {
            cancellation.ThrowIfCancellationRequested();
            using var access = DbAccessFactory.CreateBatchImportAccess(target.Connection, target.Provider);
            batch.Run(path => DatabaseOperations.Import(path, target.Table, access, validateLengths, sourceTable, options, cancellation),
                cancellation, progress);
        }
        finally { watch.Stop(); }
    }

    public BatchImportResult Complete()
    {
        completed = true;
        var result = new BatchImportResult(batch.Count, batch.Rows, batch.Timing(watch.Elapsed));
        Dispose();
        return result;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (!completed) batch.RecordAttempt(watch.Elapsed);
        release(completed);
    }
}

// A retry uses the original file list and resumes at the first uncommitted file.
internal sealed class BatchImportProgress(string[] files)
{
    private int next;
    private TimeSpan elapsed;
    private bool attempted;
    public bool InUse { get; set; }
    public bool Invalidated { get; set; }
    public int Count => files.Length;
    /// <summary>The rows imported so far.</summary>
    public long Rows { get; private set; }

    public BatchImportTiming Timing(TimeSpan duration) => new(duration, elapsed, attempted);

    public void RecordAttempt(TimeSpan duration)
    {
        elapsed += duration;
        attempted = true;
    }

    /// <summary>What to say when the user stops the import.</summary>
    public (string English, string Chinese) Stopped => next == 0 ? WorkspaceOperationRunner.ImportStopped
        : ($"Import canceled. {next:N0} of {Plural.Of(files.Length, "file")} were imported and are kept. Import this folder again to continue.",
            $"已取消导入。已完成 {next:N0} / {files.Length:N0} 个文件并保留，再次导入此文件夹可继续。");

    public static BatchImportProgress Open(string folder)
    {
        if (!Directory.Exists(folder)) throw new UserException("Select an existing folder.", "请选择已有的文件夹。");
        var paths = ImportFiles.GetFiles(folder).Select(file => file.FullName)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) throw new UserException("The folder contains no CSV or XLSX files.", "文件夹中没有 CSV 或 XLSX 文件。");
        return new(paths);
    }

    public void Run(Func<string, long> import, CancellationToken cancellation, Action<int, int, string>? progress)
    {
        while (next < files.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            string path = files[next];
            progress?.Invoke(next + 1, files.Length, Path.GetFileName(path));
            try { Rows += import(path); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                static string Names(IEnumerable<string> paths, string empty) => string.Join(", ", paths.Select(Path.GetFileName).DefaultIfEmpty(empty));
                var imported = files.Take(next);
                var pending = files.Skip(next + 1);
                string failed = Path.GetFileName(path);
                throw new BatchImportException(
                    $"Imported: {Names(imported, "None")}\nFailed: {failed}\nPending: {Names(pending, "None")}\n" +
                    $"Retry this folder and table in the same window to resume.\n{ex.Message}",
                    $"已导入：{Names(imported, "无")}\n失败：{failed}\n待处理：{Names(pending, "无")}\n" +
                    $"在同一窗口对同一文件夹和表重试，即可继续导入。\n{ex.Chinese()}", failed, ex);
            }
            next++;
        }
    }
}
