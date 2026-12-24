#nullable enable
using System;
using System.Data.SQLite;
using System.IO;
using System.Threading;
using DBUtil;
using SQLitePCL;

namespace DataPieCore;

/// <summary>Copies a live SQLite database with the online backup API, so open connections and WAL files are handled.</summary>
public static class SQLiteBackup
{
    public static long SizeOf(string connectionString)
    {
        var file = new FileInfo(SourcePath(connectionString));
        return file.Exists ? file.Length : 0;
    }

    /// <summary>Creates a verified, timestamped copy beside the database and returns its path. A canceled backup leaves no file.</summary>
    /// <param name="progress">Receives the copied percentage. The copy is checked after 100.</param>
    public static string Create(string connectionString, DateTime now, Action<int>? progress = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        string source = SourcePath(connectionString);
        if (!File.Exists(source)) throw new FileNotFoundException("The SQLite database file was not found.", source);
        string prefix = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + ".backup-" + now.ToString("yyyyMMdd-HHmmss"));
        string extension = Path.GetExtension(source), target = prefix + extension;
        for (int i = 2; File.Exists(target); i++) target = prefix + "-" + i + extension;
        // Publish only a complete copy; a failed backup must not look usable.
        string staging = target + ".partial";
        try
        {
            Copy(connectionString, staging, progress, cancellation);
            Verify(connectionString, staging, cancellation);
            cancellation.ThrowIfCancellationRequested();
            File.Move(staging, target);
        }
        finally
        {
            foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
                try { File.Delete(staging + suffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return target;
    }

    private static string SourcePath(string connectionString) => Path.GetFullPath(new SQLiteConnectionStringBuilder(connectionString).DataSource);

    private static string For(string connectionString, string path, bool create) => new SQLiteConnectionStringBuilder(connectionString)
    {
        DataSource = path, FailIfMissing = !create, ReadOnly = false, Pooling = false
    }.ToString();

    private const int PagesPerStep = 1024;

    private static void Copy(string connectionString, string target, Action<int>? progress, CancellationToken cancellation)
    {
        using var source = SQLiteConnections.Create(connectionString);
        using var destination = SQLiteConnections.Create(For(connectionString, target, create: true));
        source.Open();
        destination.Open();
        // Reading holds one snapshot, so that changes by other programs between two steps do not restart the copy.
        using var transaction = SQLiteConnections.Command("BEGIN", source);
        transaction.ExecuteNonQuery();
        transaction.CommandText = "SELECT COUNT(*) FROM sqlite_master";
        transaction.ExecuteScalar();
        int reported = -1;
        void Report(int remaining, int total)
        {
            int percent = total == 0 ? 100 : (int)((total - remaining) * 100L / total);
            if (percent == reported) return;
            reported = percent;
            progress?.Invoke(percent);
        }
        if (source is SQLiteConnection plain)
            plain.BackupDatabase((SQLiteConnection)destination, "main", "main", PagesPerStep, (_, _, _, _, _, remaining, total, _) =>
            {
                Report(remaining, total);
                return !cancellation.IsCancellationRequested;
            }, 100);
        else CopyEncrypted((Microsoft.Data.Sqlite.SqliteConnection)source, (Microsoft.Data.Sqlite.SqliteConnection)destination, Report, cancellation);
        cancellation.ThrowIfCancellationRequested();
        Report(0, 1);
    }

    // The provider's own method copies everything in one step.
    private static void CopyEncrypted(Microsoft.Data.Sqlite.SqliteConnection source, Microsoft.Data.Sqlite.SqliteConnection destination, Action<int, int> report, CancellationToken cancellation)
    {
        using var backup = raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
        if (backup.IsInvalid) Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(raw.sqlite3_errcode(destination.Handle), destination.Handle);
        while (!cancellation.IsCancellationRequested)
        {
            int result = raw.sqlite3_backup_step(backup, PagesPerStep);
            if (result is raw.SQLITE_BUSY or raw.SQLITE_LOCKED) { cancellation.WaitHandle.WaitOne(100); continue; }
            if (result is not (raw.SQLITE_OK or raw.SQLITE_DONE)) Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(result, destination.Handle);
            report(raw.sqlite3_backup_remaining(backup), raw.sqlite3_backup_pagecount(backup));
            if (result == raw.SQLITE_DONE) return;
        }
    }

    private static void Verify(string connectionString, string path, CancellationToken cancellation)
    {
        using var connection = SQLiteConnections.Create(For(connectionString, path, create: false));
        connection.Open();
        using var command = SQLiteConnections.Command("PRAGMA quick_check(1)", connection);
        using var registration = DbCommandCancellation.Register(command, cancellation);
        object? result;
        try { result = command.ExecuteScalar(); }
        catch (System.Data.Common.DbException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("Backup canceled.", ex, cancellation); }
        cancellation.ThrowIfCancellationRequested();
        if (!string.Equals(Convert.ToString(result), "ok", StringComparison.Ordinal))
            throw new IOException("The backup failed its integrity check and was removed.");
    }
}
