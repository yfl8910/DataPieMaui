namespace DataPieMaui.Services;

internal static class WindowsFiles
{
    private static nint WindowHandle(Window owner) => WinRT.Interop.WindowNative.GetWindowHandle(
        owner.Handler?.PlatformView ?? throw new InvalidOperationException("The application window is not ready."));

    public static async Task<string?> OpenAsync(Window owner, params string[] extensions)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        foreach (var extension in extensions) picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle(owner));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public static async Task<string?> SaveAsync(Window owner, string name, string extension)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = Shared.FileNames.SafeFileName(name) };
        picker.FileTypeChoices.Add(extension.TrimStart('.').ToUpperInvariant(), new[] { extension });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle(owner));
        string? path;
        try { path = (await picker.PickSaveFileAsync())?.Path; }
        // The dialog opens the chosen file itself. 0x80070020: another program uses it, for example Excel.
        catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            throw new Shared.UserException("The selected file is in use. Close the program that uses it, or choose another file name.",
                "所选文件正在使用。请关闭正在使用它的程序，或换一个文件名。");
        }
        if (path != null) await Task.Run(() => DataPieCore.OutputFile.DiscardEmpty(path));
        return path;
    }

    public static async Task<string?> FolderAsync(Window owner)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle(owner));
        return (await picker.PickSingleFolderAsync())?.Path;
    }

}
