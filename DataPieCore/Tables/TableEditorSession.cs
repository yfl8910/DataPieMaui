using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DBUtil;

namespace DataPieCore;

// One editor is permanently bound to its original database and qualified table.
public sealed class TableEditorSession : IDisposable
{
    private bool deferCount;
    private bool countOnDemand;
    private readonly object countGate = new();
    private SearchPredicate countPredicate;
    private System.Threading.CancellationTokenSource countCancellation;
    private int countVersion;
    private bool disposed;
    public bool CountPending { get; private set; }
    public bool CountKnown { get; private set; }
    public string CountError { get; private set; }
    public event Action CountChanged;
    public Task CountTask { get; private set; } = Task.CompletedTask;
    private readonly string connectionString, databaseType, destination;
    private readonly HashSet<string> keys;
    private string sqliteRowId;
    private long? sqliteSchemaVersion;
    private readonly string rowIdAlias = "__editor_" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<DataRow, object> rowIds = new();
    // SQLite keeps dates and decimals in several forms that read as the same value. The stored form finds the record again.
    private IReadOnlyList<string> storedColumns = Array.Empty<string>();
    private readonly Dictionary<DataRow, Dictionary<string, object>> storedValues = new();
    private readonly Dictionary<string, (string SqlType, bool ReadOnly, int Size)> metadata = new();
    private readonly HashSet<string> insertable = new(StringComparer.Ordinal);
    private readonly HashSet<string> defaults;
    public string TableName { get; }
    private readonly string sourceTableName;
    private readonly string sourceSchema;
    public bool MatchesSource(string connection, string provider, string schema, string name)
        => connectionString == connection && databaseType == provider && sourceTableName == name
            && (provider == DatabaseTypes.SQLite || sourceSchema == schema);
    public bool MatchesSource(TableEditorSession other)
        => MatchesSource(other.connectionString, other.databaseType, other.sourceSchema, other.sourceTableName);
    // Keep imports bound to the editor's original database and qualified table.
    public void Import(Action<DBUtil.IDbAccess, string, string> importer)
    {
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        importer(access, databaseType == DatabaseTypes.SqlServer ? destination : sourceTableName, sourceTableName);
    }
    public const int PageSize = 100;
    public bool IsSqlServer => databaseType == DatabaseTypes.SqlServer;
    public DataTable Data { get; private set; } = new();
    public int Page { get; private set; }
    public bool HasNext { get; private set; }
    public long TotalRows { get; private set; }
    public string? SearchColumn { get; private set; }
    public IReadOnlyList<SearchCondition> Conditions { get; private set; } = Array.Empty<SearchCondition>();
    public AnalysisFilterConfig AdvancedFilters { get; private set; }
    public bool IsSearchable(string column) => Data.Columns.Contains(column)
        && Comparable(Data.Columns[column].DataType) && Data.Columns[column].DataType != typeof(byte[])
        && (!metadata.TryGetValue(column, out var field) || !Unsupported(field.SqlType));
    public IReadOnlyList<AnalysisFilterField> FilterFields => Data.Columns.Cast<DataColumn>().Where(c => IsSearchable(c.ColumnName))
        .Select(c => new AnalysisFilterField(c.ColumnName, FilterKind(c.DataType))).ToArray();
    public static string FilterKind(Type type) => type == typeof(DateTime) || type == typeof(DateTimeOffset) ? "Date" : type == typeof(bool) ? "Boolean" : type == typeof(Guid) ? "Guid" : type == typeof(TimeSpan) ? "Time" : type == typeof(string) ? "Text" : "Number";
    public bool HasDraft { get; set; }
    public bool IsBusy { get; set; }
    public bool ConnectionReadOnly { get; }
    public bool CanEdit => !ConnectionReadOnly && (sqliteRowId != null || Data.Columns.Cast<DataColumn>().Any(CanCompare));
    public bool CanInsert => !ConnectionReadOnly && Data.Columns.Count > 0;
    public string ReadOnlyReason => ConnectionReadOnly ? "This connection is read-only." : "No supported columns are available to identify this record safely.";
    public string ChineseReadOnlyReason => ConnectionReadOnly ? "此连接为只读。" : "没有可用于安全标识记录的受支持字段。";
    public string IdentityNotice => sqliteRowId != null ? "Records are located using SQLite rowid and original values."
        : keys.Count > 0 ? "Records are located using their key and original values."
        : "No unique key: original comparable values identify each record. Changes matching zero or multiple rows are rolled back.";
    private const string ClrType = "clr", WideDecimal = "wide decimal";
    private static bool Unsupported(string sqlType) => sqlType is "xml" or "sql_variant" or ClrType or WideDecimal;
    private bool CanCompare(DataColumn column) => Comparable(column.DataType)
        && (!metadata.TryGetValue(column.ColumnName, out var info) || !Unsupported(info.SqlType));
    private string Quote(string name) => SqlQueryBuilder.QuoteIdentifier(name, databaseType);
    private TableEditorSession(string connectionString, string databaseType, TableStruct table)
    {
        this.connectionString = connectionString;
        ConnectionReadOnly = ConnectionAccess.IsReadOnly(connectionString, databaseType);
        sourceTableName = table.Name;
        sourceSchema = table.TableSchemaName;
        this.databaseType = databaseType;
        keys = table.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        defaults = table.Columns.Where(c => !string.IsNullOrEmpty(c.Default)).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        TableName = databaseType == DatabaseTypes.SqlServer ? table.TableSchemaName + "." + table.Name : table.Name;
        destination = databaseType == DatabaseTypes.SqlServer ? Quote(table.TableSchemaName) + "." + Quote(table.Name) : Quote(table.Name);
    }

