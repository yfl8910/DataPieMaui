using DataPie.SQLite.Procedures;
#nullable enable
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using DBUtil;
using SQLitePCL;

namespace DataPieCore;

/// <summary>A backup file beside a database and when it was made.</summary>
public sealed record SQLiteBackupFile(string Path, DateTime At, long Size);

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
            using (var live = SQLiteConnections.Create(connectionString))
            using (var copy = SQLiteConnections.Create(For(connectionString, staging, create: true)))
                if (!Copy(live, copy, progress, cancellation)) cancellation.ThrowIfCancellationRequested();
            cancellation.ThrowIfCancellationRequested();
            if (!Verify(connectionString, staging, cancellation)) throw new RefusedOperationException("The backup failed its integrity check and was removed.", "备份未通过完整性检查，已删除。");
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

    /// <summary>The backups beside the database, newest first.</summary>
    public static IReadOnlyList<SQLiteBackupFile> List(string connectionString)
    {
        string source = SourcePath(connectionString), prefix = Path.GetFileNameWithoutExtension(source) + ".backup-", extension = Path.GetExtension(source);
        var found = new List<SQLiteBackupFile>();
        foreach (var file in new DirectoryInfo(Path.GetDirectoryName(source)!).EnumerateFiles())
        {
            if (!file.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !file.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase)) continue;
            string stamp = Path.GetFileNameWithoutExtension(file.Name)[prefix.Length..];
            if (stamp.Length < 15 || stamp.Length > 15 && stamp[15] != '-') continue;
            if (DateTime.TryParseExact(stamp[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) found.Add(new(file.FullName, at, file.Length));
        }
        return found.OrderByDescending(file => file.At).ThenByDescending(file => file.Path.Length).ThenByDescending(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Replaces the content of the database with a backup. It is one transaction: after a failure or cancellation the database is unchanged.</summary>
    public static void Restore(string connectionString, string backup, Action<int>? progress = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ConnectionAccess.EnsureWritable(connectionString, DatabaseTypes.SQLite);
        backup = Path.GetFullPath(backup);
        if (!File.Exists(backup)) throw new RefusedOperationException("The backup file was not found: " + backup, "找不到备份文件：" + backup);
        if (string.Equals(backup, SourcePath(connectionString), StringComparison.OrdinalIgnoreCase))
            throw new RefusedOperationException("This is the current database. Choose a backup file.", "所选文件就是当前数据库，请选择备份文件。");
        bool sound;
        try { sound = Verify(connectionString, backup, cancellation); }
        catch (System.Data.Common.DbException ex)
        {
            throw new RestoreSourceException(ex);
        }
        if (!sound) throw new RefusedOperationException("The backup file is damaged. The current database was not changed.", "备份文件已损坏，当前数据库没有改变。");
        using var source = SQLiteConnections.Create(For(connectionString, backup, create: false));
        using var target = SQLiteConnections.Create(connectionString);
        if (!Copy(source, target, progress, cancellation)) throw new OperationCanceledException("Restore canceled.", cancellation);
    }

    /// <summary>The number of saved procedures that a restore would remove, because the backup is older than all of them,
    /// and whether there are files of DataPie 3.1, which are used again then.</summary>
    public static (int Count, bool Files) LostProcedures(string connectionString, string backup)
    {
        using var current = SQLiteConnections.Create(connectionString);
        current.Open();
        int count = ProcedureStorage.Read(current).Count;
        if (count == 0 || !File.Exists(backup)) return default;
        using var source = SQLiteConnections.Create(For(connectionString, backup, create: false));
        try { source.Open(); return ProcedureStorage.Exists(source) ? default : (count, ProcedureFiles.Read(SourcePath(connectionString)).Found.Count > 0); }
        // The restore explains what is wrong with the file.
        catch (System.Data.Common.DbException) { return default; }
    }

    private static string SourcePath(string connectionString) => Path.GetFullPath(new SQLiteConnectionStringBuilder(connectionString).DataSource);

    private static string For(string connectionString, string path, bool create) => new SQLiteConnectionStringBuilder(connectionString)
    {
        DataSource = path, FailIfMissing = !create, ReadOnly = false, Pooling = false
    }.ToString();

    private const int PagesPerStep = 1024;

    // Waits of 100 ms before a file used by another program is reported.
    private const int MaxWaits = 100;
    private static RefusedOperationException InUse() => new("The database is being used by another program. Close it there and try again.", "数据库正被其他程序使用，请先在其他程序中关闭后重试。");

    /// <summary>Returns false if it was canceled before the last page; the destination is then unchanged.</summary>
    private static bool Copy(System.Data.Common.DbConnection source, System.Data.Common.DbConnection destination, Action<int>? progress, CancellationToken cancellation)
    {
        source.Open();
        destination.Open();
        // Reading holds one snapshot, so that changes by other programs between two steps do not restart the copy.
        using var transaction = source.Command("BEGIN");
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
        {
            bool stopped = false;
            int waits = 0;
            // The callback is not called after the last page.
            plain.BackupDatabase((SQLiteConnection)destination, "main", "main", PagesPerStep, (_, _, _, _, _, remaining, total, retry) =>
            {
                waits = retry ? waits + 1 : 0;
                if (!retry) Report(remaining, total);
                return !(stopped = cancellation.IsCancellationRequested || waits > MaxWaits);
            }, 100);
            if (stopped && !cancellation.IsCancellationRequested) throw InUse();
            if (stopped) return false;
        }
        else if (!CopyEncrypted((Microsoft.Data.Sqlite.SqliteConnection)source, (Microsoft.Data.Sqlite.SqliteConnection)destination, Report, cancellation)) return false;
        Report(0, 1);
        return true;
    }

    // The provider's own method copies everything in one step.
    private static bool CopyEncrypted(Microsoft.Data.Sqlite.SqliteConnection source, Microsoft.Data.Sqlite.SqliteConnection destination, Action<int, int> report, CancellationToken cancellation)
    {
        using var backup = raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
        if (backup.IsInvalid) Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(raw.sqlite3_errcode(destination.Handle), destination.Handle);
        int waits = 0;
        while (!cancellation.IsCancellationRequested)
        {
            int result = raw.sqlite3_backup_step(backup, PagesPerStep);
            if (result is raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
            {
                if (++waits > MaxWaits) throw InUse();
                cancellation.WaitHandle.WaitOne(100);
                continue;
            }
            waits = 0;
            if (result is not (raw.SQLITE_OK or raw.SQLITE_DONE)) Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(result, destination.Handle);
            report(raw.sqlite3_backup_remaining(backup), raw.sqlite3_backup_pagecount(backup));
            if (result == raw.SQLITE_DONE) return true;
        }
        return false;
    }

    private static bool Verify(string connectionString, string path, CancellationToken cancellation)
    {
        using var connection = SQLiteConnections.Create(For(connectionString, path, create: false));
        connection.Open();
        using var command = connection.Command("PRAGMA quick_check(1)");
        using var registration = DbCommandCancellation.Register(command, cancellation);
        object? result;
        try { result = command.ExecuteScalar(); }
        catch (System.Data.Common.DbException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("Backup canceled.", ex, cancellation); }
        cancellation.ThrowIfCancellationRequested();
        return string.Equals(Convert.ToString(result), "ok", StringComparison.Ordinal);
    }
}

public sealed class RestoreSourceException(Exception inner)
    : InvalidOperationException("The backup cannot be opened. It must be a SQLite database with the same password as the current one. The current database was not changed. " + inner.Message, inner), ILocalizedError
{
    public string ChineseMessage => "无法打开备份文件。它必须是 SQLite 数据库，并且密码与当前数据库相同。当前数据库没有改变。" + InnerException!.Message;
}

/// <summary>Rewrites a database file without the space left by deleted data.</summary>
public static class SQLiteCompaction
{
    /// <summary>The size of the database and the part of it that is not used, in bytes.</summary>
    public static (long Size, long Free) Measure(string connectionString)
    {
        using var connection = SQLiteConnections.Create(connectionString);
        connection.Open();
        long Read(string name)
        {
            using var command = connection.Command("PRAGMA " + name);
            return Convert.ToInt64(command.ExecuteScalar());
        }
        long page = Read("page_size");
        return (page * Read("page_count"), page * Read("freelist_count"));
    }

    public static void Run(string connectionString, CancellationToken cancellation = default)
    {
        ConnectionAccess.EnsureWritable(connectionString, DatabaseTypes.SQLite);
        using var connection = SQLiteConnections.Create(connectionString);
        connection.Open();
        using var command = connection.Command("VACUUM");
        DbCommandCancellation.ExecuteNonQuery(command, cancellation);
    }
}
