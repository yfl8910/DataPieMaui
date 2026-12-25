#nullable enable
using System;
using System.Data.SQLite;
using Microsoft.Data.SqlClient;

namespace DataPieCore;

/// <summary>An error with a Chinese explanation for the user.</summary>
public interface ILocalizedError { string ChineseMessage { get; } }

public sealed class ReadOnlyConnectionException() : InvalidOperationException("This connection is read-only. Edit the saved connection to allow changes, then connect again."), ILocalizedError
{
    public string ChineseMessage => "此连接为只读，不能修改数据或结构。如需修改，请编辑已保存的连接，取消“只读”后重新连接。";
}

/// <summary>
/// The read-only flag is part of the connection string, so every component that opens the database sees it.
/// SQLite enforces it. SQL Server has no such session setting, so all write methods and free-form queries check it here.
/// </summary>
public static class ConnectionAccess
{
    public static bool IsReadOnly(string connectionString, string databaseType) => databaseType == DatabaseTypes.SqlServer
        ? new SqlConnectionStringBuilder(connectionString).ApplicationIntent == ApplicationIntent.ReadOnly
        : new SQLiteConnectionStringBuilder(connectionString).ReadOnly;

    public static string WithReadOnly(string connectionString, string databaseType, bool readOnly)
    {
        if (databaseType == DatabaseTypes.SqlServer)
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            if (readOnly) builder.ApplicationIntent = ApplicationIntent.ReadOnly; else builder.Remove("Application Intent");
            return builder.ToString();
        }
        var sqlite = new SQLiteConnectionStringBuilder(connectionString);
        if (readOnly) sqlite.ReadOnly = true; else sqlite.Remove("Read Only");
        return sqlite.ToString();
    }

    public static void EnsureWritable(string connectionString, string databaseType)
    {
        if (IsReadOnly(connectionString, databaseType)) throw new ReadOnlyConnectionException();
    }

    /// <summary>Rejects free-form SQL that may write. SQLite rejects such statements itself.</summary>
    internal static void EnsureQueryAllowed(string connectionString, string databaseType, string sql)
    {
        if (databaseType == DatabaseTypes.SqlServer && IsReadOnly(connectionString, databaseType) && !SqlRisk.ReadsOnly(sql)) throw new ReadOnlyConnectionException();
    }
}