    public static TableEditorSession Open(string connectionString, string databaseType, string schema, string name,
        bool deferCount = false, bool countOnDemand = false)
    {
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        var table = (access is SqlServerDbAccess sqlServer ? sqlServer.ReadTable(schema, name) : ((SQLiteDbAccess)access).ReadTable(name))
            ?? throw new RefusedOperationException("The selected table is no longer available. Refresh the table list.", "所选的表已不存在，请刷新表列表。");
        var editor = new TableEditorSession(connectionString, databaseType, table);
        editor.deferCount = deferCount || countOnDemand;
        editor.countOnDemand = countOnDemand;
        editor.FindLocator(table);
        editor.LoadPage(0);
        return editor;
    }

    private void FindLocator(TableStruct table)
    {
        if (keys.Count > 0) return;
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        access.conn.Open();
        using var command = access.conn.CreateCommand();
        if (databaseType == DatabaseTypes.SQLite)
        {
            var names = table.Columns.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string candidate = new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(n => !names.Contains(n));
            if (candidate == null) return;
            command.CommandText = $"SELECT {Quote(candidate)} FROM {destination} LIMIT 0";
            try { using var reader = command.ExecuteReader(); sqliteRowId = candidate; }
            catch (System.Data.Common.DbException) { /* WITHOUT ROWID tables use their declared key/original values. */ }
        }
        else if (databaseType == DatabaseTypes.SqlServer)
        {
            command.CommandText = """
                SELECT i.index_id,c.name FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
                JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                WHERE i.object_id=OBJECT_ID(@table) AND i.is_unique=1 AND i.has_filter=0
                  AND i.is_disabled=0 AND i.is_hypothetical=0 AND ic.key_ordinal>0
                  AND NOT EXISTS(SELECT 1 FROM sys.index_columns k JOIN sys.columns n ON n.object_id=k.object_id AND n.column_id=k.column_id
                      WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal>0 AND n.is_nullable=1)
                ORDER BY i.index_id,ic.key_ordinal
                """;
            var parameter = command.CreateParameter(); parameter.ParameterName = "@table"; parameter.Value = destination; command.Parameters.Add(parameter);
            using var reader = command.ExecuteReader();
            int? first = null;
            while (reader.Read())
            {
                int index = reader.GetInt32(0); first ??= index;
                if (index != first) break;
                keys.Add(reader.GetString(1));
            }
        }
    }

    // When loading is canceled, the current rows and search stay as they are.
    public void LoadPage(int page, System.Threading.CancellationToken cancellation = default)
        => LoadPage(page, Conditions, AdvancedFilters, cancellation: cancellation);

    public void NavigateToPage(int page, System.Threading.CancellationToken cancellation = default)
        => LoadPage(page, Conditions, AdvancedFilters, refreshCount: false, cancellation);

    public void Search(IReadOnlyList<SearchCondition> conditions, System.Threading.CancellationToken cancellation = default)
        => LoadPage(0, conditions.Where(c => !string.IsNullOrEmpty(c.Text)).ToArray(), null, cancellation: cancellation);
    public void SearchAdvanced(AnalysisFilterConfig config, System.Threading.CancellationToken cancellation = default)
        => LoadPage(0, Array.Empty<SearchCondition>(), AnalysisFilters.Snapshot(config), cancellation: cancellation);
    public void ValidateAdvanced(AnalysisFilterConfig config) => BuildPredicate(Array.Empty<SearchCondition>(), config);

