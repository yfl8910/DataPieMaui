// Not checked for null yet; the signatures are annotated.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DBUtil;

namespace DataPieCore;

// One editor is permanently bound to its original database and qualified table.
public sealed class TableEditorSession : IDisposable
{
    private readonly bool deferCount;
    private readonly TableEditorRowCount rowCount;
    public bool CountPending => rowCount.CountPending;
    public bool CountKnown => rowCount.CountKnown;
    public string CountError => rowCount.CountError;
    public event Action CountChanged
    {
        add => rowCount.CountChanged += value;
        remove => rowCount.CountChanged -= value;
    }
    public Task CountTask => rowCount.CountTask;
    private readonly string connectionString, databaseType, destination;
    private readonly HashSet<string> keys;
    private readonly TableEditorPageReader pageReader;
    private TableEditorPage currentPage;
    private string sqliteRowId;
    public string TableName { get; }
    private readonly string sourceTableName;
    private readonly string sourceSchema;
    public bool MatchesSource(string connection, string provider, string schema, string name)
        => connectionString == connection && databaseType == provider && sourceTableName == name
            && (provider == DatabaseTypes.SQLite || sourceSchema == schema);
    public bool MatchesSource(TableEditorSession other)
        => MatchesSource(other.connectionString, other.databaseType, other.sourceSchema, other.sourceTableName);
    internal (string Connection, string Provider, string Table, string SourceTable) ImportTarget =>
        (connectionString, databaseType, IsSqlServer ? destination : sourceTableName, sourceTableName);
    // Keep imports bound to the editor's original database and qualified table.
    public void Import(Action<DBUtil.IDbAccess, string, string> importer)
    {
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        importer(access, ImportTarget.Table, sourceTableName);
    }
    public const int PageSize = 100;
    public bool IsSqlServer => databaseType == DatabaseTypes.SqlServer;
    public DataTable Data => currentPage.Rows;
    public int Page => currentPage.Number;
    public bool HasNext => currentPage.HasNext;
    public long TotalRows => rowCount.TotalRows;
    public string SearchColumn { get; private set; }
    public IReadOnlyList<SearchCondition> Conditions { get; private set; } = Array.Empty<SearchCondition>();
    public AnalysisFilterConfig AdvancedFilters { get; private set; }
    public bool IsSearchable(string column) => Data.Columns.Contains(column)
        && TableEditorPageReader.Comparable(Data.Columns[column].DataType) && Data.Columns[column].DataType != typeof(byte[])
        && (!Metadata.TryGetValue(column, out var field) || !Unsupported(field.SqlType));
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
    /// <summary>Whether a key or rowid finds each record. Without one, only its original values do.</summary>
    public bool HasStableIdentity => sqliteRowId != null || keys.Count > 0;
    public string IdentityNotice => sqliteRowId != null ? "Records are located using SQLite rowid and original values."
        : keys.Count > 0 ? "Records are located using their key and original values."
        : "No unique key: original comparable values identify each record. Changes matching zero or multiple rows are rolled back.";
    public string ChineseIdentityNotice => sqliteRowId != null ? "使用 SQLite rowid 和原始值定位记录。"
        : keys.Count > 0 ? "使用键和原始值定位记录。"
        : "此表没有唯一键，将使用可比较的原始值定位记录。更改匹配零条或多条记录时将回滚。";
    private IReadOnlyDictionary<string, (string SqlType, bool ReadOnly, int Size)> Metadata => currentPage.Fields;
    private static bool Unsupported(string sqlType) => sqlType is "xml" or "sql_variant" or TableEditorPageReader.ClrType or TableEditorPageReader.WideDecimal;
    private bool CanCompare(DataColumn column) => TableEditorPageReader.Comparable(column.DataType)
        && (!Metadata.TryGetValue(column.ColumnName, out var info) || !Unsupported(info.SqlType));
    private string Quote(string name) => SqlQueryBuilder.QuoteIdentifier(name, databaseType);
    private TableEditorSession(string connectionString, string databaseType, TableStruct table, bool deferCount, bool countOnDemand)
    {
        this.connectionString = connectionString;
        ConnectionReadOnly = ConnectionAccess.IsReadOnly(connectionString, databaseType);
        sourceTableName = table.Name;
        sourceSchema = table.TableSchemaName;
        this.databaseType = databaseType;
        keys = table.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        currentPage = new TableEditorPage(new DataTable())
        {
            Defaults = table.Columns.Where(c => !string.IsNullOrEmpty(c.Default)).Select(c => c.Name).ToHashSet(StringComparer.Ordinal)
        };
        TableName = table.FullName;
        destination = SqlQueryBuilder.QuoteTable(table.TableSchemaName, table.Name, databaseType);
        this.deferCount = deferCount || countOnDemand;
        rowCount = new(countOnDemand, (filter, cancellation) => TableEditorRowCount.Read(connectionString, databaseType, destination, filter, cancellation));
        FindLocator(table);
        pageReader = new(connectionString, databaseType, destination, sourceTableName, keys, sqliteRowId);
    }

