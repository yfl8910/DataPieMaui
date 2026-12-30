// Not checked for null yet; the signatures are annotated.
#nullable enable annotations
#nullable disable warnings
using static DataPieCore.SqlQueryBuilder;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SQLite;
using System.Globalization;
using System.Linq;
using System.Threading;
using DataPieCore;

namespace DBUtil;

public partial class SQLiteDbAccess
{
    /// <summary>A column of the source that is written to a column of the table.</summary>
    private sealed class ImportColumn
    {
        public int Ordinal { get; init; }
        public string Name { get; init; } = null!;
        public Column? Target { get; init; }
        public ImportKind Kind { get; init; }
        public bool BlankAsNull { get; init; }
        public Func<string, object>? Converter { get; init; }
        public Func<bool?>? DaysHaveTime { get; init; }
        /// <summary>Set if texts have to keep the declared length.</summary>
        public string? TextType { get; init; }

        public object ToStore(object value)
        {
            value ??= DBNull.Value;
            if (BlankAsNull && value is string text && string.IsNullOrWhiteSpace(text)) value = DBNull.Value;
            if (Converter != null && value is string exported) value = Converter(exported);
            if (value != DBNull.Value) value = CheckValue(value, Kind);
            if (Kind == ImportKind.Date) value = SQLiteDays.Fit(value, DaysHaveTime);
            return TextType == null ? value : SQLiteTextColumns.Fit(value, TextType);
        }
    }

