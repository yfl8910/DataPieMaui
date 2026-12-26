using System;
using System.Collections.Generic;
using System.Data;

namespace DBUtil
{
    /// <summary>One database connection and the operations that differ between SQL Server and SQLite. Created by <see cref="DbAccessFactory"/>.</summary>
    public interface IDbAccess : IDisposable
    {
        string ConnectionString { get; }

        /// <summary>The connection belongs to this object. Callers may use it but must not dispose it.</summary>
        IDbConnection conn { get; }

        /// <summary>Runs statements and returns the number of affected rows.</summary>
        int ExecuteSql(string strSql, System.Threading.CancellationToken cancellation = default);

        /// <summary>Adds all rows of the reader to a table. Nothing is added when a row fails or the import is canceled.</summary>
        /// <summary>Adds all rows, or none when a row is refused. Returns the number of rows.</summary>
        long BulkInsert(string tableName, IDataReader reader, System.Threading.CancellationToken cancellation = default);

        IDataReader GetDataReader(string strSql, System.Threading.CancellationToken cancellation = default);

        List<TableStruct> ShowTables();

        /// <summary>Stored procedures, or for SQLite the SQL scripts beside the file.</summary>
        List<Proc> GetProcs();

        /// <summary>Opens another connection to the same database.</summary>
        IDbAccess CreateNewAccess();

        int TruncateTable(string TableName);

        /// <summary>Runs a procedure without parameters and returns the number of affected rows.</summary>
        int RunProcedure(string storedProcName, System.Threading.CancellationToken cancellation = default);

        /// <summary>The databases of the server.</summary>
        List<string> GetDataBaseInfo();

        DbSchema ShowDbSchema();
    }
}
