using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using Microsoft.Data.SqlClient;
using DataPieCore;

namespace DBUtil;

/// <summary>How the values of a column are changed and checked before they are written.</summary>
/// <param name="MaxLength">The longest text, or 0 if it is not checked.</param>
internal sealed record ImportRule(bool BlankAsNull = false, int MaxLength = 0, Func<string, object>? Convert = null);

public partial class SqlServerDbAccess
{
    public long BulkInsert(string tableName, IDataReader reader, CancellationToken cancellation = default)
        => BulkInsert(tableName, reader, null, false, cancellation);

    public long BulkInsert(string tableName, IDataReader reader, string sourceFile, CancellationToken cancellation = default)
        => BulkInsert(tableName, reader, sourceFile, true, cancellation);

    private long BulkInsert(string tableName, IDataReader reader, string? sourceFile, bool validateFieldLengths, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SqlServer);
        if (string.IsNullOrWhiteSpace(tableName)) throw new ArgumentException(nameof(tableName));
        ArgumentNullException.ThrowIfNull(reader);
        string destination = SqlQueryBuilder.QuoteSqlServerTableName(tableName);

        using var owned = reuseBulkConnection ? null : new SqlConnection(ConnectionString);
        var connection = owned ?? (SqlConnection)conn;
        connection.EnsureOpen();

        var target = ReadImportTarget(connection, destination, validateFieldLengths, cancellation);
        reader = DestinationNamesReader.Wrap(reader, target.Columns);
        if (RefuseUnknownFields && Enumerable.Range(0, reader.FieldCount).Any(i => target.Columns.Contains(reader.GetName(i))))
            UnknownFieldsException.Check(reader, target.Columns.Contains);

