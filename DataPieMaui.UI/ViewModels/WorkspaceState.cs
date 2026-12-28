using DataPieCore;
using DataPieMaui.Services.Shared;

namespace DataPieMaui.ViewModels;

public class WorkspaceState
{
    internal event Action? Changed;
    public string? DatabaseType { get; set => Set(ref field, value); }
    public bool IsConnected => DatabaseType is DatabaseTypes.SqlServer or DatabaseTypes.SQLite;
    public bool Busy { get; set => Set(ref field, value); }
    /// <summary>Whether a window of the system for choosing a file or folder is open.</summary>
    public bool ChoosingFile { get; set => Set(ref field, value); }
    public bool Converting { get; set => Set(ref field, value); }
    public string Connection { get; set => Set(ref field, value); } = "Not connected";

    private void Set<T>(ref T current, T value)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        current = value;
        Changed?.Invoke();
    }

    private string status = "Select or create a database connection.";
    public string Status { get => status; set => SetStatus(value); }
    public string? ChineseStatus { get; private set; } = "请选择或创建数据库连接。";
    internal int StatusVersion { get; private set; }
    /// <summary>The files that the message reports as written. The next message drops them.</summary>
    public IReadOnlyList<string> StatusFiles { get; private set; } = [];

    /// <summary>Drops the message of the page that was left.</summary>
    internal void ClearStatus()
    {
        if (IsConnected) SetStatus("Ready.", "就绪。");
    }

    internal void SetStatus(string english, string? chinese = null, IReadOnlyList<string>? files = null)
    {
        status = english;
        ChineseStatus = chinese;
        StatusFiles = files ?? [];
        StatusVersion++;
        Changed?.Invoke();
    }

    /// <summary>What the last export could not keep. The message about its files says so.</summary>
    internal ShortenedTimes? ExportNote { get; set; }

    /// <summary>Reports a finished export. Several files are in one folder.</summary>
    internal void SetExported(string title, string chineseTitle, TimeSpan elapsed, params string[] files) => SetExported(
        $"{title} completed in {elapsed.TotalSeconds:F1} s", $"{chineseTitle}完成，耗时 {elapsed.TotalSeconds:F1} 秒。", files);

    internal void SetBatchExported(BatchExportTiming timing, string[] files)
    {
        var (english, chinese) = timing.Details;
        SetExported($"Batch export completed in {timing.Total.TotalSeconds:F1} s · {english}",
            $"批量导出完成，耗时 {timing.Total.TotalSeconds:F1} 秒（{chinese}）。", files);
    }

    private void SetExported(string english, string chinese, string[] files)
    {
        files = files.Select(Path.GetFullPath).ToArray();
        string folder = Path.GetDirectoryName(files[0]) ?? "";
        SetStatus(english + " · " + (files.Length == 1 ? "File: " + files[0] : $"{Plural.Of(files.Length, "file")} in {folder}") + ExportNote?.English,
            chinese + (files.Length == 1 ? "文件：" + files[0] : $"共 {files.Length:N0} 个文件，保存在 {folder}") + ExportNote?.Chinese, files);
    }
}
