using DataPieMaui.Services.Shared;

namespace DataPieMaui.Services;

internal sealed class ProcedurePlanStore(string path) : PlanStore<ProcedurePlan>(path, "ProcedurePlan")
{
    protected override bool Complete(ProcedurePlan plan) => plan.Items is { } items && items.All(item => item is { Name: not null });
}