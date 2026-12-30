using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>Imports files into the table that is open in the editor. A folder that failed or was canceled continues with its next file.</summary>
internal sealed class TableEditorImport(TableEditorSession session, IDesktopServices desktop, BatchImportSessions batches)
{
    private readonly BatchImportTarget target = new(session.ImportTarget.Connection, session.ImportTarget.Provider, session.ImportTarget.Table);

    public TableImportOptions Options { get; } = new(session.TableName, () => desktop.OpenAsync(".xlsx", ".xls", ".csv", ".db"), () => desktop.FolderAsync()) { CanValidateLengths = session.IsSqlServer };
    /// <summary>Whether the last run reached the database, so the page has to be read again.</summary>
    public bool Attempted { get; private set; }
    public BatchImportTiming? BatchTiming { get; private set; }
    public (string English, string Chinese) Stopped { get; private set; } = WorkspaceOperationRunner.ImportStopped;
    public bool HasPendingBatch => Options.Batch && batches.HasPending(target, Options.Folder);

    // The file or folder whose unknown columns the user agreed to skip.
    private string? accepted;
    private string Source => Options.Batch ? Options.Folder : Options.Path;
    /// <summary>Lets the next run of the same file or folder skip columns that the table does not have.</summary>
    public void SkipUnknownFields() => accepted = Source;

    /// <summary>Returns the number of files and rows.</summary>
    public (int Files, long Rows) Run(CancellationToken cancellation)
    {
        Attempted = false;
        Stopped = WorkspaceOperationRunner.ImportStopped;
        BatchTiming = null;
        var readOptions = Options.ReadOptions with { RefuseUnknownFields = accepted != Source };
        if (!Options.Batch)
        {
            if (!File.Exists(Options.Path)) throw new UserException("Select an existing file.", "请选择已有的文件。");
            long imported = ImportFile(Options.Path);
            accepted = null;
            return (1, imported);
        }
        using var attempt = batches.Begin(target, Options.Folder);
        try
        {
            attempt.Run(session.ImportTarget.SourceTable, Options.ValidateLengths, readOptions, cancellation,
                (_, _, _) => Attempted = true);
            var result = attempt.Complete();
            BatchTiming = result.Timing;
            accepted = null;
            return (result.Files, result.Rows);
        }
        catch (OperationCanceledException)
        {
            Stopped = attempt.Stopped;
            throw;
        }

        long ImportFile(string path)
        {
            Attempted = true;
            long rows = 0;
            session.Import((access, destination, table) => rows = DatabaseOperations.Import(path, destination, access, Options.ValidateLengths, table, readOptions, cancellation));
            return rows;
        }
    }
}
