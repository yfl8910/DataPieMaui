using DataPieCore;
using System.Diagnostics;

namespace DataPieMaui.Services.Shared;

/// <summary>Imports files into the table that is open in the editor. A folder that failed or was canceled continues with its next file.</summary>
internal sealed class TableEditorImport(TableEditorSession session, IDesktopServices desktop)
{
    private readonly Dictionary<string, BatchImportProgress> batches = new(StringComparer.OrdinalIgnoreCase);
    private BatchImportProgress? batch;

    public TableImportOptions Options { get; } = new(session.TableName, () => desktop.OpenAsync(".xlsx", ".xls", ".csv", ".db"), () => desktop.FolderAsync()) { CanValidateLengths = session.IsSqlServer };
    /// <summary>Whether the last run reached the database, so the page has to be read again.</summary>
    public bool Attempted { get; private set; }
    public BatchImportTiming? BatchTiming { get; private set; }
    public (string English, string Chinese) Stopped => batch?.Stopped ?? WorkspaceOperationRunner.ImportStopped;

    // The file or folder whose unknown columns the user agreed to skip.
    private string? accepted;
    private string Source => Options.Batch ? Options.Folder : Options.Path;
    /// <summary>Lets the next run of the same file or folder skip columns that the table does not have.</summary>
    public void SkipUnknownFields() => accepted = Source;

    /// <summary>Returns the number of files and rows.</summary>
    public (int Files, long Rows) Run(CancellationToken cancellation)
    {
        Attempted = false;
        batch = null;
        BatchTiming = null;
        var readOptions = Options.ReadOptions with { RefuseUnknownFields = accepted != Source };
        if (!Options.Batch)
        {
            if (!File.Exists(Options.Path)) throw new UserException("Select an existing file.", "请选择已有的文件。");
            long imported = ImportFile(Options.Path);
            accepted = null;
            return (1, imported);
        }
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.Folder));
        if (!batches.TryGetValue(folder, out batch))
            batches.Add(folder, batch = BatchImportProgress.Open(folder));
        long start = Stopwatch.GetTimestamp();
        try { batch.Run(ImportFile); }
        finally { BatchTiming = batch.RecordAttempt(Stopwatch.GetElapsedTime(start)); }
        batches.Remove(folder);
        accepted = null;
        return (batch.Count, batch.Rows);

        long ImportFile(string path)
        {
            Attempted = true;
            long rows = 0;
            session.Import((access, target, table) => rows = DatabaseOperations.Import(path, target, access, Options.ValidateLengths, table, readOptions, cancellation));
            return rows;
        }
    }
}
