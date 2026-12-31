using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SQLite;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using DBUtil;
using Microsoft.Data.SqlClient;

namespace DataPieCore
{
    public sealed class SQLiteMigrationResult
    {
        public List<MigrationIssue> Issues { get; } = new List<MigrationIssue>();
    }

    /// <summary>The table being copied, or the index being created once all rows were copied.</summary>
    public sealed record SQLiteMigrationProgress(string Table, long RowsCopied, string? Index = null);

    public static class SqlServerToSQLite
    {
        private const int QueryTimeoutSeconds = 600;
        private const int RowsPerProgress = 1000;

        /// <summary>Copies the rows of all tables from the SQL Server database to the SQLite database.</summary>
        /// <param name="password">The password of the SQLite file, or null if it is not encrypted.</param>
        /// <param name="progress">Receives the number of rows copied so far.</param>
        /// <param name="issues">Receives the columns with numbers that could not be stored exactly.</param>
        public static long CopySqlServerRowsToSQLiteDB(DbSchema schema, string sqlConnString, string sqlitePath, string? password,
            CancellationToken cancellation = default, Action<SQLiteMigrationProgress>? progress = null, List<MigrationIssue>? issues = null)
        {
            ArgumentNullException.ThrowIfNull(schema);
            long rows = 0;
            string? currentTable = null;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                using var source = new SqlConnection(sqlConnString);
                source.Open();
                using var destination = OpenSQLite(sqlitePath, password);
                // The file is only kept if everything was copied. Each additional commit would wait for the disk.
                using var transaction = destination.BeginTransaction();
                foreach (var table in schema.Tables)
                {
                    cancellation.ThrowIfCancellationRequested();
                    currentTable = table.FullName;
                    progress?.Invoke(new(currentTable, rows));
                    long started = Stopwatch.GetTimestamp(), before = rows;
                    CopyRows(table);
                    progress?.Invoke(new(currentTable, rows));
                    Trace.TraceInformation("Migration {0}: {1:N0} rows in {2:F3}s.", currentTable, rows - before, Stopwatch.GetElapsedTime(started).TotalSeconds);
                }
                cancellation.ThrowIfCancellationRequested();
                transaction.Commit();

                void CopyRows(TableStruct table)
                {
                    using var query = new SqlCommand(SelectRows(table), source) { CommandTimeout = DbCommandCancellation.TimeLimit(source, cancellation, QueryTimeoutSeconds) };
                    using var registration = DbCommandCancellation.Register(query, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    using var reader = SqlServerValueReader.Wrap(query.ExecuteReader(CommandBehavior.SequentialAccess), sequential: true);
                    using var insert = InsertRow(table, destination, transaction);
                    var parameters = insert.Parameters.Cast<DbParameter>().ToArray();
                    var types = parameters.Select(parameter => parameter.DbType).ToArray();
                    var rounded = new long[types.Length];
                    while (reader.Read())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        for (int i = 0; i < parameters.Length; i++)
                        {
                            object? value = reader.GetValue(i), stored = types[i] == DbType.Object ? value : StoredValue(value);
                            if (types[i] == DbType.Double && IsRounded(value, stored)) rounded[i]++;
                            parameters[i].Value = stored;
                        }
                        insert.ExecuteNonQuery();
                        if (++rows % RowsPerProgress == 0) progress?.Invoke(new(currentTable, rows));
                    }
                    // A canceled query may end like a complete one.
                    cancellation.ThrowIfCancellationRequested();
                    for (int i = 0; i < rounded.Length; i++)
                        if (rounded[i] > 0)
                            issues?.Add(new(MigrationKind.Table, currentTable + "." + table.Columns[i].Name, MigrationOutcome.Different,
                                $"values rounded because SQLite stores about 15 digits: {rounded[i]}."));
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
                    : ($"reading table '{currentTable}'", $"读取表“{currentTable}”");
                throw new RefusedOperationException($"Migration timed out while {operation}. No file was written. Run the migration again after resolving the timeout.",
                    $"迁移时{chineseOperation}超时，没有写入文件。请解决超时问题后重新迁移。", ex);
            }
            return rows;
        }

        // SQLite has no types for decimals, times without a date, and times with a time zone.
        private static object? StoredValue(object value) => value switch
        {
            decimal number => (double)number,
            TimeSpan time => time.ToString("c", CultureInfo.InvariantCulture),
            DateTimeOffset => DateDisplay.Format(value),
            _ => value
        };

        /// <summary>Whether a decimal lost digits. The reader returns decimals with more than 28 digits as text.</summary>
        private static bool IsRounded(object value, object? stored) => value switch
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

        private static string SelectRows(TableStruct table)
            => $"SELECT {string.Join(", ", table.Columns.Select(column => SqlQueryBuilder.SqlServerName(column.Name)))} FROM {SqlQueryBuilder.QuoteTable(table.TableSchemaName, table.Name, DatabaseTypes.SqlServer)}";

