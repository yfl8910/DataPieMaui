using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>Confirms running several procedures and sets the order in which they run.</summary>
public sealed class ProcedureRunForm(string database, IEnumerable<DefinitionObject> procedures) : IDialogForm
{
    private readonly List<DefinitionObject> items = procedures.ToList();
    public string Title => "Run stored procedures";
    public string ChineseTitle => "运行存储过程";
    public string Database { get; } = database;
    public IReadOnlyList<DefinitionObject> Items => items;
    public bool SortedByName => items.SequenceEqual(ByName());

    /// <summary>Moves a procedure to a position. A position outside the list means the nearest end.</summary>
    public bool MoveTo(DefinitionObject item, int position)
    {
        int from = items.IndexOf(item);
        position = Math.Clamp(position, 0, items.Count - 1);
        if (from < 0 || from == position) return false;
        items.RemoveAt(from);
        items.Insert(position, item);
        return true;
    }
    public bool Move(DefinitionObject item, int offset) => MoveTo(item, items.IndexOf(item) + offset);
    public void SortByName()
    {
        var sorted = ByName().ToArray();
        items.Clear();
        items.AddRange(sorted);
    }
    private IEnumerable<DefinitionObject> ByName() => items.OrderBy(p => p.Schema, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Saves the procedures in this order under a name. Null when plans are not offered.</summary>
    internal Func<string, IReadOnlyList<DefinitionObject>, Task>? SavePlan { get; init; }
    internal Func<IEnumerable<string>> PlanNames { get; init; } = () => [];
    public string PlanName { get; set; } = "";
    /// <summary>Whether saving replaces a plan.</summary>
    public bool PlanExists => PlanNames().Contains(PlanName.Trim(), StringComparer.OrdinalIgnoreCase);
    public bool Saving { get; private set; }
    /// <summary>The name and the order saved last.</summary>
    private (string Name, DefinitionObject[] Items)? saved;
    public bool Saved => saved is { } last && last.Name == PlanName.Trim() && last.Items.SequenceEqual(items);
    public Exception? Error { get; private set; }

    public async Task SaveAsync()
    {
        if (Saving || SavePlan == null) return;
        Saving = true; Error = null;
        var (name, order) = (PlanName.Trim(), items.ToArray());
        try { await SavePlan(name, order); saved = (name, order); }
        catch (Exception ex) { ErrorLog.Write("Saving a run plan failed", ex); Error = ex; }
        finally { Saving = false; }
    }
}
