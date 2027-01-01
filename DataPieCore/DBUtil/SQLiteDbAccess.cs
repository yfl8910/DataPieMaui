using static DataPieCore.SqlQueryBuilder;
using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using DataPie.SQLite.Procedures;
using System.Data.SQLite;
using System.Threading;
using DataPieCore;

namespace DBUtil
{
    public partial class SQLiteDbAccess : IDbAccess
    {
        public string ConnectionString { get; }
        public IDbConnection conn { get; }

        private readonly bool reuseBulkConnection;

        /// <summary>Whether an import stops when the source has columns that the table does not have. They are skipped otherwise.</summary>
        internal bool RefuseUnknownFields { get; set; }

        internal SQLiteDbAccess(string connectionString, bool reuseBulkConnection)
        {
            this.reuseBulkConnection = reuseBulkConnection;
            ConnectionString = connectionString;
            conn = SQLiteConnections.Create(connectionString);
        }

        /// <summary>
        /// 执行sql语句
        /// </summary>
        /// <param name="strSql">要执行的sql语句</param>
        /// <param name="cancellation">取消时未提交的修改会回滚，并抛出 OperationCanceledException</param>
        /// <returns>受影响的行数</returns>
        public int ExecuteSql(string strSql, CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            try
            {
                conn.EnsureOpen();
                int affected = -1;
                var statements = SQLiteScript.Parts(strSql);
                for (int i = 0; i < statements.Count; i++)
                {
                    using var cmd = conn.Command(statements[i].Text);
                    int count;
                    try { count = DbCommandCancellation.ExecuteNonQuery(cmd, cancellation); }
                    catch (Exception ex) when (SqlErrorLocation.Mark(ex, statements[i], i, statements.Count)) { throw; }
                    // A negative count means that nothing was counted.
                    if (count >= 0) affected = Math.Max(affected, 0) + count;
                }
                OpenTransaction.Refuse(conn);
                return affected;
            }
            finally { conn.Close(); }
        }

        public IDataReader GetDataReader(string strSql, CancellationToken cancellation = default) => OwnedDataReader.Open(this, strSql, 30, cancellation);
        public void Dispose() => conn.Dispose();
        public IDbAccess CreateNewAccess() => DbAccessFactory.Create(ConnectionString, DatabaseTypes.SQLite);

        public int TruncateTable(string tableName)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            try
            {
                conn.EnsureOpen();
                SQLiteForeignKeys.TurnOff(conn);
                using var transaction = conn.BeginTransaction();
                SQLiteForeignKeys.RefuseClearing(conn, transaction, tableName);
                int count = conn.Execute("DELETE FROM " + SQLiteName(tableName), transaction);
                transaction.Commit();
                return count;
            }
            finally { conn.Close(); }
        }

        public int RunProcedure(string storedProcName, CancellationToken cancellation = default, ProcedureOutput? output = null) => RunProcedure(storedProcName, [], cancellation, output);

        internal int RunProcedure(string storedProcName, IDataParameter[] parameters, CancellationToken cancellation = default, ProcedureOutput? output = null)
        {
            var result = ExecuteSaved(storedProcName, parameters, cancellation, output);
            if (result.HasReturnCode) output?.AddMessage($"RETURN {result.ReturnCode}");
            foreach (var pair in result.OutputParameters)
                output?.AddMessage($"@{pair.Key} = {(pair.Value == null ? "NULL" : Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture))}");
            return result.RowsAffected;
        }

        private SQLiteProcedureResult ExecuteSaved(string storedProcName, System.Collections.Generic.IEnumerable<IDataParameter> parameters,
            CancellationToken cancellation, ProcedureOutput? output)
        {
            try
            {
                var db = OpenDatabase();
                var procedure = SQLiteProcedureScripts.Load(db, storedProcName);
                var arguments = parameters.ToDictionary(p => p.ParameterName, p => p.Value);
                return procedure.ExecuteResult(db, arguments, output == null ? null : reader => output.Add(reader),
                    cancellation: cancellation, interrupt: () =>
                    {
                        if (db is SQLiteConnection plain) plain.Cancel();
                        else if (db is Microsoft.Data.Sqlite.SqliteConnection encrypted) SQLitePCL.raw.sqlite3_interrupt(encrypted.Handle);
                    });
            }
            // A procedure that only reads can run on a read-only connection.
            catch (DbException ex) when ((ex.InnerException ?? ex) is SQLiteException { ResultCode: SQLiteErrorCode.ReadOnly } or Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 8 } && ConnectionAccess.IsReadOnly(ConnectionString, DatabaseTypes.SQLite))
            { throw new ReadOnlyConnectionException(); }
            finally { conn.Close(); }
        }
    }
}
