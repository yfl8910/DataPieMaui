using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>What the object page remembers while other pages are shown.</summary>
public sealed class ObjectBrowserState
{
    public string Search { get; set; } = "";
    public DefinitionObject? Selected { get; set; }
    private DbSchema? schema;
    public void Bind(DbSchema? current, bool keepSelection = false, string? type = null)
    {
        if (ReferenceEquals(schema, current)) return;
        schema = current;
        if (!keepSelection || current == null || Selected is not { } selected)
        {
            Selected = null;
            return;
        }
        if (selected.Kind == "Table")
        {
            if (!current.Tables.Any(t => t.Name == selected.Name && (type == DatabaseTypes.SQLite || t.TableSchemaName == selected.Schema)))
                Selected = null;
        }
        else Selected = current.DefinitionObjects.FirstOrDefault(o => o.Kind == selected.Kind && o.Schema == selected.Schema && o.Name == selected.Name);
    }
}

/// <summary>The tables, views and procedures that match the search, kept until the objects or the search change.</summary>
internal sealed class ObjectIndex
{
    private DbSchema? schema;
    private ILookup<string, DefinitionObject>? objects;
    private string? keyword;
    private readonly Dictionary<string, DefinitionObject[]> matches = [];

    public DefinitionObject[] Find(DbSchema? current, string type, string kind, string search)
    {
        var currentDefinitions = current?.DefinitionObjects ?? [];
        if (objects == null || !ReferenceEquals(schema, current))
        {
            objects = (current?.Tables.Select(t => new DefinitionObject("Table", type == DatabaseTypes.SqlServer ? t.TableSchemaName : "main", t.Name)) ?? [])
                .Concat(currentDefinitions).ToLookup(o => o.Kind);
            schema = current;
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
