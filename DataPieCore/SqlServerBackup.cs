#nullable enable
using System;
using System.Linq;
using System.Threading;
using DBUtil;
using Microsoft.Data.SqlClient;

namespace DataPieCore;

/// <summary>What a backup of the connected database needs. The folder is on the server, not on this computer.</summary>
public sealed record SqlServerBackupPlan(string Database, long UsedMb, bool HistoryKnown, DateTime? LastBackup, string Folder, bool Compress)
{
    public string SuggestedPath(DateTime now)
    {
        string name = string.Concat(Database.Select(c => c < ' ' || "\\/:*?\"<>|".Contains(c) ? '_' : c)) + "-" + now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".bak";
        return Folder == "" ? name : Folder.TrimEnd('\\', '/') + (Folder.Contains('/') && !Folder.Contains('\\') ? "/" : "\\") + name;
    }

    /// <summary>A copy-only backup does not disturb scheduled differential or log backups.</summary>
    public string Sql(string path) => $"BACKUP DATABASE {SqlQueryBuilder.SqlServerName(Database)}\nTO DISK = N{SqlQueryBuilder.TextValue(path)}\nWITH COPY_ONLY, CHECKSUM,{(Compress ? " COMPRESSION," : "")} STATS = 5;";

    public static bool ValidPath(string? path) => path is { Length: > 4 and <= 259 } && !path.Any(char.IsControl) && path.Trim() == path && path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
        && (path.StartsWith(@"\\") || path[0] == '/' || char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');
}

/// <summary>Checked is false when this account may not check backup files.</summary>
public sealed record SqlServerBackupResult(string Path, long? SizeBytes, bool Checked);

public static class SqlServerBackup
{
    public static SqlServerBackupPlan Prepare(string connectionString)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DB_NAME(), DB_ID(), CONVERT(int,SERVERPROPERTY('EngineEdition')), CONVERT(nvarchar(128),SERVERPROPERTY('Edition')), HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()),'DATABASE','BACKUP DATABASE'), "
            + "(SELECT SUM(CONVERT(bigint,FILEPROPERTY(name,'SpaceUsed')))/128 FROM sys.database_files WHERE type=0), CONVERT(nvarchar(260),SERVERPROPERTY('InstanceDefaultBackupPath'))";
        string database, folder; long used; bool compress;
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            int engine = Convert.ToInt32(reader.GetValue(2));
            if (engine is 5 or 6 or 8 or 11) throw new RefusedOperationException("Azure backs up this database by itself. A backup file cannot be written to a folder there.", "此数据库由 Azure 自动备份，不能备份到服务器文件夹。");
            if (Convert.ToInt32(reader.GetValue(1)) == 2) throw new RefusedOperationException("tempdb cannot be backed up.", "tempdb 不能备份。");
            if (reader.GetValue(4) is not 1) throw new RefusedOperationException("This account may not back up the database. It needs the db_backupoperator, db_owner, or sysadmin role.", "此账号没有备份权限，需要 db_backupoperator、db_owner 或 sysadmin 角色。");
            database = reader.GetString(0);
            used = reader.IsDBNull(5) ? 0 : reader.GetInt64(5);
            folder = reader.IsDBNull(6) ? "" : reader.GetString(6);
            // Express and Web cannot compress backups.
            compress = engine is 2 or 3 && !reader.GetString(3).StartsWith("Web", StringComparison.OrdinalIgnoreCase);
        }
        // Reading the settings of the server or its history may need more permissions than making a backup.
        object? Optional(string sql, out bool known)
        {
            command.CommandText = sql;
            try { known = true; return command.ExecuteScalar() is { } value and not DBNull ? value : null; }
            catch (SqlException) { known = false; return null; }
        }
        // Servers before 2019 keep the folder only in the registry.
        if (folder == "") folder = Optional("DECLARE @path nvarchar(260); EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE', N'Software\\Microsoft\\MSSQLServer\\MSSQLServer', N'BackupDirectory', @path OUTPUT, 'no_output'; SELECT @path", out _) as string ?? "";
        if (folder == "" && Optional("SELECT TOP (1) physical_name FROM sys.database_files WHERE type=0 ORDER BY file_id", out _) is string file && file.LastIndexOfAny(['\\', '/']) is > 0 and var end) folder = file[..end];
        var last = Optional("SELECT MAX(backup_finish_date) FROM msdb.dbo.backupset WHERE database_name=DB_NAME() AND type IN ('D','I')", out bool history) as DateTime?;
        return new(database, used, history, last, folder, compress);
    }

    /// <summary>Writes a backup on the server and checks that it can be read. An existing file is never changed.</summary>
    public static SqlServerBackupResult Run(string connectionString, SqlServerBackupPlan plan, string path, Action<int>? progress = null, CancellationToken cancellation = default)
    {
        if (!SqlServerBackupPlan.ValidPath(path)) throw new ArgumentException("The backup path is invalid.", nameof(path));
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 0;
        if (Exists(connection, path) == true) throw new RefusedOperationException("This file already exists on the server. Choose another name.", "服务器上已有这个文件，请换一个文件名。");
        void Report(object sender, SqlInfoMessageEventArgs args)
        {
            // Message 3211 is "45 percent processed." in the language of the login. 100 is reported before the file is closed.
            foreach (SqlError message in args.Errors)
                if (message.Number == 3211 && int.TryParse(string.Concat(message.Message.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(char.IsAsciiDigit)), out int percent)) progress?.Invoke(Math.Min(percent, 99));
        }
        connection.InfoMessage += Report;
        command.CommandText = plan.Sql(path);
        DbCommandCancellation.ExecuteNonQuery(command, cancellation);
        connection.InfoMessage -= Report;
        progress?.Invoke(100);

        bool verified = true;
        command.CommandText = $"RESTORE VERIFYONLY FROM DISK = N{SqlQueryBuilder.TextValue(path)} WITH CHECKSUM";
        try { DbCommandCancellation.ExecuteNonQuery(command, cancellation); }
        // Checking needs the right to create databases, which the backup itself does not.
        catch (SqlException ex) when (ex.Errors.Cast<SqlError>().Any(error => error.Number is 262 or 3110)) { verified = false; }
        catch (OperationCanceledException) { verified = false; }
        long? size = null;
        command.CommandText = "SELECT TOP (1) CONVERT(bigint,ISNULL(s.compressed_backup_size,s.backup_size)) FROM msdb.dbo.backupset s JOIN msdb.dbo.backupmediafamily f ON f.media_set_id=s.media_set_id WHERE f.physical_device_name=@path ORDER BY s.backup_set_id DESC";
        command.Parameters.AddWithValue("@path", path);
        try { size = command.ExecuteScalar() as long?; } catch (SqlException) { }
        return new(path, size, verified);
    }

    /// <summary>Whether the file is on the server, or null when this account may not look.</summary>
    public static bool? Exists(string connectionString, string path)
    {
        try { using var connection = new SqlConnection(connectionString); connection.Open(); return Exists(connection, path); }
        catch (SqlException) { return null; }
    }
    private static bool? Exists(SqlConnection connection, string path)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DECLARE @found int; EXEC master.dbo.xp_fileexist @path, @found OUTPUT; SELECT @found";
        command.Parameters.AddWithValue("@path", path);
        try { return command.ExecuteScalar() is int found ? found == 1 : null; }
        catch (SqlException) { return null; }
    }
}
