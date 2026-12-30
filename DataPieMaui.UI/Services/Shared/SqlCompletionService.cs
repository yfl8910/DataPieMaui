using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>Supplies the names of the connected database to the SQL editor. Columns are read when first needed.</summary>
public sealed class SqlCompletionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private DBUtil.DbSchema? schema;
    private SqlObjectName[] objects = [];
    private Dictionary<SqlObjectName, Task<IReadOnlyList<string>>> columns = [];

    public async Task<SqlSuggestions?> SuggestAsync(string sql, int caret, bool force)
    {
        if (sql.Length > 100_000 || Database is not { Schema: { } current, Connection: { } connection }) return null;
        bool sqlite = connection.DatabaseType == DatabaseTypes.SQLite;
        if (!ReferenceEquals(schema, current))
        {
            schema = current;
            columns = [];
            objects = current.Tables.Select(t => new SqlObjectName(sqlite ? "" : t.TableSchemaName, t.Name, "Table"))
                .Concat(current.DefinitionObjects.Where(o => o.Kind == "View").Select(o => new SqlObjectName(sqlite ? "" : o.Schema, o.Name, "View"))).ToArray();
        }
        var currentColumns = columns;
        var suggestions = await SqlCompletion.SuggestAsync(sql, caret, force, connection.DatabaseType, objects, item =>
        {
            if (!currentColumns.TryGetValue(item, out var names)) currentColumns[item] = names = ReadAsync(current, connection, item);
            return names;
        });
        return ReferenceEquals(current, Database.Schema) ? suggestions : null;
    }

    private async Task<IReadOnlyList<string>> ReadAsync(DBUtil.DbSchema owner, DatabaseConnectionInfo connection, SqlObjectName item)
    {
        try
        {
            if (item.Kind == "Table")
            {
                var table = owner.Tables.First(t => t.Name == item.Name && (item.Schema.Length == 0 || t.TableSchemaName == item.Schema));
                await Database.EnsureColumnsAsync(table);
                return table.Columns.Select(c => c.Name).ToArray();
            }
            string type = connection.DatabaseType;
            string name = (item.Schema.Length == 0 ? "" : SqlQueryBuilder.QuoteIdentifier(item.Schema, type) + ".") + SqlQueryBuilder.QuoteIdentifier(item.Name, type);
            return await Task.Run(() =>
            {
                using var access = DBUtil.DbAccessFactory.Create(connection.ConnectionString, type);
                using var reader = access.GetDataReader(type == DatabaseTypes.SqlServer ? "SELECT TOP 0 * FROM " + name : "SELECT * FROM " + name + " LIMIT 0");
                return Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            });
        }
        // Suggestions are optional. A broken view or a lost connection must not interrupt typing.
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Columns of {0} are not available: {1}", item.Name, ex);
            return [];
        }
    }
}
