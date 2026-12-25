#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using DBUtil;
using Microsoft.Data.SqlClient;

namespace DataPieCore;

/// <summary>A transaction that has written to the log and has not ended.</summary>
public sealed record SqlServerOpenTransaction(int Session, DateTime Since, string Host, string Program);

/// <summary>The largest log file of a database and what keeps it from being cleared. Sizes are in MB.</summary>
public sealed record SqlServerLogStatus(string Database, string RecoveryModel, string ReuseWait, string File, int LogFiles, long SizeMb, long UsedMb,
    int GrowthMb, int GrowthPercent, bool Replicated, bool LogShipping, bool BackupKnown, DateTime? LastBackup, SqlServerOpenTransaction? OpenTransaction)
{
    public bool IsSimple => RecoveryModel == "SIMPLE";
    /// <summary>Availability groups and mirroring need the full recovery model.</summary>
    public bool CanSetSimple => !IsSimple && !Replicated;
    /// <summary>Growth by a percentage gets larger with the file, and very small steps make many fragments.</summary>
    public bool GrowthNeedsChange => GrowthPercent > 0 || GrowthMb is > 0 and < 64;
    public long SuggestedMb => SizeMb >= 4096 ? 2048 : Math.Max(SqlServerLog.MinimumMb, SizeMb / 2);
    // A shrunk file is often a little larger than its target.
    public bool CanShrink => SizeMb > SqlServerLog.MinimumMb * 5 / 4;
}

public static class SqlServerLog
{
    public const int MinimumMb = 256;
    public const int GrowthMb = 256;

    public static SqlServerLogStatus Read(string connectionString)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DB_ID(), CONVERT(int,SERVERPROPERTY('EngineEdition')), IS_ROLEMEMBER('db_owner'), IS_SRVROLEMEMBER('sysadmin')";
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            if (Convert.ToInt32(reader.GetValue(1)) is 5 or 6 or 8 or 11)
                throw new RefusedOperationException("Azure manages the log of this database by itself.", "此数据库的日志由 Azure 自动管理，不需要手动收缩。");
            if (Convert.ToInt32(reader.GetValue(0)) <= 4)
                throw new RefusedOperationException("This is a system database. Connect to one of your own databases.", "当前是系统数据库，请连接到自己的数据库。");
            if (reader.GetValue(2) is not 1 && reader.GetValue(3) is not 1)
                throw new RefusedOperationException("This account may not shrink the log. It needs the db_owner or sysadmin role.", "此账号没有收缩日志的权限，需要 db_owner 或 sysadmin 角色。");
        }
        command.CommandText = """
            SELECT TOP (1) d.name, d.recovery_model_desc, d.log_reuse_wait_desc, f.name, COUNT(*) OVER (), CONVERT(bigint,f.size)/128,
                CONVERT(bigint,ISNULL(FILEPROPERTY(f.name,'SpaceUsed'),0))/128, f.growth, f.is_percent_growth,
                CASE WHEN d.replica_id IS NOT NULL OR EXISTS (SELECT 1 FROM sys.database_mirroring m WHERE m.database_id=d.database_id AND m.mirroring_guid IS NOT NULL) THEN 1 ELSE 0 END
            FROM sys.databases d CROSS JOIN sys.database_files f WHERE d.database_id=DB_ID() AND f.type=1 ORDER BY f.size DESC
            """;
        SqlServerLogStatus status;
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            bool percent = Convert.ToBoolean(reader.GetValue(8));
            int growth = Convert.ToInt32(reader.GetValue(7));
            status = new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), Convert.ToInt32(reader.GetValue(4)), reader.GetInt64(5), reader.GetInt64(6),
                percent ? 0 : (growth + 127) / 128, percent ? growth : 0, Convert.ToInt32(reader.GetValue(9)) == 1, false, false, null, null);
        }
        // These views may need permissions that the owner of a database does not have.
        T Optional<T>(string sql, Func<SqlDataReader, T> read, T otherwise)
        {
            command.CommandText = sql;
            try
            {
                using var reader = command.ExecuteReader();
                return reader.Read() ? read(reader) : otherwise;
            }
            catch (SqlException) { return otherwise; }
        }
        var (known, last) = Optional("SELECT MAX(backup_finish_date) FROM msdb.dbo.backupset WHERE database_name=DB_NAME() AND type IN ('D','I') AND is_copy_only=0",
            reader => (true, reader.IsDBNull(0) ? (DateTime?)null : reader.GetDateTime(0)), (false, null));
        bool shipping = Optional("SELECT 1 FROM msdb.dbo.log_shipping_primary_databases WHERE primary_database=DB_NAME()", _ => true, false);
        var open = Optional("""
            SELECT TOP (1) s.session_id, t.database_transaction_begin_time, ISNULL(s.host_name,''), ISNULL(s.program_name,'')
            FROM sys.dm_tran_database_transactions t JOIN sys.dm_tran_session_transactions x ON x.transaction_id=t.transaction_id
                JOIN sys.dm_exec_sessions s ON s.session_id=x.session_id
            WHERE t.database_id=DB_ID() AND t.database_transaction_begin_time IS NOT NULL AND s.session_id<>@@SPID ORDER BY t.database_transaction_begin_time
            """, reader => new SqlServerOpenTransaction(Convert.ToInt32(reader.GetValue(0)), reader.GetDateTime(1), reader.GetString(2), reader.GetString(3)), null);
        return status with { BackupKnown = known, LastBackup = last, LogShipping = shipping, OpenTransaction = open };
    }

    /// <summary>The statements for the chosen changes, in order.</summary>
    public static IReadOnlyList<string> Statements(SqlServerLogStatus status, bool setSimple, bool setGrowth, long? targetMb)
    {
        string database = Quote(status.Database), file = status.File.Replace("'", "''");
        var result = new List<string>();
        if (setSimple) result.Add($"ALTER DATABASE {database} SET RECOVERY SIMPLE;");
        if (targetMb is { } target)
        {
            // Clears what is no longer needed; only empty space at the end of the file can be removed.
            result.Add("CHECKPOINT;");
            result.Add($"DBCC SHRINKFILE (N'{file}', {target}) WITH NO_INFOMSGS;");
        }
        if (setGrowth) result.Add($"ALTER DATABASE {database} MODIFY FILE (NAME = N'{file}', FILEGROWTH = {GrowthMb}MB);");
        return result;
    }

    public static void Run(string connectionString, SqlServerLogStatus status, bool setSimple, bool setGrowth, long? targetMb, CancellationToken cancellation = default)
    {
        ConnectionAccess.EnsureWritable(connectionString, "SQLSERVER");
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 0;
        void Execute(string sql) { command.CommandText = sql; DbCommandCancellation.ExecuteNonQuery(command, cancellation); }
        foreach (string sql in Statements(status, setSimple, setGrowth, targetMb)) Execute(sql);
        // The part in use may be at the end of the file. The first attempt moves it to the start, so that a later one can finish.
        for (int attempt = 0; targetMb is { } target && attempt < 3; attempt++)
        {
            command.CommandText = "SELECT CONVERT(bigint,size)/128 FROM sys.database_files WHERE type=1 AND name=@file";
            command.Parameters.AddWithValue("@file", status.File);
            long size = Convert.ToInt64(command.ExecuteScalar());
            command.Parameters.Clear();
            if (size <= target + target / 10) break;
            foreach (string sql in Statements(status, false, false, target)) Execute(sql);
        }
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
}
