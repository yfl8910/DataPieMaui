using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>A table or view in the object list of the query page.</summary>
internal sealed record SqlObject(string Key, string Schema, string Name, string Label, string Kind, string SqlName, TableStruct? Table)
{
    // The usual dbo schema is left out; any other schema tells tables with the same name apart.
    public string ListName => Label.StartsWith("dbo.", StringComparison.OrdinalIgnoreCase) ? Name : Label;
}

/// <summary>The tables and views of the query page, and the SQL and designer tables made from them.</summary>
public sealed class SqlObjectService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private SqlWorkbenchState Workbench => Context.SqlWorkbench;
    private DbSchema? indexedSchema;
    private int indexedTableCount;
    private IReadOnlyList<DefinitionObject>? indexedDefinitions;
    private SqlObject[] objects = [], visible = [];
    private (string Kind, string Search)? visibleFilter;

    internal SqlObject[] All
    {
        get
        {
            var schema = Database.Schema!;
            if (!ReferenceEquals(indexedSchema, schema) || indexedTableCount != schema.Tables.Count
                || !ReferenceEquals(indexedDefinitions, schema.DefinitionObjects))
            {
                string type = Type;
                objects = schema.Tables.Select(table => new SqlObject("table:" + TableSelection.Key(table, type), table.TableSchemaName ?? "", table.Name,
                        TableSelection.Label(table, type), "Table", TableSelection.SqlName(table.TableSchemaName, table.Name, type), table))
                    .Concat(schema.DefinitionObjects.Where(o => o.Kind == "View").Select(o => new SqlObject("view:" + o.Schema + "." + o.Name, o.Schema, o.Name,
                        TableSelection.Label(o, type), "View", TableSelection.SqlName(o.Schema, o.Name, type), null))).ToArray();
                indexedSchema = schema;
                indexedTableCount = schema.Tables.Count;
                indexedDefinitions = schema.DefinitionObjects;
                visibleFilter = null;
            }
            return objects;
        }
    }

    /// <summary>The objects of the chosen kind that match the search.</summary>
    internal SqlObject[] Visible
    {
        get
        {
            var all = All;
            var filter = (Kind: Workbench.ObjectKind, Search: Workbench.Search);
            if (visibleFilter != filter)
            {
                visible = all.Where(item => item.Kind == filter.Kind
                    && item.Label.Contains(filter.Search, StringComparison.OrdinalIgnoreCase)).ToArray();
                visibleFilter = filter;
            }
            return visible;
        }
    }

    internal SqlObject? Selected => All.FirstOrDefault(o => o.Key == Workbench.SelectedObject);

    internal void Select(SqlObject item)
    {
        Workbench.SelectedObject = item.Key;
        if (item.Table == null) return;
        Context.Form.QueryTable = TableSelection.Key(item.Table, Type);
        // The first click of a double click already starts reading.
        _ = Database.PrepareColumnsAsync(item.Table);
    }

    /// <summary>Writes a SELECT, UPDATE or DELETE template for the object into the editor.</summary>
    public Task GenerateAsync(string key, string kind) => RunAsync("Generate SQL", async watch =>
    {
        watch.Start();
        var item = All.Single(o => o.Key == key);
        Select(item);
        var query = Workbench.Queries.Active;
        if (item.Table != null) await GenerateTableAsync(kind, query);
        else
        {
            var columns = await ReadColumnsAsync(item, (reader, i) => SqlQueryBuilder.QuoteIdentifier(reader.GetName(i), Type));
            if (columns.Length == 0) throw new UserException("The view has no columns.", "视图没有可查询的字段。");
            query.Sql = "SELECT " + string.Join(", ", columns) + " FROM " + item.SqlName;
        }
    });

    /// <summary>Writes a template for the table selected last.</summary>
    internal async Task GenerateTableAsync(string kind, SqlQueryTab query)
    {
        var table = TableSelection.Resolve(Database.Schema!.Tables, Required(Context.Form.QueryTable, "Select a table.", "请选择表。"), Type);
        await Database.EnsureColumnsAsync(table);
        query.Sql = kind switch
        {
            "UPDATE" => SqlWriter.WriteUpdate(table, Type),
            "DELETE" => SqlWriter.WriteDelete(table, Type),
            _ => SqlWriter.WriteSelect(table, Type, 1000)
        };
    }

    /// <summary>Adds the object to the SQL designer and suggests how to join it.</summary>
    public Task AddToDesignAsync(string key) => RunAsync("Add designer table", async watch =>
    {
        watch.Start();
        var item = All.Single(o => o.Key == key);
        var columns = await ReadColumnsAsync(item, (reader, i) => new SqlDesignColumn(reader.GetName(i), reader.GetFieldType(i)));
        var table = new SqlDesignTable { Name = item.Name, Schema = item.Schema, Label = item.Label, Columns = columns };
        var tables = Workbench.Design.Tables;
        tables.Add(table);
        if (tables.Count > 1)
            table.Joins.Add(SqlDesignRelationships.Suggest(Workbench.Design, table) ?? new() { LeftTable = tables[0].Id });
        Workbench.Error = null;
    });

    /// <summary>Puts the SQL of the designer into the editor.</summary>
    public Task ApplyDesignAsync(string sql) => RunAsync("Use designed SQL", async watch =>
    {
        var form = Context.Form;
        if (!string.IsNullOrWhiteSpace(form.Sql) && form.Sql != sql && !await Dialogs.ConfirmAsync(
            "Replace SQL", "Replace the SQL in the editor with this design?", "Replace",
            "替换 SQL", "将编辑器中的 SQL 替换为本次设计生成的 SQL 吗？", "替换")) return;
        watch.Start();
        form.Sql = sql;
        Workbench.DesignerOpen = false;
        Workbench.Error = null;
    });

    private Task<T[]> ReadColumnsAsync<T>(SqlObject item, Func<System.Data.IDataReader, int, T> column)
    {
        string sql = Type == DatabaseTypes.SqlServer ? $"SELECT TOP 0 * FROM {item.SqlName}" : $"SELECT * FROM {item.SqlName} LIMIT 0";
        return Task.Run(() =>
        {
            using var access = Database.OpenAccess();
            using var reader = access.GetDataReader(sql);
            return Enumerable.Range(0, reader.FieldCount).Select(i => column(reader, i)).ToArray();
        });
    }
}