        using var transaction = connection.BeginTransaction();
        if (target.Writable.Count == 0)
        {
            long added = InsertDefaults(connection, transaction, destination, reader, cancellation);
            transaction.Commit();
            return added;
        }
        using var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, transaction)
        {
            DestinationTableName = destination,
            BulkCopyTimeout = DbCommandCancellation.TimeLimit(connection, cancellation, 600),
            EnableStreaming = true
        };
        AddColumnMappings(bulkCopy, reader, target.Writable);
        // Keep the provider reader visible to SqlBulkCopy when no value transformations are needed.
        var values = target.Rules.Count == 0 && reader is DbDataReader ? null : new ImportValueReader(reader, target.Rules, sourceFile);
        try
        {
            if (cancellation.CanBeCanceled) LockForWriting(connection, transaction, destination, bulkCopy.BulkCopyTimeout, cancellation);
            using var limit = new SqlCommand("SET LOCK_TIMEOUT " + LockWaitSeconds * 1000, connection, transaction);
            limit.ExecuteNonQuery();
            Write(bulkCopy, values ?? reader, cancellation);
        }
        catch (Exception ex) when (Explain(ex, tableName, values) is { } explained) { throw explained; }
        cancellation.ThrowIfCancellationRequested();
        long rowsCopied = bulkCopy.RowsCopied64;
        transaction.Commit();
        return rowsCopied;
    }

    /// <summary>How long an import waits for rows that another connection locks. SqlBulkCopy cannot be canceled while it waits, so this must end by itself.</summary>
    internal int LockWaitSeconds { get; set; } = 600;

    /// <summary>All columns of the table, those that can be written, and the rules for their values.</summary>
    private static (HashSet<string> Columns, HashSet<string> Writable, Dictionary<string, ImportRule> Rules) ReadImportTarget(
        SqlConnection connection, string destination, bool validateFieldLengths, CancellationToken cancellation)
    {
        var columns = new HashSet<string>(StringComparer.Ordinal);
        var writable = new HashSet<string>(StringComparer.Ordinal);
        var rules = new Dictionary<string, ImportRule>(StringComparer.Ordinal);
        using var command = new SqlCommand($"SELECT TOP (0) * FROM {destination}", connection);
        using var registration = DbCommandCancellation.Register(command, cancellation);
        // Waits when another connection locks the table.
        using var reader = OrCanceled(() => command.ExecuteReader(CommandBehavior.KeyInfo), cancellation);
        using var schema = reader.GetSchemaTable();
        for (int i = 0; i < reader.FieldCount; i++)
        {
            string name = reader.GetName(i), type = reader.GetDataTypeName(i);
            columns.Add(name);
            // The database generates these values.
            if (schema.Rows[i]["IsAutoIncrement"] is true || schema.Rows[i]["IsRowVersion"] is true) continue;
            writable.Add(name);
            int size = validateFieldLengths && type is "nvarchar" or "nchar" ? Convert.ToInt32(schema.Rows[i]["ColumnSize"]) : 0;
            var rule = new ImportRule(BlankImportValuesBecomeNull(type), size is > 0 and < int.MaxValue ? size : 0, ImportText.ConverterFor(type));
            if (rule != new ImportRule()) rules.Add(name, rule);
        }
        return (columns, writable, rules);
    }

    private static long InsertDefaults(SqlConnection connection, SqlTransaction transaction, string destination, IDataReader reader, CancellationToken cancellation)
    {
        using var insert = new SqlCommand($"INSERT INTO {destination} DEFAULT VALUES", connection, transaction);
        long count = 0;
        while (reader.Read()) { cancellation.ThrowIfCancellationRequested(); insert.ExecuteNonQuery(); count++; }
        return count;
    }

    // SqlBulkCopy cannot be stopped while it waits for the table. This takes the same lock before, without locking any row.
    private static void LockForWriting(SqlConnection connection, SqlTransaction transaction, string destination, int timeout, CancellationToken cancellation)
    {
        using var command = new SqlCommand($"SELECT 1 FROM {destination} WITH (UPDLOCK) WHERE @never = 1", connection, transaction) { CommandTimeout = timeout };
        command.Parameters.Add("@never", SqlDbType.Int).Value = 0;
        using var registration = DbCommandCancellation.Register(command, cancellation);
        OrCanceled(command.ExecuteNonQuery, cancellation);
    }

    private static T OrCanceled<T>(Func<T> run, CancellationToken cancellation)
    {
        try { return run(); }
        catch (SqlException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("Import canceled.", ex, cancellation); }
    }

    private static void Write(SqlBulkCopy bulkCopy, IDataReader rows, CancellationToken cancellation)
    {
        var provider = rows as DbDataReader;
        if (!cancellation.CanBeCanceled)
        {
            if (provider != null) bulkCopy.WriteToServer(provider); else bulkCopy.WriteToServer(rows);
            return;
        }
        try { (provider != null ? bulkCopy.WriteToServerAsync(provider, cancellation) : bulkCopy.WriteToServerAsync(new CancelableDataReader(rows, cancellation), cancellation)).GetAwaiter().GetResult(); }
        catch (Exception ex) when (cancellation.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException("Import canceled.", ex, cancellation);
        }
    }

    /// <summary>Tells which value the server or a rule refused. Null for other errors.</summary>
    private static RefusedOperationException? Explain(Exception ex, string tableName, ImportValueReader? values)
    {
        if (Cause<FieldValueException>(ex) is { } invalid && values?.WrongColumn != null)
            return new($"Import into {tableName} failed at data row {values.RowNumber} (header not counted), column {values.WrongColumn}: {invalid.Message}",
                $"导入 {tableName} 失败，出错位置：第 {values.RowNumber} 行数据（不含表头），{values.WrongColumn} 列。原因：{invalid.ChineseMessage}", ex);
        if (Cause<SqlException>(ex) is { Number: 547 } violated)
            return new($"Import into {tableName} failed and nothing was written. {violated.Message}",
                $"导入 {tableName} 失败，没有写入数据。{DatabaseMessages.Chinese(violated)}", ex);
        if (DatabaseMessages.WrongType(ex) is not { } wrong) return null;
        var (location, chineseLocation) = values == null ? ("", "") : ($"data row {values.RowNumber} (header not counted), ", $"第 {values.RowNumber} 行数据（不含表头），");
        // Text fits every text column unless it is too long.
        bool tooLong = wrong.Type.Contains("char", StringComparison.OrdinalIgnoreCase);
        return new($"Import into {tableName} failed at {location}column {wrong.Column}: \"{wrong.Value}\" is " + (tooLong ? "too long for the column." : $"not a valid {wrong.Type} value."),
            $"导入 {tableName} 失败，出错位置：{chineseLocation}{wrong.Column} 列。原因：“{wrong.Value}”" + (tooLong ? "太长，超过了此列的长度上限。" : $"不是有效的 {wrong.Type} 值。"), ex);

        static T? Cause<T>(Exception ex) where T : Exception => ex as T ?? ex.InnerException as T;
    }

    internal static bool BlankImportValuesBecomeNull(string type) => type.ToLowerInvariant() is
        "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or "smallmoney"
        or "float" or "real" or "bit" or "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "time"
        or "uniqueidentifier" or "binary" or "varbinary" or "image" || SqlServerValueReader.IsClrType(type);

    private static void AddColumnMappings(SqlBulkCopy bulkCopy, IDataReader reader, HashSet<string> writable)
    {
        for (int i = 0; i < reader.FieldCount; i++)
        {
            string name = reader.GetName(i);
            if (writable.Remove(name)) bulkCopy.ColumnMappings.Add(i, name);
        }
        if (bulkCopy.ColumnMappings.Count == 0)
            throw new RefusedOperationException("No matching columns were found in the destination table.", "文件中没有与目标表同名的字段。请检查文件首行的字段名和所选的目标表。");
    }
}
