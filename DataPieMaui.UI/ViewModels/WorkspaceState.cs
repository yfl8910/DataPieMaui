using DataPieCore;

namespace DataPieMaui.ViewModels;

public class WorkspaceState
{
    internal event Action? Changed;
    public string? DatabaseType { get; set => Set(ref field, value); }
    public bool IsConnected => DatabaseType is DatabaseTypes.SqlServer or DatabaseTypes.SQLite;
    public bool Busy { get; set => Set(ref field, value); }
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

    /// <summary>Drops the message of the page that was left.</summary>
    internal void ClearStatus()
    {
        if (IsConnected) SetStatus("Ready.", "就绪。");
    }

    internal void SetStatus(string english, string? chinese = null)
    {
        status = english;
        ChineseStatus = chinese;
        StatusVersion++;
        Changed?.Invoke();
    }
}
