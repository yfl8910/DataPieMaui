using System.Data.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DBUtil;
using System.Data.SQLite;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace DataPieCore
{
    public sealed class SQLiteMigrationResult
    {
        public List<MigrationIssue> Issues { get; } = new List<MigrationIssue>();
    }

    /// <summary>The table being copied, or the index being created once all rows were copied.</summary>
    public sealed record SQLiteMigrationProgress(string Table, long RowsCopied, string Index = null);

    public static class SqlServerToSQLite
    {
        /// <summary>
        /// Copies table rows from the SQL Server database to the SQLite database.
        /// </summary>
        /// <param name="sqlConnString">The SQL Server connection string</param>
        /// <param name="sqlitePath">The path to the SQLite database file.</param>
        /// <param name="schema">The schema of the SQL Server database.</param>
        /// <param name="password">The password to use for encrypting the file</param> 
        /// <param name="commandTimeoutSeconds">SQL Server query timeout in seconds; zero disables the timeout.</param>
        /// <param name="rowsPerTransaction">Maximum rows committed per transaction.</param>
        /// <param name="cancellation">Cancellation for this copy.</param>
        /// <param name="progress">Receives committed row counts for this copy.</param>
        /// <param name="issues">Receives the columns with numbers that could not be stored exactly.</param>
        public static long CopySqlServerRowsToSQLiteDB(DbSchema schema, string sqlConnString, string sqlitePath, string password,
            int commandTimeoutSeconds = 600, int rowsPerTransaction = 1000, CancellationToken cancellation = default,
            Action<SQLiteMigrationProgress> progress = null, List<MigrationIssue> issues = null)
        {
            if (commandTimeoutSeconds < 0) throw new ArgumentOutOfRangeException(nameof(commandTimeoutSeconds));
            if (rowsPerTransaction < 1) throw new ArgumentOutOfRangeException(nameof(rowsPerTransaction));
            ArgumentNullException.ThrowIfNull(schema);
            long rowsCopied = 0;
            string currentTable = null;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                using var source = new SqlConnection(sqlConnString);
                source.Open();
                using var destination = SQLiteConnections.Create(CreateSQLiteConnectionString(sqlitePath, password));
                destination.Open();
                foreach (var table in schema.Tables)
                {
                    long tableStarted = Stopwatch.GetTimestamp();
                    long readTicks = 0, commitTicks = 0;
                    long initialRows = rowsCopied;
                    cancellation.ThrowIfCancellationRequested();
                    currentTable = table.TableSchemaName + "." + table.Name;
                    progress?.Invoke(new(currentTable, rowsCopied));
                    using var query = new SqlCommand(BuildSqlServerTableQuery(table), source)
                    {
                        CommandTimeout = commandTimeoutSeconds
                    };
                    using var registration = DbCommandCancellation.Register(query, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    using var reader = DBUtil.SqlServerValueReader.Wrap(query.ExecuteReader(CommandBehavior.SequentialAccess), sequential: true);
                    readTicks += Stopwatch.GetTimestamp() - tableStarted;
                    using var insert = BuildSQLiteInsert(table, destination);
                    insert.Connection = destination;
                    var parameters = insert.Parameters.Cast<DbParameter>().ToArray();
                    var types = table.Columns.Select(GetDbTypeOfColumn).ToArray();
                    var rounded = new long[types.Length];
                    DbTransaction transaction = destination.BeginTransaction();
                    try
                    {
                        insert.Transaction = transaction;
                        insert.Prepare();
                        int batchRows = 0;
                        while (true)
                        {
                            long readStarted = Stopwatch.GetTimestamp();
                            if (!reader.Read())
                            {
                                readTicks += Stopwatch.GetTimestamp() - readStarted;
                                break;
                            }
                            cancellation.ThrowIfCancellationRequested();
                            for (int j = 0; j < parameters.Length; j++)
                            {
                                object value = reader[j];
                                object stored = CastValueForColumn(value, types[j]);
                                if (types[j] == DbType.Double && IsRounded(value, stored)) rounded[j]++;
                                parameters[j].Value = stored ?? DBNull.Value;
                            }
                            readTicks += Stopwatch.GetTimestamp() - readStarted;
                            insert.ExecuteNonQuery();
                            batchRows++;
                            if (batchRows == rowsPerTransaction)
                            {
                                long commitStarted = Stopwatch.GetTimestamp();
                                transaction.Commit();
                                commitTicks += Stopwatch.GetTimestamp() - commitStarted;
                                rowsCopied += batchRows;
                                progress?.Invoke(new(currentTable, rowsCopied));
                                batchRows = 0;
                                transaction.Dispose();
                                transaction = destination.BeginTransaction();
                                insert.Transaction = transaction;
                            }
                        }
                        cancellation.ThrowIfCancellationRequested();
                        long finalCommit = Stopwatch.GetTimestamp();
                        transaction.Commit();
                        commitTicks += Stopwatch.GetTimestamp() - finalCommit;
                        rowsCopied += batchRows;
                        progress?.Invoke(new(currentTable, rowsCopied));
                    }
                    finally { transaction.Dispose(); }
                    for (int j = 0; j < rounded.Length; j++)
                        if (rounded[j] > 0)
                            issues?.Add(new(MigrationKind.Table, currentTable + "." + table.Columns[j].Name, MigrationOutcome.Different,
                                $"values rounded because SQLite stores about 15 digits: {rounded[j]}."));
                    double elapsed = Stopwatch.GetElapsedTime(tableStarted).TotalSeconds;
                    double read = (double)readTicks / Stopwatch.Frequency;
                    double commit = (double)commitTicks / Stopwatch.Frequency;
                    Trace.TraceInformation("Migration {0}: {1:N0} rows, source read and conversion {2:F3}s, destination work {3:F3}s, commit {4:F3}s.",
                        currentTable, rowsCopied - initialRows, read, Math.Max(0, elapsed - read - commit), commit);
                }
            }
            catch (SqlException ex) when (cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException("Migration canceled.", ex, cancellation);
            }
            catch (SqlException ex) when (ex.Number == -2)
            {
                var (operation, chineseOperation) = currentTable == null
                    ? ("opening the SQL Server connection", "连接 SQL Server")
                    : ($"reading table '{currentTable}' (query timeout: {commandTimeoutSeconds}s)", $"读取表“{currentTable}”（查询时限 {commandTimeoutSeconds} 秒）");
                throw new RefusedOperationException($"Migration timed out while {operation}. No file was written. Run the migration again after resolving the timeout.",
                    $"迁移时{chineseOperation}超时，没有写入文件。请解决超时问题后重新迁移。", ex);
            }
            return rowsCopied;
        }
        /// <summary>
        /// Used in order to adjust the value received from SQL Servr for the SQLite database.
        /// </summary>
        /// <param name="val">The value object</param>
        /// <param name="columnSchema">The corresponding column schema</param>
        /// <returns>SQLite adjusted value.</returns>
        private static object CastValueForColumn(object val, DbType dt)
        {
            if (val is DBNull)
                return null;



            switch (dt)
            {
                case DbType.Int32:
                    if (val is short)
                        return (int)(short)val;
                    if (val is byte)
                        return (int)(byte)val;
                    if (val is long)
                        return (int)(long)val;
                    if (val is decimal)
                        return (int)(decimal)val;
                    break;

                case DbType.Int16:
                    if (val is int)
                        return (short)(int)val;
                    if (val is byte)
                        return (short)(byte)val;
                    if (val is long)
                        return (short)(long)val;
                    if (val is decimal)
                        return (short)(decimal)val;
                    break;

                case DbType.Int64:
                    if (val is int)
                        return (long)(int)val;
                    if (val is short)
                        return (long)(short)val;
                    if (val is byte)
                        return (long)(byte)val;
                    if (val is decimal)
                        return (long)(decimal)val;
                    break;

                case DbType.Single:
                    if (val is double)
                        return (float)(double)val;
                    if (val is decimal)
                        return (float)(decimal)val;
                    break;

                case DbType.Double:
                    if (val is float)
                        return (double)(float)val;
                    if (val is double)
                        return (double)val;
                    if (val is decimal)
                        return (double)(decimal)val;
                    break;

                case DbType.String:
                    if (val is Guid)
                        return ((Guid)val).ToString();
                    if (val is TimeSpan)
                        return ((TimeSpan)val).ToString("c", System.Globalization.CultureInfo.InvariantCulture);
                    if (val is DateTimeOffset)
                        return DateDisplay.Format(val);
                    break;

                case DbType.Guid:
                    if (val is string)
                        return ParseStringAsGuid((string)val);
                    if (val is byte[])
                        return ParseBlobAsGuid((byte[])val);
                    break;

                case DbType.Byte:
                case DbType.Binary:
                case DbType.Boolean:
                case DbType.DateTime:
                case DbType.Object:
                    break;

                default:
                    throw new ArgumentException("Illegal database type [" + Enum.GetName(typeof(DbType), dt) + "]");
            } // switch

            return val;
        }

        /// <summary>Whether a decimal lost digits. The reader returns decimals with more than 28 digits as text.</summary>
        private static bool IsRounded(object value, object stored) => value switch
        {
            // Most values have up to 15 digits, which a double always keeps. The other comparison is much slower.
            decimal exact => stored is double number && Math.Abs(number) < 7.9e28 && !HasFewDigits(exact)
                && !(decimal.TryParse(number.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal kept) && kept == exact),
            string text => text.TrimStart('-', '0', '.').Replace(".", "").TrimEnd('0').Length > 15,
            _ => false
        };

        private static bool HasFewDigits(decimal number)
        {
            Span<int> parts = stackalloc int[4];
            decimal.GetBits(number, parts);
            return parts[2] == 0 && ((ulong)(uint)parts[1] << 32 | (uint)parts[0]) < 1_000_000_000_000_000;
        }

        // SQL Server names rowversion columns "timestamp", which SQLite tools read as a date.
        private static bool StoredAsBytes(string type) => type is "timestamp" or "binary" or "image" or "geography" or "geometry" or "hierarchyid";

        private static Guid ParseStringAsGuid(string str)
        {
            try
            {
                return new Guid(str);
            }
            catch
            {
                return Guid.Empty;
            } // catch
        }

        private static Guid ParseBlobAsGuid(byte[] blob)
        {
            byte[] data = blob;
            if (blob.Length > 16)
            {
                data = new byte[16];
                for (int i = 0; i < 16; i++)
                    data[i] = blob[i];
            }
            else if (blob.Length < 16)
            {
                data = new byte[16];
                for (int i = 0; i < blob.Length; i++)
                    data[i] = blob[i];
            }

            return new Guid(data);
        }


        /// <summary>
        /// Builds a SELECT query for a specific table. Needed in the process of copying rows
        /// from the SQL Server database to the SQLite database.
        /// </summary>
        /// <param name="ts">The table schema of the table for which we need the query.</param>
        /// <returns>The SELECT query for the table.</returns>
        private static string BuildSqlServerTableQuery(TableStruct ts)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("SELECT ");
            for (int i = 0; i < ts.Columns.Count; i++)
            {
                sb.Append(SqlQueryBuilder.QuoteIdentifier(ts.Columns[i].Name, DatabaseTypes.SqlServer));
                if (i < ts.Columns.Count - 1)
                    sb.Append(", ");
            } // for

            sb.Append(" FROM " + SqlQueryBuilder.QuoteIdentifier(ts.TableSchemaName, DatabaseTypes.SqlServer) + "." + SqlQueryBuilder.QuoteIdentifier(ts.Name, DatabaseTypes.SqlServer));

            return sb.ToString();
        }

        /// <summary>
        /// Creates a command object needed to insert values into a specific SQLite table.
        /// </summary>
        /// <param name="ts">The table schema object for the table.</param>
        /// <returns>A command object with the required functionality.</returns>
        private static DbCommand BuildSQLiteInsert(TableStruct ts, DbConnection connection)
        {
            var res = connection.CreateCommand();

            StringBuilder sb = new StringBuilder();
            sb.Append("INSERT INTO " + QuoteSQLiteName(ts.Name) + " (");
            for (int i = 0; i < ts.Columns.Count; i++)
            {
                sb.Append(QuoteSQLiteName(ts.Columns[i].Name));
                if (i < ts.Columns.Count - 1)
                    sb.Append(", ");
            } // for
            sb.Append(") VALUES (");

            List<string> pnames = new List<string>();
            for (int i = 0; i < ts.Columns.Count; i++)
            {
                string pname = "@p" + i;
                sb.Append(pname);
                if (i < ts.Columns.Count - 1)
                    sb.Append(", ");

                DbType dbType = GetDbTypeOfColumn(ts.Columns[i]);
                var prm = res.CreateParameter();
                prm.ParameterName = pname; prm.DbType = dbType; prm.SourceColumn = ts.Columns[i].Name;
                res.Parameters.Add(prm);

                // Remember the parameter name in order to avoid duplicates
                pnames.Add(pname);
            } // for
            sb.Append(")");
            res.CommandText = sb.ToString();
            res.CommandType = CommandType.Text;
            return res;
        }

        /// <summary>
        /// Matches SQL Server types to general DB types
        /// </summary>
        /// <param name="cs">The column schema to use for the match</param>
        /// <returns>The matched DB type</returns>
        private static DbType GetDbTypeOfColumn(Column cs)
        {
            if (cs.Type == "tinyint")
                return DbType.Byte;
            if (cs.Type == "int")
                return DbType.Int32;
            if (cs.Type == "smallint")
                return DbType.Int16;
            if (cs.Type == "bigint")
                return DbType.Int64;
            if (cs.Type == "bit")
                return DbType.Boolean;
            if (cs.Type == "nvarchar" || cs.Type == "varchar" ||
                cs.Type == "text" || cs.Type == "ntext")
                return DbType.String;
            if (cs.Type == "float")
                return DbType.Double;
            if (cs.Type == "real")
                return DbType.Single;
            if (cs.Type == "blob")
                return DbType.Binary;
            if (cs.Type == "varbinary")
                return DbType.Binary;
            if (cs.Type == "numeric")
                return DbType.Double;
            if (cs.Type == "money" || cs.Type == "smallmoney")
                return DbType.Double;
            if (StoredAsBytes(cs.Type))
                return DbType.Binary;
            if (cs.Type == "datetime" || cs.Type == "datetime2" || cs.Type == "smalldatetime" || cs.Type == "date")
                return DbType.DateTime;
            if (cs.Type == "time")
                return DbType.String;
            if (cs.Type == "nchar" || cs.Type == "char")
                return DbType.String;
            if (cs.Type == "uniqueidentifier" || cs.Type == "guid")
                return DbType.Guid;
            if (cs.Type == "xml")
                return DbType.String;
            if (cs.Type == "sql_variant")
                return DbType.Object;
            if (cs.Type == "integer")
                return DbType.Int64;
            if (cs.Type == "datetimeoffset")
                return DbType.String;
            if (cs.Type == "decimal")
                return DbType.Double;



            throw new ApplicationException("Illegal DB type found (" + cs.Type + ")");
        }

        /// <summary>
        /// Creates the SQLite database from the schema read from the SQL Server.
        /// </summary>
        /// <param name="sqlitePath">The path to the generated DB file.</param>
        /// <param name="schema">The schema of the SQL server database.</param>
        /// <param name="password">The password to use for encrypting the DB or null if non is needed.</param>
        /// <param name="createViews">Whether to translate and create supported views.</param>
        /// <param name="cancellation">Cancellation for this schema conversion.</param>
        public static SQLiteMigrationResult CreateSQLiteDatabase(DbSchema schema, string sqlitePath, string password, bool createViews,
            CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(schema);
            cancellation.ThrowIfCancellationRequested();
            var duplicate = schema.Tables.GroupBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null)
                throw new RefusedOperationException($"Multiple source tables map to SQLite table '{duplicate.Key}'.",
                    $"SQLite 不区分架构，以下表的名称重复，无法转换：{string.Join("、", duplicate.Select(table => table.TableSchemaName + "." + table.Name))}。请先重命名其中的表。");

            SQLiteConnection.CreateFile(sqlitePath);
            using var connection = SQLiteConnections.Create(CreateSQLiteConnectionString(sqlitePath, password));
            connection.Open();
            SQLiteTextColumns.MarkConverted(connection);
            foreach (var table in schema.Tables)
            {
                cancellation.ThrowIfCancellationRequested();
                AddSQLiteTable(connection, table);
            }
            // SQL Server foreign keys may reference a unique key instead of the primary key.
            int index = 0;
            var indexedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tablesByName = schema.Tables.ToDictionary(table => table.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var key in schema.Tables.SelectMany(table => table.ForeignKeys))
            {
                cancellation.ThrowIfCancellationRequested();
                var parent = tablesByName[key.ReferencedTableName];
                if (parent.Columns.Where(column => column.IsPrimaryKey).Select(column => column.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(key.ReferencedColumnNames) ||
                    SQLiteIndexMigration.HasUniqueKey(parent, key.ReferencedColumnNames))
                    continue;
                string target = QuoteSQLiteName(parent.Name) + " (" + QuoteSQLiteNames(key.ReferencedColumnNames) + ")";
                if (!indexedKeys.Add(target)) continue;
                using var command = SQLiteConnections.Command($"CREATE UNIQUE INDEX {QuoteSQLiteName("__DataPie_FK_" + index++)} ON {target}", connection);
                command.ExecuteNonQuery();
            }
            var result = new SQLiteMigrationResult();
            foreach (var table in schema.Tables)
                foreach (var column in table.Columns.Where(LosesDefault))
                    result.Issues.Add(new(MigrationKind.Default, $"{table.TableSchemaName}.{table.Name}.{column.Name}", MigrationOutcome.Omitted,
                        $"default value {column.Default} is not supported; created without it."));
            cancellation.ThrowIfCancellationRequested();
            if (createViews) result.Issues.AddRange(SQLiteViewMigration.Create(connection, schema));
            cancellation.ThrowIfCancellationRequested();
            result.Issues.AddRange(SQLiteProcedureScripts.Export(connection, sqlitePath, schema));
            result.Issues.AddRange(schema.Triggers.Select(trigger => new MigrationIssue(MigrationKind.Trigger, trigger, MigrationOutcome.Skipped, "triggers are written differently in SQLite; create it manually if it is still needed.")));
            cancellation.ThrowIfCancellationRequested();
            return result;
        }


        /// <summary>
        /// Creates the indexes of the schema. Runs after the rows were copied, because filling tables with indexes is much slower.
        /// </summary>
        /// <returns>The number of indexes created. Those that differ or are missing are added to the issues.</returns>
        public static int CreateIndexes(DbSchema schema, string sqlitePath, string password, List<MigrationIssue> issues,
            Action<string> progress = null, CancellationToken cancellation = default)
        {
            using var connection = SQLiteConnections.Create(CreateSQLiteConnectionString(sqlitePath, password));
            connection.Open();
            return SQLiteIndexMigration.Create(connection, schema, issues, progress, cancellation);
        }

        /// <summary>
        /// Creates SQLite connection string from the specified DB file path.
        /// </summary>
        /// <param name="sqlitePath">The path to the SQLite database file.</param>
        /// <returns>SQLite connection string</returns>
        private static string CreateSQLiteConnectionString(string sqlitePath, string password)
        {
            SQLiteConnectionStringBuilder builder = new SQLiteConnectionStringBuilder();
            builder.DataSource = sqlitePath;
            builder.Pooling = false;
            if (password != null)
                builder.Password = password;
            builder.PageSize = 4096;
            builder.UseUTF16Encoding = true;
            string connstring = builder.ConnectionString;

            return connstring;
        }

        /// <summary>
        /// Creates the CREATE TABLE DDL for SQLite and a specific table.
        /// </summary>
        /// <param name="conn">The SQLite connection</param>
        /// <param name="dt">The table schema object for the table to be generated.</param>
        private static void AddSQLiteTable(DbConnection conn, TableStruct dt)
        {
            // Prepare a CREATE TABLE DDL statement
            string stmt = BuildCreateTableQuery(dt);
            // Execute the query in order to actually create the table.
            using var cmd = SQLiteConnections.Command(stmt, conn);
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// returns the CREATE TABLE DDL for creating the SQLite table from the specified
        /// table schema object.
        /// </summary>
        /// <param name="ts">The table schema object from which to create the SQL statement.</param>
        /// <returns>CREATE TABLE DDL for the specified table.</returns>
        private static string BuildCreateTableQuery(TableStruct ts)
        {
            StringBuilder sb = new StringBuilder();

            sb.Append("CREATE TABLE " + QuoteSQLiteName(ts.Name) + " (\n");

            var primaryKeys = ts.Columns.Where(column => column.IsPrimaryKey).ToList();
            bool pkey = false;
            for (int i = 0; i < ts.Columns.Count; i++)
            {
                var col = ts.Columns[i];
                string cline = BuildColumnStatement(col, primaryKeys.Count == 1 && col.IsPrimaryKey, ref pkey);
                sb.Append(cline);
                if (i < ts.Columns.Count - 1)
                    sb.Append(",\n");
            } // foreach

            // add primary keys...
            if (primaryKeys.Count > 0 && !pkey)
            {
                sb.Append(",\n");
                sb.Append("    PRIMARY KEY (");
                sb.Append(string.Join(", ", primaryKeys.Select(column => QuoteSQLiteName(column.Name))));
                sb.Append(")\n");
            }
            else
                sb.Append("\n");

            foreach (var foreignKey in ts.ForeignKeys)
            {
                if (foreignKey.ColumnNames.Count == 0 || foreignKey.ColumnNames.Count != foreignKey.ReferencedColumnNames.Count)
                    throw new InvalidOperationException($"Invalid foreign key on table '{ts.Name}'.");
                sb.Append($",\n    FOREIGN KEY ({QuoteSQLiteNames(foreignKey.ColumnNames)}) REFERENCES " +
                    $"{QuoteSQLiteName(foreignKey.ReferencedTableName)} ({QuoteSQLiteNames(foreignKey.ReferencedColumnNames)}) " +
                    $"ON DELETE {ForeignKeyAction(foreignKey.OnDelete)} ON UPDATE {ForeignKeyAction(foreignKey.OnUpdate)}");
            }

            sb.Append("\n");
            sb.Append(");\n");

            string query = sb.ToString();
            return query;
        }

        private static string QuoteSQLiteName(string name) => SqlQueryBuilder.QuoteIdentifier(name, DatabaseTypes.SQLite);

        private static string QuoteSQLiteNames(IEnumerable<string> names) => string.Join(", ", names.Select(QuoteSQLiteName));

        private static string ForeignKeyAction(string action) => action switch
        {
            "NO ACTION" or "RESTRICT" or "CASCADE" or "SET NULL" or "SET DEFAULT" => action,
            _ => throw new InvalidOperationException($"Unsupported foreign key action: {action}")
        };

        /// <summary>
        /// Used when creating the CREATE TABLE DDL. Creates a single row
        /// for the specified column.
        /// </summary>
        /// <param name="col">The column schema</param>
        /// <returns>A single column line to be inserted into the general CREATE TABLE DDL statement</returns>
        private static string BuildColumnStatement(Column col, bool singlePrimaryKey, ref bool pkey)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("\t" + QuoteSQLiteName(col.Name) + "\t");

            // Special treatment for IDENTITY columns
            if (col.IsIdentity)
            {
                if (singlePrimaryKey && (col.Type == "tinyint" || col.Type == "int" || col.Type == "smallint" ||
                    col.Type == "bigint" || col.Type == "integer"))
                {
                    sb.Append("integer PRIMARY KEY AUTOINCREMENT");
                    pkey = true;
                }
                else
                    sb.Append("integer");
            }
            else
            {
                if (col.Type == "int")
                    sb.Append("integer");
                else
                {
                    sb.Append(StoredAsBytes(col.Type) ? "blob" : col.Type is "time" or "datetimeoffset" ? "text" : col.Type);
                }
                if (col.Type is "decimal" or "numeric" && col.Precision > 0 && col.Scale >= 0)
                    sb.Append($"({col.Precision},{col.Scale})");
                else if (col.MaxLength > 0 && !StoredAsBytes(col.Type) && col.Type is not ("time" or "datetimeoffset"))
                    // SQL Server counts nchar and nvarchar in bytes here, but declares them in characters.
                    sb.Append("(" + (col.Type is "nchar" or "nvarchar" ? col.MaxLength / 2 : col.MaxLength) + ")");
            }
            // SQL Server usually ignores the case when it compares texts.
            if (SQLiteExpressionTypes.KindOf(col.Type) == ValueKind.Text && !col.IsCaseSensitive)
                sb.Append(" COLLATE NOCASE");
            if (!col.IsNullable)
                sb.Append(" NOT NULL");

            string defaultValue = ConvertDefault(col);
            if (defaultValue != null) sb.Append(" DEFAULT " + defaultValue);

            return sb.ToString();
        }

        // The current time, or the current day: getdate(), or CONVERT([date],getdate()). Calculations such as dateadd(...) are not supported.
        private const string CurrentTime = @"^(?:(?<day>CONVERT\s*\(\s*\[?date\]?\s*,|CAST\s*\()\s*)?(?:CURRENT_TIMESTAMP|(?:GETDATE|SYSDATETIME|(?<utc>GETUTCDATE|SYSUTCDATETIME))\s*\(\s*\))(?(day)(?:\s*,\s*\(?\d+\)?|\s+AS\s+\[?date\]?)?\s*\))$";

        /// <summary>
        /// Converts a default value. Returns null if there is none, or if SQLite does not support it.
        /// </summary>
        private static string ConvertDefault(Column column)
        {
            string value = StripParentheses(column.Default ?? "");
            if (Regex.IsMatch(value, @"^[Nn]?'(?:''|[^'])*'$"))
            {
                value = value.TrimStart('N', 'n');
                if (column.Type is not ("char" or "nchar") || column.MaxLength <= 0) return value;
                string text = value[1..^1].Replace("''", "'");
                return "'" + SQLiteTextColumns.Fill(text, column.Type == "nchar" ? column.MaxLength / 2 : column.MaxLength, column.Type == "char").Replace("'", "''") + "'";
            }
            if (Regex.Match(value, CurrentTime, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) is { Success: true } now)
            {
                // The rows were copied with dates that include the time 00:00:00, so new ones need the same form.
                string zone = now.Groups["utc"].Success ? "'now'" : "'now', 'localtime'";
                return column.Type switch
                {
                    "time" => $"(time({zone}))",
                    "datetimeoffset" => null,
                    _ => now.Groups["day"].Success || column.Type == "date" ? $"(datetime({zone}, 'start of day'))" : $"(datetime({zone}))"
                };
            }
            return double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) ? value : null;
        }

        // SQL Server encloses defaults, for example ((0)) or (N'text'). Text may contain parentheses, too.
        private static string StripParentheses(string value)
        {
            value = value.Trim();
            while (value.StartsWith('('))
            {
                int depth = 0, end = 0;
                bool quoted = false;
                for (; end < value.Length; end++)
                {
                    if (value[end] == '\'') quoted = !quoted;
                    else if (!quoted && value[end] == '(') depth++;
                    else if (!quoted && value[end] == ')' && --depth == 0) break;
                }
                if (end != value.Length - 1) break;
                value = value[1..end].Trim();
            }
            return value;
        }

        private static bool LosesDefault(Column column) => ConvertDefault(column) == null &&
            StripParentheses(column.Default ?? "") is { Length: > 0 } value && !value.Equals("NULL", StringComparison.OrdinalIgnoreCase);
    }
}
