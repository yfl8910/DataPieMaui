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

    public SQLiteMigrationOutput(string path)
    {
        target = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(target)!;
        // SQLite adds journal suffixes to this path on Windows.
        staging = Path.Combine(directory, ".dp-" + Guid.NewGuid().ToString("N")[..16]);
        DatabasePath = Path.Combine(staging, Path.GetFileName(target));
        Directory.CreateDirectory(staging);
    }

    public string DatabasePath { get; }

    /// <summary>Refuses a destination that is open elsewhere, before the data is copied and again before it is replaced.</summary>
    public static void EnsureReplaceable(string path)
    {
        if (!File.Exists(path)) return;
        bool open = File.Exists(path + "-wal") || File.Exists(path + "-shm") || File.Exists(path + "-journal");
        if (!open)
            try { using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { open = true; }
        if (open)
            throw new RefusedOperationException("The destination file is in use or cannot be written: " + path + ". Close the program that uses it, or choose another file name.",
                "目标文件正在使用或无法写入：" + path + "。请关闭正在使用它的程序，或换一个文件名。");
    }

    public void Publish(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using (var connection = DBUtil.SQLiteConnections.Plain(new SQLiteConnectionStringBuilder
        {
            DataSource = DatabasePath, ReadOnly = true, FailIfMissing = true, Pooling = false
        }))
        {
            connection.Open();
            using var command = new SQLiteCommand("PRAGMA quick_check", connection);
            if (!string.Equals(Convert.ToString(command.ExecuteScalar()), "ok", StringComparison.Ordinal))
                throw new IOException("The migrated SQLite database failed its integrity check.");
        }
        cancellation.ThrowIfCancellationRequested();

        using var publishLock = new FileStream(target + ".datapie-publish.lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        EnsureReplaceable(target);

        cancellation.ThrowIfCancellationRequested();
        File.Move(DatabasePath, target, overwrite: true);
    }

    public void Dispose()
    {
        try { Directory.Delete(staging, recursive: true); }
        catch (IOException ex) { Trace.TraceWarning("Could not clean migration staging directory: {0}", ex); }
        catch (UnauthorizedAccessException ex) { Trace.TraceWarning("Could not clean migration staging directory: {0}", ex); }
    }
}