    public static TableEditorSession Open(string connectionString, string databaseType, string schema, string name,
        bool deferCount = false, bool countOnDemand = false)
    {
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        var table = (access is SqlServerDbAccess sqlServer ? sqlServer.ReadTable(schema, name) : ((SQLiteDbAccess)access).ReadTable(name))
            ?? throw new RefusedOperationException("The selected table is no longer available. Refresh the table list.", "所选的表已不存在，请刷新表列表。");
        var editor = new TableEditorSession(connectionString, databaseType, table, deferCount, countOnDemand);
        try { editor.LoadPage(0); return editor; }
        catch { editor.Dispose(); throw; }
    }

    private void FindLocator(TableStruct table)
    {
        if (keys.Count > 0) return;
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        access.conn.Open();
        if (databaseType == DatabaseTypes.SQLite)
        {
            var names = table.Columns.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? candidate = new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(n => !names.Contains(n));
            if (candidate == null) return;
            try { access.conn.Scalar($"SELECT {Quote(candidate)} FROM {destination} LIMIT 0"); sqliteRowId = candidate; }
            catch (System.Data.Common.DbException) { /* WITHOUT ROWID tables use their declared key/original values. */ }
        }
        else if (databaseType == DatabaseTypes.SqlServer)
        {
            var found = access.conn.Rows("""
                SELECT i.index_id,c.name FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
                JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                WHERE i.object_id=OBJECT_ID(@table) AND i.is_unique=1 AND i.has_filter=0
                  AND i.is_disabled=0 AND i.is_hypothetical=0 AND ic.key_ordinal>0
                  AND NOT EXISTS(SELECT 1 FROM sys.index_columns k JOIN sys.columns n ON n.object_id=k.object_id AND n.column_id=k.column_id
                      WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal>0 AND n.is_nullable=1)
                ORDER BY i.index_id,ic.key_ordinal
                """, row => (Index: row.GetInt32(0), Name: row.GetString(1)), null, ("@table", destination));
            keys.UnionWith(found.Where(column => column.Index == found[0].Index).Select(column => column.Name));
        }
    }

    // When loading is canceled, the current rows and search stay as they are.
    public void LoadPage(int page, CancellationToken cancellation = default)
        => LoadPage(page, Conditions, AdvancedFilters, cancellation: cancellation);

    public void NavigateToPage(int page, CancellationToken cancellation = default)
        => LoadPage(page, Conditions, AdvancedFilters, refreshCount: false, cancellation);

    public void Search(IReadOnlyList<SearchCondition> conditions, CancellationToken cancellation = default)
        => LoadPage(0, conditions.Where(c => !string.IsNullOrEmpty(c.Text)).ToArray(), null, cancellation: cancellation);
    public void SearchAdvanced(AnalysisFilterConfig? config, CancellationToken cancellation = default)
        => LoadPage(0, Array.Empty<SearchCondition>(), AnalysisFilters.Snapshot(config), cancellation: cancellation);
    public void ValidateAdvanced(AnalysisFilterConfig config) => BuildPredicate(Array.Empty<SearchCondition>(), config);

