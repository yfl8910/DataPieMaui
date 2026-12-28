using DataPieCore;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

/// <summary>Exports the selected tables and views and manages export plans.</summary>
public sealed class ExportService(WorkspaceContext context)
{
    public ExportOutput Output { get; private set; } = new();
    /// <summary>Files written by the last export.</summary>
    public IReadOnlyList<string> Files { get; private set; } = [];
    internal TimeSpan Elapsed { get; private set; }
    public IReadOnlyList<SavedExportPlan> Plans { get; private set; } = [];
    public int PlanId { get; private set; }
    /// <summary>Objects of the current plan that the database no longer has.</summary>
    public IReadOnlyList<string> Missing { get; private set; } = [];
    private ExportPlanStore Store => new(context.StorePath);
    private DatabaseConnectionInfo Connection => context.Database.Connection ?? throw new UserException("Connect to a database first.", "请先连接数据库。");
    private IEnumerable<SelectableObject> Selected => context.Exports.Where(x => x.Selected);

    /// <summary>Another database starts without choices or plans.</summary>
    internal void Reset()
    {
        Output = NewOutput(); ClearFiles(); Plans = []; PlanId = 0; Missing = [];
    }
    // Starts with the Excel writer chosen on the export page.
    private ExportOutput NewOutput() => new() { Engine = context.Form.ExcelExportMode, Style = context.Form.ExcelStyle };
    internal void ClearFiles() { Files = []; Elapsed = TimeSpan.Zero; }
    /// <summary>Starts a custom export.</summary>
    internal void Begin()
    {
        ClearFiles();
        if (PlanId == 0 && Content([], Output) == Content([], new() { Engine = Output.Engine, Style = Output.Style })) Output = NewOutput();
    }

    /// <summary>Settings that are neither exported nor saved. A plain selection is quickly made again and does not count.</summary>
    internal bool HasUnsavedSettings => Files.Count == 0 && (PlanId != 0 ? IsPlanModified
        : Selected.Any(x => !x.Export.IsDefault) || Content([], Output) != Content([], NewOutput()));

    /// <summary>Ends a custom export: clears the selected objects and every setting. Saved plans stay. Returns false when the user keeps editing.</summary>
    public async Task<bool> CloseAsync()
    {
        if (context.State.Busy || context.Dialogs.Current != null) return false;
        if (HasUnsavedSettings && !await context.Dialogs.ConfirmAsync("Close custom export", "The selected objects and their settings have not been exported or saved. Closing clears them.", "Clear and close",
            "关闭自定义导出", "这次的设置还没有导出，也没有保存。关闭后，已选对象和设置会清空。", "清空并关闭", danger: true, cancel: "Keep editing", chineseCancel: "继续编辑")) return false;
        Clear();
        context.Notify();
        return true;
    }

    private void Clear()
    {
        foreach (var item in context.Exports) { item.Selected = false; item.Export = new(); }
        Output = NewOutput(); ClearFiles(); PlanId = 0; Missing = [];
    }

    private ExportQuery Query(SelectableObject item) => new(Connection.DatabaseType, item.Schema, item.Name);
    public Task LoadColumnsAsync(SelectableObject item) => item.Export.Available != null ? Task.CompletedTask
        : context.Operations.RunReadAsync("Read fields", async watch =>
        {
            watch.Start();
            item.Export.Available = await Task.Run(() => { using var access = context.Database.OpenAccess(); return Query(item).ReadColumns(access); });
        });

    /// <summary>The dialog disables its own controls during an export, so that the export can be canceled there.</summary>
    internal bool DialogOpen { get; set; }

    /// <summary>Checks the settings of one object without reading its data.</summary>
    public ExportException? Check(SelectableObject item)
    {
        var settings = item.Export;
        try { Query(item).Build(settings.Available!, settings.Columns, settings.Filter, settings.Rows, DateTime.Now); return null; }
        catch (ExportException ex) { return ex; }
    }

