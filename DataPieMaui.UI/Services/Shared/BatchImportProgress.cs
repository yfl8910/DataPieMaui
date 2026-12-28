using DataPieCore;

namespace DataPieMaui.Services.Shared;

internal sealed class BatchImportException(string message, string chineseMessage, string file, Exception cause)
    : InvalidOperationException(message, cause), DataPieCore.ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
    /// <summary>The name of the file that failed.</summary>
    public string File { get; } = file;
}

internal readonly record struct BatchImportTiming(TimeSpan Current, TimeSpan Previous)
{
    public (string English, string Chinese) Details => Previous == TimeSpan.Zero
        ? ($"{Current.TotalSeconds:F1} s", $"耗时 {Current.TotalSeconds:F1} 秒")
        : ($"This attempt {Current.TotalSeconds:F1} s · Total {(Previous + Current).TotalSeconds:F1} s",
           $"本次耗时 {Current.TotalSeconds:F1} 秒 · 累计耗时 {(Previous + Current).TotalSeconds:F1} 秒");
}

// A retry uses the original file list and resumes at the first uncommitted file.
internal sealed class BatchImportProgress(string[] files)
{
    private int next;
    private TimeSpan elapsed;
    public int Count => files.Length;
    /// <summary>The rows imported so far.</summary>
    public long Rows { get; private set; }

    public BatchImportTiming RecordAttempt(TimeSpan duration)
    {
        var timing = new BatchImportTiming(duration, elapsed);
        elapsed += duration;
        return timing;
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

    public void Run(Func<string, long> import, Action<int, int, string>? progress = null)
    {
        while (next < files.Length)
        {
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
