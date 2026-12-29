using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>Supplies the names of the connected database to the SQL editor. Columns are read when first needed.</summary>
public sealed class SqlCompletionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private DBUtil.DbSchema? schema;
    private int tables;
    private IReadOnlyList<DBUtil.DefinitionObject>? definitions;
    private SqlObjectName[] objects = [];
    private readonly Dictionary<SqlObjectName, Task<IReadOnlyList<string>>> columns = [];

    /// <summary>Reads the columns again when they are next needed.</summary>
    public void ForgetColumns() => columns.Clear();

    public async Task<SqlSuggestions?> SuggestAsync(string sql, int caret, bool force)
    {
        if (sql.Length > 100_000 || Database is not { Schema: { } current, Connection: { } connection }) return null;
        bool sqlite = connection.DatabaseType == DatabaseTypes.SQLite;
        if (!ReferenceEquals(schema, current) || tables != current.Tables.Count || !ReferenceEquals(definitions, current.DefinitionObjects))
        {
            schema = current; tables = current.Tables.Count; definitions = current.DefinitionObjects; columns.Clear();
            objects = current.Tables.Select(t => new SqlObjectName(sqlite ? "" : t.TableSchemaName, t.Name, "Table"))
                .Concat(current.DefinitionObjects.Where(o => o.Kind == "View").Select(o => new SqlObjectName(sqlite ? "" : o.Schema, o.Name, "View"))).ToArray();
        }
        return await SqlCompletion.SuggestAsync(sql, caret, force, connection.DatabaseType, objects, item =>
        {
            if (!columns.TryGetValue(item, out var names)) columns[item] = names = ReadAsync(current, connection.DatabaseType, item);
            return names;
        });
    }

    private async Task<IReadOnlyList<string>> ReadAsync(DBUtil.DbSchema owner, string type, SqlObjectName item)
    {
        try
        {
            if (item.Kind == "Table")
            {
                var table = owner.Tables.First(t => t.Name == item.Name && (item.Schema.Length == 0 || t.TableSchemaName == item.Schema));
                await Database.EnsureColumnsAsync(table);
                return table.Columns.Select(c => c.Name).ToArray();
            }
            string name = (item.Schema.Length == 0 ? "" : SqlQueryBuilder.QuoteIdentifier(item.Schema, type) + ".") + SqlQueryBuilder.QuoteIdentifier(item.Name, type);
            return await Task.Run(() =>
            {
                using var access = Database.OpenAccess();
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
