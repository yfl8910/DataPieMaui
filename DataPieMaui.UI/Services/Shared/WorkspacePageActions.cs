using System.Diagnostics;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

/// <summary>Gives page actions access to the same state, database session, and operation gate.</summary>
public abstract class WorkspacePageActions(WorkspaceContext context)
{
    private protected WorkspaceContext Context { get; } = context;
    private protected DatabaseOperations Database => Context.Database;
    private protected IDesktopServices Desktop => Context.Desktop;
    private protected WorkspaceState State => Context.State;
    private protected WorkspaceDialogs Dialogs => Context.Dialogs;
    private protected string Type => Database.Connection?.DatabaseType ?? throw new UserException("Connect to a database first.", "请先连接数据库。");

    private protected static string Required(string? value, string message, string chineseMessage)
        => string.IsNullOrWhiteSpace(value) ? throw new UserException(message, chineseMessage) : value;

    /// <summary>What a message adds about the backup that was made first, or nothing without one.</summary>
    private protected static (string English, string Chinese) BackupNote(string? path, string english = " Backup: ", string chinese = "备份：")
        => path == null ? ("", "") : (english + path, chinese + path);

    private protected Task RunAsync(string title, Func<Stopwatch, Task> action) => Context.Operations.RunAsync(title, action);
}
