using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>What the object page remembers while other pages are shown.</summary>
public sealed class ObjectBrowserState
{
    public string Search { get; set; } = "";
    public bool SidebarHidden { get; set; }
    public DefinitionObject? Selected { get; set; }
    private DbSchema? schema;
    public void Bind(DbSchema? current)
    {
        if (ReferenceEquals(schema, current)) return;
        schema = current;
        Selected = null;
    }
}

/// <summary>The tables, views and procedures that match the search, kept until the objects or the search change.</summary>
internal sealed class ObjectIndex
{
    private DbSchema? schema;
    private int tableCount = -1;
    private IReadOnlyList<DefinitionObject>? definitions;
    private ILookup<string, DefinitionObject>? objects;
    private string? keyword;
    private readonly Dictionary<string, DefinitionObject[]> matches = [];

    public DefinitionObject[] Find(DbSchema? current, string type, string kind, string search)
    {
        int count = current?.Tables.Count ?? 0;
        var currentDefinitions = current?.DefinitionObjects ?? [];
        if (objects == null || !ReferenceEquals(schema, current) || tableCount != count || !ReferenceEquals(definitions, currentDefinitions))
        {
            objects = (current?.Tables.Select(t => new DefinitionObject("Table", type == DatabaseTypes.SqlServer ? t.TableSchemaName : "main", t.Name)) ?? [])
                .Concat(currentDefinitions).OrderBy(o => o.Schema).ThenBy(o => o.Name).ToLookup(o => o.Kind);
            schema = current;
            tableCount = count;
            definitions = currentDefinitions;
            matches.Clear();
        }
        search = search.Trim();
        if (search != keyword)
        {
            keyword = search;
            matches.Clear();
        }
        if (!matches.TryGetValue(kind, out var found))
            matches[kind] = found = objects[kind].Where(o => TableSelection.Label(o, type).Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        return found;
    }
}
