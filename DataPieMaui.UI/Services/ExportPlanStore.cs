using DataPieMaui.Services.Shared;

namespace DataPieMaui.Services;

internal sealed class ExportPlanStore(string path) : PlanStore<ExportPlan>(path, "ExportPlan")
{
    protected override bool Complete(ExportPlan plan) => plan is { Items: not null, Output: not null };
}