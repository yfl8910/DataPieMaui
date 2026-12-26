using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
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
                if (conn.State != ConnectionState.Open)
                    conn.Open();
                int affected = -1;
                var batches = SqlServerScript.Parts(strSql);
                for (int i = 0; i < batches.Count; i++)
                    for (int run = 0; run < batches[i].Repeat; run++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        using var cmd = new SqlCommand(batches[i].Text, (SqlConnection)conn) { CommandTimeout = 1000 };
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
                try
                {
                    conn?.Close();
                }
                catch
                {
                }
            }
        }

        public IDataReader GetDataReader(string strSql, System.Threading.CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureQueryAllowed(ConnectionString, DatabaseTypes.SqlServer, strSql);
            return OwnedDataReader.Open(this, strSql, 10000, cancellation);
        }

        public void Dispose() => conn?.Dispose();
        public IDbAccess CreateNewAccess() => DbAccessFactory.Create(ConnectionString, DatabaseTypes.SqlServer);

        #region 批量插入操作

        public long BulkInsert(string tableName, IDataReader reader, System.Threading.CancellationToken cancellation = default)
            => BulkInsert(tableName, reader, null, false, cancellation);

        public long BulkInsert(string tableName, IDataReader reader, string sourceFile, System.Threading.CancellationToken cancellation = default)
            => BulkInsert(tableName, reader, sourceFile, true, cancellation);

        private long BulkInsert(string tableName, IDataReader reader, string sourceFile, bool validateFieldLengths, System.Threading.CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SqlServer);
            if (string.IsNullOrWhiteSpace(tableName))
                throw new ArgumentException(nameof(tableName));
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));
            string destination = SqlQueryBuilder.QuoteSqlServerTableName(tableName);

            using var owned = reuseBulkConnection ? null : new SqlConnection(ConnectionString);
            var connection = owned ?? (SqlConnection)conn;
            if (connection.State != ConnectionState.Open) connection.Open();

            // Discover columns using the SAME connection used for bulk copy
            var destinationColumns = new HashSet<string>(StringComparer.Ordinal);
            var lengthLimits = new Dictionary<string, int>(StringComparer.Ordinal);
            var blankAsNullColumns = new HashSet<string>(StringComparer.Ordinal);
            var textConverters = new Dictionary<string, Func<string, object>>(StringComparer.Ordinal);
            using (var schemaCmd = new SqlCommand($"SELECT TOP (0) * FROM {destination}", connection))
            using (DbCommandCancellation.Register(schemaCmd, cancellation))
            using (var schemaReader = ReadSchema(schemaCmd))
            {
                using var schema = schemaReader.GetSchemaTable();
                var known = Enumerable.Range(0, schemaReader.FieldCount).Select(schemaReader.GetName).ToHashSet(StringComparer.Ordinal);
                reader = DestinationNamesReader.Wrap(reader, known);
                if (RefuseUnknownFields && Enumerable.Range(0, reader.FieldCount).Any(i => known.Contains(reader.GetName(i))))
                    UnknownFieldsException.Check(reader, known.Contains);
                for (int i = 0; i < schemaReader.FieldCount; i++)
                {
                    // The database generates these values.
                    if (schema.Rows[i]["IsAutoIncrement"] is true || schema.Rows[i]["IsRowVersion"] is true) continue;
                    destinationColumns.Add(schemaReader.GetName(i));
                    string type = schemaReader.GetDataTypeName(i);
                    if (BlankImportValuesBecomeNull(type)) blankAsNullColumns.Add(schemaReader.GetName(i));
                    if (ImportText.ConverterFor(type) is { } converter) textConverters.Add(schemaReader.GetName(i), converter);
                    if (validateFieldLengths && (type == "nvarchar" || type == "nchar"))
                    {
                        int size = Convert.ToInt32(schema.Rows[i]["ColumnSize"]);
                        if (size > 0 && size < int.MaxValue)
                            lengthLimits.Add(schemaReader.GetName(i), size);
                    }
                }
            }

            if (destinationColumns.Count == 0)
            {
                using var transaction = connection.BeginTransaction();
                using var insert = new SqlCommand($"INSERT INTO {destination} DEFAULT VALUES", connection, transaction);
                long count = 0;
                while (reader.Read()) { cancellation.ThrowIfCancellationRequested(); insert.ExecuteNonQuery(); count++; }
                transaction.Commit();
                return count;
            }
            using var bulkTransaction = connection.BeginTransaction();
            using var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, bulkTransaction)
            {
                DestinationTableName = destination,
                BulkCopyTimeout = 600,
                EnableStreaming = true
            };
            AddColumnMappings(bulkCopy, reader, destinationColumns);
            // Keep the provider reader visible to SqlBulkCopy when no value transformations are needed.
            ImportLengthDataReader checkedReader = null;
            try
            {
                if (reader is System.Data.Common.DbDataReader providerReader
                    && lengthLimits.Count == 0 && blankAsNullColumns.Count == 0)
                    Write(null, providerReader);
                else
                    Write(checkedReader = new ImportLengthDataReader(reader, lengthLimits, sourceFile, blankAsNullColumns, textConverters), null);
            }
            catch (Exception ex) when (Cause<FieldValueException>(ex) is { } invalid && checkedReader?.WrongColumn != null)
            {
                throw new RefusedOperationException($"Import into {tableName} failed at data row {checkedReader.RowNumber} (header not counted), column {checkedReader.WrongColumn}: {invalid.Message}",
                    $"导入 {tableName} 失败，出错位置：第 {checkedReader.RowNumber} 行数据（不含表头），{checkedReader.WrongColumn} 列。原因：{invalid.ChineseMessage}", ex);
            }
            catch (Exception ex) when (Cause<SqlException>(ex) is { Number: 547 } violated)
            {
                throw new RefusedOperationException($"Import into {tableName} failed and nothing was written. {violated.Message}",
                    $"导入 {tableName} 失败，没有写入数据。{DatabaseMessages.Chinese(violated)}", ex);
            }
            catch (Exception ex) when (DatabaseMessages.WrongType(ex) is { } wrong)
            {
                var (location, chineseLocation) = checkedReader == null ? ("", "") : ($"data row {checkedReader.RowNumber} (header not counted), ", $"第 {checkedReader.RowNumber} 行数据（不含表头），");
                // Text fits every text column unless it is too long.
                bool tooLong = wrong.Type.Contains("char", StringComparison.OrdinalIgnoreCase);
                throw new RefusedOperationException($"Import into {tableName} failed at {location}column {wrong.Column}: \"{wrong.Value}\" is " + (tooLong ? "too long for the column." : $"not a valid {wrong.Type} value."),
                    $"导入 {tableName} 失败，出错位置：{chineseLocation}{wrong.Column} 列。原因：“{wrong.Value}”" + (tooLong ? "太长，超过了此列的长度上限。" : $"不是有效的 {wrong.Type} 值。"), ex);
            }
            cancellation.ThrowIfCancellationRequested();
            long rowsCopied = bulkCopy.RowsCopied64;
            bulkTransaction.Commit();
            return rowsCopied;

            static T Cause<T>(Exception ex) where T : Exception => ex as T ?? ex.InnerException as T;

            // SqlBulkCopy cannot be stopped while it waits for the table. This takes the same lock before, without locking any row.
            void LockForWriting()
            {
                using var command = new SqlCommand($"SELECT 1 FROM {destination} WITH (UPDLOCK) WHERE @never = 1", connection, bulkTransaction) { CommandTimeout = bulkCopy.BulkCopyTimeout };
                command.Parameters.Add("@never", SqlDbType.Int).Value = 0;
                using var registration = DbCommandCancellation.Register(command, cancellation);
                try { command.ExecuteNonQuery(); }
                catch (SqlException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("Import canceled.", ex, cancellation); }
            }

            // Waits when another connection locks the table.
            SqlDataReader ReadSchema(SqlCommand command)
            {
                try { return command.ExecuteReader(CommandBehavior.KeyInfo); }
                catch (SqlException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("Import canceled.", ex, cancellation); }
            }

            void Write(IDataReader rows, System.Data.Common.DbDataReader provider)
            {
                if (!cancellation.CanBeCanceled)
                {
                    if (provider != null) bulkCopy.WriteToServer(provider); else bulkCopy.WriteToServer(rows);
                    return;
                }
                LockForWriting();
                try { (provider != null ? bulkCopy.WriteToServerAsync(provider, cancellation) : bulkCopy.WriteToServerAsync(new CancelableDataReader(rows, cancellation), cancellation)).GetAwaiter().GetResult(); }
                catch (Exception ex) when (cancellation.IsCancellationRequested && ex is not OperationCanceledException)
                {
                    throw new OperationCanceledException("Import canceled.", ex, cancellation);
                }
            }
        }

        internal static bool BlankImportValuesBecomeNull(string type) => type.ToLowerInvariant() is
            "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or "smallmoney"
            or "float" or "real" or "bit" or "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "time"
            or "uniqueidentifier" or "binary" or "varbinary" or "image" || SqlServerValueReader.IsClrType(type);

        internal static void AddColumnMappings(SqlBulkCopy bulkCopy, IDataReader reader, HashSet<string> destinationColumns)
        {
            for (int i = 0; i < reader.FieldCount; i++)
            {
                string name = reader.GetName(i);
                if (destinationColumns.Remove(name))
                    bulkCopy.ColumnMappings.Add(i, name);
            }

            if (bulkCopy.ColumnMappings.Count == 0)
                throw new DataPieCore.RefusedOperationException("No matching columns were found in the destination table.", "文件中没有与目标表同名的字段。请检查文件首行的字段名和所选的目标表。");
        }

        public int TruncateTable(string tableName)
            => ExecuteSql("TRUNCATE TABLE " + SqlQueryBuilder.QuoteSqlServerTableName(tableName));

        #endregion 批量插入操作

        #region 存储过程操作

        /// <summary>
        /// 执行存储过程，返回影响行数
        /// </summary>
        public int RunProcedure(string storedProcName, System.Threading.CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SqlServer);
            using var connection = new SqlConnection(ConnectionString);
            using var command = new SqlCommand(storedProcName, connection)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 100000
            };
            connection.Open();
            return DbCommandCancellation.ExecuteNonQuery(command, cancellation);
        }

        #endregion 存储过程操作
    }
}