    private SearchColumn ResolveSearchColumn(string name)
    {
        if (string.IsNullOrEmpty(name) || !IsSearchable(name)) throw new InvalidInputException("Select a searchable column: " + name, "此字段不能搜索：" + name);
        string expression = databaseType == DatabaseTypes.SqlServer && metadata.TryGetValue(name, out var field) && field.SqlType is "text" or "ntext"
            ? "CONVERT(nvarchar(max)," + Quote(name) + ")" : Quote(name);
        bool time = databaseType == DatabaseTypes.SQLite && Data.Columns[name].DataType == typeof(string)
            && metadata.TryGetValue(name, out var stored) && SQLiteDbAccess.DateColumn(stored.SqlType) == true;
        return new SearchColumn(name, Data.Columns[name].DataType, expression, TimeText: time);
    }
    private SearchPredicate BuildPredicate(IReadOnlyList<SearchCondition> conditions, AnalysisFilterConfig config)
    {
        if (config == null) return SearchConditions.BuildAnd(conditions, databaseType, ResolveSearchColumn);
        var text = Data.Columns.Cast<DataColumn>().Where(c => c.DataType == typeof(string) && IsSearchable(c.ColumnName)).Select(c => ResolveSearchColumn(c.ColumnName)).ToArray();
        return AnalysisFilters.Build(config, databaseType, ResolveSearchColumn, text);
    }