    // Both spellings work, so that a plan survives a change of language.
    private static string Expand(string template, DateTime now, string name) => FileNames.SafeFileName(template
        .Replace("{日期}", "{date}").Replace("{时间}", "{time}").Replace("{名称}", "{name}")
        .Replace("{date}", now.ToString("yyyy-MM-dd")).Replace("{time}", now.ToString("HHmmss")).Replace("{name}", name));
    private string Extension => Output.Csv ? ".csv" : ".xlsx";
    private string FileName(string name, DateTime now) => (Output.OnePerObject
        ? Expand(string.IsNullOrWhiteSpace(Output.ItemName) ? "{name}" : Output.ItemName.Trim(), now, name)
        : Expand(string.IsNullOrWhiteSpace(Output.FileName) ? Connection.DisplayName + "_{date}" : Output.FileName.Trim(), now, Connection.DisplayName)) + Extension;
    public string ExampleFileName => context.Database.Connection == null ? "" : FileName(Selected.FirstOrDefault()?.Name ?? "Orders", DateTime.Now);

    public Task ExportAsync() => context.Operations.RunAsync("Batch export", async watch =>
    {
        var items = Selected.ToArray();
        if (items.Length == 0) throw new ExportException("Select the tables or views to export.", "请选择要导出的表或视图。");
        ClearFiles();
        var output = Output.Copy();
        var now = DateTime.Now;
        if (string.IsNullOrWhiteSpace(output.Folder))
        {
            if (await context.Desktop.FolderAsync() is not { } folder) return;
            Output.Folder = output.Folder = folder;
        }
        string directory = output.Folder.Trim();
        if (!Path.IsPathFullyQualified(directory) || !await PathCheck.RunAsync(() => Directory.Exists(directory)))
            throw new ExportException("The destination folder does not exist: " + directory, "保存文件夹不存在：" + directory);
        var duplicates = items.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = items.Select(item => duplicates.Contains(item.Name) ? item.DisplayName : item.Name).ToArray();
        string[] files = output.OnePerObject ? names.Select(name => Path.GetFullPath(Path.Combine(directory, FileName(name, now)))).ToArray()
            : [Path.GetFullPath(Path.Combine(directory, FileName("", now)))];
        if (files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            throw new ExportException("Several objects would be written to the same file. Add {name} to the file name, or export them to different folders.", "多个对象会写入同一个文件。请在文件名中加入 {名称}，或分别导出到不同文件夹。");
        // Report wrong settings before asking to replace anything.
        var sources = await Task.Run(() => items.Zip(names, (item, name) => (Name: name, Query: BuildQuery(item, now))).ToArray());
        var existing = await PathCheck.RunAsync(() => files.Where(File.Exists).ToArray());
        if (existing.Length > 0)
        {
            string list = string.Join("\n", existing.Take(5).Select(Path.GetFileName)) + (existing.Length > 5 ? "\n…" : "");
            if (!await context.Dialogs.ConfirmAsync("Replace files", $"The destination already contains {existing.Length} of these files:\n{list}", "Replace",
                "替换文件", $"目标文件夹中已有 {existing.Length} 个同名文件：\n{list}", "替换")) return;
            foreach (var file in existing) EnsureNotOpen(file);
        }
        watch.Start();
        var progress = new Progress<int>(index =>
        {
            // Late reports are ignored.
            if (context.Operations.CanCancel) context.State.SetStatus($"Exporting {names[index]} ({index + 1} of {names.Length})…", $"正在导出 {names[index]}（{index + 1} / {names.Length}）…");
        });
        await context.Operations.ExportAsync(cancellation => OutputFile.WriteAll(files, temporary => Write(output, sources, temporary, progress, cancellation)));
        watch.Stop();
        Elapsed = watch.Elapsed;
        Files = files;
        context.State.SetExported("Batch export", "批量导出", Elapsed, files);
    });

    private string BuildQuery(SelectableObject item, DateTime now)
    {
        var settings = item.Export;
        if (settings.IsDefault) return TableSelection.SelectAll(item, Connection.DatabaseType);
        using var access = context.Database.OpenAccess();
        var query = Query(item);
        // Fields may have changed since the settings were opened.
        string sql = query.Build(query.ReadColumns(access), settings.Columns, settings.Filter, settings.Rows, now);
        query.CheckDates(access, settings.Filter);
        return sql;
    }

    private static void EnsureNotOpen(string path)
    {
        try { using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ExportException("The file is open in another program or cannot be changed: " + path, "文件正被其他程序打开，或无法修改：" + path);
        }
    }

    private void Write(ExportOutput output, (string Name, string Query)[] sources, string[] files, IProgress<int> progress, CancellationToken cancellation)
    {
        using var access = context.Database.OpenAccess();
        for (int i = 0; i < files.Length; i++)
        {
            if (output.Csv)
            {
                progress.Report(i);
                using var reader = access.GetDataReader(sources[i].Query, cancellation);
                try { CsvExporter.SaveCsv(reader, files[i], output.Encoding, output.Separator.Single()); }
                catch (System.Text.EncoderFallbackException)
                {
                    throw new ExportException($"{sources[i].Name} contains characters that GBK cannot store. Choose UTF-8.", $"{sources[i].Name} 中有 GBK 无法保存的字符，请改用 UTF-8。");
                }
                continue;
            }
            var sheets = output.Separate ? [sources[i]] : sources;
            if (output.Engine == "mini") { progress.Report(i); ExcelIO.ExportSheetsWithMiniExcel(sheets, files[i], access, cancellation); continue; }
            using var workbook = new ExcelExporter(files[i]);
            for (int sheet = 0; sheet < sheets.Length; sheet++)
            {
                progress.Report(output.Separate ? i : sheet);
                using var reader = access.GetDataReader(sheets[sheet].Query, cancellation);
                workbook.WriteSheet(sheets[sheet].Name, reader, ExcelExportOptions.For(output.Engine == "formatted" ? output.Style : null));
            }
            workbook.Complete();
        }
    }

    /// <summary>Opens the file named in the status message, or shows it in its folder. The message stays, so that both can be used.</summary>
    public async Task OpenReportedAsync(bool folder)
    {
        var files = context.State.StatusFiles;
        if (files.Count == 0) return;
        try
        {
            await context.Desktop.OpenFileAsync(files.FirstOrDefault(File.Exists)
                ?? throw new ExportException("The file was moved or deleted: " + files[0], "文件已被移动或删除：" + files[0]), folder);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Open exported file failed", ex);
            if (context.Dialogs.Current == null) await context.Dialogs.AlertAsync("The file could not be opened", ex.Message, "无法打开文件", ex.Chinese());
        }
    }

    public Task OpenAsync(bool folder) => context.Operations.RunAsync(folder ? "Open folder" : "Open file", async watch =>
    {
        if (Files.Count == 0) return;
        if (!File.Exists(Files[0])) throw new ExportException("The file was moved or deleted: " + Files[0], "文件已被移动或删除：" + Files[0]);
        watch.Start();
        await context.Desktop.OpenFileAsync(Files[0], folder);
    });

    public async Task LoadPlansAsync()
    {
        if (context.Database.Connection is not { } connection) return;
        var plans = await Task.Run(() => Store.Load(connection.Key));
        if (ReferenceEquals(connection, context.Database.Connection)) Plans = plans;
    }

    private static string Content(IEnumerable<ExportPlanItem> items, ExportOutput output) => System.Text.Json.JsonSerializer.Serialize(
        new ExportPlan(items.OrderBy(x => x.Kind + "|" + x.Schema + "|" + x.Name, StringComparer.Ordinal).ToArray(), output));
    private ExportPlanItem[] SelectedItems() => Selected.Select(x => new ExportPlanItem(x.Kind, x.Schema, x.Name, Copy(x.Export))).ToArray();
    private SelectableObject? Find(ExportPlanItem entry) => context.Exports.FirstOrDefault(x => x.Kind == entry.Kind && x.Schema == entry.Schema && x.Name == entry.Name);
    /// <summary>Whether the current choices differ from the chosen plan, ignoring objects that no longer exist.</summary>
    public bool IsPlanModified => Plans.FirstOrDefault(p => p.Id == PlanId) is { } saved
        && Content(saved.Plan.Items.Where(x => Find(x) != null), saved.Plan.Output) != Content(SelectedItems(), Output);

    /// <summary>Asks before losing unsaved changes or the current selection. Returns whether the plan was chosen.</summary>
    public async Task<bool> SelectPlanAsync(int id)
    {
        bool chosen = false;
        await context.Operations.RunAsync("Choose export plan", async watch =>
        {
            string name = Plans.FirstOrDefault(p => p.Id == id)?.Name ?? "";
            int count = Selected.Count();
            if (IsPlanModified)
            {
                string current = Plans.First(p => p.Id == PlanId).Name;
                if (!await context.Dialogs.ConfirmAsync("Discard changes", $"The plan {current} has unsaved changes. Discard them and {(id == 0 ? "start without a plan" : "open " + name)}?", "Discard",
                    "放弃修改", $"方案“{current}”有未保存的修改。要放弃修改并{(id == 0 ? "切换到“不使用方案”" : $"打开“{name}”")}吗？", "放弃修改", danger: true)) return;
            }
            else if (id != 0 && PlanId == 0 && count > 0 && !await context.Dialogs.ConfirmAsync("Replace selection", $"Opening {name} replaces the {Plural.Of(count, "selected object")} and their export settings.", "Open plan",
                "替换已选对象", $"打开“{name}”会替换当前已选的 {count} 个对象及其导出设置。", "打开方案")) return;
            watch.Start();
            SelectPlan(id); chosen = true;
        });
        return chosen;
    }

    private void SelectPlan(int id)
    {
        var saved = Plans.FirstOrDefault(p => p.Id == id);
        Clear();
        if (saved == null) { context.Notify(); return; }
        PlanId = saved.Id;
        var missing = new List<string>();
        foreach (var entry in saved.Plan.Items)
        {
            if (Find(entry) is not { } item) { missing.Add(string.IsNullOrEmpty(entry.Schema) || Connection.DatabaseType == DatabaseTypes.SQLite ? entry.Name : entry.Schema + "." + entry.Name); continue; }
            item.Selected = true; item.Export = Copy(entry.Settings);
        }
        Missing = missing;
        Output = saved.Plan.Output.Copy();
        context.Notify();
    }

    private static ExportSettings Copy(ExportSettings source) => new()
    { Columns = source.Columns, FilterColumn = source.FilterColumn, Operation = source.Operation, Value = source.Value, EndValue = source.EndValue, Rows = source.Rows };

    /// <summary>Returns whether the plan was saved.</summary>
    public async Task<bool> SavePlanAsync(string name)
    {
        bool done = false;
        await context.Operations.RunAsync("Save export plan", async watch =>
        {
            name = name.Trim();
            if (name.Length == 0) throw new ExportException("Enter a plan name.", "请输入方案名称。");
            var items = SelectedItems();
            if (items.Length == 0) throw new ExportException("Select the tables or views to export.", "请选择要导出的表或视图。");
            if (Plans.Any(p => p.Id != PlanId && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                && !await context.Dialogs.ConfirmAsync("Replace export plan", $"A plan named {name} already exists.", "Replace", "替换导出方案", $"已有名为“{name}”的方案，要替换吗？", "替换")) return;
            watch.Start();
            string database = Connection.Key;
            var plan = new ExportPlan(items, Output.Copy());
            PlanId = await Task.Run(() => Store.Save(database, name, plan));
            await LoadPlansAsync();
            Missing = []; done = true;
            context.State.SetStatus("Export plan saved: " + name, "已保存导出方案：" + name);
        });
        return done;
    }

    public Task DeletePlanAsync() => context.Operations.RunAsync("Delete export plan", async watch =>
    {
        if (Plans.FirstOrDefault(p => p.Id == PlanId) is not { } plan) return;
        if (!await context.Dialogs.ConfirmAsync("Delete export plan", $"Delete the plan {plan.Name}? The selected objects and settings are cleared as well. Exported files are kept.", "Delete", "删除导出方案", $"将删除方案“{plan.Name}”，并清空已选对象和设置。已导出的文件不受影响。", "删除", danger: true)) return;
        watch.Start();
        await Task.Run(() => Store.Delete(plan.Id));
        Clear();
        await LoadPlansAsync();
    });
}
