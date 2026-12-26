using static DataPieCore.SqlQueryBuilder;
using System.Data.Common;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using DataPieCore;

namespace DBUtil
{
    public partial class SQLiteDbAccess : IDbAccess
    {
        public string ConnectionString { get; }
        public IDbConnection conn { get; }

        private readonly bool reuseBulkConnection;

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
        public int ExecuteSql(string strSql, System.Threading.CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            try
            {
                if (conn.State != ConnectionState.Open)
                {
                    conn.Open();
                }
                int affected = -1;
                var statements = SQLiteScript.Parts(strSql);
                for (int i = 0; i < statements.Count; i++)
                {
                    using var cmd = SQLiteConnections.Command(statements[i].Text, (DbConnection)conn);
                    int count;
                    try { count = DbCommandCancellation.ExecuteNonQuery(cmd, cancellation); }
                    catch (Exception ex) when (SqlErrorLocation.Mark(ex, statements[i], i, statements.Count)) { throw; }
                    // A negative count means that nothing was counted.
                    if (count >= 0) affected = Math.Max(affected, 0) + count;
                }
                return affected;
            }
            finally
            {
                conn.Close();
            }
        }

    
        public IDataReader GetDataReader(string strSql, System.Threading.CancellationToken cancellation = default) => OwnedDataReader.Open(this, strSql, 30, cancellation);
        public void Dispose() => conn?.Dispose();
        public IDbAccess CreateNewAccess() => DbAccessFactory.Create(ConnectionString, DatabaseTypes.SQLite);

        public int TruncateTable(string tableName)
        {
            return ExecuteSql("DELETE FROM " + SQLiteName(tableName));
        }


        public bool BulkInsert(string tableName, IDataReader reader, System.Threading.CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            if (string.IsNullOrWhiteSpace(tableName)) throw new ArgumentException(nameof(tableName));
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            if (names.Length == 0) throw new ArgumentException("No columns to import.");
            using var owned = reuseBulkConnection ? null : SQLiteConnections.Create(ConnectionString);
            var connection = owned ?? (DbConnection)conn;
            if (connection.State != ConnectionState.Open) connection.Open();
            using var transaction = connection.BeginTransaction();
            var blankAsNull = new bool[names.Length];
            var primaryKeys = new List<(string Name, string Type)>();
            var destinationColumns = new Dictionary<string, (string Name, string Type)>(StringComparer.OrdinalIgnoreCase);
            using (var schema = connection.CreateCommand())
            {
                schema.Transaction = transaction;
                schema.CommandText = "PRAGMA table_info(" + SQLiteName(tableName) + ")";
                using var columns = schema.ExecuteReader();
                while (columns.Read())
                {
                    string name = Convert.ToString(columns[1]);
                    string type = Convert.ToString(columns[2]) ?? "";
                    if (Convert.ToInt32(columns[5]) > 0) primaryKeys.Add((name, type));
                    destinationColumns.Add(name, (name, type));
                }
            }
            bool hasPrimaryIndex = false;
            if (primaryKeys.Count == 1 && primaryKeys[0].Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase))
            {
                using var indexes = connection.CreateCommand();
                indexes.Transaction = transaction;
                indexes.CommandText = "PRAGMA index_list(" + SQLiteName(tableName) + ")";
                using var indexReader = indexes.ExecuteReader();
                while (indexReader.Read()) if (Convert.ToString(indexReader[3]) == "pk") hasPrimaryIndex = true;
            }
            string identity = primaryKeys.Count == 1 && primaryKeys[0].Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase) && !hasPrimaryIndex
                ? primaryKeys[0].Name : null;
            var matched = new List<int>();
            var matchedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < names.Length; i++)
            {
                if (!destinationColumns.TryGetValue(names[i], out var destination)) continue;
                if (!matchedNames.Add(destination.Name)) throw new RefusedOperationException($"Multiple source columns match destination column '{destination.Name}'.", $"文件中有多个列对应目标表的“{destination.Name}”列，请只保留一个。");
                matched.Add(i);
                blankAsNull[i] = NumericOrDateColumn(destination.Type);
            }
            if (matched.Count == 0) throw new DataPieCore.RefusedOperationException("No matching columns were found in the destination table.", "文件中没有与目标表同名的字段。请检查文件首行的字段名和所选的目标表。");
            var ordinals = matched.Where(i => !string.Equals(names[i], identity, StringComparison.OrdinalIgnoreCase)).ToArray();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = ordinals.Length == 0 ? "INSERT INTO " + SQLiteName(tableName) + " DEFAULT VALUES"
                : "INSERT INTO " + SQLiteName(tableName) + " (" +
                string.Join(",", ordinals.Select(i => SQLiteName(destinationColumns[names[i]].Name))) + ") VALUES (" +
                string.Join(",", Enumerable.Range(0, ordinals.Length).Select(i => "@p" + i)) + ")";
            var parameters = new DbParameter[ordinals.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                parameters[i] = command.CreateParameter();
                parameters[i].ParameterName = "@p" + i;
                command.Parameters.Add(parameters[i]);
            }
            command.Prepare();
            int rowNumber = 0;
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                rowNumber++;
                int column = -1;
                try
                {
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        column = ordinals[i];
                        var value = reader.GetValue(column) ?? DBNull.Value;
                        if (blankAsNull[column] && value is string text && string.IsNullOrWhiteSpace(text)) value = DBNull.Value;
                        // SQLiteParameter retains inferred types; each row may contain a different CLR type.
                        parameters[i].ResetDbType();
                        parameters[i].Value = value;
                    }
                    column = -1;
                    command.ExecuteNonQuery();
                }
                catch (Exception ex)
                {
                    var (location, chineseLocation) = column >= 0 ? (", column " + names[column], $"，{names[column]} 列") : ("", "");
                    throw new RefusedOperationException($"Import into {tableName} failed at data row {rowNumber} (header not counted){location}: {ex.Message}",
                        $"导入 {tableName} 失败，出错位置：第 {rowNumber} 行数据（不含表头）{chineseLocation}。原因：{ex.Message}", ex);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }
        private static bool NumericOrDateColumn(string declaredType)
        {
            var type = declaredType.ToUpperInvariant();
            // Honor SQLite affinity precedence: INT before text, text before numeric.
            if (type.Contains("INT")) return true;
            if (type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT") || type.Contains("BLOB") || type.Length == 0) return false;
            return true; // REAL, FLOAT, DOUBLE and NUMERIC affinity (including DATE/DATETIME).
        }
        public int RunProcedure(string storedProcName, System.Threading.CancellationToken cancellation = default)
        {
            return RunProcedure(storedProcName, Array.Empty<IDataParameter>(), out _, cancellation);
        }

        internal int RunProcedure(string storedProcName, IDataParameter[] parameters, out int rowsAffected, System.Threading.CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            var script = SQLiteProcedureScripts.Load(ConnectionString, storedProcName);
            var bound = SQLiteProcedureScripts.Bind(script, parameters);
            try
            {
                if (conn.State != ConnectionState.Open) conn.Open();
                using var transaction = ((DbConnection)conn).BeginTransaction();
                using var command = SQLiteConnections.Command(script.Sql, (DbConnection)conn);
                command.Transaction = transaction;
                command.CommandTimeout = 600;
                SQLiteConnections.AddParameters(command, bound);
                rowsAffected = DbCommandCancellation.ExecuteNonQuery(command, cancellation);
                transaction.Commit();
                return rowsAffected;
            }
            finally
            {
                conn.Close();
            }
        }

    }
}
