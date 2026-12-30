using DataPieCore;
using DBUtil;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

public sealed record ProcedurePlanItem(string? Schema, string Name);
/// <summary>Procedures without parameters in the order in which they run.</summary>
public sealed record ProcedurePlan(IReadOnlyList<ProcedurePlanItem> Items);

/// <summary>Manages saved sets of procedures and selects them again.</summary>
internal sealed class ProcedurePlanService(WorkspaceContext context) : WorkspacePageActions(context)
{
    public IReadOnlyList<SavedPlan<ProcedurePlan>> Plans { get; private set; } = [];
    public int PlanId { get; private set; }
    public SavedPlan<ProcedurePlan>? CurrentPlan => Plans.FirstOrDefault(p => p.Id == PlanId);
    /// <summary>Procedures of the current plan that cannot run: they are gone or have parameters now.</summary>
    public IReadOnlyList<string> Missing { get; private set; } = [];
    private ProcedurePlanStore Store => new(Context.StorePath);

    /// <summary>Another database has other plans.</summary>
    internal void Reset() { Plans = []; PlanId = 0; Missing = []; }

    public async Task LoadPlansAsync()
    {
        if (Database.Connection is not { } connection) return;
        var plans = await Task.Run(() => Store.Load(connection.Key));
        if (ReferenceEquals(connection, Database.Connection)) Plans = plans;
    }

    /// <summary>Selects the procedures of a plan in its order. 0 leaves the plan and clears the selection.</summary>
    public void SelectPlan(int id)
    {
        if (State.Busy) return;
        var saved = Plans.FirstOrDefault(p => p.Id == id);
        foreach (var item in Context.Procedures) item.Selected = false;
        var missing = new List<string>();
        foreach (var entry in saved?.Plan.Items ?? [])
        {
            if (Context.Procedures.FirstOrDefault(p => p.Schema == entry.Schema && p.Name == entry.Name) is { DefinitionObject.HasParameters: false } item) item.Selected = true;
            else missing.Add(string.IsNullOrEmpty(entry.Schema) || Type == DatabaseTypes.SQLite ? entry.Name : entry.Schema + "." + entry.Name);
        }
        PlanId = saved?.Id ?? 0;
        Missing = missing;
        Context.Notify();
    }

    /// <summary>Saves the procedures in this order. Replaces a plan with the same name.</summary>
    public async Task SaveAsync(string name, IReadOnlyList<DefinitionObject> procedures)
    {
        var connection = Database.Connection ?? throw new UserException("Connect to a database first.", "请先连接数据库。");
        name = name.Trim();
        if (name.Length == 0) throw new UserException("Enter a plan name.", "请输入方案名称。");
        var plan = new ProcedurePlan(procedures.Select(p => new ProcedurePlanItem(p.Schema, p.Name)).ToArray());
        PlanId = await Task.Run(() => Store.Save(connection.Key, name, plan));
        Missing = [];
        await LoadPlansAsync();
    }

    /// <summary>Deletes the current plan. The selection stays.</summary>
    public Task DeletePlanAsync() => RunAsync("Delete run plan", async watch =>
    {
        if (CurrentPlan is not { } plan) return;
        if (!await Dialogs.ConfirmAsync("Delete run plan", $"Delete the plan {plan.Name}? The stored procedures themselves are kept.", "Delete",
            "删除执行方案", $"将删除方案“{plan.Name}”。存储过程本身不受影响。", "删除", danger: true)) return;
        watch.Start();
        await Task.Run(() => Store.Delete(plan.Id));
        PlanId = 0; Missing = [];
        await LoadPlansAsync();
        State.SetStatus("Run plan deleted: " + plan.Name, "已删除执行方案：" + plan.Name);
    });
}