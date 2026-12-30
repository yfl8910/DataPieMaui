using System.Text.Json;
using DataPieCore;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

/// <summary>Manages saved export plans and the custom export choices they restore.</summary>
internal sealed class ExportPlanService(WorkspaceContext context, ExportService export) : WorkspacePageActions(context)
{
    public IReadOnlyList<SavedPlan<ExportPlan>> Plans { get; private set; } = [];
    public int PlanId { get; private set; }
    public SavedPlan<ExportPlan>? CurrentPlan => Plans.FirstOrDefault(p => p.Id == PlanId);
    /// <summary>Objects of the current plan that the database no longer has.</summary>
    public IReadOnlyList<string> Missing { get; private set; } = [];
    private ExportPlanStore Store => new(Context.StorePath);
    private DatabaseConnectionInfo Connection => Database.Connection ?? throw new UserException("Connect to a database first.", "请先连接数据库。");
    private IEnumerable<SelectableObject> Selected => Context.Exports.Where(x => x.Selected);

    /// <summary>Another database starts without choices or plans.</summary>
    internal void Reset()
    {
        ResetSelection();
        Plans = [];
    }
    // Starts with the Excel writer chosen on the export page.
    private ExportOutput NewOutput() => new() { Engine = Context.Form.ExcelExportMode, Style = Context.Form.ExcelStyle };
    /// <summary>Starts a custom export.</summary>
    internal void Begin()
    {
        export.ClearFiles();
        if (PlanId == 0 && Content([], export.Output) == Content([], new() { Engine = export.Output.Engine, Style = export.Output.Style })) export.Output = NewOutput();
    }

    /// <summary>Settings that are neither exported nor saved. A plain selection is quickly made again and does not count.</summary>
    internal bool HasUnsavedSettings => export.Files.Count == 0 && (PlanId != 0 ? IsPlanModified
        : Selected.Any(x => !x.Export.IsDefault) || Content([], export.Output) != Content([], NewOutput()));

    /// <summary>Ends a custom export: clears the selected objects and every setting. Saved plans stay. Returns false when the user keeps editing.</summary>
    public async Task<bool> CloseAsync()
    {
        if (State.Busy || Dialogs.Current != null) return false;
        if (HasUnsavedSettings && !await Dialogs.ConfirmAsync("Close custom export", "The selected objects and their settings have not been exported or saved. Closing clears them.", "Clear and close",
            "关闭自定义导出", "这次的设置还没有导出，也没有保存。关闭后，已选对象和设置会清空。", "清空并关闭", danger: true, cancel: "Keep editing", chineseCancel: "继续编辑")) return false;
        ClearChoices();
        Context.Notify();
        return true;
    }

    private void ClearChoices()
    {
        foreach (var item in Context.Exports) { item.Selected = false; item.Export = new(); }
        ResetSelection();
    }

    private void ResetSelection()
    {
        export.Output = NewOutput();
        export.ClearFiles();
        PlanId = 0;
        Missing = [];
    }

    public async Task LoadPlansAsync()
    {
        if (Database.Connection is not { } connection) return;
        var plans = await Task.Run(() => Store.Load(connection.Key));
        if (ReferenceEquals(connection, Database.Connection)) Plans = plans;
    }

    private static string Content(IEnumerable<ExportPlanItem> items, ExportOutput output) => JsonSerializer.Serialize(
        new ExportPlan(items.OrderBy(x => x.Kind + "|" + x.Schema + "|" + x.Name, StringComparer.Ordinal).ToArray(), output));
    private ExportPlanItem[] SelectedItems() => Selected.Select(x => new ExportPlanItem(x.Kind, x.Schema, x.Name, Copy(x.Export))).ToArray();
    private SelectableObject? Find(ExportPlanItem entry) => Context.Exports.FirstOrDefault(x => x.Kind == entry.Kind && x.Schema == entry.Schema && x.Name == entry.Name);
    /// <summary>Whether the current choices differ from the chosen plan, ignoring objects that no longer exist.</summary>
    public bool IsPlanModified => CurrentPlan is { } saved
        && Content(saved.Plan.Items.Where(x => Find(x) != null), saved.Plan.Output) != Content(SelectedItems(), export.Output);

