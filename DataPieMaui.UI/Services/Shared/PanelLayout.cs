namespace DataPieMaui.Services.Shared;

[Flags]
public enum SidePanels { None = 0, Navigation = 1, Objects = 2, SqlTables = 4 }

/// <summary>The side panels that are hidden. The application remembers them.</summary>
public sealed class PanelLayout
{
    public SidePanels Hidden
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed?.Invoke(value);
        }
    }
    public event Action<SidePanels>? Changed;
    public bool IsHidden(SidePanels panel) => Hidden.HasFlag(panel);
    public void Toggle(SidePanels panel) => Hidden ^= panel;
}
