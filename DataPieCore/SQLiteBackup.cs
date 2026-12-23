#nullable enable
using System;
using System.Data.SQLite;
using System.IO;
using DBUtil;

namespace DataPieCore;

/// <summary>Copies a live SQLite database with the online backup API, so open connections and WAL files are handled.</summary>
public static class SQLiteBackup
{
    public static long SizeOf(string connectionString)
    {
        var file = new FileInfo(SourcePath(connectionString));
        return file.Exists ? file.Length : 0;
    }

    /// <summary>Creates a verified, timestamped copy beside the database and returns its path.</summary>
    public static string Create(string connectionString, DateTime now)
    {
        string source = SourcePath(connectionString);
        if (!File.Exists(source)) throw new FileNotFoundException("The SQLite database file was not found.", source);
        string prefix = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + ".backup-" + now.ToString("yyyyMMdd-HHmmss"));
        string extension = Path.GetExtension(source), target = prefix + extension;
        for (int i = 2; File.Exists(target); i++) target = prefix + "-" + i + extension;
        // Publish only a complete copy; a failed backup must not look usable.
        string staging = target + ".partial";
        try
        {
            Copy(connectionString, staging);
            Verify(connectionString, staging);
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

    private static void Copy(string connectionString, string target)
    {
        using var source = SQLiteConnections.Create(connectionString);
        using var destination = SQLiteConnections.Create(For(connectionString, target, create: true));
        source.Open();
        destination.Open();
        if (source is SQLiteConnection plain) plain.BackupDatabase((SQLiteConnection)destination, "main", "main", -1, null, 0);
        else ((Microsoft.Data.Sqlite.SqliteConnection)source).BackupDatabase((Microsoft.Data.Sqlite.SqliteConnection)destination);
    }

    private static void Verify(string connectionString, string path)
    {
        using var connection = SQLiteConnections.Create(For(connectionString, path, create: false));
        connection.Open();
        using var command = SQLiteConnections.Command("PRAGMA quick_check(1)", connection);
        if (!string.Equals(Convert.ToString(command.ExecuteScalar()), "ok", StringComparison.Ordinal))
            throw new IOException("The backup failed its integrity check and was removed.");
    }
}
