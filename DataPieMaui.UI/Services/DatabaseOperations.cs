using DataPieCore;
using DBUtil;
using System.Diagnostics;

namespace DataPieMaui.Services;

internal sealed class DatabaseOperations
{
    private readonly object schemaGate = new();
    private readonly Dictionary<TableStruct, Task> loadingColumns = [];

    public DatabaseConnectionInfo? Connection { get; private set; }
    public DbSchema? Schema { get; private set; }
    public string ConnectionTiming { get; private set; } = "";
    public string ChineseConnectionTiming { get; private set; } = "";
    public bool IsReadOnly => Connection is { } connection && ConnectionAccess.IsReadOnly(connection.ConnectionString, connection.DatabaseType);
    // Call before asking for input or confirmation. The write methods check again.
    public void EnsureWritable() { if (IsReadOnly) throw new ReadOnlyConnectionException(); }
    public IDbAccess OpenAccess() => Connection is { } connection
        ? DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType)
        : throw new Shared.UserException("Connect to a database first.", "请先连接数据库。");

    public async Task ConnectAsync(DatabaseConnectionInfo connection, IProgress<(string English, string Chinese)>? progress = null)
    {
        var result = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            var watch = Stopwatch.StartNew();
            progress?.Report(("Connecting to database…", "正在连接数据库…"));
            access.conn.Open();
            var opened = watch.Elapsed;
            progress?.Report(("Reading database object list…", "正在读取数据库对象列表…"));
            var schema = ReadSchema(access);
            var metadata = watch.Elapsed - opened;
            string timings = $"Connection {opened.TotalSeconds:F2}s · Object list {metadata.TotalSeconds:F2}s · {Plural.Of(schema.Tables.Count, "table")} · {Plural.Of(schema.DefinitionObjects.Count, "view/procedure", "views/procedures")}";
            string chinese = $"连接 {opened.TotalSeconds:F2} 秒 · 对象列表 {metadata.TotalSeconds:F2} 秒 · {schema.Tables.Count:N0} 张表 · {schema.DefinitionObjects.Count:N0} 个视图或过程";
            Trace.TraceInformation("Database connection stages: {0}", timings);
            return (schema, timings, chinese);
        });
        lock (schemaGate)
        {
            Connection = connection;
            ReplaceSchema(result.schema);
            ConnectionTiming = result.timings;
            ChineseConnectionTiming = result.chinese;
        }
    }

    /// <summary>Reloads the object list for this connection without replacing its identity or connection timing.</summary>
    public async Task RefreshSchemaAsync()
    {
        DatabaseConnectionInfo connection;
        DbSchema? previous;
        lock (schemaGate)
        {
            connection = Connection ?? throw new Shared.UserException("Connect to a database first.", "请先连接数据库。");
            previous = Schema;
        }
        var refreshed = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            return ReadSchema(access);
        });
        lock (schemaGate)
            if (ReferenceEquals(connection, Connection) && ReferenceEquals(previous, Schema)) ReplaceSchema(refreshed);
    }

    // A committed change makes the column cache stale even if the new object list cannot be read.
    public void InvalidateSchema(string? droppedTable)
    {
        lock (schemaGate)
        {
            if (Schema is not { } schema || Connection is not { } connection) return;
            ReplaceSchema(new DbSchema
            {
                Name = schema.Name,
                Tables = schema.Tables.Where(table => Shared.TableSelection.Key(table, connection.DatabaseType) != droppedTable)
                    .Select(table => new TableStruct { Name = table.Name, TableSchemaName = table.TableSchemaName }).ToList(),
                DefinitionObjects = schema.DefinitionObjects
            });
        }
    }

    private void ReplaceSchema(DbSchema schema)
    {
        Schema = schema;
        loadingColumns.Clear();
    }

    private static DbSchema ReadSchema(IDbAccess access)
    {
        var schema = access.ShowDbSchema();
        schema.Tables = schema.Tables.OrderBy(t => t.TableSchemaName).ThenBy(t => t.Name).ToList();
        schema.DefinitionObjects = schema.DefinitionObjects.OrderBy(o => o.Schema).ThenBy(o => o.Name).ToArray();
        return schema;
    }

    /// <summary>Reads the columns once, also when several callers need them at the same time.</summary>
    public async Task EnsureColumnsAsync(TableStruct table)
    {
        Task loading;
        lock (schemaGate)
        {
            var owner = Schema;
            var connection = Connection;
            if (owner == null || connection == null || !owner.Tables.Contains(table)) throw SchemaChanged();
            if (table.ColumnsLoaded) return;
            if (!loadingColumns.TryGetValue(table, out loading!))
                loadingColumns[table] = loading = ReadColumnsAsync(owner, connection, table);
        }
        try { await loading; }
        finally
        {
            lock (schemaGate)
                if (loadingColumns.TryGetValue(table, out var current) && ReferenceEquals(loading, current)) loadingColumns.Remove(table);
        }
    }

    /// <summary>Starts reading the columns of a table that will probably be used next. A failure is reported when they are needed.</summary>
    public async Task PrepareColumnsAsync(TableStruct table)
    {
        try { await EnsureColumnsAsync(table); }
        catch (Exception ex) { Trace.TraceWarning("Columns of {0} were not prepared: {1}", table.Name, ex); }
    }

    private async Task ReadColumnsAsync(DbSchema owner, DatabaseConnectionInfo connection, TableStruct table)
    {
        var watch = Stopwatch.StartNew();
        var columns = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            return access is SqlServerDbAccess sqlServer
                ? (sqlServer.ReadTable(table.TableSchemaName, table.Name) ?? throw SchemaChanged()).Columns
                : ((SQLiteDbAccess)access).ReadSchemaColumns(table.Name);
        });
        lock (schemaGate)
        {
            if (!ReferenceEquals(owner, Schema)) throw SchemaChanged();
            table.Columns = columns;
        }
        Trace.TraceInformation("Loaded table columns in {0:F2}s; {1} columns.", watch.Elapsed.TotalSeconds, columns.Count);
    }

    private static Shared.UserException SchemaChanged() =>
        new("The database schema changed. Refresh and select the table again.", "数据库结构已变化，请刷新后重新选择表。");

    /// <summary>Imports one file and returns the number of rows.</summary>
    public static long Import(string path, string table, IDbAccess access, bool validateFieldLengths = false, string? sourceTableName = null, ImportReadOptions options = default, CancellationToken cancellation = default)
    {
        if (access is SqlServerDbAccess target) target.RefuseUnknownFields = options.RefuseUnknownFields;
        else if (access is SQLiteDbAccess file) file.RefuseUnknownFields = options.RefuseUnknownFields;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".xlsx" when options.UseMiniExcel: return ExcelIO.MiniExcelReaderImport(path, table, access, validateFieldLengths, sourceTableName, cancellation);
            case ".xls" or ".xlsx": return ExcelIO.ExcelDataReaderImport(path, table, access, validateFieldLengths, sourceTableName, cancellation);
            case ".csv": return ExcelIO.CsvImport(path, table, access, validateFieldLengths, options.SampleCsv, cancellation);
            case ".db":
                using (var source = DbAccessFactory.Create(new DBConfig { ProviderName = DatabaseTypes.SQLite, DataBase = path }.GetConstring(), DatabaseTypes.SQLite))
                using (var reader = source.GetDataReader(SqlQueryBuilder.BuildSelectAll(sourceTableName ?? table, DatabaseTypes.SQLite), cancellation))
                    if (validateFieldLengths && access is SqlServerDbAccess sqlServer)
                        return sqlServer.BulkInsert(table, reader, path, cancellation);
                    else
                        return access.BulkInsert(table, reader, cancellation);
            default: throw new Shared.UserException("Unsupported file format: " + path, "不支持此文件格式：" + path);
        }
    }

    public Task DropTableAsync(string table) => Task.Run(() =>
    {
        if (Schema == null || !Schema.Tables.Any(t => Shared.TableSelection.Key(t, Connection!.DatabaseType) == table)) throw new Shared.UserException("Select a table in the current database.", "请选择当前数据库中的表。");
        using var access = OpenAccess();
        if (Connection!.DatabaseType == DatabaseTypes.SQLite)
        {
            // SQLite may cascade deletes when DROP TABLE is used. Reject incoming foreign keys instead.
            foreach (var other in Schema.Tables.Where(t => t.Name != table))
            {
                using var reader = access.GetDataReader("PRAGMA foreign_key_list(" + SqlQueryBuilder.QuoteIdentifier(other.Name, DatabaseTypes.SQLite) + ")");
                while (reader.Read())
                    if (string.Equals(Convert.ToString(reader.GetValue(2)), table, StringComparison.OrdinalIgnoreCase))
                        throw new Shared.UserException("Cannot delete this table because " + other.Name + " references it with a foreign key.",
                            "无法删除此表：表 " + other.Name + " 通过外键引用了它。");
            }
        }
        access.ExecuteSql(SqlQueryBuilder.BuildDropTable(table, Connection!.DatabaseType));
    });

    public Shared.SQLiteConversion ConvertToSqlite(string path, CancellationToken cancellation, Action<SQLiteMigrationProgress> progress)
    {
        if (Connection is not { DatabaseType: DatabaseTypes.SqlServer } connection || Schema == null)
            throw new Shared.UserException("Connect to SQL Server first.", "请先连接 SQL Server。");
        var schema = new DbSchema { Name = Schema.Name };
        SQLiteMigrationOutput.EnsureReplaceable(Path.GetFullPath(path));
        cancellation.ThrowIfCancellationRequested();
        using var access = (SqlServerDbAccess)DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
        schema.Tables = access.ShowTables(cancellation);
        access.LoadForeignKeys(schema.Tables, cancellation);
        access.LoadIndexes(schema.Tables, cancellation);
        schema.ViewDefinitions = access.ReadViewDefinitions(cancellation);
        schema.Procedures = access.ReadProcedureDefinitions(cancellation);
        schema.Triggers = access.ReadTriggers(cancellation);
        schema.IsCaseSensitive = access.ReadCaseSensitivity(cancellation);
        using var output = new SQLiteMigrationOutput(path);
        var migration = SqlServerToSQLite.CreateSQLiteDatabase(schema, output.DatabasePath, null, true, cancellation);
        long rows = SqlServerToSQLite.CopySqlServerRowsToSQLiteDB(schema, connection.ConnectionString, output.DatabasePath, null,
            cancellation: cancellation, progress: progress, issues: migration.Issues);
        int indexes = SqlServerToSQLite.CreateIndexes(schema, output.DatabasePath, null, migration.Issues,
            index => progress(new("", rows, index)), cancellation);
        output.Publish(cancellation);
        return new(schema.Tables.Count, rows, indexes, migration.Issues);
    }
}
