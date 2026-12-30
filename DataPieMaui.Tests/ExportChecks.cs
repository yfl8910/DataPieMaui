using System.Data.SQLite;
using System.Text;
using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DataPieMaui.ViewModels;
using DBUtil;
using DataPieMaui.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Data.SqlClient;

internal static class ExportChecks
{
    private static readonly DateTime Now = new(2026, 1, 15, 9, 30, 0);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Rejected(Action action, string text)
    {
        try { action(); }
        catch (ExportException ex) when (ex.Message.Contains(text) && ex.ChineseMessage.Length > 0) { return; }
        throw new Exception("Not rejected: " + text);
    }

    private static string Ids(IDbAccess access, ExportQuery query, ExportFilter? filter, int? rows = null)
    {
        query.CheckDates(access, filter);
        using var reader = access.GetDataReader(query.Build(query.ReadColumns(access), ["Id"], filter, rows, Now));
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetValue(0).ToString()!);
        return string.Join(",", ids.Order());
    }

    private static void Filters(IDbAccess access, ExportQuery query)
    {
        void Expect(string expected, string column, string operation, string value = "", string end = "")
        {
            string actual = Ids(access, query, new(column, operation, value, end));
            Check(actual == expected, $"{column} {operation} {value} => {actual}, expected {expected}");
        }
        Expect("1", "Name]`\"x", "Equals", "O'Brien"); Expect("2", "Name]`\"x", "Contains", "50%"); Expect("3", "Name]`\"x", "IsNull"); Expect("1,2,4", "Name]`\"x", "IsNotNull");
        Expect("", "Name]`\"x", "Equals", "' OR 1=1 --");
        Expect("2,3,4", "Amount", "GreaterOrEqual", "10.5"); Expect("1", "Amount", "LessOrEqual", "-1"); Expect("2", "Amount", "Equals", "10.5");
        // 1: 2025-12-31 23:59, 2: 2026-01-01, 3: 2026-01-15 08:00, 4: 2026-02-01
        Expect("1", "Day", "LastMonth"); Expect("2,3", "Day", "ThisMonth"); Expect("3", "Day", "Today"); Expect("", "Day", "Yesterday");
        Expect("2,3,4", "Day", "ThisYear"); Expect("1", "Day", "LastYear"); Expect("1,2", "Day", "DateRange", "2025-12-31", "2026-01-01");
        Check(Ids(access, query, null, 2).Split(',').Length == 2, "Row limit was ignored");
        Rejected(() => Ids(access, query, new("Amount", "Equals", "1 OR 1=1")), "not valid"); Rejected(() => Ids(access, query, new("Amount", "Contains", "1")), "condition");
        Rejected(() => Ids(access, query, new("Day", "DateRange", "2026-02-01", "2026-01-01")), "start and end"); Rejected(() => Ids(access, query, new("Amount", "Equals")), "enter a filter value");
        Rejected(() => Ids(access, query, new("Gone", "IsNull")), "Gone"); var columns = query.ReadColumns(access);
        Rejected(() => query.Build(columns, [], null, null, Now), "at least one"); Rejected(() => query.Build(columns, ["Id", "Old"], null, null, Now), "Old");
    }

    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        root = Path.Combine(root, "export"); Directory.CreateDirectory(root);
        string path = Path.Combine(root, "data.db"), connection = new DBConfig { ProviderName = "SQLITE", DataBase = path }.GetConstring();
        SQLiteConnection.CreateFile(path);
        void Execute(string sql) { using var access = DbAccessFactory.Create(connection, "SQLITE"); access.ExecuteSql(sql); }
        Execute("""
            CREATE TABLE Orders(Id INTEGER PRIMARY KEY, "Name]`""x" TEXT, Amount REAL, Day TEXT);
            INSERT INTO Orders VALUES(1,'O''Brien',-1,'2025-12-31 23:59:00'),(2,'50% off',10.5,'2026-01-01'),(3,NULL,20,'2026-01-15 08:00:00'),(4,'500',30,'2026-02-01');
            CREATE VIEW Totals AS SELECT Id, Amount * 2 AS Twice FROM Orders;
            CREATE TABLE Mixed(Id INTEGER, Day DATETIME); INSERT INTO Mixed VALUES(1,'2026-01-02'),(2,'2026/1/3');
            CREATE TABLE Words(Id INTEGER, Word TEXT); INSERT INTO Words VALUES(1,'中文;a,b'),(2,'😀');
            """);
        await test("Export filters select fields, values, relative dates and row limits in SQLite", () =>
        {
            using var access = DbAccessFactory.Create(connection, "SQLITE");
            Filters(access, new("SQLITE", null, "Orders"));
            var view = new ExportQuery("SQLITE", null, "Totals");
            Check(view.ReadColumns(access)[1].Kind == "Number" && Ids(access, view, new("Twice", "GreaterOrEqual", "40")) == "3,4", "Computed view column was not filtered as a number");
            Rejected(() => Ids(access, new("SQLITE", null, "Mixed"), new("Day", "ThisMonth")), "2026/1/3");
            return Task.CompletedTask;
        });
        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server) await test("Export filters work in SQL Server, also on a read-only connection", () => { SqlServer(server); return Task.CompletedTask; });

        var desktop = new Desktop();
        string store = Path.Combine(root, "store.db");
        async Task<WorkspaceContext> Open()
        {
            var context = new WorkspaceController(desktop, store).Context;
            await context.Database.ConnectAsync(new("SQLITE", connection, "Shop")); context.State.DatabaseType = "SQLITE"; context.LoadExportObjects(false);
            await context.ExportPlans.LoadPlansAsync();
            return context;
        }
        async Task<WorkspaceDialog> Dialog(WorkspaceContext context)
        {
            for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
            return context.Dialogs.Current ?? throw new Exception("Dialog did not open");
        }
        SelectableObject Item(WorkspaceContext context, string name) => context.Exports.Single(x => x.Name == name);
        await test("The chosen Excel writer is reported for saving and used by every other Excel export", async () =>
        {
            var context = await Open(); var saved = new List<string>(); context.Form.ExcelExportModeChanged += saved.Add;
            bool Formatted(string path)
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(path);
                using var reader = new StreamReader(zip.Entries.First(e => e.FullName.EndsWith("sheet1.xml")).Open());
                return reader.ReadToEnd().Contains("showGridLines=\"0\"");
            }
            var orders = context.Database.Schema!.Tables.Single(t => t.Name == "Orders");
            foreach (string mode in new[] { "formatted", "mini", "unknown" })
            {
                context.Form.ExcelExportMode = mode; bool formatted = mode == "formatted";
                string table = Path.Combine(root, mode + "-table.xlsx"), query = Path.Combine(root, mode + "-query.xlsx"), edited = Path.Combine(root, mode + "-editor.xlsx");
                desktop.Save = table; await context.TableActions.ExportExcelAsync(orders);
                await context.Preview.LoadAsync(context.Results, "SELECT * FROM Orders", "Orders", new System.Diagnostics.Stopwatch());
                desktop.Save = query; await context.Preview.ExportAsync(context.Results, context.Results.Current!, csv: false);
                TableEditorSession.Open(connection, "SQLITE", "", "Orders").ExportExcel(edited, context.Form.ExportStyle);
                Check(new[] { table, query, edited }.All(path => Formatted(path) == formatted), mode + " was not applied to all exports");
                context.ExportPlans.Begin(); Check(context.Exporting.Output.Engine == context.Form.ExcelExportMode && !context.ExportPlans.HasUnsavedSettings, "Custom export did not start with the chosen writer");
            }
            // A plan saved before styles existed is compact.
            Check(System.Text.Json.JsonSerializer.Deserialize<ExportOutput>("{\"Engine\":\"formatted\"}")!.Style == ExcelStyle.Compact, "Older plan");
            var styles = new List<ExcelStyle>(); context.Form.ExcelStyleChanged += styles.Add;
            context.Form.ExcelStyle = ExcelStyle.Grid; Check(context.Form.ExportStyle == null, "A plain export got a style");
            context.Form.ExcelExportMode = "formatted"; saved.RemoveAt(saved.Count - 1); Check(context.Form.ExportStyle == ExcelStyle.Grid, "The style is not used");
            context.ExportPlans.Begin(); Check(context.Exporting.Output.Style == ExcelStyle.Grid && !context.ExportPlans.HasUnsavedSettings, "Custom export did not start with the chosen style");
            context.Exporting.Output.Style = ExcelStyle.Report; context.ExportPlans.Begin(); Check(context.Form.ExcelStyle == ExcelStyle.Grid, "Custom export changed the remembered style");
            context.Form.ExcelStyle = (ExcelStyle)9; Check(styles.SequenceEqual([ExcelStyle.Grid, ExcelStyle.Compact]), "Styles were not reported for saving");
            Check(saved.SequenceEqual(["formatted", "mini", "standard"]), "The writer was not reported for saving: " + string.Join(",", saved));
            desktop.Save = null;
        });
        string output = Path.Combine(root, "out"); Directory.CreateDirectory(output);

        await test("Export writes chosen fields to dated files, asks before replacing and keeps files on failure", async () =>
        {
            var context = await Open(); var export = context.Exporting; string date = DateTime.Now.ToString("yyyy-MM-dd");
            var orders = Item(context, "Orders"); orders.Selected = true;
            await export.LoadColumnsAsync(orders);
            orders.Export.Include(["Day"], false); Check(orders.Export.Columns!.Count == 3, "Field was not removed"); orders.Export.Include(["Day"], true); Check(orders.Export.Columns == null, "All fields were not recognized");
            orders.Export.Include(["Name]`\"x"], false); orders.Export.FilterBy("Id", "SQLITE"); Check(export.Check(orders)!.ChineseMessage.Contains("请填写筛选值"), "Incomplete filter was accepted"); orders.Export.Value = "2"; Check(export.Check(orders) == null, "Valid settings were rejected");
            await export.ExportAsync(); Check(export.Files.Count == 0 && context.State.Status == "Batch export canceled.", "Canceling the folder picker exported files");
            var folderChoice = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            desktop.FolderChoice = folderChoice.Task;
            var pickerWall = System.Diagnostics.Stopwatch.StartNew();
            var picking = export.ExportAsync();
            Check(context.State.ChoosingFile && !context.Operations.CanCancel, "Preparation started before choosing the folder");
            var pickerWait = System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(250);
            pickerWait.Stop();
            folderChoice.SetResult(output);
            await picking;
            desktop.FolderChoice = null;
            Check(pickerWall.Elapsed - export.Timing.Total >= pickerWait.Elapsed, "Export timing included the folder picker wait");
            string workbook = Path.Combine(output, $"Shop_{date}.xlsx");
            Check(export.Files.SequenceEqual([workbook]) && export.Output.Folder == output && ExcelTableSql.Sheets(workbook).SequenceEqual(["Orders"]), "Workbook name or sheet is wrong");
            string status = context.State.Status;
            Check(export.Timing.Preparation > TimeSpan.Zero && export.Timing.Writing > TimeSpan.Zero && status.StartsWith("Batch export completed in ")
                && status.Contains("Preparation ") && status.Contains("Writing ")
                && context.State.StatusFiles.SequenceEqual([workbook]) && status.EndsWith("File: " + workbook),
                "The export did not report elapsed time or the exported file: " + status);
            await export.OpenReportedAsync(folder: false); Check(desktop.Opened == (workbook, false) && context.State.Status == status && context.State.StatusFiles.Count == 1, "Opening the reported file failed or dropped the message");
            File.Move(workbook, workbook + "x"); var missing = export.OpenReportedAsync(folder: true);
            Check((await Dialog(context)).ChineseMessage!.Contains("已被移动或删除"), "A missing file was not reported"); context.Dialogs.Complete(true); await missing; File.Move(workbook + "x", workbook);
            await export.OpenAsync(folder: true); Check(desktop.Opened == (workbook, true), "Folder was not opened");
            Check(context.State.StatusFiles.Count == 0, "The next message kept the files");

            var wall = System.Diagnostics.Stopwatch.StartNew();
            var replacing = export.ExportAsync();
            Check((await Dialog(context)).Title == "Replace files" && !context.Operations.CanCancel, "Preparation was still active during confirmation");
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(250);
            waiting.Stop();
            context.Dialogs.Complete(true);
            await replacing;
            Check(wall.Elapsed - export.Timing.Total >= waiting.Elapsed, "Export timing included the overwrite confirmation wait");

            Item(context, "Totals").Selected = true; export.Output.Separate = true; await export.ExportAsync();
            Check(export.Files.Select(Path.GetFileName).SequenceEqual(["Orders.xlsx", "Totals.xlsx"]), "Separate workbooks are wrong");
            Check(context.State.StatusFiles.Count == 2 && context.State.Status.EndsWith("2 files in " + output) && context.State.ChineseStatus!.EndsWith("共 2 个文件，保存在 " + output), "Several files are reported wrongly: " + context.State.Status);
            export.Output.Csv = true; export.Output.ItemName = "{名称}_{日期}"; await export.ExportAsync();
            string csv = Path.Combine(output, $"Orders_{date}.csv");
            Check(File.ReadAllBytes(csv).Take(3).SequenceEqual(Encoding.UTF8.Preamble.ToArray()) && File.ReadAllText(csv) == "Id,Amount,Day\r\n2,10.5,2026-01-01\r\n", "CSV is wrong: " + File.ReadAllText(csv));

            foreach (var item in context.Exports) item.Selected = item.Name == "Words";
            export.Output.ItemName = "words"; export.Output.Separator = ";"; await export.ExportAsync();
            string words = Path.Combine(output, "words.csv"), before = File.ReadAllText(words);
            Check(before.Contains("\"中文;a,b\"") && before.Contains("😀"), "Separator was not quoted");
            export.Output.Encoding = "gbk"; var running = export.ExportAsync();
            Check((await Dialog(context)).Message.Contains("words.csv"), "Replacement was not confirmed"); context.Dialogs.Complete(true);
            for (int i = 0; i < 500 && context.Dialogs.Current?.Title != "Batch export failed"; i++) await Task.Delay(10);
            Check(context.Dialogs.Current?.ChineseMessage?.Contains("UTF-8") == true, "Unsupported GBK character was not reported"); context.Dialogs.Complete(true); await running;
            Check(File.ReadAllText(words) == before && export.Files.Count == 0 && !Directory.GetFiles(output, "~*").Any(), "A failed export changed the file or left temporary files");
            Item(context, "Words").Export = new() { Rows = 1 }; running = export.ExportAsync(); await Dialog(context); context.Dialogs.Complete(true); await running;
            Check(Encoding.GetEncoding(936).GetString(File.ReadAllBytes(words)) == "Id;Word\r\n1;\"中文;a,b\"\r\n", "GBK CSV is wrong");

            Item(context, "Orders").Selected = true; running = export.ExportAsync();
            Check((await Dialog(context)).ChineseMessage!.Contains("{名称}"), "Colliding file names were accepted"); context.Dialogs.Complete(true); await running;
            export.Output.ItemName = ""; export.Output.Folder = Path.Combine(root, "missing"); running = export.ExportAsync();
            Check((await Dialog(context)).Message.Contains("does not exist"), "Missing folder was accepted"); context.Dialogs.Complete(true); await running;
        });
        await test("Export plans restore objects, settings and output, and report missing objects", async () =>
        {
            var context = await Open(); var export = context.Exporting; var plans = context.ExportPlans;
            Check(plans.Plans.Count == 0, "Unexpected plan");
            foreach (string name in new[] { "Orders", "Mixed" }) Item(context, name).Selected = true;
            Item(context, "Orders").Export = new() { Columns = ["Id", "Day"], FilterColumn = "Day", Operation = "LastMonth", Rows = 100 };
            export.Output.Csv = true; export.Output.Folder = output; export.Output.Separator = "\t"; export.Output.ItemName = "{name}_{date}";
            Check(await plans.SavePlanAsync(" 月报 ") && plans.PlanId > 0, "Plan was not saved");
            await context.RefreshSchemaAsync();
            Check(Item(context, "Orders") is { Selected: true, Export.Rows: 100 }, "Refreshing objects lost the export settings");
            Execute("DROP TABLE Mixed");
            context = await Open(); export = context.Exporting; plans = context.ExportPlans;
            Check(plans.Plans.Single().Name == "月报" && !context.Exports.Any(x => x.Selected), "Plan was not listed after a restart");
            Check(await plans.SelectPlanAsync(plans.Plans[0].Id) && !plans.IsPlanModified, "Plan opened with changes or an unnecessary question");
            Check(context.Exports.Count(x => x.Selected) == 1 && Item(context, "Orders").Export is { Columns: ["Id", "Day"], FilterColumn: "Day", Operation: "LastMonth", Rows: 100 }
                && export.Output is { Csv: true, Separator: "\t", ItemName: "{name}_{date}" } && export.Output.Folder == output && plans.Missing.SequenceEqual(["Mixed"]), "Plan was not restored");
            // Editing the page must not change the stored plan.
            async Task<bool> Choose(int id, string title, bool accept)
            {
                var choosing = plans.SelectPlanAsync(id);
                Check((await Dialog(context)).Title == title, "Wrong question: " + context.Dialogs.Current!.Title); context.Dialogs.Complete(accept);
                return await choosing;
            }
            int monthly = plans.PlanId;
            Check(await plans.SavePlanAsync("Second") && plans.Plans.Count == 2 && !plans.IsPlanModified, "Save as failed"); int second = plans.PlanId;
            export.Output.Separator = ";"; Item(context, "Orders").Export.Rows = 5; Check(plans.IsPlanModified, "Change was not noticed");
            Check(!await Choose(monthly, "Discard changes", false) && plans.PlanId == second && Item(context, "Orders").Export.Rows == 5, "Declining lost the unsaved changes");
            Check(await Choose(monthly, "Discard changes", true) && export.Output.Separator == "\t" && Item(context, "Orders").Export.Rows == 100, "Unsaved edits changed the plan");
            Check(await plans.SelectPlanAsync(second) && !plans.IsPlanModified, "Switching unchanged plans failed"); Item(context, "Orders").Export.Rows = 5;
            Check(!await Choose(0, "Discard changes", false) && plans.PlanId == second && Item(context, "Orders") is { Selected: true, Export.Rows: 5 }, "Declining to leave a plan lost the changes");
            bool Empty() => plans.PlanId == 0 && !context.Exports.Any(x => x.Selected || !x.Export.IsDefault) && export.Output is { Csv: false, Folder: "", ItemName: "" };
            Check(await Choose(0, "Discard changes", true) && Empty(), "Leaving a changed plan kept its objects or settings");
            Check(await plans.SelectPlanAsync(second) && await plans.SelectPlanAsync(0) && Empty(), "Leaving an unchanged plan kept its objects or settings");
            Item(context, "Orders").Selected = true; Item(context, "Orders").Export.Rows = 5;
            Check(!await Choose(monthly, "Replace selection", false) && plans.PlanId == 0 && Item(context, "Orders").Export.Rows == 5, "Declining replaced the selection");
            Check(await Choose(second, "Replace selection", true), "Plan was not opened"); var removing = plans.DeletePlanAsync(); await Dialog(context); context.Dialogs.Complete(true); await removing;
            foreach (var item in context.Exports) item.Selected = item.Name == "Words";
            var saving = plans.SavePlanAsync("月报"); await Dialog(context); context.Dialogs.Complete(false); Check(!await saving && plans.Plans[0].Plan.Items.Any(x => x.Name == "Orders"), "Declined replacement changed the plan");

            var other = new WorkspaceController(desktop, store).Context; string otherPath = Path.Combine(root, "other.db"); File.Copy(path, otherPath);
            await other.Database.ConnectAsync(new("SQLITE", new DBConfig { ProviderName = "SQLITE", DataBase = otherPath }.GetConstring(), "Other")); await other.ExportPlans.LoadPlansAsync();
            Check(other.ExportPlans.Plans.Count == 0, "Plan was offered for another database");

            foreach (var item in context.Exports) item.Selected = false;
            await plans.SelectPlanAsync(plans.Plans[0].Id); var deleting = plans.DeletePlanAsync(); await Dialog(context); context.Dialogs.Complete(true); await deleting;
            Check(plans.Plans.Count == 0 && Empty(), "Plan was not deleted or its objects were kept");
        });
        await test("Closing a custom export clears its objects and settings and asks only when something would be lost", async () =>
        {
            var context = await Open(); var export = context.Exporting; var plans = context.ExportPlans; desktop.Folder = output;
            bool Cleared() => context.Exports.All(x => !x.Selected && x.Export.IsDefault) && export.Output is { Csv: false, Separate: false, Folder: "", FileName: "", ItemName: "" } && plans.PlanId == 0 && export.Files.Count == 0;
            async Task<bool> Asked(bool accept)
            {
                var closing = plans.CloseAsync(); var dialog = await Dialog(context);
                Check(dialog.Title == "Close custom export" && dialog.ChineseCancel == "继续编辑", "Wrong question"); context.Dialogs.Complete(accept); return await closing;
            }
            Item(context, "Orders").Selected = Item(context, "Totals").Selected = true;
            Check(await plans.CloseAsync() && Cleared(), "A plain selection was kept or needed a confirmation");
            Item(context, "Orders").Selected = true; Item(context, "Orders").Export.Rows = 2; export.Output.Csv = true;
            Check(!await Asked(false) && Item(context, "Orders") is { Selected: true, Export.Rows: 2 } && export.Output.Csv, "Continuing lost the settings");
            Check(await Asked(true) && Cleared(), "Settings were not cleared");
            export.Output.FileName = "x"; Check(await Asked(true) && Cleared(), "A changed file name was not noticed");
            // Exported settings are not lost work.
            Item(context, "Orders").Selected = true; Item(context, "Orders").Export.Rows = 2; export.Output.Csv = true; export.Output.ItemName = "close"; await export.ExportAsync();
            Check(export.Files.Count == 1 && await plans.CloseAsync() && Cleared() && File.Exists(Path.Combine(output, "close.csv")), "Closing after an export failed");
            // A saved plan stays available.
            Item(context, "Orders").Selected = true; Item(context, "Orders").Export.Rows = 2; Check(await plans.SavePlanAsync("Close"), "Plan was not saved"); int id = plans.PlanId;
            Check(await plans.CloseAsync() && Cleared() && plans.Plans.Any(p => p.Id == id), "Closing an unchanged plan failed");
            await plans.SelectPlanAsync(id); Check(Item(context, "Orders").Export.Rows == 2, "Closing changed the saved plan"); Item(context, "Orders").Export.Rows = 3;
            Check(!await Asked(false) && plans.PlanId == id && await Asked(true) && Cleared(), "Changed plan was closed without asking");
            context.State.Busy = true; Check(!await plans.CloseAsync(), "Closed during an operation"); context.State.Busy = false;
        });
        await test("The custom export window adds objects and saves and restores plans", async () =>
        {
            var controller = new WorkspaceController(desktop, store); var context = controller.Context;
            await context.Database.ConnectAsync(new("SQLITE", connection, "Shop")); context.State.DatabaseType = "SQLITE"; context.LoadExportObjects(false);
            await using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var click = new MouseEventArgs();
                int id = await renderer.Mount(new CascadingValue<WorkspaceController>(), new() { ["Value"] = controller, ["ChildContent"] = (RenderFragment)(builder => { builder.OpenComponent<ExportPage>(0); builder.CloseComponent(); }) });
                await renderer.Fire(id, "data-custom-export", "True", "onclick", click);
                await renderer.Fire(id, "data-add-objects", "True", "onclick", click);
                await renderer.Fire(id, "data-pick", "Orders", "onchange", new ChangeEventArgs { Value = true });
                await renderer.Fire(id, "data-pick-kind", "View", "onclick", click);
                await renderer.Fire(id, "data-pick", "Totals", "onchange", new ChangeEventArgs { Value = true });
                await renderer.Fire(id, "data-pick-done", "True", "onclick", click);
                Check(context.Exports.Where(x => x.Selected).Select(x => x.Name).SequenceEqual(["Orders", "Totals"]), "Objects were not added");
                await renderer.Fire(id, "data-new-plan", "True", "onclick", click);
                await renderer.Fire(id, "data-plan-name", "True", "oninput", new ChangeEventArgs { Value = "Window plan" });
                await renderer.Fire(id, "class", "export-plan-name", "onsubmit", EventArgs.Empty);
                int planId = context.ExportPlans.CurrentPlan is { Name: "Window plan" } saved ? saved.Id : 0;
                Check(planId > 0, "The dialog did not save its selected objects as a plan");
                await renderer.Fire(id, "data-dismiss", "True", "onclick", click);
                bool open = true; try { await renderer.Fire(id, "data-add-objects", "True", "onclick", click); } catch (Exception ex) when (ex.Message.StartsWith("Missing event")) { open = false; }
                Check(!open && !context.Exports.Any(x => x.Selected), "The window did not close or kept its selection");
                await renderer.Fire(id, "data-custom-export", "True", "onclick", click);
                await renderer.Fire(id, "id", "export-plan", "onchange", new ChangeEventArgs { Value = planId.ToString() });
                Check(context.ExportPlans.CurrentPlan?.Id == planId && context.Exports.Where(x => x.Selected).Select(x => x.Name).SequenceEqual(["Orders", "Totals"]),
                    "Reopening the saved plan did not restore the selection");
            });
        });
    }

    private static void SqlServer(string server)
    {
        string name = "DataPieExport_" + Guid.NewGuid().ToString("N")[..8];
        var builder = new SqlConnectionStringBuilder(server) { Pooling = false };
        void On(string database, string sql) { builder.InitialCatalog = database; using var db = new SqlConnection(builder.ToString()); db.Open(); using var command = new SqlCommand(sql, db); command.ExecuteNonQuery(); }
        On("master", $"CREATE DATABASE [{name}]");
        try
        {
            On(name, "CREATE SCHEMA [drop]");
            foreach (string type in new[] { "date", "datetime", "datetime2", "datetimeoffset" })
            {
                string time = type == "date" ? "" : " 08:00", late = type == "date" ? "" : " 23:59", zone = type == "datetimeoffset" ? " +08:00" : "";
                On(name, $"CREATE TABLE [drop].Orders(Id int, [Name]]`\"x] nvarchar(20), Amount decimal(9,2), Day {type}, Data xml); INSERT INTO [drop].Orders VALUES(1,N'O''Brien',-1,'2025-12-31{late}{zone}',NULL),(2,N'50% off',10.5,'2026-01-01{(zone.Length > 0 ? " 00:00" + zone : "")}',NULL),(3,NULL,20,'2026-01-15{time}{zone}',NULL),(4,N'500',30,'2026-02-01{(zone.Length > 0 ? " 00:00" + zone : "")}',NULL)");
                using (var access = DbAccessFactory.Create(ConnectionAccess.WithReadOnly(builder.ToString(), "SQLSERVER", true), "SQLSERVER"))
                {
                    var query = new ExportQuery("SQLSERVER", "drop", "Orders");
                    Check(string.Join(",", query.ReadColumns(access).Select(c => c.Kind)) == "Number,Text,Number,Date,Other", "Field types are wrong for " + type);
                    Filters(access, query); Check(Ids(access, query, new("Data", "IsNull")) == "1,2,3,4", "XML filter failed");
                }
                On(name, "DROP TABLE [drop].Orders");
            }
        }
        finally { On("master", $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
    }

    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => ValueTask.FromResult(default(T)!);
    }

    private sealed class Desktop : IDesktopServices
    {
        public string? Folder { get; set; }
        public Task<string?>? FolderChoice { get; set; }
        public (string, bool) Opened { get; private set; }
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult<string?>(null);
        public string? Save { get; set; }
        public Task<string?> SaveAsync(string name, string extension) => Task.FromResult(Save);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => FolderChoice ?? Task.FromResult(Folder);
        public Task OpenFileAsync(string path, bool inFolder) { Opened = (path, inFolder); return Task.CompletedTask; }
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