    /// <summary>Asks before losing unsaved changes or the current selection. Returns whether the plan was chosen.</summary>
    public async Task<bool> SelectPlanAsync(int id)
    {
        bool chosen = false;
        await RunAsync("Choose export plan", async watch =>
        {
            string name = Plans.FirstOrDefault(p => p.Id == id)?.Name ?? "";
            int count = Selected.Count();
            if (IsPlanModified)
            {
                string current = Plans.First(p => p.Id == PlanId).Name;
                if (!await Dialogs.ConfirmAsync("Discard changes", $"The plan {current} has unsaved changes. Discard them and {(id == 0 ? "start without a plan" : "open " + name)}?", "Discard",
                    "放弃修改", $"方案“{current}”有未保存的修改。要放弃修改并{(id == 0 ? "切换到“不使用方案”" : $"打开“{name}”")}吗？", "放弃修改", danger: true)) return;
            }
            else if (id != 0 && PlanId == 0 && count > 0 && !await Dialogs.ConfirmAsync("Replace selection", $"Opening {name} replaces the {Plural.Of(count, "selected object")} and their export settings.", "Open plan",
                "替换已选对象", $"打开“{name}”会替换当前已选的 {count} 个对象及其导出设置。", "打开方案")) return;
            watch.Start();
            SelectPlan(id); chosen = true;
        });
        return chosen;
    }

    private void SelectPlan(int id)
    {
        var saved = Plans.FirstOrDefault(p => p.Id == id);
        ClearChoices();
        if (saved == null) { Context.Notify(); return; }
        PlanId = saved.Id;
        var missing = new List<string>();
        foreach (var entry in saved.Plan.Items)
        {
            if (Find(entry) is not { } item)
            {
                missing.Add(string.IsNullOrEmpty(entry.Schema) || Connection.DatabaseType == DatabaseTypes.SQLite ? entry.Name : entry.Schema + "." + entry.Name);
                continue;
            }
            item.Selected = true;
            item.Export = Copy(entry.Settings);
        }
        Missing = missing;
        export.Output = saved.Plan.Output.Copy();
        Context.Notify();
    }

    private static ExportSettings Copy(ExportSettings source) => new()
    { Columns = source.Columns, FilterColumn = source.FilterColumn, Operation = source.Operation, Value = source.Value, EndValue = source.EndValue, Rows = source.Rows };

    /// <summary>Returns whether the plan was saved.</summary>
    public async Task<bool> SavePlanAsync(string name)
    {
        bool done = false;
        await RunAsync("Save export plan", async watch =>
        {
            name = name.Trim();
            if (name.Length == 0) throw new ExportException("Enter a plan name.", "请输入方案名称。");
            var items = SelectedItems();
            if (items.Length == 0) throw new ExportException("Select the tables or views to export.", "请选择要导出的表或视图。");
            if (Plans.Any(p => p.Id != PlanId && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                && !await Dialogs.ConfirmAsync("Replace export plan", $"A plan named {name} already exists.", "Replace", "替换导出方案", $"已有名为“{name}”的方案，要替换吗？", "替换")) return;
            watch.Start();
            string database = Connection.Key;
            var plan = new ExportPlan(items, export.Output.Copy());
            PlanId = await Task.Run(() => Store.Save(database, name, plan));
            await LoadPlansAsync();
            Missing = []; done = true;
            State.SetStatus("Export plan saved: " + name, "已保存导出方案：" + name);
        });
        return done;
    }

    public Task DeletePlanAsync() => RunAsync("Delete export plan", async watch =>
    {
        if (CurrentPlan is not { } plan) return;
        if (!await Dialogs.ConfirmAsync("Delete export plan", $"Delete the plan {plan.Name}? The selected objects and settings are cleared as well. Exported files are kept.", "Delete", "删除导出方案", $"将删除方案“{plan.Name}”，并清空已选对象和设置。已导出的文件不受影响。", "删除", danger: true)) return;
        watch.Start();
        await Task.Run(() => Store.Delete(plan.Id));
        ClearChoices();
        await LoadPlansAsync();
    });
}
