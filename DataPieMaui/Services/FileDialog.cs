using System.Runtime.InteropServices;

namespace DataPieMaui.Services;

// The common dialogs of Windows. The pickers of the Windows Runtime fail (0x80004005) after a folder was typed as the file name.
// GetSaveFileName selects a path without creating the destination file.
internal static class FileDialog
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int Size;
        public nint Owner, Instance;
        public string? Filter, CustomFilter;
        public int MaxCustomFilter, FilterIndex;
        public nint File;
        public int MaxFile;
        public nint FileTitle;
        public int MaxFileTitle;
        public string? InitialDirectory, Title;
        public int Flags;
        public short FileOffset, FileExtension;
        public string? DefaultExtension;
        public nint CustomData, Hook;
        public string? TemplateName;
        public nint Reserved;
        public int ReservedInt, FlagsEx;
    }
    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetSaveFileNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSaveFileName(ref OpenFileName dialog);
    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetOpenFileNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileName(ref OpenFileName dialog);
    [DllImport("comdlg32.dll")]
    private static extern int CommDlgExtendedError();

    /// <summary>Selects an existing file.</summary>
    public static string? Open(nint owner, params string[] extensions)
    {
        string patterns = string.Join(";", extensions.Select(extension => "*" + extension));
        // Without the read-only box, for an existing file.
        return Show(owner, "", $"{patterns}\0{patterns}\0\0", null, null, 0x4 | 0x1000, save: false);
    }

    /// <summary>Selects a file with exactly this extension, because the writers choose the format by it.</summary>
    public static string? SelectExact(nint owner, string name, string extension)
    {
        string initial = Shared.FileNames.SafeFileName(name) + extension;
        while (Save(owner, initial, extension, extension.TrimStart('.').ToUpperInvariant(), null) is { } path)
        {
            if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                path += extension;
                // The dialog has not asked about replacing this file, so it is shown again with the full name.
                if (File.Exists(path)) { initial = path; continue; }
            }
            RequireUnused(path);
            return path;
        }
        return null;
    }

    private static void RequireUnused(string path)
    {
        if (!File.Exists(path)) return;
        try { using var _ = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        // 0x80070020: another program uses it, for example Excel.
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            throw new Shared.UserException("The selected file is in use. Close the program that uses it, or choose another file name.",
                "所选文件正在使用。请关闭正在使用它的程序，或换一个文件名。");
        }
        catch (UnauthorizedAccessException) { }
    }

    public static string? Select(nint owner, string name, string extension, string title)
        => Save(owner, Shared.FileNames.SafeFileName(name) + extension, extension, "SQLite", title);

    // Asks before a file is replaced.
    private static string? Save(nint owner, string filename, string extension, string kind, string? title)
        => Show(owner, filename, $"{kind} (*{extension})\0*{extension}\0\0", extension.TrimStart('.'), title, 0x2, save: true);

    private static string? Show(nint owner, string filename, string filter, string? defaultExtension, string? title, int flags, bool save)
    {
        const int capacity = 32768;
        var buffer = Marshal.AllocHGlobal(capacity * sizeof(char));
        try
        {
            var initial = new char[capacity];
            filename.CopyTo(0, initial, 0, Math.Min(filename.Length, capacity - 1));
            Marshal.Copy(initial, 0, buffer, capacity);
            var dialog = new OpenFileName
            {
                Size = Marshal.SizeOf<OpenFileName>(), Owner = owner,
                Filter = filter, FilterIndex = 1,
                File = buffer, MaxFile = capacity, Title = title,
                DefaultExtension = defaultExtension,
                // Explorer, no current-directory change, existing directory.
                Flags = 0x80000 | 0x8 | 0x800 | flags
            };
            if (save ? GetSaveFileName(ref dialog) : GetOpenFileName(ref dialog)) return Marshal.PtrToStringUni(buffer);
            var error = CommDlgExtendedError();
            if (error != 0) throw new Shared.UserException($"The file dialog failed (0x{error:X}).", $"无法打开文件对话框（0x{error:X}）。");
            return null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