    private SearchColumn ResolveSearchColumn(string name)
    {
        if (string.IsNullOrEmpty(name) || !IsSearchable(name)) throw new InvalidInputException("Select a searchable column: " + name, "此字段不能搜索：" + name);
        string expression = databaseType == DatabaseTypes.SqlServer && Metadata.TryGetValue(name, out var field) && field.SqlType is "text" or "ntext"
            ? "CONVERT(nvarchar(max)," + Quote(name) + ")" : Quote(name);
        bool time = databaseType == DatabaseTypes.SQLite && Data.Columns[name].DataType == typeof(string)
            && Metadata.TryGetValue(name, out var stored) && SQLiteDbAccess.DateColumn(stored.SqlType) == true;
        return new SearchColumn(name, Data.Columns[name].DataType, expression, TimeText: time);
    }
    private SearchPredicate BuildPredicate(IReadOnlyList<SearchCondition> conditions, AnalysisFilterConfig config)
    {
        if (config == null) return SearchConditions.BuildAnd(conditions, databaseType, ResolveSearchColumn);
        var text = Data.Columns.Cast<DataColumn>().Where(c => c.DataType == typeof(string) && IsSearchable(c.ColumnName)).Select(c => ResolveSearchColumn(c.ColumnName)).ToArray();
        return AnalysisFilters.Build(config, databaseType, ResolveSearchColumn, text);
    }

    // Export every row matching the applied search, independently of the current page.
    public void ExportExcel(string path, ExcelStyle? style = null, CancellationToken cancellation = default)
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
                    ExcelIO.Save(temporary, new CancelableDataReader(reader, cancellation), "Data", style);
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
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (page < 0) throw new ArgumentOutOfRangeException(nameof(page));
        var predicate = BuildPredicate(conditions, advanced);
        var next = pageReader.Read(page, currentPage, predicate, refreshCount, readExactCount: refreshCount && !deferCount, cancellation);
        var previous = currentPage;
        currentPage = next;
        previous.Rows.Dispose();

