// Not checked for null yet; the signatures are annotated.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using DBUtil;

namespace DataPieCore;

internal sealed class TableEditorPage(DataTable rows)
{
    public DataTable Rows { get; } = rows;
    public int Number { get; init; }
    public bool HasNext { get; init; }
    public long? ExactTotal { get; init; }
    public long? SchemaVersion { get; init; }
    public IReadOnlyList<string> StoredColumns { get; init; } = [];
    public IReadOnlyDictionary<DataRow, object> RowIds { get; init; } = ReadOnlyDictionary<DataRow, object>.Empty;
    public IReadOnlyDictionary<DataRow, Dictionary<string, object>> StoredValues { get; init; } = ReadOnlyDictionary<DataRow, Dictionary<string, object>>.Empty;
    public IReadOnlyDictionary<string, (string SqlType, bool ReadOnly, int Size)> Fields { get; init; } = ReadOnlyDictionary<string, (string, bool, int)>.Empty;
    public IReadOnlySet<string> Insertable { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> Defaults { get; init; } = new HashSet<string>(StringComparer.Ordinal);
}

/// <summary>Reads a page and the original values and metadata required to edit it.</summary>
internal sealed class TableEditorPageReader(string connectionString, string databaseType, string destination,
    string sourceTableName, IReadOnlySet<string> keys, string sqliteRowId)
{
    internal const string ClrType = "clr", WideDecimal = "wide decimal";
    private const int PageSize = TableEditorSession.PageSize;
    private readonly string rowIdAlias = "__editor_" + Guid.NewGuid().ToString("N");
    private bool wideDecimalsAsText;

    private string Quote(string name) => SqlQueryBuilder.QuoteIdentifier(name, databaseType);

    public TableEditorPage Read(int page, TableEditorPage current, SearchPredicate predicate, bool refreshCount,
        bool readExactCount, CancellationToken cancellation)
    {
        try
        {
            try { return ReadPage(page, current, predicate, refreshCount, readExactCount, cancellation); }
            catch (OverflowException) when (databaseType == DatabaseTypes.SqlServer && !wideDecimalsAsText)
            {
                // A table column holds one type, so decimals beyond System.Decimal are shown as read-only text.
                wideDecimalsAsText = true;
                return ReadPage(page, current, predicate, refreshCount, readExactCount, cancellation);
            }
        }
        catch (Exception ex) when (cancellation.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException("Loading canceled.", ex, cancellation);
        }
    }

    private sealed class PageFields
    {
        public readonly Dictionary<string, (string SqlType, bool ReadOnly, int Size)> Info = new();
        public readonly HashSet<string> Insertable = new(StringComparer.Ordinal);
    }

    private TableEditorPage ReadPage(int page, TableEditorPage current, SearchPredicate predicate, bool refreshCount,
        bool readExactCount, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        long offset = (long)page * PageSize;
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        access.conn.Open();
        using var command = access.conn.CreateCommand();
        command.CommandTimeout = 30;
        using var interrupter = new DbCommandCancellation.Interrupter(command, cancellation);
        bool sqlite = databaseType == DatabaseTypes.SQLite;
        long? schemaVersion = null;
        if (sqlite)
        {
            // This cookie changes on DDL, letting ordinary paging reuse metadata across connections.
            command.CommandText = "PRAGMA main.schema_version";
            schemaVersion = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        List<Column>? schemaColumns = null;
        List<Column> SchemaColumns() => schemaColumns ??= SQLiteDbAccess.ReadSchemaColumns(access.conn, sourceTableName);
        SearchConditions.Bind(command, predicate.Parameters);
        string filter = predicate.Sql.Length == 0 ? "" : " WHERE " + predicate.Sql;
        string order = sqliteRowId != null ? Quote(sqliteRowId) : keys.Count > 0 ? string.Join(",", keys.Select(Quote)) : "(SELECT NULL)";
        long? total = readExactCount ? TableEditorRowCount.Read(command, databaseType, destination, predicate.Sql) : null;

        bool backwards = false;
        if (!refreshCount && Math.Abs((long)page - current.Number) == 1
            && SeekFrom(command, current, previous: page < current.Number) is { } seek)
        {
            filter = (predicate.Sql.Length == 0 ? " WHERE " : " WHERE (" + predicate.Sql + ") AND ") + "(" + seek.Boundary + ")";
            order = seek.Order;
            backwards = page < current.Number;
            offset = 0;
        }

        var stored = !sqlite ? Array.Empty<string>() : schemaVersion == current.SchemaVersion ? current.StoredColumns : ReadStoredColumns(SchemaColumns());
        // Without its column type a value is returned as it is stored.
        string projection = string.Concat((sqliteRowId == null ? Array.Empty<string>() : new[] { $"{Quote(sqliteRowId)} AS {Quote(rowIdAlias)}," })
            .Concat(stored.Select((name, i) => $"+{Quote(name)} AS {Quote(StoredAlias(i))},"))) + "*";
        command.CommandText = sqlite
            ? $"SELECT {projection} FROM {destination}{filter} ORDER BY {order} LIMIT {PageSize + 1} OFFSET {offset}"
            : $"SELECT * FROM {destination}{filter} ORDER BY {order} OFFSET {offset} ROWS FETCH NEXT {PageSize + 1} ROWS ONLY";
        using var reader = SqlServerValueReader.Wrap(command.ExecuteReader(CommandBehavior.KeyInfo), wideDecimalsAsText: wideDecimalsAsText);
        var fields = sqlite && !refreshCount && schemaVersion == current.SchemaVersion && HasCurrentColumns(reader, current.Rows) ? null : ReadFields(reader);
        var rows = ReadRows(reader, fields == null ? current.Rows : null);
        try
        {
            reader.Close();
            var defaults = current.Defaults;
            if (sqlite && fields != null)
            {
                var updatedDefaults = new HashSet<string>(current.Defaults, StringComparer.Ordinal);
                ReadSQLiteColumns(SchemaColumns(), rows, fields, updatedDefaults);
                defaults = updatedDefaults;
            }

            cancellation.ThrowIfCancellationRequested();
            bool hasNext = rows.Rows.Count > PageSize;
            if (hasNext) rows.Rows.RemoveAt(PageSize);
            if (backwards) rows = Reversed(rows);
            var (rowIds, storedValues) = TakeOriginalValues(rows, stored);
            rows.AcceptChanges();
            cancellation.ThrowIfCancellationRequested();
            return new TableEditorPage(rows)
            {
                Number = page,
                HasNext = backwards || hasNext,
                ExactTotal = total,
                SchemaVersion = schemaVersion,
                StoredColumns = stored,
                RowIds = rowIds,
                StoredValues = storedValues,
                Fields = fields?.Info ?? current.Fields,
                Insertable = fields?.Insertable ?? current.Insertable,
                Defaults = defaults
            };
        }
        catch { rows.Dispose(); throw; }
    }

    /// <summary>
    /// For the page next to the current one: the condition and order that start at its first or last row, which is faster than
    /// skipping rows. Null when the key cannot be compared exactly. Binds the key values to the command.
    /// </summary>
    private (string Boundary, string Order)? SeekFrom(IDbCommand command, TableEditorPage current, bool previous)
    {
        var rows = current.Rows;
        if (rows.Rows.Count == 0) return null;
        bool sqlite = databaseType == DatabaseTypes.SQLite;
        var edge = rows.Rows[previous ? 0 : rows.Rows.Count - 1];
        var seekKeys = sqliteRowId != null ? new[] { sqliteRowId } : keys.ToArray();
        var boundaries = seekKeys.Select(key => sqliteRowId != null ? current.RowIds[edge]
            : rows.Columns.Contains(key) ? edge[key] : null).ToArray();
        // Temporal and floating-point keys keep OFFSET paging until their exact provider
        // parameter types/precision can be preserved. Never round a seek boundary.
        bool usable = seekKeys.Length > 0 && !seekKeys.Any(key => current.Fields.TryGetValue(key, out var field) && field.SqlType == WideDecimal)
            && boundaries.All(value => value is byte or short or int or long or decimal or string or Guid)
            && (sqliteRowId != null || seekKeys.All(key => !rows.Columns[key].AllowDBNull
                || (sqlite && keys.Count == 1 && current.Fields.TryGetValue(key, out var info) && info.SqlType == "integer")));
        if (!usable) return null;

        var parameters = boundaries.Select((value, i) => new SearchParameter("@pageBoundary" + i, value)).ToArray();
        SearchConditions.Bind(command, parameters);
        string comparison = previous ? " < " : " > ";
        string boundary;
        if (sqlite && seekKeys.Length > 1)
        {
            // SQLite can seek into a composite index using a row-value comparison.
            boundary = "(" + string.Join(",", seekKeys.Select(Quote)) + ")" + comparison
                + "(" + string.Join(",", parameters.Select(p => p.Name)) + ")";
        }
        else
        {
            // Lexicographic comparison in the same order as ORDER BY.
            var branches = seekKeys.Select((key, i) => "(" + string.Join(" AND ",
                seekKeys.Take(i).Select((earlier, j) => Quote(earlier) + " = " + parameters[j].Name)
                    .Append(Quote(key) + comparison + parameters[i].Name)) + ")");
            boundary = string.Join(" OR ", branches);
        }
        return (boundary, string.Join(",", seekKeys.Select(key => Quote(key) + (previous ? " DESC" : " ASC"))));
    }

    private bool HasCurrentColumns(IDataReader reader, DataTable currentRows)
    {
        int firstColumn = Enumerable.Range(0, reader.FieldCount).TakeWhile(i => IsHelper(reader.GetName(i))).Count();
        return reader.FieldCount == currentRows.Columns.Count + firstColumn
            && currentRows.Columns.Cast<DataColumn>().Select((column, i) => (column, Index: i + firstColumn))
                .All(item => item.column.ColumnName == reader.GetName(item.Index) && item.column.DataType == reader.GetFieldType(item.Index));
    }

    private PageFields ReadFields(IDataReader reader)
    {
        bool sqlite = databaseType == DatabaseTypes.SQLite;
        var fields = new PageFields();
        using var schema = reader.GetSchemaTable();
        for (int i = 0; i < reader.FieldCount; i++)
        {
            string name = reader.GetName(i);
            if (IsHelper(name)) continue;
            DataRow info = schema.Rows[i];
            bool Flag(string field) => schema.Columns.Contains(field) && info[field] is bool flag && flag;
            string type = sqlite ? reader.GetDataTypeName(i).ToLowerInvariant() : SqlServerValueReader.IsClrType(reader.GetDataTypeName(i)) ? ClrType
                : reader is SqlServerValueReader values && values.IsWideDecimal(i) ? WideDecimal : reader.GetDataTypeName(i).ToLowerInvariant();
            var fieldType = reader.GetFieldType(i);
            bool readOnly = Flag("IsReadOnly") || Flag("IsExpression") || Flag("IsAutoIncrement")
                || type is "timestamp" or "rowversion" or WideDecimal || !Comparable(fieldType) || fieldType == typeof(byte[]);
            if (!readOnly) fields.Insertable.Add(name);
            fields.Info.Add(name, (type, readOnly || keys.Contains(name), sqlite ? 0 : Convert.ToInt32(info["ColumnSize"])));
        }
        return fields;
    }

    private DataTable ReadRows(IDataReader reader, DataTable previousRows)
    {
        var next = new DataTable();
        try
        {
            if (databaseType != DatabaseTypes.SQLite) { next.Load(reader); return next; }
            // DataTable.Load imports provider constraints, including VARCHAR(n) lengths
            // and key comparisons that need not match SQLite's rules. Preserve every row.
            for (int i = 0; i < reader.FieldCount; i++)
            {
                string name = reader.GetName(i);
                next.Columns.Add(name, IsHelper(name) && name != rowIdAlias ? typeof(object) : reader.GetFieldType(i));
            }
            while (reader.Read())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                next.Rows.Add(values);
            }
            if (previousRows != null)
                foreach (DataColumn column in previousRows.Columns)
                    next.Columns[column.ColumnName].AllowDBNull = column.AllowDBNull;
            return next;
        }
        catch { next.Dispose(); throw; }
    }

    // SQLite's reader schema does not mark generated table columns read-only, and has no defaults or nullability.
    private void ReadSQLiteColumns(List<Column> columns, DataTable next, PageFields fields, HashSet<string> defaults)
    {
        foreach (var column in columns)
        {
            if (next.Columns.Contains(column.Name)) next.Columns[column.Name].AllowDBNull = column.IsNullable;
            if (string.IsNullOrEmpty(column.Default)) defaults.Remove(column.Name);
            else defaults.Add(column.Name);
            if (column.IsComputed && fields.Info.TryGetValue(column.Name, out var info)) fields.Info[column.Name] = info with { ReadOnly = true };
            if (column.IsComputed || column.IsIdentity) fields.Insertable.Remove(column.Name);
        }
    }

    private static DataTable Reversed(DataTable rows)
    {
        var ascending = rows.Clone();
        for (int i = rows.Rows.Count - 1; i >= 0; i--) ascending.ImportRow(rows.Rows[i]);
        rows.Dispose();
        return ascending;
    }

    private string StoredAlias(int index) => rowIdAlias + "_" + index;
    private bool IsHelper(string column) => column.StartsWith(rowIdAlias, StringComparison.Ordinal);

    // Text, whole numbers and binary data have one form only.
    private static IReadOnlyList<string> ReadStoredColumns(List<Column> columns)
        => columns.Where(column => new[] { "DATE", "TIME", "DEC", "NUM", "REAL", "FLOA", "DOUB", "MONEY", "CURR" }.Any(part => column.Type.Contains(part, StringComparison.OrdinalIgnoreCase)))
            .Select(column => column.Name).ToArray();

    // Keep SQLite row IDs and exact stored dates and numbers outside the visible columns.
    private (Dictionary<DataRow, object> RowIds, Dictionary<DataRow, Dictionary<string, object>> StoredValues)
        TakeOriginalValues(DataTable rows, IReadOnlyList<string> stored)
    {
        var rowIds = new Dictionary<DataRow, object>();
        var storedValues = new Dictionary<DataRow, Dictionary<string, object>>();
        if (stored.Count > 0)
        {
            foreach (DataRow row in rows.Rows)
                storedValues.Add(row, stored.Select((name, i) => (name, Value: row[StoredAlias(i)]))
                    .ToDictionary(item => item.name, item => item.Value));
            for (int i = 0; i < stored.Count; i++) rows.Columns.Remove(StoredAlias(i));
        }
        if (sqliteRowId != null)
        {
            foreach (DataRow row in rows.Rows) rowIds.Add(row, row[rowIdAlias]);
            rows.PrimaryKey = Array.Empty<DataColumn>();
            rows.Constraints.Clear();
            rows.Columns.Remove(rowIdAlias);
        }
        return (rowIds, storedValues);
    }

    internal static bool Comparable(Type type) => type == typeof(string) || type == typeof(byte[]) || type == typeof(Guid)
        || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
        || type == typeof(bool) || type == typeof(byte) || type == typeof(short) || type == typeof(int) || type == typeof(long)
        || type == typeof(float) || type == typeof(double) || type == typeof(decimal);
}
