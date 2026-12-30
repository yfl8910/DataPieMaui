using System;
using System.Data;
using Microsoft.Data.SqlClient;
using DataPieCore;

namespace DBUtil
{
    /// <summary>
    /// SqlServer数据库访问对象
    /// </summary>
    public partial class SqlServerDbAccess : IDbAccess
    {
        /// <summary>
        /// 连接字符串
        /// </summary>
        public string ConnectionString { get; }

        /// <summary>
        /// 连接对象
        /// </summary>
        public IDbConnection conn { get; }

        private readonly bool reuseBulkConnection;

        /// <summary>Whether an import stops when the source has columns that the table does not have. They are skipped otherwise.</summary>
        internal bool RefuseUnknownFields { get; set; }

        internal SqlServerDbAccess(string connectionString, bool reuseBulkConnection)
        {
            this.reuseBulkConnection = reuseBulkConnection;
            ConnectionString = connectionString;
            conn = new SqlConnection(connectionString);
        }

        /// <summary>
        /// 执行sql语句
        /// </summary>
        /// <param name="strSql">要执行的sql语句</param>
        /// <param name="cancellation">取消时未提交的修改会回滚，并抛出 OperationCanceledException</param>
        /// <returns>受影响的行数</returns>
        public int ExecuteSql(string strSql, System.Threading.CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SqlServer);
            try
            {
                conn.EnsureOpen();
                int affected = -1;
                var batches = SqlServerScript.Parts(strSql);
                for (int i = 0; i < batches.Count; i++)
                    for (int run = 0; run < batches[i].Repeat; run++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        using var cmd = new SqlCommand(batches[i].Text, (SqlConnection)conn) { CommandTimeout = DbCommandCancellation.TimeLimit(conn, cancellation, 1000) };
                        int count;
                        try { count = DbCommandCancellation.ExecuteNonQuery(cmd, cancellation); }
                        catch (Exception ex) when (SqlErrorLocation.MarkLine(ex, strSql, batches[i], i + 1, batches.Count)) { throw; }
                        // A negative count means that nothing was counted.
                        if (count >= 0) affected = Math.Max(affected, 0) + count;
                    }
                OpenTransaction.Refuse(conn);
                return affected;
            }
            catch
            {
                // The transaction may have been opened by an earlier batch.
                DbCommandCancellation.Rollback(conn);
                throw;
            }
            finally
            {
                try { conn.Close(); }
                catch { /* Preserve the original failure. */ }
            }
        }

        public IDataReader GetDataReader(string strSql, System.Threading.CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureQueryAllowed(ConnectionString, DatabaseTypes.SqlServer, strSql);
            return OwnedDataReader.Open(this, strSql, DbCommandCancellation.TimeLimit(conn, cancellation, 10000), cancellation);
        }

        public void Dispose() => conn.Dispose();
        public IDbAccess CreateNewAccess() => DbAccessFactory.Create(ConnectionString, DatabaseTypes.SqlServer);

        public int TruncateTable(string tableName)
            => ExecuteSql("TRUNCATE TABLE " + SqlQueryBuilder.QuoteSqlServerTableName(tableName));

        /// <summary>
        /// 执行存储过程，返回影响行数
        /// </summary>
        public int RunProcedure(string storedProcName, System.Threading.CancellationToken cancellation = default, ProcedureOutput? output = null)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SqlServer);
            using var connection = new SqlConnection(ConnectionString);
            using var command = new SqlCommand(storedProcName, connection)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = DbCommandCancellation.TimeLimit(connection, cancellation, ProcedureTimeout)
            };
            connection.Open();
            return Execute(command, output, cancellation);
        }
    }
}
