namespace DataPieMaui.Services;

// Native operations stay behind this boundary; workspace logic can run without MAUI.
public interface IDesktopServices
{
    Task<string?> OpenAsync(params string[] extensions);
    Task<string?> SaveAsync(string name, string extension);
    // Selects a destination without creating or modifying any file.
    Task<string?> SelectNewFilePathAsync(string name, string extension, string title);
    Task<string?> FolderAsync();
    /// <summary>Opens a file in its default program, or shows it in its folder.</summary>
    Task OpenFileAsync(string path, bool inFolder) => Task.CompletedTask;
    Task CopyTextAsync(string text);
    Task ShowTablePreviewAsync(QueryResultSession session);
    Task ShowTableEditorAsync(DataPieCore.TableEditorSession session, string connectionLabel);
}

internal static class DesktopFiles
{
    /// <summary>Opens a file written earlier, or explains that it is gone.</summary>
    public static Task OpenWrittenAsync(this IDesktopServices desktop, string path, bool inFolder) => File.Exists(path) ? desktop.OpenFileAsync(path, inFolder)
        : throw new Shared.UserException("The file was moved or deleted: " + path, "文件已被移动或删除：" + path);
}