    public long BulkInsert(string tableName, IDataReader reader, CancellationToken cancellation = default)
    {
        ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
        if (string.IsNullOrWhiteSpace(tableName)) throw new ArgumentException(nameof(tableName));
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.FieldCount == 0) throw new ArgumentException("No columns to import.");
        using var owned = reuseBulkConnection ? null : SQLiteConnections.Create(ConnectionString);
        var connection = owned ?? (DbConnection)conn;
        connection.EnsureOpen();
        SQLiteForeignKeys.TurnOff(connection);
        using var transaction = connection.BeginTransaction();
        var all = ReadSchemaColumns(connection, tableName, transaction);
        var targets = all.Where(column => !column.IsComputed).ToDictionary(column => column.Name, StringComparer.OrdinalIgnoreCase);
        reader = DestinationNamesReader.Wrap(reader, targets.Keys);
        var columns = MatchColumns(reader, targets, connection, transaction, tableName);
        if (RefuseUnknownFields && columns.Count > 0 && columns.Count < reader.FieldCount)
            UnknownFieldsException.Check(reader, all.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).Contains);
        if (columns.Count == 0) throw new RefusedOperationException("No matching columns were found in the destination table.", "文件中没有与目标表同名的字段。请检查文件首行的字段名和所选的目标表。");
        // SQLite numbers the new rows itself.
        columns.RemoveAll(column => column.Target.IsIdentity);
        using var insert = InsertCommand(tableName, columns, connection, transaction);
        var references = new SQLiteForeignKeys.ImportCheck(connection, transaction, tableName, targets.Keys);
        long rowNumber = 0;
        while (reader.Read())
        {
            cancellation.ThrowIfCancellationRequested();
            rowNumber++;
            ImportColumn? current = null;
            try
            {
                for (int i = 0; i < columns.Count; i++)
                {
                    current = columns[i];
                    var parameter = insert.Parameters[i];
                    // SQLiteParameter retains inferred types; each row may contain a different CLR type.
                    parameter.ResetDbType();
                    parameter.Value = current.ToStore(reader.GetValue(current.Ordinal));
                }
                current = null;
                insert.ExecuteNonQuery();
                if (rowNumber == 1) references.FirstRowInserted();
            }
            catch (Exception ex)
            {
                var (location, chineseLocation) = current != null ? (", column " + current.Name, $"，{current.Name} 列") : ("", "");
                throw new RefusedOperationException($"Import into {tableName} failed at data row {rowNumber} (header not counted){location}: {ex.Message}",
                    $"导入 {tableName} 失败，出错位置：第 {rowNumber} 行数据（不含表头）{chineseLocation}。原因：{DatabaseMessages.Chinese(ex)}", ex);
            }
        }
        if (rowNumber > 0) references.Finish();
        cancellation.ThrowIfCancellationRequested();
        transaction.Commit();
        return rowNumber;
    }

    private List<ImportColumn> MatchColumns(IDataReader reader, Dictionary<string, Column> targets, IDbConnection connection, IDbTransaction transaction, string tableName)
    {
        bool converted = SQLiteTextColumns.IsConverted(connection, transaction);
        var columns = new List<ImportColumn>();
        for (int i = 0; i < reader.FieldCount; i++)
        {
            string name = reader.GetName(i);
            if (!targets.TryGetValue(name, out var target)) continue;
            if (columns.Exists(column => column.Target == target)) throw new RefusedOperationException($"Multiple source columns match destination column '{target.Name}'.", $"文件中有多个列对应目标表的“{target.Name}”列，请只保留一个。");
            var haveTime = new Lazy<bool?>(() => SQLiteDays.HaveTime(connection, transaction, SQLiteName(tableName), SQLiteName(target.Name), target.Type));
            columns.Add(new()
            {
                Ordinal = i, Name = name, Target = target, Kind = ImportKindOf(target.Type), BlankAsNull = NumericOrDateColumn(target.Type),
                Converter = ReadExportedTexts ? ConverterFor(target, connection, transaction, tableName) : null,
                DaysHaveTime = () => haveTime.Value,
                TextType = converted && SQLiteTextColumns.Declared(target.Type).Length > 0 ? target.Type : null
            });
        }
        return columns;
    }

    private static DbCommand InsertCommand(string tableName, List<ImportColumn> columns, IDbConnection connection, IDbTransaction transaction)
    {
        var command = connection.Command("INSERT INTO " + SQLiteName(tableName) + (columns.Count == 0 ? " DEFAULT VALUES"
            : $" ({string.Join(",", columns.Select(column => SQLiteName(column.Target.Name)))}) VALUES ({string.Join(",", columns.Select((_, i) => "@p" + i))})"),
            transaction, columns.Select((_, i) => ("@p" + i, (object)null)).ToArray());
        command.Prepare();
        return command;
    }

    /// <summary>Whether texts are read from a file, in which binary values, GUIDs and booleans are written as text. They are stored like the other values of the column.</summary>
    internal bool ReadExportedTexts { get; set; }

    private static Func<string, object>? ConverterFor(Column column, IDbConnection connection, IDbTransaction transaction, string tableName)
    {
        string type = column.Type.ToUpperInvariant();
        if (type.Contains("INT") || type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT")) return null;
        if (type.Contains("BLOB") || type.Contains("BINARY") || type == "IMAGE")
            return text => string.IsNullOrWhiteSpace(text) ? DBNull.Value : ImportText.Bytes(text) ?? (object)text;
        if (type == "BIT" || type.Contains("BOOL"))
            return text => text.Trim().ToUpperInvariant() switch { "TRUE" => 1L, "FALSE" => 0L, _ => text };
        if (type is not ("UNIQUEIDENTIFIER" or "GUID")) return null;
        // GUIDs are stored as bytes or as text, and one form does not equal the other.
        // The first text decides, before it is stored. Without any, the table need not be read.
        var bytes = new Lazy<bool>(() => connection.Scalar($"SELECT typeof({SQLiteName(column.Name)}) FROM {SQLiteName(tableName)} WHERE {SQLiteName(column.Name)} IS NOT NULL LIMIT 1", transaction) is string { Length: > 0 } stored
            ? stored == "blob" : connection is SQLiteConnection);
        return text => bytes.Value && Guid.TryParse(text, out var id) ? id.ToByteArray() : text;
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
}
