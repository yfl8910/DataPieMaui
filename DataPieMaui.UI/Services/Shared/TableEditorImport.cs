using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>Imports files into the table that is open in the editor. A folder that failed or was canceled continues with its next file.</summary>
internal sealed class TableEditorImport(TableEditorSession session, IDesktopServices desktop)
{
    private readonly Dictionary<string, BatchImportProgress> batches = new(StringComparer.OrdinalIgnoreCase);
    private BatchImportProgress? batch;

    public TableImportOptions Options { get; } = new(session.TableName, () => desktop.OpenAsync(".xlsx", ".xls", ".csv", ".db"), () => desktop.FolderAsync());
    /// <summary>Whether the last run reached the database, so the page has to be read again.</summary>
    public bool Attempted { get; private set; }
    public (string English, string Chinese) Stopped => batch?.Stopped ?? WorkspaceOperationRunner.ImportStopped;

    /// <summary>Returns the number of files and rows.</summary>
    public (int Files, long Rows) Run(CancellationToken cancellation)
    {
        Attempted = false;
        batch = null;
        if (!Options.Batch)
        {
            if (!File.Exists(Options.Path)) throw new UserException("Select an existing file.", "请选择已有的文件。");
            return (1, ImportFile(Options.Path));
        }
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.Folder));
        if (!batches.TryGetValue(folder, out batch))
            batches.Add(folder, batch = BatchImportProgress.Open(folder));
        batch.Run(ImportFile);
        batches.Remove(folder);
        return (batch.Count, batch.Rows);

        long ImportFile(string path)
        {
            Attempted = true;
            long rows = 0;
            session.Import((access, target, table) => rows = DatabaseOperations.Import(path, target, access, Options.ValidateLengths, table, Options.ReadOptions, cancellation));
            return rows;
        }
    }
}
