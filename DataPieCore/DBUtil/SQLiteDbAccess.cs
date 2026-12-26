using static DataPieCore.SqlQueryBuilder;
using System.Data.Common;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Globalization;
using System.Linq;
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
                OpenTransaction.Refuse(conn);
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
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            try
            {
                if (conn.State != ConnectionState.Open) conn.Open();
                SQLiteForeignKeys.TurnOff((DbConnection)conn);
                using var transaction = ((DbConnection)conn).BeginTransaction();
                SQLiteForeignKeys.RefuseClearing((DbConnection)conn, transaction, tableName);
                using var command = SQLiteConnections.Command("DELETE FROM " + SQLiteName(tableName), (DbConnection)conn);
                command.Transaction = transaction;
                int count = command.ExecuteNonQuery();
                transaction.Commit();
                return count;
            }
            finally { conn.Close(); }
        }


        public long BulkInsert(string tableName, IDataReader reader, System.Threading.CancellationToken cancellation = default)
        {
            ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            if (string.IsNullOrWhiteSpace(tableName)) throw new ArgumentException(nameof(tableName));
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            if (names.Length == 0) throw new ArgumentException("No columns to import.");
            using var owned = reuseBulkConnection ? null : SQLiteConnections.Create(ConnectionString);
            var connection = owned ?? (DbConnection)conn;
            if (connection.State != ConnectionState.Open) connection.Open();
            SQLiteForeignKeys.TurnOff(connection);
            using var transaction = connection.BeginTransaction();
            var blankAsNull = new bool[names.Length];
            var kinds = new ImportKind[names.Length];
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
            reader = DestinationNamesReader.Wrap(reader, destinationColumns.Keys);
            names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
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
                kinds[i] = ImportKindOf(destination.Type);
            }
            if (RefuseUnknownFields && matched.Count > 0 && matched.Count < names.Length)
            {
                // Unlike table_info, this lists generated columns as well.
                using var all = connection.CreateCommand();
                all.Transaction = transaction;
                all.CommandText = "PRAGMA table_xinfo(" + SQLiteName(tableName) + ")";
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var columns = all.ExecuteReader()) while (columns.Read()) known.Add(Convert.ToString(columns[1]));
                UnknownFieldsException.Check(reader, known.Contains);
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
            var textColumns = SQLiteTextColumns.Read(connection, transaction, SQLiteName(tableName));
            var declaredTypes = names.Select(textColumns.GetValueOrDefault).ToArray();
            var converters = !ReadExportedTexts ? new Func<string, object>[names.Length]
                : names.Select((name, i) => matched.Contains(i) ? ConverterFor(destinationColumns[name], connection, transaction, tableName) : null).ToArray();
            var daysWithTime = names.Select((name, i) => kinds[i] != ImportKind.Date ? null
                : SQLiteDays.HaveTime(connection, transaction, SQLiteName(tableName), SQLiteName(destinationColumns[name].Name), destinationColumns[name].Type)).ToArray();
            var references = new SQLiteForeignKeys.ImportCheck(connection, transaction, tableName, destinationColumns.Keys);
            long rowNumber = 0;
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
                        if (converters[column] != null && value is string exported) value = converters[column](exported);
                        if (value != DBNull.Value) value = CheckValue(value, kinds[column]);
                        if (kinds[column] == ImportKind.Date) value = SQLiteDays.Fit(value, daysWithTime[column]);
                        if (declaredTypes[column] != null) value = SQLiteTextColumns.Fit(value, declaredTypes[column]);
                        // SQLiteParameter retains inferred types; each row may contain a different CLR type.
                        parameters[i].ResetDbType();
                        parameters[i].Value = value;
                    }
                    column = -1;
                    command.ExecuteNonQuery();
                    if (rowNumber == 1) references.FirstRowInserted();
                }
                catch (Exception ex)
                {
                    var (location, chineseLocation) = column >= 0 ? (", column " + names[column], $"，{names[column]} 列") : ("", "");
                    throw new RefusedOperationException($"Import into {tableName} failed at data row {rowNumber} (header not counted){location}: {ex.Message}",
                        $"导入 {tableName} 失败，出错位置：第 {rowNumber} 行数据（不含表头）{chineseLocation}。原因：{DatabaseMessages.Chinese(ex)}", ex);
                }
            }
            if (rowNumber > 0) references.Finish();
            cancellation.ThrowIfCancellationRequested();
            transaction.Commit();
            return rowNumber;
        }

        /// <summary>Whether texts are read from a file, in which binary values, GUIDs and booleans are written as text. They are stored like the other values of the column.</summary>
        internal bool ReadExportedTexts { get; set; }

        private static Func<string, object> ConverterFor((string Name, string Type) column, DbConnection connection, DbTransaction transaction, string tableName)
        {
            string type = column.Type.ToUpperInvariant();
            if (type.Contains("INT") || type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT")) return null;
            if (type.Contains("BLOB") || type.Contains("BINARY") || type == "IMAGE")
                return text => string.IsNullOrWhiteSpace(text) ? DBNull.Value : ImportText.Bytes(text) ?? (object)text;
            if (type == "BIT" || type.Contains("BOOL"))
                return text => text.Trim().ToUpperInvariant() switch { "TRUE" => 1L, "FALSE" => 0L, _ => text };
            if (type is not ("UNIQUEIDENTIFIER" or "GUID")) return null;
            // GUIDs are stored as bytes or as text, and one form does not equal the other.
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT typeof({SQLiteName(column.Name)}) FROM {SQLiteName(tableName)} WHERE {SQLiteName(column.Name)} IS NOT NULL LIMIT 1";
            bool bytes = Convert.ToString(command.ExecuteScalar()) is { Length: > 0 } stored ? stored == "blob" : connection is SQLiteConnection;
            return text => bytes && Guid.TryParse(text, out var id) ? id.ToByteArray() : text;
        }

        private enum ImportKind { Any, Integer, Number, Date, Time, Text }
        /// <summary>Null if the column does not hold dates or times, and otherwise whether it holds times only.</summary>
        internal static bool? DateColumn(string declaredType) => ImportKindOf(declaredType) switch { ImportKind.Date => false, ImportKind.Time => true, _ => null };

        // Booleans are left out: SQLite stores them in several forms.
        private static ImportKind ImportKindOf(string declaredType)
        {
            var type = declaredType.ToUpperInvariant();
            if (type.Contains("INT")) return ImportKind.Integer;
            if (type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT")) return ImportKind.Text;
            if (!NumericOrDateColumn(type)) return ImportKind.Any;
            if (type.Contains("DATE") || type.Contains("TIMESTAMP")) return ImportKind.Date;
            if (type.Contains("TIME")) return ImportKind.Time;
            return new[] { "REAL", "FLOA", "DOUB", "DEC", "NUMERIC", "NUMBER", "MONEY" }.Any(type.Contains) ? ImportKind.Number : ImportKind.Any;
        }

        /// <summary>The value to store. A value that could not be read later is refused.</summary>
        private static object CheckValue(object value, ImportKind kind)
        {
            if (kind is ImportKind.Date or ImportKind.Time) return ReadableDate(value, kind);
            if (kind == ImportKind.Text) return value is double or float ? NumberText((IFormattable)value) : value;
            if (kind != ImportKind.Any) CheckNumber(value, kind);
            return value;
        }

        // Excel keeps every number as a floating-point number, which SQLite would write as 1001.0 in a text column.
        private static string NumberText(IFormattable number)
        {
            string text = number.ToString(null, CultureInfo.InvariantCulture);
            return text.Contains('E') && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact) && Math.Abs(exact) >= 0.00000000001m
                ? exact.ToString("0.############################", CultureInfo.InvariantCulture) : text;
        }

        private static readonly string[] Times = { " HH:mm", " HH:mm:ss", " HH:mm:ss.FFFFFFF", "'T'HH:mm", "'T'HH:mm:ss", "'T'HH:mm:ss.FFFFFFF" };
        internal static readonly string[] IsoDates = Times.Select(time => "yyyy-MM-dd" + time).Prepend("yyyy-MM-dd").ToArray();
        // The year comes first, so that day and month cannot be confused.
        internal static readonly string[] OtherDates = new[] { "yyyy-M-d", "yyyy/M/d", "yyyy.M.d", "yyyy年M月d日" }
            .SelectMany(day => Times.Select(time => day + time.Replace("HH", "H")).Prepend(day)).ToArray();

        // One value that SQLite cannot read as a date makes every query of the table fail.
        internal static object ReadableDate(object value, string declaredType) => ReadableDate(value, ImportKindOf(declaredType));
        private static object ReadableDate(object value, ImportKind kind)
        {
            // Excel keeps a time without a date as a time of its first day.
            if (kind == ImportKind.Time && value is TimeSpan { Ticks: >= 0 and < TimeSpan.TicksPerDay } or DateTime { Year: < 1900 })
                return new DateTime((value is TimeSpan span ? span : ((DateTime)value).TimeOfDay).Ticks).ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
            if (value is DateTime or DateTimeOffset or TimeSpan) return value;
            string text = Convert.ToString(value, CultureInfo.InvariantCulture).Trim();
            if (DateTime.TryParseExact(text, IsoDates, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return text;
            if (DateTime.TryParseExact(text, OtherDates, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return date.ToString(text.Contains(':') ? "yyyy-MM-dd HH:mm:ss.FFFFFFF" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (kind == ImportKind.Time && DateTime.TryParseExact(text, new[] { "H:mm", "H:mm:ss", "H:mm:ss.FFFFFFF" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                return time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
            // Compact dates and time zones are left as they are. A time alone would read as a time of today.
            if (text.Length >= 8 && text.Take(4).All(char.IsAsciiDigit))
                try { SQLiteConvert.ToDateTime(text, SQLiteDateFormats.ISO8601, DateTimeKind.Unspecified, null); return value; }
                catch (FormatException) { }
            throw kind == ImportKind.Time
                ? new FieldValueException($"\"{text}\" is not a valid time. Write times like 13:45:00.", $"“{text}”不是有效的时间，请使用 13:45:00 这样的写法。", null)
                : new FieldValueException($"\"{text}\" is not a valid date. Write dates like 2026-01-31.", $"“{text}”不是有效的日期，请使用 2026-01-31 这样的写法。", null);
        }

        // SQLite would keep other values as text, which later reads as 0.
        private static void CheckNumber(object value, ImportKind kind)
        {
            if (value is string text)
            {
                if (kind == ImportKind.Integer && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return;
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
                    throw new FieldValueException($"\"{text}\" is not a number.", $"“{text}”不是数字。", null);
                if (kind == ImportKind.Integer) CheckWhole(number, text);
            }
            else if (value is DateTime date)
                throw new FieldValueException($"{date:yyyy-MM-dd HH:mm:ss} is a date, not a number.", $"{date:yyyy-MM-dd HH:mm:ss} 是日期，不是数字。", null);
            else if (kind == ImportKind.Integer && value is double or float or decimal)
                CheckWhole(Convert.ToDouble(value, CultureInfo.InvariantCulture), Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        private static void CheckWhole(double number, string text)
        {
            if (number != Math.Truncate(number)) throw new FieldValueException($"{text} is not a whole number.", $"{text} 不是整数。", null);
            if (Math.Abs(number) >= 9223372036854775808d) throw new FieldValueException($"{text} is too large for a whole number.", $"{text} 超出整数范围。", null);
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
                rowsAffected = SQLiteProcedureScripts.Run((DbConnection)conn, transaction, script, bound, cancellation);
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
