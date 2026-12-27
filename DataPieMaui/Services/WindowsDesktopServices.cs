namespace DataPieMaui.Services;

internal sealed class WindowsDesktopServices(Func<Window?> owner, Shared.WorkspaceTabs tabs) : IDesktopServices
{
    private Window Owner => owner() ?? throw new InvalidOperationException("The application window is not ready.");
    private nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(Owner.Handler?.PlatformView ?? throw new InvalidOperationException("The application window is not ready."));
    public Task<string?> OpenAsync(params string[] extensions) => MainThread.InvokeOnMainThreadAsync(() => FileDialog.Open(Handle, extensions));
    public Task<string?> SaveAsync(string name, string extension) => MainThread.InvokeOnMainThreadAsync(() => FileDialog.SelectExact(Handle, name, extension));
    public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => MainThread.InvokeOnMainThreadAsync(() => FileDialog.Select(Handle, name, extension, title));
    public Task<string?> FolderAsync() => MainThread.InvokeOnMainThreadAsync(() => FolderDialog.Select(Handle));
    public Task OpenFileAsync(string path, bool inFolder) => Task.Run(() =>
    {
        using var process = System.Diagnostics.Process.Start(inFolder
            ? new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            : new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
    });
    public Task CopyTextAsync(string text) => MainThread.InvokeOnMainThreadAsync(() => Clipboard.Default.SetTextAsync(text));

    public Task ShowTablePreviewAsync(QueryResultSession session)
        => MainThread.InvokeOnMainThreadAsync(() => tabs.ShowPreview(session));

    public Task ShowTableEditorAsync(DataPieCore.TableEditorSession session, string connectionLabel)
        => MainThread.InvokeOnMainThreadAsync(() => tabs.ShowEditor(session, connectionLabel));
}