    // Export every row matching the applied search, independently of the current page.
    public void ExportExcel(string path, bool formatted = false, System.Threading.CancellationToken cancellation = default)
    {
        var predicate = BuildPredicate(Conditions, AdvancedFilters);
        path = System.IO.Path.GetFullPath(path);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".xlsx";
        try
        {
            using (var access = DbAccessFactory.Create(connectionString, databaseType))
            {
                access.conn.Open();
                using var command = access.conn.CreateCommand();
                command.CommandTimeout = 300;
                SearchConditions.Bind(command, predicate.Parameters);
                string filter = predicate.Sql.Length == 0 ? "" : " WHERE " + predicate.Sql;
                string order = keys.Count > 0 ? " ORDER BY " + string.Join(",", keys.Select(Quote)) : "";
                command.CommandText = $"SELECT * FROM {destination}{filter}{order}";
                using var registration = DbCommandCancellation.Register(command, cancellation);
                try
                {
                    using var reader = SqlServerValueReader.Wrap(command.ExecuteReader());
                    ExcelIO.Save(temporary, new CancelableDataReader(reader, cancellation), "Data", formatted);
                }
                catch (Exception ex) when (cancellation.IsCancellationRequested && ex is not OperationCanceledException)
                {
                    throw new OperationCanceledException("Export canceled.", ex, cancellation);
                }
            }
            System.IO.File.Move(temporary, path, true);
        }
        finally { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); }
    }

    private void LoadPage(int page, IReadOnlyList<SearchCondition> conditions, AnalysisFilterConfig advanced, bool refreshCount = true,
        System.Threading.CancellationToken cancellation = default)
    {
        try
        {
            try { ReadPage(page, conditions, advanced, refreshCount, cancellation); }
            catch (OverflowException) when (databaseType == DatabaseTypes.SqlServer && !wideDecimalsAsText)
            {
                // A table column holds one type, so decimals beyond System.Decimal are shown as read-only text.
                wideDecimalsAsText = true;
                ReadPage(page, conditions, advanced, refreshCount, cancellation);
            }
        }
        catch (Exception ex) when (cancellation.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException("Loading canceled.", ex, cancellation);
        }
    }

    private bool wideDecimalsAsText;

    /// <summary>The fields of a page that is being read. They replace the current ones when the page is complete.</summary>
    private sealed class PageFields
    {
        public readonly Dictionary<string, (string SqlType, bool ReadOnly, int Size)> Info = new();
        public readonly HashSet<string> Insertable = new(StringComparer.Ordinal);
    }

    private void ReadPage(int page, IReadOnlyList<SearchCondition> conditions, AnalysisFilterConfig advanced, bool refreshCount,
        System.Threading.CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (page < 0) throw new ArgumentOutOfRangeException(nameof(page));
        long offset = checked((long)page * PageSize);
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
        var predicate = BuildPredicate(conditions, advanced);
        SearchConditions.Bind(command, predicate.Parameters);
        string filter = predicate.Sql.Length == 0 ? "" : " WHERE " + predicate.Sql;
        string order = sqliteRowId != null ? Quote(sqliteRowId) : keys.Count > 0 ? string.Join(",", keys.Select(Quote)) : "(SELECT NULL)";
        long totalRows = TotalRows;
        if (refreshCount && !deferCount)
        {
            command.CommandText = $"SELECT {(sqlite ? "COUNT(*)" : "COUNT_BIG(*)")} FROM {destination}{filter}";
            totalRows = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        bool backwards = false;
        if (!refreshCount && Math.Abs((long)page - Page) == 1 && SeekFrom(command, previous: page < Page) is { } seek)
        {
            filter = (predicate.Sql.Length == 0 ? " WHERE " : " WHERE (" + predicate.Sql + ") AND ") + "(" + seek.Boundary + ")";
            order = seek.Order;
            backwards = page < Page;
            offset = 0;
        }
        var stored = !sqlite ? Array.Empty<string>() : schemaVersion == sqliteSchemaVersion ? storedColumns : ReadStoredColumns(access.conn);
        // Without its column type a value is returned as it is stored.
        string projection = string.Concat((sqliteRowId == null ? Array.Empty<string>() : new[] { $"{Quote(sqliteRowId)} AS {Quote(rowIdAlias)}," })
            .Concat(stored.Select((name, i) => $"+{Quote(name)} AS {Quote(StoredAlias(i))},"))) + "*";
        command.CommandText = sqlite
            ? $"SELECT {projection} FROM {destination}{filter} ORDER BY {order} LIMIT {PageSize + 1} OFFSET {offset}"
            : $"SELECT * FROM {destination}{filter} ORDER BY {order} OFFSET {offset} ROWS FETCH NEXT {PageSize + 1} ROWS ONLY";
        using var reader = SqlServerValueReader.Wrap(command.ExecuteReader(CommandBehavior.KeyInfo), wideDecimalsAsText: wideDecimalsAsText);
        // Null keeps the fields of the current page.
        var fields = sqlite && !refreshCount && schemaVersion == sqliteSchemaVersion && HasCurrentColumns(reader) ? null : ReadFields(reader);
        var next = ReadRows(reader, keepNullable: fields == null);
        reader.Close();
        if (sqlite && fields != null) ReadSQLiteColumns(access.conn, next, fields);
        // From here on the new page replaces the current one.
        cancellation.ThrowIfCancellationRequested();

        bool hasNext = next.Rows.Count > PageSize;
        if (hasNext) next.Rows.RemoveAt(PageSize);
        if (backwards)
        {
            next = Reversed(next);
            hasNext = true;
        }
        ShowRows(next, stored);
        if (fields != null)
        {
            metadata.Clear(); foreach (var entry in fields.Info) metadata.Add(entry.Key, entry.Value);
            insertable.Clear(); insertable.UnionWith(fields.Insertable);
        }
        sqliteSchemaVersion = schemaVersion;
        Page = page; HasNext = hasNext;
        if (!deferCount) TotalRows = totalRows;
        Conditions = conditions.ToArray();
        AdvancedFilters = AnalysisFilters.Snapshot(advanced);
        SearchColumn = Conditions.FirstOrDefault()?.Column;
        if (refreshCount)
        {
            if (deferCount) ResetCount(predicate, page == 0 && !hasNext ? next.Rows.Count : null);
            else CountKnown = true;
        }
    }

    /// <summary>
    /// For the page next to the current one: the condition and order that start at its first or last row, which is faster than
    /// skipping rows. Null when the key cannot be compared exactly. Binds the key values to the command.
    /// </summary>
    private (string Boundary, string Order)? SeekFrom(IDbCommand command, bool previous)
    {
        if (Data.Rows.Count == 0) return null;
        bool sqlite = databaseType == DatabaseTypes.SQLite;
        var edge = Data.Rows[previous ? 0 : Data.Rows.Count - 1];
        var seekKeys = sqliteRowId != null ? new[] { sqliteRowId } : keys.ToArray();
        var boundaries = seekKeys.Select(key => sqliteRowId != null ? rowIds[edge]
            : Data.Columns.Contains(key) ? edge[key] : null).ToArray();
        // Temporal and floating-point keys keep OFFSET paging until their exact provider
        // parameter types/precision can be preserved. Never round a seek boundary.
        bool usable = seekKeys.Length > 0 && !seekKeys.Any(key => metadata.TryGetValue(key, out var field) && field.SqlType == WideDecimal)
            && boundaries.All(value => value is byte or short or int or long or decimal or string or Guid)
            && (sqliteRowId != null || seekKeys.All(key => !Data.Columns[key].AllowDBNull
                || (sqlite && keys.Count == 1 && metadata.TryGetValue(key, out var info) && info.SqlType == "integer")));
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

    private bool HasCurrentColumns(IDataReader reader)
    {
        int firstColumn = Enumerable.Range(0, reader.FieldCount).TakeWhile(i => IsHelper(reader.GetName(i))).Count();
        return reader.FieldCount == Data.Columns.Count + firstColumn
            && Data.Columns.Cast<DataColumn>().Select((column, i) => (column, Index: i + firstColumn))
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

    private DataTable ReadRows(IDataReader reader, bool keepNullable)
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
            if (keepNullable)
                foreach (DataColumn column in Data.Columns)
                    next.Columns[column.ColumnName].AllowDBNull = column.AllowDBNull;
            return next;
        }
        catch { next.Dispose(); throw; }
    }

    // SQLite's reader schema does not mark generated table columns read-only, and has no defaults or nullability.
    private void ReadSQLiteColumns(IDbConnection connection, DataTable next, PageFields fields)
    {
        using var columns = connection.CreateCommand();
        columns.CommandText = "PRAGMA table_xinfo(" + destination + ")";
        using var columnReader = columns.ExecuteReader();
        var sqliteKeys = new List<(string Name, string Type)>();
        while (columnReader.Read())
        {
            string name = columnReader.GetString(1);
            if (next.Columns.Contains(name)) next.Columns[name].AllowDBNull = Convert.ToInt32(columnReader.GetValue(3)) == 0;
            if (!columnReader.IsDBNull(4)) defaults.Add(name);
            else defaults.Remove(name);
            if (Convert.ToInt32(columnReader.GetValue(5)) > 0) sqliteKeys.Add((name, columnReader.GetString(2)));
            if (Convert.ToInt32(columnReader.GetValue(6)) != 0 && fields.Info.TryGetValue(name, out var info))
            {
                fields.Info[name] = info with { ReadOnly = true };
                fields.Insertable.Remove(name);
            }
        }
        columnReader.Close();
        // INTEGER PRIMARY KEY aliases rowid only when no separate PK index exists.
        if (sqliteKeys.Count != 1 || !sqliteKeys[0].Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase)) return;
        using var indexes = connection.CreateCommand();
        indexes.CommandText = "PRAGMA index_list(" + destination + ")";
        using var indexReader = indexes.ExecuteReader();
        while (indexReader.Read())
            if (indexReader.GetString(3) == "pk") return;
        fields.Insertable.Remove(sqliteKeys[0].Name);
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
    private IReadOnlyList<string> ReadStoredColumns(IDbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_xinfo(" + destination + ")";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            string type = Convert.ToString(reader.GetValue(2)) ?? "";
            bool hidden = Convert.ToInt32(reader.GetValue(6)) == 1;
            if (!hidden && new[] { "DATE", "TIME", "DEC", "NUM", "REAL", "FLOA", "DOUB", "MONEY", "CURR" }.Any(part => type.Contains(part, StringComparison.OrdinalIgnoreCase)))
                names.Add(reader.GetString(1));
        }
        return names;
    }

    // Keeps the rowids and stored values aside and shows the rows.
    private void ShowRows(DataTable next, IReadOnlyList<string> stored)
    {
        rowIds.Clear();
        storedValues.Clear();
        storedColumns = stored;
        if (stored.Count > 0)
        {
            foreach (DataRow row in next.Rows)
                storedValues.Add(row, stored.Select((name, i) => (name, Value: row[StoredAlias(i)])).ToDictionary(item => item.name, item => item.Value));
            for (int i = 0; i < stored.Count; i++) next.Columns.Remove(StoredAlias(i));
        }
        if (sqliteRowId != null)
        {
            foreach (DataRow row in next.Rows) rowIds.Add(row, row[rowIdAlias]);
            next.PrimaryKey = Array.Empty<DataColumn>();
            next.Constraints.Clear();
            next.Columns.Remove(rowIdAlias);
        }
        next.AcceptChanges();
        Data.Dispose(); Data = next;
    }

    private void ResetCount(SearchPredicate predicate, int? firstPageTotal)
    {
        lock (countGate)
        {
            if (disposed) return;
            if (!countOnDemand)
            {
                StartCount(predicate.Sql, predicate.Parameters);
                return;
            }
            countVersion++;
            countCancellation?.Cancel();
            countCancellation = null;
            countPredicate = predicate;
            CountTask = Task.CompletedTask;
            CountPending = false;
            CountKnown = firstPageTotal.HasValue;
            CountError = null;
            TotalRows = firstPageTotal.GetValueOrDefault();
        }
    }

    public Task RequestCountAsync()
    {
        lock (countGate)
        {
            if (!disposed && countOnDemand && !CountKnown && !CountPending && countPredicate != null)
                StartCount(countPredicate.Sql, countPredicate.Parameters);
            return CountTask;
        }
    }

    // Called with countGate held so a request always uses the current filter.
    private void StartCount(string predicate, IReadOnlyList<SearchParameter> parameters)
    {
        countCancellation?.Cancel();
        var cancellation = new System.Threading.CancellationTokenSource();
        countCancellation = cancellation;
        int version = ++countVersion;
        CountKnown = false; CountPending = true; CountError = null;
        CountTask = Task.Run(() =>
        {
            long? total = null; string error = null;
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                using var access = DbAccessFactory.Create(connectionString, databaseType);
                access.conn.Open();
                using var command = access.conn.CreateCommand();
                command.CommandTimeout = 30;
                command.CommandText = $"SELECT {(databaseType == DatabaseTypes.SqlServer ? "COUNT_BIG(*)" : "COUNT(*)")} FROM {destination}"
                    + (predicate.Length == 0 ? "" : " WHERE " + predicate);
                SearchConditions.Bind(command, parameters);
                using var registration = DbCommandCancellation.Register(command, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                total = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            catch (Exception ex) { if (!cancellation.IsCancellationRequested) error = ex.Message; }
            finally
            {
                bool publish;
                lock (countGate)
                {
                    publish = !disposed && version == countVersion && !cancellation.IsCancellationRequested;
                    if (publish)
                    {
                        CountPending = false; CountKnown = total.HasValue; CountError = error;
                        if (total.HasValue) TotalRows = total.Value;
                        countCancellation = null;
                    }
                }
                cancellation.Dispose();
                if (publish) CountChanged?.Invoke();
            }
        });
    }

    public void Dispose()
    {
        lock (countGate)
        {
            disposed = true; countVersion++;
            countCancellation?.Cancel(); countCancellation = null;
        }
        Data.Dispose();
    }

    public bool IsEditable(string column) => CanEdit && metadata.TryGetValue(column, out var info) && !info.ReadOnly;
    public bool IsPrimaryKey(string column) => keys.Contains(column);
    public bool IsInsertable(string column) => CanInsert && insertable.Contains(column);
    public bool HasDefault(string column) => defaults.Contains(column);
    public bool IsRequiredForInsert(string column) => IsInsertable(column) && !HasDefault(column)
        && (!Data.Columns[column].AllowDBNull || keys.Contains(column));
    public object Parse(string column, string text, bool isNull, bool forInsert = false)
    {
        if (!(forInsert ? IsInsertable(column) : IsEditable(column))) throw new RefusedOperationException($"Column {column} is read-only.", $"{column} 列为只读。");
        var dataColumn = Data.Columns[column];
        if (isNull)
        {
            if (!dataColumn.AllowDBNull) throw new RefusedOperationException($"{column} cannot be NULL.", $"{column} 不能为空。");
            return DBNull.Value;
        }
        var type = dataColumn.DataType;
        if (type == typeof(string))
        {
            // Encrypted files return dates as text. A date that cannot be read later is refused like in other files.
            if (databaseType == DatabaseTypes.SQLite && SQLiteDbAccess.DateColumn(metadata[column].SqlType) != null)
            {
                if (string.IsNullOrWhiteSpace(text) && dataColumn.AllowDBNull) return DBNull.Value;
                try { return SQLiteDbAccess.ReadableDate(text, metadata[column].SqlType); }
                catch (FieldValueException ex) { throw new FieldValueException($"{column}: {ex.Message}", $"{column}：{ex.ChineseMessage}", ex); }
            }
            int max = metadata[column].Size;
            if (max > 0 && text.Length > max) throw new RefusedOperationException($"{column}: length {text.Length} exceeds {max}.", $"{column}：长度为 {text.Length}，超过上限 {max}。");
            return text;
        }
        try { return SearchConditions.ParseValue(text, type); }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new FieldValueException($"{column}: \"{text}\" is not a valid value. {Expected(type, false)}", $"{column}：“{text}”不是有效的值。{Expected(type, true)}", ex);
        }
    }

    private static string Expected(Type type, bool chinese) => type == typeof(DateTime) || type == typeof(DateTimeOffset)
        ? chinese ? "请输入日期，例如 2026-01-31 或 2026-01-31 08:30。" : "Enter a date such as 2026-01-31 or 2026-01-31 08:30."
        : type == typeof(TimeSpan) ? chinese ? "请输入时间，例如 08:30:00。" : "Enter a time such as 08:30:00."
        : type == typeof(bool) ? chinese ? "请输入 True 或 False。" : "Enter True or False."
        : type == typeof(Guid) ? chinese ? "请输入完整的 GUID。" : "Enter a complete GUID."
        : chinese ? "请输入允许范围内的数字。" : "Enter a number in the allowed range.";

    public void Save(DataRow original, IReadOnlyDictionary<string, object> changes)
    {
        EnsureRow(original);
        if (changes.Count == 0) return;
        foreach (var column in changes.Keys)
            if (!IsEditable(column)) throw new RefusedOperationException($"Column {column} is read-only.", $"{column} 列为只读。");
        Write(new[] { original }, changes);
    }
    public void Insert(IReadOnlyDictionary<string, object> values)
    {
        if (!CanInsert) throw new RefusedOperationException(ReadOnlyReason, ChineseReadOnlyReason);
        foreach (var column in values.Keys)
            if (!IsInsertable(column)) throw new RefusedOperationException($"Column {column} is generated or read-only.", $"{column} 列为只读或由数据库自动生成。");
        foreach (DataColumn column in Data.Columns)
            if (IsRequiredForInsert(column.ColumnName) && (!values.TryGetValue(column.ColumnName, out var value) || value is null or DBNull))
                throw new RefusedOperationException($"{column.ColumnName} is required.", $"请填写 {column.ColumnName}。");
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        access.conn.Open();
        if (databaseType == DatabaseTypes.SQLite)
        {
            using var enable = access.conn.CreateCommand(); enable.CommandText = "PRAGMA foreign_keys=ON"; enable.ExecuteNonQuery();
        }
        using var transaction = access.conn.BeginTransaction();
        var textColumns = TextColumns(access.conn, transaction);
        using var command = access.conn.CreateCommand(); command.Transaction = transaction; command.CommandTimeout = 30;
        foreach (var value in values)
        {
            var parameter = command.CreateParameter(); parameter.ParameterName = "@p" + command.Parameters.Count; parameter.Value = StoredForm(command, value.Key, value.Value ?? DBNull.Value, null, textColumns);
            if (parameter is SqlParameter sql && Enum.TryParse<SqlDbType>(metadata[value.Key].SqlType, true, out var type)) sql.SqlDbType = type;
            command.Parameters.Add(parameter);
        }
        command.CommandText = values.Count == 0 ? $"INSERT INTO {destination} DEFAULT VALUES"
            : $"INSERT INTO {destination} ({string.Join(",", values.Keys.Select(Quote))}) VALUES ({string.Join(",", Enumerable.Range(0, values.Count).Select(i => "@p" + i))})";
        if (command.ExecuteNonQuery() != 1) throw new RefusedOperationException("The inserted record could not be verified. No changes were committed.", "无法核对新增的记录，未提交任何更改。");
        transaction.Commit();
    }
    public void Delete(IReadOnlyList<DataRow> originals)
    {
        if (originals.Count == 0) return;
        foreach (var row in originals) EnsureRow(row);
        if (originals.Distinct().Count() != originals.Count) throw new ArgumentException("Duplicate rows.");
        Write(originals, null);
    }
    private void EnsureRow(DataRow row)
    {
        if (!CanEdit || !ReferenceEquals(row.Table, Data) || row.RowState != DataRowState.Unchanged)
            throw new RefusedOperationException("Reload the table before editing this record.", "请先刷新表，再编辑这条记录。");
    }
    private Dictionary<string, string> TextColumns(IDbConnection connection, IDbTransaction transaction)
        => databaseType == DatabaseTypes.SQLite ? SQLiteTextColumns.Read((DbConnection)connection, (DbTransaction)transaction, destination) : [];

    // A SQLite date gets the form of the value before it, or of the other dates of the column, so that it equals them.
    private object StoredForm(IDbCommand command, string column, object value, object before, Dictionary<string, string> textColumns)
    {
        if (textColumns.TryGetValue(column, out var type))
        {
            try { return SQLiteTextColumns.Fit(value, type); }
            catch (RefusedOperationException ex) { throw new RefusedOperationException($"{column}: {ex.Message}", $"{column}：{ex.ChineseMessage}", ex); }
        }
        if (databaseType != DatabaseTypes.SQLite || SQLiteDbAccess.DateColumn(metadata[column].SqlType) != false || SQLiteDays.AsDay(value) == null) return value;
        return SQLiteDays.Fit(value, before is string text && SQLiteDays.AsDay(text) != null ? text.Length > 10
            : SQLiteDays.HaveTime((DbConnection)command.Connection, (DbTransaction)command.Transaction, destination, Quote(column), metadata[column].SqlType));
    }

    private void Write(IReadOnlyList<DataRow> originals, IReadOnlyDictionary<string, object> changes)
    {
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        access.conn.Open();
        // SQLite's default connection may leave FK enforcement disabled.
        if (databaseType == DatabaseTypes.SQLite)
        {
            using var enable = access.conn.CreateCommand();
            enable.CommandText = "PRAGMA foreign_keys=ON"; enable.ExecuteNonQuery();
        }
        using var transaction = access.conn.BeginTransaction(IsolationLevel.Serializable);
        var textColumns = TextColumns(access.conn, transaction);
        foreach (var original in originals)
        {
            using var command = access.conn.CreateCommand(); command.Transaction = transaction; command.CommandTimeout = 30;
            string Parameter(string column, object value)
            {
                string name = "@p" + command.Parameters.Count;
                var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value ?? DBNull.Value;
                if (parameter is SqlParameter sql && Enum.TryParse<SqlDbType>(metadata[column].SqlType, true, out var type))
                    sql.SqlDbType = type switch { SqlDbType.Text => SqlDbType.VarChar, SqlDbType.NText => SqlDbType.NVarChar, SqlDbType.Image => SqlDbType.VarBinary, _ => type };
                command.Parameters.Add(parameter); return name;
            }
            var stored = storedValues.GetValueOrDefault(original);
            string assignments = changes == null ? "" : string.Join(",", changes.Select(c => Quote(c.Key) + "=" + Parameter(c.Key, StoredForm(command, c.Key, c.Value, stored?.GetValueOrDefault(c.Key), textColumns))));
            // Compare the entire original row, including rowversion. Any conflict rolls back the batch.
            string predicate = string.Join(" AND ", Data.Columns.Cast<DataColumn>().Where(CanCompare).Select(c =>
            {
                if (stored != null && stored.TryGetValue(c.ColumnName, out var exact))
                    return Quote(c.ColumnName) + (exact is DBNull ? " IS NULL" : (exact is string ? " COLLATE BINARY=" : "=") + Parameter(c.ColumnName, exact));
                if (original.IsNull(c)) return Quote(c.ColumnName) + " IS NULL";
                string value = Parameter(c.ColumnName, original[c]);
                // SQL Server cannot compare the old text, ntext and image types directly.
                string legacy = databaseType != DatabaseTypes.SqlServer ? null : metadata[c.ColumnName].SqlType switch
                    { "text" => "varchar(max)", "ntext" => "nvarchar(max)", "image" => "varbinary(max)", _ => null };
                string field = legacy == null ? Quote(c.ColumnName) : $"CONVERT({legacy},{Quote(c.ColumnName)})";
                if (c.DataType == typeof(string))
                    return databaseType == DatabaseTypes.SqlServer
                        ? $"CONVERT(varbinary(max),{field})=CONVERT(varbinary(max),{value})"
                        : $"{Quote(c.ColumnName)} COLLATE BINARY={value}";
                return field + "=" + value;
            }));
            if (sqliteRowId != null)
            {
                if (!rowIds.TryGetValue(original, out var id)) throw new RefusedOperationException("Refresh before editing this record.", "请先刷新，再编辑这条记录。");
                var parameter = command.CreateParameter(); parameter.ParameterName = "@rowId"; parameter.Value = id; command.Parameters.Add(parameter);
                predicate = Quote(sqliteRowId) + "=@rowId" + (predicate.Length > 0 ? " AND " + predicate : "");
            }
            if (predicate.Length == 0) throw new RefusedOperationException(ReadOnlyReason, ChineseReadOnlyReason);
            command.CommandText = changes == null ? $"DELETE FROM {destination} WHERE {predicate}" : $"UPDATE {destination} SET {assignments} WHERE {predicate}";
            if (command.ExecuteNonQuery() != 1)
                throw new RefusedOperationException("The record changed, was deleted, or matches multiple rows. No changes were committed. Refresh before retrying; duplicate records require a primary key or unique identifier.", "记录已被修改、删除，或与多条记录完全相同，未提交任何更改。请刷新后重试；表中有重复记录时，需要主键或唯一键才能编辑。");
        }
        transaction.Commit();
    }
    private static bool Comparable(Type type) => type == typeof(string) || type == typeof(byte[]) || type == typeof(Guid)
        || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
        || type == typeof(bool) || type == typeof(byte) || type == typeof(short) || type == typeof(int) || type == typeof(long)
        || type == typeof(float) || type == typeof(double) || type == typeof(decimal);
}
