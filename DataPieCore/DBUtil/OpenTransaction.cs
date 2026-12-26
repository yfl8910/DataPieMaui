using System;
using System.Data;
using DataPieCore;

namespace DBUtil;

/// <summary>Reports a script that begins a transaction and never ends it. Its changes are lost when the connection closes.</summary>
internal static class OpenTransaction
{
    public static void Refuse(IDbConnection connection)
    {
        if (connection.State != ConnectionState.Open || !IsOpen(connection)) return;
        throw new RefusedOperationException("The SQL started a transaction without COMMIT, so all changes in the transaction were rolled back. Add COMMIT at the end and run it again.",
            "SQL 开启了事务，但没有执行 COMMIT，事务中的修改已全部撤销。请在末尾加上 COMMIT 后重新执行。");
    }

    private static bool IsOpen(IDbConnection connection)
    {
        if (connection is System.Data.SQLite.SQLiteConnection sqlite) return !sqlite.AutoCommit;
        if (connection is Microsoft.Data.Sqlite.SqliteConnection encrypted) return SQLitePCL.raw.sqlite3_get_autocommit(encrypted.Handle) == 0;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@TRANCOUNT";
        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }
}