        private static DbCommand InsertRow(TableStruct table, DbConnection connection, DbTransaction transaction)
        {
            var command = connection.Command($"INSERT INTO {QuoteSQLiteName(table.Name)} ({QuoteSQLiteNames(table.Columns.Select(column => column.Name))}) "
                + $"VALUES ({string.Join(", ", table.Columns.Select((_, i) => "@p" + i))})", transaction, table.Columns.Select((_, i) => ("@p" + i, (object)DBNull.Value)).ToArray());
            for (int i = 0; i < table.Columns.Count; i++) command.Parameters[i].DbType = ParameterType(table.Columns[i].Type);
            command.Prepare();
            return command;
        }

        private static DbType ParameterType(string type) => type switch
        {
            "tinyint" => DbType.Byte,
            "smallint" => DbType.Int16,
            "int" => DbType.Int32,
            "bigint" => DbType.Int64,
            "bit" => DbType.Boolean,
            "real" => DbType.Single,
            "float" or "decimal" or "numeric" or "money" or "smallmoney" => DbType.Double,
            "char" or "varchar" or "text" or "nchar" or "nvarchar" or "ntext" or "xml" or "time" or "datetimeoffset" => DbType.String,
            "date" or "datetime" or "datetime2" or "smalldatetime" => DbType.DateTime,
            "uniqueidentifier" => DbType.Guid,
            "sql_variant" => DbType.Object,
            "varbinary" => DbType.Binary,
            _ when StoredAsBytes(type) => DbType.Binary,
            _ => throw new ApplicationException("Illegal DB type found (" + type + ")")
        };

        /// <summary>Creates the SQLite file with the tables and, if wanted, the views that can be converted.</summary>
        /// <param name="password">The password of the SQLite file, or null if it is not encrypted.</param>
        public static SQLiteMigrationResult CreateSQLiteDatabase(DbSchema schema, string sqlitePath, string? password, bool createViews,
            CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(schema);
            cancellation.ThrowIfCancellationRequested();
            var duplicate = schema.Tables.GroupBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null)
                throw new RefusedOperationException($"Multiple source tables map to SQLite table '{duplicate.Key}'.",
                    $"SQLite 不区分架构，以下表的名称重复，无法转换：{string.Join("、", duplicate.Select(table => table.FullName))}。请先重命名其中的表。");

            if (schema.Tables.Select(table => table.Name).Concat(schema.ViewDefinitions.Select(view => view.ViewName)).FirstOrDefault(DataPie.SQLite.Procedures.ProcedureStorage.IsReserved) is { } reserved)
                throw new RefusedOperationException($"DataPie saves the procedures in a table named {reserved}. Rename this table or view first.", $"DataPie 用名为 {reserved} 的表保存存储过程，请先给源库中的同名表或视图改名。");

            SQLiteConnection.CreateFile(sqlitePath);
            using var connection = OpenSQLite(sqlitePath, password);
            SQLiteTextColumns.MarkConverted(connection);
            using (var transaction = connection.BeginTransaction())
            {
                foreach (var table in schema.Tables)
                {
                    cancellation.ThrowIfCancellationRequested();
                    connection.Execute(CreateTable(table), transaction);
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
                    if (indexedKeys.Add(target)) connection.Execute($"CREATE UNIQUE INDEX {QuoteSQLiteName("__DataPie_FK_" + index++)} ON {target}", transaction);
                }
                transaction.Commit();
            }
            var result = new SQLiteMigrationResult();
            foreach (var table in schema.Tables)
                foreach (var column in table.Columns.Where(LosesDefault))
                    result.Issues.Add(new(MigrationKind.Default, $"{table.FullName}.{column.Name}", MigrationOutcome.Omitted,
                        $"default value {column.Default} is not supported; created without it."));
            cancellation.ThrowIfCancellationRequested();
            if (createViews) result.Issues.AddRange(SQLiteViewMigration.Create(connection, schema));
            cancellation.ThrowIfCancellationRequested();
            result.Issues.AddRange(SQLiteProcedureScripts.Export(connection, schema));
            result.Issues.AddRange(schema.Triggers.Select(trigger => new MigrationIssue(MigrationKind.Trigger, trigger, MigrationOutcome.Skipped, "triggers are written differently in SQLite; create it manually if it is still needed.")));
            cancellation.ThrowIfCancellationRequested();
            return result;
        }

        /// <summary>
        /// Creates the indexes of the schema. Runs after the rows were copied, because filling tables with indexes is much slower.
        /// </summary>
        /// <returns>The number of indexes created. Those that differ or are missing are added to the issues.</returns>
        public static int CreateIndexes(DbSchema schema, string sqlitePath, string? password, List<MigrationIssue> issues,
            Action<string>? progress = null, CancellationToken cancellation = default)
        {
            using var connection = OpenSQLite(sqlitePath, password);
            return SQLiteIndexMigration.Create(connection, schema, issues, progress, cancellation);
        }

