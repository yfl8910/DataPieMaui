using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

/// <summary>Lets the status bar say that a file window waits for the user.</summary>
internal sealed class ReportedPickers(IDesktopServices desktop, WorkspaceState state) : IDesktopServices
{
    private async Task<string?> ChooseAsync(Func<Task<string?>> choose)
    {
        state.ChoosingFile = true;
        try { return await choose(); }
        finally { state.ChoosingFile = false; }
    }

    public Task<string?> OpenAsync(params string[] extensions) => ChooseAsync(() => desktop.OpenAsync(extensions));
    public Task<string?> SaveAsync(string name, string extension) => ChooseAsync(() => desktop.SaveAsync(name, extension));
    public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => ChooseAsync(() => desktop.SelectNewFilePathAsync(name, extension, title));
    public Task<string?> FolderAsync() => ChooseAsync(desktop.FolderAsync);
    public Task OpenFileAsync(string path, bool inFolder) => desktop.OpenFileAsync(path, inFolder);
    public Task CopyTextAsync(string text) => desktop.CopyTextAsync(text);
    public Task ShowTablePreviewAsync(QueryResultSession session) => desktop.ShowTablePreviewAsync(session);
    public Task ShowTableEditorAsync(DataPieCore.TableEditorSession session, string connectionLabel) => desktop.ShowTableEditorAsync(session, connectionLabel);
}
