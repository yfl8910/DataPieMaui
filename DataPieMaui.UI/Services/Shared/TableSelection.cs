using DataPieCore;
using DataPieMaui.ViewModels;
using DBUtil;

namespace DataPieMaui.Services.Shared;

internal static class TableSelection
{
    public static string Key(TableStruct table, string type) => type == DatabaseTypes.SqlServer ? SqlName(table.TableSchemaName, table.Name, type) : table.Name;
    /// <summary>The quoted name for use in SQL. SQLite has no schema.</summary>
    public static string SqlName(string? schema, string name, string type) => type == DatabaseTypes.SqlServer
        ? SqlQueryBuilder.QuoteIdentifier(schema, type) + "." + SqlQueryBuilder.QuoteIdentifier(name, type)
        : SqlQueryBuilder.QuoteIdentifier(name, type);
    public static string Label(TableStruct table, string type) => type == DatabaseTypes.SqlServer ? table.TableSchemaName + "." + table.Name : table.Name;
    public static string Label(DefinitionObject item, string type) => type == DatabaseTypes.SQLite ? item.Name : item.DisplayName;
    public static TableStruct Resolve(IEnumerable<TableStruct> tables, string value, string type)
        => tables.SingleOrDefault(t => Key(t, type) == value)
            ?? throw new UserException("Select a table in the current database. Refresh the schema if the table list changed.", "请选择当前数据库中的表。如果表列表已变化，请先刷新。");
    public static string SelectAll(TableStruct table, string type)
        => "SELECT * FROM " + (type == DatabaseTypes.SqlServer ? Key(table, type) : SqlQueryBuilder.QuoteIdentifier(table.Name, type));
    public static string SelectAll(SelectableObject item, string type)
        => SelectAll(item.Name, item.Schema, type);

    internal static string SelectAll(string name, string? schema, string type, int? limit = null)
    {
        bool sqlServer = type == DatabaseTypes.SqlServer;
        string target = SqlQueryBuilder.QuoteIdentifier(name, type);
        if (sqlServer && !string.IsNullOrEmpty(schema))
            target = SqlQueryBuilder.QuoteIdentifier(schema, type) + "." + target;
        if (limit == null) return "SELECT * FROM " + target;
        return sqlServer ? $"SELECT TOP ({limit.Value}) * FROM {target}" : $"SELECT * FROM {target} LIMIT {limit.Value}";
    }
}