        private static DbConnection OpenSQLite(string path, string? password)
        {
            var builder = new SQLiteConnectionStringBuilder { DataSource = path, Pooling = false, PageSize = 4096, UseUTF16Encoding = true };
            if (password != null) builder.Password = password;
            var connection = SQLiteConnections.Create(builder.ConnectionString);
            try { connection.Open(); return connection; }
            catch { connection.Dispose(); throw; }
        }

        private static string CreateTable(TableStruct table)
        {
            var keys = table.Columns.Where(column => column.IsPrimaryKey).ToList();
            // Only a single integer key can number its rows by itself.
            var numbered = keys.Count == 1 && keys[0].IsIdentity && keys[0].Type is "tinyint" or "smallint" or "int" or "bigint" or "integer" ? keys[0] : null;
            var lines = table.Columns.Select(column => "\t" + ColumnDefinition(column, column == numbered)).ToList();
            if (keys.Count > 0 && numbered == null) lines.Add($"    PRIMARY KEY ({QuoteSQLiteNames(keys.Select(column => column.Name))})");
            foreach (var foreignKey in table.ForeignKeys)
            {
                if (foreignKey.ColumnNames.Count == 0 || foreignKey.ColumnNames.Count != foreignKey.ReferencedColumnNames.Count)
                    throw new InvalidOperationException($"Invalid foreign key on table '{table.Name}'.");
                lines.Add($"    FOREIGN KEY ({QuoteSQLiteNames(foreignKey.ColumnNames)}) REFERENCES " +
                    $"{QuoteSQLiteName(foreignKey.ReferencedTableName)} ({QuoteSQLiteNames(foreignKey.ReferencedColumnNames)}) " +
                    $"ON DELETE {ForeignKeyAction(foreignKey.OnDelete)} ON UPDATE {ForeignKeyAction(foreignKey.OnUpdate)}");
            }
            return $"CREATE TABLE {QuoteSQLiteName(table.Name)} (\n{string.Join(",\n", lines)}\n);";
        }

        private static string QuoteSQLiteName(string name) => SqlQueryBuilder.QuoteIdentifier(name, DatabaseTypes.SQLite);

        private static string QuoteSQLiteNames(IEnumerable<string> names) => string.Join(", ", names.Select(QuoteSQLiteName));

        private static string ForeignKeyAction(string action) => action switch
        {
            "NO ACTION" or "RESTRICT" or "CASCADE" or "SET NULL" or "SET DEFAULT" => action,
            _ => throw new InvalidOperationException($"Unsupported foreign key action: {action}")
        };

        private static string ColumnDefinition(Column column, bool numbered)
        {
            string definition = QuoteSQLiteName(column.Name) + "\t" + (numbered ? "integer PRIMARY KEY AUTOINCREMENT" : column.IsIdentity ? "integer" : SQLiteType(column));
            // SQL Server usually ignores the case when it compares texts.
            if (SQLiteExpressionTypes.KindOf(column.Type) == ValueKind.Text && !column.IsCaseSensitive) definition += " COLLATE NOCASE";
            if (!column.IsNullable) definition += " NOT NULL";
            return ConvertDefault(column) is { } value ? definition + " DEFAULT " + value : definition;
        }

        private static string SQLiteType(Column column)
        {
            if (StoredAsBytes(column.Type)) return "blob";
            if (column.Type is "time" or "datetimeoffset") return "text";
            string type = column.Type == "int" ? "integer" : column.Type;
            if (type is "decimal" or "numeric" && column.Precision > 0 && column.Scale >= 0) return $"{type}({column.Precision},{column.Scale})";
            // SQL Server counts nchar and nvarchar in bytes here, but declares them in characters.
            return column.MaxLength > 0 ? $"{type}({(type is "nchar" or "nvarchar" ? column.MaxLength / 2 : column.MaxLength)})" : type;
        }

        // The current time, or the current day: getdate(), or CONVERT([date],getdate()). Calculations such as dateadd(...) are not supported.
        private const string CurrentTime = @"^(?:(?<day>CONVERT\s*\(\s*\[?date\]?\s*,|CAST\s*\()\s*)?(?:CURRENT_TIMESTAMP|(?:GETDATE|SYSDATETIME|(?<utc>GETUTCDATE|SYSUTCDATETIME))\s*\(\s*\))(?(day)(?:\s*,\s*\(?\d+\)?|\s+AS\s+\[?date\]?)?\s*\))$";

        /// <summary>
        /// Converts a default value. Returns null if there is none, or if SQLite does not support it.
        /// </summary>
        private static string? ConvertDefault(Column column)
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
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? value : null;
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
