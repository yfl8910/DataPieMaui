using DataPieCore;
using DBUtil;
using System.Diagnostics;

namespace DataPieMaui.Services;

internal sealed class DatabaseOperations
{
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

    public async Task ConnectAsync(DatabaseConnectionInfo connection, IProgress<string>? progress = null)
    {
        var result = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            var watch = Stopwatch.StartNew();
            progress?.Report("Connecting to database…");
            access.conn.Open();
            var opened = watch.Elapsed;
            progress?.Report("Reading database object list…");
            var schema = access switch
            {
                SqlServerDbAccess sqlServer => sqlServer.ShowDbSchemaSummary(),
                SQLiteDbAccess sqlite => sqlite.ShowDbSchemaSummary(),
                _ => access.ShowDbSchema()
            };
            var metadata = watch.Elapsed - opened;
            // Every page lists the objects in this order.
            schema.Tables = schema.Tables.OrderBy(t => t.TableSchemaName).ThenBy(t => t.Name).ToList();
            schema.DefinitionObjects = schema.DefinitionObjects.OrderBy(o => o.Schema).ThenBy(o => o.Name).ToArray();
            string timings = $"Connection {opened.TotalSeconds:F2}s · Object list {metadata.TotalSeconds:F2}s · {schema.Tables.Count:N0} tables · {schema.DefinitionObjects.Count:N0} views/procedures";
            string chinese = $"连接 {opened.TotalSeconds:F2} 秒 · 对象列表 {metadata.TotalSeconds:F2} 秒 · {schema.Tables.Count:N0} 张表 · {schema.DefinitionObjects.Count:N0} 个视图或过程";
            Trace.TraceInformation("Database connection stages: {0}", timings);
            return (schema, timings, chinese);
        });
        Connection = connection;
        Schema = result.schema;
        ConnectionTiming = result.timings;
        ChineseConnectionTiming = result.chinese;
    }

    private readonly Dictionary<TableStruct, Task> loadingColumns = [];

    /// <summary>Reads the columns once, also when several callers need them at the same time.</summary>
    public async Task EnsureColumnsAsync(TableStruct table)
    {
        if (table.ColumnsLoaded) return;
        Task? loading;
        lock (loadingColumns)
            if (!loadingColumns.TryGetValue(table, out loading)) loadingColumns[table] = loading = ReadColumnsAsync(table);
        try { await loading; }
        finally { lock (loadingColumns) loadingColumns.Remove(table); }
    }

    /// <summary>Starts reading the columns of a table that will probably be used next. A failure is reported when they are needed.</summary>
    public async Task PrepareColumnsAsync(TableStruct table)
    {
        try { await EnsureColumnsAsync(table); }
        catch (Exception ex) { Trace.TraceWarning("Columns of {0} were not prepared: {1}", table.Name, ex); }
    }

    private async Task ReadColumnsAsync(TableStruct table)
    {
        var owner = Schema;
        var watch = Stopwatch.StartNew();
        var columns = await Task.Run(() =>
        {
            using var access = OpenAccess();
            return access is SqlServerDbAccess sqlServer
                ? sqlServer.ReadTable(table.TableSchemaName, table.Name).Columns
                : ((SQLiteDbAccess)access).ReadSchemaColumns(table.Name);
        });
        if (!ReferenceEquals(owner, Schema) || owner == null || !owner.Tables.Contains(table)) throw new Shared.UserException("The database schema changed. Refresh and select the table again.", "数据库结构已变化，请刷新后重新选择表。");
        table.Columns = columns; table.ColumnsLoaded = true;
        Trace.TraceInformation("Loaded table columns in {0:F2}s; {1} columns.", watch.Elapsed.TotalSeconds, columns.Count);
    }

    public static void Import(string path, string table, IDbAccess access, bool validateFieldLengths = false, string? sourceTableName = null, ImportReadOptions options = default, CancellationToken cancellation = default)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".xlsx" when options.UseMiniExcel: ExcelIO.MiniExcelReaderImport(path, table, access, validateFieldLengths, sourceTableName, cancellation); break;
            case ".xls" or ".xlsx": ExcelIO.ExcelDataReaderImport(path, table, access, validateFieldLengths, sourceTableName, cancellation); break;
            case ".csv": ExcelIO.CsvImport(path, table, access, validateFieldLengths, options.SampleCsv, cancellation); break;
            case ".db":
                using (var source = DbAccessFactory.Create(new DBConfig { ProviderName = DatabaseTypes.SQLite, DataBase = path }.GetConstring(), DatabaseTypes.SQLite))
                using (var reader = source.GetDataReader(SqlQueryBuilder.BuildSelectAll(sourceTableName ?? table, DatabaseTypes.SQLite), cancellation))
                    if (validateFieldLengths && access is SqlServerDbAccess sqlServer)
                        sqlServer.BulkInsert(table, reader, path, cancellation);
                    else
                        access.BulkInsert(table, reader, cancellation);
                break;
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

    public string ConvertToSqlite(string path, CancellationToken cancellation, Action<SQLiteMigrationProgress> progress)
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
        using var output = new SQLiteMigrationOutput(path);
        var migration = SqlServerToSQLite.CreateSQLiteDatabase(schema, output.DatabasePath, null, true, cancellation);
        long rows = SqlServerToSQLite.CopySqlServerRowsToSQLiteDB(schema, connection.ConnectionString, output.DatabasePath, null,
            cancellation: cancellation, progress: progress);
        int indexes = SqlServerToSQLite.CreateIndexes(schema, output.DatabasePath, null, migration.IndexErrors,
            index => progress(new("", rows, index)), cancellation);
        output.Publish(cancellation);
        var warnings = migration.DefaultErrors.Concat(migration.IndexErrors).Concat(migration.ViewErrors).Concat(migration.ProcedureErrors).ToArray();
        return $"Copied {rows:N0} rows and created {indexes:N0} indexes. Default value issues: {migration.DefaultErrors.Count}; index conversion issues: {migration.IndexErrors.Count}; view conversion issues: {migration.ViewErrors.Count}; procedure conversion issues: {migration.ProcedureErrors.Count}."
            + (warnings.Length == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, warnings));
    }
}