        Conditions = conditions.ToArray();
        AdvancedFilters = AnalysisFilters.Snapshot(advanced);
        SearchColumn = Conditions.FirstOrDefault()?.Column;
        if (refreshCount)
            rowCount.SetPage(predicate, next.ExactTotal, page == 0 && !next.HasNext ? next.Rows.Rows.Count : null);
    }

    public Task RequestCountAsync() => rowCount.RequestAsync();

    public void Dispose()
    {
        rowCount.Dispose();
        Data.Dispose();
    }

    public bool IsEditable(string column) => CanEdit && Metadata.TryGetValue(column, out var info) && !info.ReadOnly;
    public bool IsPrimaryKey(string column) => keys.Contains(column);
    public bool IsInsertable(string column) => CanInsert && currentPage.Insertable.Contains(column);
    public bool HasDefault(string column) => currentPage.Defaults.Contains(column);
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
            if (databaseType == DatabaseTypes.SQLite && SQLiteDbAccess.DateColumn(Metadata[column].SqlType) != null)
            {
                if (string.IsNullOrWhiteSpace(text) && dataColumn.AllowDBNull) return DBNull.Value;
                try { return SQLiteDbAccess.ReadableDate(text, Metadata[column].SqlType); }
                catch (FieldValueException ex) { throw new FieldValueException($"{column}: {ex.Message}", $"{column}：{ex.ChineseMessage}", ex); }
            }
            int max = Metadata[column].Size;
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
        using var access = OpenForWriting();
        using var transaction = access.conn.BeginTransaction();
        var textColumns = TextColumns(access.conn, transaction);
        using var command = access.conn.Command(values.Count == 0 ? $"INSERT INTO {destination} DEFAULT VALUES"
            : $"INSERT INTO {destination} ({string.Join(",", values.Keys.Select(Quote))}) VALUES ({string.Join(",", Enumerable.Range(0, values.Count).Select(i => "@p" + i))})", transaction);
        command.CommandTimeout = 30;
        foreach (var value in values) AddParameter(command, value.Key, StoredForm(command, value.Key, value.Value ?? DBNull.Value, null, textColumns));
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
        => databaseType == DatabaseTypes.SQLite ? SQLiteTextColumns.Read(connection, transaction, destination) : [];

    // A SQLite date gets the form of the value before it, or of the other dates of the column, so that it equals them.
    private object StoredForm(IDbCommand command, string column, object value, object before, Dictionary<string, string> textColumns)
    {
        if (textColumns.TryGetValue(column, out var type))
        {
            try { return SQLiteTextColumns.Fit(value, type); }
            catch (RefusedOperationException ex) { throw new RefusedOperationException($"{column}: {ex.Message}", $"{column}：{ex.ChineseMessage}", ex); }
        }
        if (databaseType != DatabaseTypes.SQLite || SQLiteDbAccess.DateColumn(Metadata[column].SqlType) != false) return value;
        return SQLiteDays.Fit(value, () => before is string text && SQLiteDays.AsDay(text) != null ? text.Length > 10
            : SQLiteDays.HaveTime(command.Connection, command.Transaction, destination, Quote(column), Metadata[column].SqlType));
    }

    private IDbAccess OpenForWriting()
    {
        var access = DbAccessFactory.Create(connectionString, databaseType);
        try
        {
            access.conn.Open();
            // SQLite's default connection may leave FK enforcement disabled.
            if (databaseType == DatabaseTypes.SQLite) access.conn.Execute("PRAGMA foreign_keys=ON");
            return access;
        }
        catch { access.Dispose(); throw; }
    }

    // Adds the value of a column with the type of the column, and returns the name of the parameter.
    private string AddParameter(IDbCommand command, string column, object value)
    {
        var parameter = command.AddParameter("@p" + command.Parameters.Count, value);
        if (parameter is SqlParameter sql && Enum.TryParse<SqlDbType>(Metadata[column].SqlType, true, out var type))
            sql.SqlDbType = type switch { SqlDbType.Text => SqlDbType.VarChar, SqlDbType.NText => SqlDbType.NVarChar, SqlDbType.Image => SqlDbType.VarBinary, _ => type };
        return parameter.ParameterName;
    }

    private void Write(IReadOnlyList<DataRow> originals, IReadOnlyDictionary<string, object> changes)
    {
        using var access = OpenForWriting();
        using var transaction = access.conn.BeginTransaction(IsolationLevel.Serializable);
        var textColumns = TextColumns(access.conn, transaction);
        foreach (var original in originals)
        {
            using var command = access.conn.Command("", transaction);
            command.CommandTimeout = 30;
            string Parameter(string column, object value) => AddParameter(command, column, value);
            var stored = currentPage.StoredValues.GetValueOrDefault(original);
            string assignments = changes == null ? "" : string.Join(",", changes.Select(c => Quote(c.Key) + "=" + Parameter(c.Key, StoredForm(command, c.Key, c.Value, stored?.GetValueOrDefault(c.Key), textColumns))));
            // Compare the entire original row, including rowversion. Any conflict rolls back the batch.
            string predicate = string.Join(" AND ", Data.Columns.Cast<DataColumn>().Where(CanCompare).Select(c =>
            {
                if (stored != null && stored.TryGetValue(c.ColumnName, out var exact))
                    return Quote(c.ColumnName) + (exact is DBNull ? " IS NULL" : (exact is string ? " COLLATE BINARY=" : "=") + Parameter(c.ColumnName, exact));
                if (original.IsNull(c)) return Quote(c.ColumnName) + " IS NULL";
                string value = Parameter(c.ColumnName, original[c]);
                // SQL Server cannot compare the old text, ntext and image types directly.
                string? legacy = databaseType != DatabaseTypes.SqlServer ? null : Metadata[c.ColumnName].SqlType switch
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
                if (!currentPage.RowIds.TryGetValue(original, out var id)) throw new RefusedOperationException("Refresh before editing this record.", "请先刷新，再编辑这条记录。");
                command.AddParameter("@rowId", id);
                predicate = Quote(sqliteRowId) + "=@rowId" + (predicate.Length > 0 ? " AND " + predicate : "");
            }
            if (predicate.Length == 0) throw new RefusedOperationException(ReadOnlyReason, ChineseReadOnlyReason);
            command.CommandText = changes == null ? $"DELETE FROM {destination} WHERE {predicate}" : $"UPDATE {destination} SET {assignments} WHERE {predicate}";
            if (command.ExecuteNonQuery() != 1)
                throw new RefusedOperationException("The record changed, was deleted, or matches multiple rows. No changes were committed. Refresh before retrying; duplicate records require a primary key or unique identifier.", "记录已被修改、删除，或与多条记录完全相同，未提交任何更改。请刷新后重试；表中有重复记录时，需要主键或唯一键才能编辑。");
        }
        transaction.Commit();
    }
}
