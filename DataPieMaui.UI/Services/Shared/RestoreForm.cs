using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>The choice of a backup to restore.</summary>
public sealed class RestoreForm(IReadOnlyList<SQLiteBackupFile> backups, BackupOption backup, Func<Task<string?>> browse) : IDialogForm
{
    public string Title => "Restore from backup";
    public string ChineseTitle => "从备份恢复";
    public IReadOnlyList<SQLiteBackupFile> Backups { get; } = backups;
    public BackupOption Backup { get; } = backup;
    public string? Path { get; set; } = backups.FirstOrDefault()?.Path;
    /// <summary>A file that is not in the list.</summary>
    public string? Other { get; private set; }
    public async Task BrowseAsync()
    {
        if (await browse() is not { } path) return;
        Path = Backups.FirstOrDefault(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase))?.Path ?? (Other = path);
    }
}
