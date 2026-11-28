using DBUtil;

namespace DataPieMaui.Services.Shared;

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
