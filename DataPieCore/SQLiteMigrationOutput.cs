using System;
using System.Data.SQLite;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace DataPieCore;

internal sealed class SQLiteMigrationOutput : IDisposable
{
    private readonly string target;
    private readonly string staging;
    private bool keepRecoveryFiles;

    public SQLiteMigrationOutput(string path)
    {
        target = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(target);
        // SQLite adds journal suffixes to this path on Windows.
        staging = Path.Combine(directory, ".dp-" + Guid.NewGuid().ToString("N")[..16]);
        DatabasePath = Path.Combine(staging, Path.GetFileName(target));
        Directory.CreateDirectory(SQLiteProcedureScripts.MigrationFolder(DatabasePath));
    }

    public string DatabasePath { get; }

    public void Publish(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using (var connection = new SQLiteConnection(new SQLiteConnectionStringBuilder
        {
            DataSource = DatabasePath, ReadOnly = true, FailIfMissing = true, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = new SQLiteCommand("PRAGMA quick_check", connection);
            if (!string.Equals(Convert.ToString(command.ExecuteScalar()), "ok", StringComparison.Ordinal))
                throw new IOException("The migrated SQLite database failed its integrity check.");
        }
        SQLiteProcedureScripts.ValidateMigrationExport(DatabasePath);
        cancellation.ThrowIfCancellationRequested();

        string scriptTarget = SQLiteProcedureScripts.MigrationFolder(target);
        string stagedScripts = SQLiteProcedureScripts.MigrationFolder(DatabasePath);
        string backup = Path.Combine(staging, "previous-procedures");
        using var publishLock = new FileStream(target + ".datapie-publish.lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
            if (File.Exists(target + suffix))
                throw new IOException("Close the destination database before replacing it. SQLite transaction files are present.");

        // After the cancellation check, publish or roll back as a single logical operation.
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(scriptTarget));
        bool movedPrevious = false, movedNew = false;
        try
        {
            if (Directory.Exists(scriptTarget))
            {
                Directory.Move(scriptTarget, backup);
                movedPrevious = true;
            }
            Directory.Move(stagedScripts, scriptTarget);
            movedNew = true;
            File.Move(DatabasePath, target, overwrite: true);
        }
        catch (Exception publishError)
        {
            try
            {
                if (movedNew) Directory.Move(scriptTarget, stagedScripts);
                if (movedPrevious) Directory.Move(backup, scriptTarget);
            }
            catch (Exception restoreError)
            {
                keepRecoveryFiles = true;
                throw new IOException($"Publishing failed and the procedure files could not be restored. Recovery files: {staging}",
                    new AggregateException(publishError, restoreError));
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (keepRecoveryFiles) return;
        try { Directory.Delete(staging, recursive: true); }
        catch (IOException ex) { Trace.TraceWarning("Could not clean migration staging directory: {0}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Trace.TraceWarning("Could not clean migration staging directory: {0}", ex.Message); }
    }
}
