using System.Data.SQLite;
using DataPieMaui.Components;
using DataPieMaui.Components.Pages;
using DataPieMaui.ViewModels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

/// <summary>Stored procedures and view definitions.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckDefinitionsAsync()
    {
        await test("View definitions load only on click, preserve selection and release on close", async () =>
        {
            var item = workspace.Context.Exports.Single(o => o.Name == "ItemNames");
            item.Selected = true;
            Check(workspace.Context.Dialogs.Current is null, "Initialization opened a definition");
            var pending = workspace.Context.Definitions.ShowAsync(item);
            for (int i = 0; i < 200 && workspace.Context.Dialogs.Current is null && !pending.IsCompleted; i++) await Task.Delay(10);
            Check(workspace.Context.Dialogs.Current?.Sql?.Contains("SELECT Name") == true, "View definition missing");
            Check(workspace.Context.Dialogs.Current?.Form is DataPieMaui.Services.Shared.DefinitionEditorSession { Original.CanEdit: true }, "SQLite view editor was not connected");
            Check(item.Selected, "Viewing a definition changed selection");
            workspace.Context.Dialogs.Complete(true); await pending;
            Check(workspace.Context.Dialogs.Current is null && !workspace.IsOperationRunning, "Definition or operation retained after close");
            item.Selected = false;
            using (var db = new SQLiteConnection(connection))
            {
                db.Open(); using var command = new SQLiteCommand("DROP VIEW ItemNames; CREATE VIEW ItemNames AS SELECT Name, Id FROM Items", db); command.ExecuteNonQuery();
            }
            pending = workspace.Context.Definitions.ShowAsync(item);
            for (int i = 0; i < 200 && workspace.Context.Dialogs.Current is null && !pending.IsCompleted; i++) await Task.Delay(10);
            Check(workspace.Context.Dialogs.Current?.Sql?.Contains("Name, Id") == true, "Reopen returned a cached definition");
            workspace.Context.Dialogs.Complete(true); await pending;
        });
        await test("Procedure tabs separate parameterized execution from batch selection", async () =>
        {
            var previous = workspace.Context.Procedures.ToArray();
            var plain = new DataPieMaui.ViewModels.SelectableObject("Plain", "Procedure") { DefinitionObject = new("Procedure", "dbo", "Plain") };
            var parameterized = new DataPieMaui.ViewModels.SelectableObject("Parameterized", "Procedure") { DefinitionObject = new("Procedure", "dbo", "Parameterized") { HasParameters = true } };
            workspace.Context.Procedures.Clear(); workspace.Context.Procedures.AddRange([plain, parameterized]);
            workspace.Context.State.DatabaseType = "SQLSERVER";
            workspace.Navigate("Procedures");
            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<IJSRuntime, NoopJs>(); services.AddSingleton<IErrorBoundaryLogger, BoundaryLogger>();
            await using var provider = services.BuildServiceProvider();
            try
            {
                using (var events = new ComponentEventRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
                {
                    await events.Dispatcher.InvokeAsync(async () =>
                    {
                        proceduresPage.ChangeTab("WithoutParameters");
                        int id = await events.Mount(new ProceduresPage { Workspace = workspace }, []);
                        Check(events.HasElement(id, "disabled", "True"), "Batch controls should start disabled");
                        await events.Fire(id, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
                        Check(plain.Selected && !events.HasElement(id, "disabled", "True"), "Checking a procedure did not enable the batch controls");
                        await events.Fire(id, "type", "checkbox", "onchange", new ChangeEventArgs { Value = false });
                        Check(!plain.Selected && events.HasElement(id, "disabled", "True"), "Unchecking the last procedure did not disable the batch controls");
                    });
                }
                workspace.Context.Procedures.AddRange(Enumerable.Range(0, 500).Select(i => new DataPieMaui.ViewModels.SelectableObject("Many" + i, "Procedure") { DefinitionObject = new("Procedure", "dbo", "Many" + i) }));
                await using (var many = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
                {
                    proceduresPage.ChangeTab("WithoutParameters");
                    string page = await many.Dispatcher.InvokeAsync(async () => (await many.RenderComponentAsync<Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Controller"] = workspace }))).ToHtmlString());
                    Check(page.Split("class=\"object-row\"").Length < 100 && page.Contains("501 procedures"), "All procedures were drawn at once");
                }
                workspace.Context.Procedures.RemoveRange(2, 500);
                foreach (bool withParameters in new[] { false, true })
                {
                    proceduresPage.ChangeTab(withParameters ? "WithParameters" : "WithoutParameters");
                    Check(proceduresPage.VisibleProcedures.SequenceEqual(new[] { withParameters ? parameterized : plain }), "Incorrect procedure classification");
                    await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
                    string html = await renderer.Dispatcher.InvokeAsync(async () =>
                    {
                        var component = await renderer.RenderComponentAsync<Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Controller"] = workspace }));
                        return component.ToHtmlString();
                    });
                    Check(html.Contains("Without parameters") && html.Contains("With parameters"), "Procedure tabs missing");
                    Check(html.Contains("Run with parameters") == withParameters, "Parameter action on wrong tab");
                    Check(html.Contains(">Run selected procedures</button>") != withParameters, "Batch action on wrong tab");
                    Check(html.Contains("type=\"checkbox\"") != withParameters, "Selection checkbox on wrong tab");
                    plain.Selected = true;
                }
                proceduresPage.ClearSelection(); Check(plain.Selected, "Other tab selection was cleared");
                workspace.Context.Form.ProcedureSearch = " PARAMETER "; Check(proceduresPage.VisibleProcedures.Single() == parameterized, "Search missed a procedure");
                workspace.Context.Form.ProcedureSearch = "missing"; Check(proceduresPage.VisibleProcedures.Count == 0, "Search did not filter procedures"); workspace.Context.Form.ProcedureSearch = "";
                var recreated = new ProceduresPage { Workspace = workspace };
                Check(recreated.VisibleProcedures.Single() == parameterized, "Tab was lost on page recreation");
                await proceduresPage.RunProceduresAsync();
                Check(workspace.Context.Dialogs.Current == null, "Parameter tab offered batch execution");
                workspace.Context.Form.ProcedureTab = null;
                Check(recreated.VisibleProcedures.Single() == plain, "The page did not start with the procedures without parameters");
                workspace.Context.Procedures.Remove(plain);
                Check(recreated.VisibleProcedures.Single() == parameterized, "The page opened the empty tab");
                recreated.ChangeTab("WithoutParameters"); Check(recreated.VisibleProcedures.Count == 0, "The empty tab could not be opened");
                workspace.Context.Procedures.Insert(0, plain);
                proceduresPage.ChangeTab("WithoutParameters"); workspace.Context.Form.ProcedureSearch = "missing"; proceduresPage.ClearSelection(); Check(!plain.Selected, "Selection hidden by the search was not cleared"); workspace.Context.Form.ProcedureSearch = "";
            }
            finally
            {
                workspace.Context.Procedures.Clear(); workspace.Context.Procedures.AddRange(previous);
                workspace.Context.State.DatabaseType = "SQLITE"; workspace.Context.Form.ProcedureTab = null;
            }
        });
        await test("Selected procedures run in the order chosen on the page", async () =>
        {
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "procedure-order")).FullName, "order.db");
            DBUtil.Proc Procedure(string name) => new() { Name = name, SchemaName = "dbo", CreateSql = $"CREATE PROCEDURE dbo.{name} AS BEGIN INSERT INTO dbo.Log (Name) VALUES (N'{name}'); END" };
            DataPieCore.SqlServerToSQLite.CreateSQLiteDatabase(new DBUtil.DbSchema
            {
                Name = "Order", Procedures = new() { Procedure("A"), Procedure("B"), Procedure("C"), Procedure("D") },
                Tables = new() { new DBUtil.TableStruct { Name = "Log", TableSchemaName = "dbo", Columns = new List<DBUtil.Column> { new DBUtil.Column { Name = "Name", Type = "nvarchar", Default = "" } } } }
            }, file, null, true);
            string orderConnection = new SQLiteConnectionStringBuilder { DataSource = file }.ToString();
            var orderWorkspace = new DataPieMaui.Services.WorkspaceController(desktop, Path.Combine(root, "procedure-order", "store.db"));
            var context = orderWorkspace.Context;
            context.Form.SqlitePath = file;
            await context.ConnectionActions.ConnectSqliteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var page = new ProceduresPage { Workspace = orderWorkspace };
            SelectableObject Item(string name) => context.Procedures.Single(p => p.Name == name);
            string Order() => string.Concat(page.SelectedProcedures.Select(p => p.Name));

            foreach (string name in new[] { "C", "A", "D", "B" }) Item(name).Selected = true;
            Check(Order() == "CADB", "Not in the order of selection: " + Order());
            Item("A").Selected = false; Item("A").Selected = true; Check(Order() == "CDBA", "Selecting again did not add at the end: " + Order());

            var running = page.RunProceduresAsync();
            var form = (DataPieMaui.Services.Shared.ProcedureRunForm)context.Dialogs.Current!.Form!;
            string Shown() => string.Concat(form.Items.Select(p => p.Name));
            DBUtil.DefinitionObject Row(string name) => form.Items.Single(p => p.Name == name);
            Check(Shown() == "CDBA" && !form.SortedByName, "The dialog shows another order: " + Shown());
            Check(!form.Move(Row("C"), -1) && !form.Move(Row("A"), 1) && Shown() == "CDBA", "Moved past the end: " + Shown());
            form.MoveTo(Row("C"), 2); Check(Shown() == "DBCA", "Not moved down: " + Shown());
            form.MoveTo(Row("A"), 0); Check(Shown() == "ADBC", "Not moved to the top: " + Shown());

            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<IJSRuntime, NoopJs>(); services.AddSingleton<IErrorBoundaryLogger, BoundaryLogger>();
            await using var provider = services.BuildServiceProvider();
            using (var events = new ComponentEventRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
                await events.Dispatcher.InvokeAsync(async () =>
                {
                    int id = await events.Mount(new DataPieMaui.Components.Shared.ProcedureRunView(), new() { ["Form"] = form });
                    Task Fire(string name, string type, EventArgs args) => events.Fire(id, "data-procedure", name, type, args);
                    await events.Fire(id, "aria-label", "Move up: C", "onclick", new MouseEventArgs()); Check(Shown() == "ADCB", "The button did not move the row: " + Shown());
                    await Fire("A", "onkeydown", new KeyboardEventArgs { Key = "ArrowDown" }); Check(Shown() == "DACB", "The key did not move the row: " + Shown());
                    await Fire("B", "onpointerenter", new PointerEventArgs { Buttons = 1 }); Check(Shown() == "DACB", "Moved without dragging: " + Shown());
                    await Fire("D", "onpointerdown", new PointerEventArgs { Buttons = 1 });
                    await Fire("A", "onpointerenter", new PointerEventArgs { Buttons = 1 }); await Fire("C", "onpointerenter", new PointerEventArgs { Buttons = 1 });
                    Check(Shown() == "ACDB", "Dragging did not move the row: " + Shown());
                    await Fire("B", "onpointerenter", new PointerEventArgs { Buttons = 0 }); await Fire("B", "onpointerenter", new PointerEventArgs { Buttons = 1 });
                    Check(Shown() == "ACDB", "Dragging went on after the button was released: " + Shown());
                    await events.Fire(id, "data-sort", "True", "onclick", new MouseEventArgs()); Check(Shown() == "ABCD" && form.SortedByName, "Not sorted by name: " + Shown());
                });

            form.MoveTo(Row("C"), 0); context.Dialogs.Complete(false); await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Order() == "CABD", "Canceling lost the order: " + Order());
            await context.RefreshSchemaAsync(); Check(Order() == "CABD", "Refreshing lost the order: " + Order());
            running = page.RunProceduresAsync();
            form = (DataPieMaui.Services.Shared.ProcedureRunForm)context.Dialogs.Current!.Form!;
            Check(Shown() == "CABD", "The order was not offered again: " + Shown());
            form.Move(Row("D"), -1);
            context.Dialogs.Complete(true); await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Order() == "CADB", "Running lost the order: " + Order());
            using var db = new SQLiteConnection(orderConnection); db.Open();
            using var command = new SQLiteCommand("SELECT group_concat(Name, '') FROM (SELECT Name FROM Log ORDER BY rowid)", db);
            Check((string)command.ExecuteScalar() == "CADB", "Ran in another order: " + command.ExecuteScalar() + " " + context.State.Status);

            var plans = context.ProcedurePlans; await plans.LoadPlansAsync(); Check(plans.Plans.Count == 0, "Plans before saving");
            running = page.RunProceduresAsync(); form = (DataPieMaui.Services.Shared.ProcedureRunForm)context.Dialogs.Current!.Form!;
            await form.SaveAsync(); Check(form.Error is DataPieMaui.Services.Shared.UserException && !form.Saved, "A plan without a name was saved");
            form.PlanName = " Month-end "; Check(!form.PlanExists, "Unknown plan exists"); await form.SaveAsync();
            Check(form is { Error: null, Saved: true, PlanExists: true } && plans.CurrentPlan?.Name == "Month-end", "Plan was not saved: " + form.Error);
            form.Move(Row("C"), 1); Check(!form.Saved, "The changed order counts as saved");
            form.PlanName = "month-END"; Check(form.PlanExists, "The name of the plan was not recognized"); await form.SaveAsync();
            Check(plans.Plans.Single().Plan.Items.Select(i => i.Name).SequenceEqual(["A", "C", "D", "B"]), "The plan was not replaced");
            form.PlanName = "Two"; await form.SaveAsync(); context.Dialogs.Complete(false); await running;
            Check(plans.Plans.Select(p => p.Name).SequenceEqual(["month-END", "Two"]), "Plans: " + string.Join(",", plans.Plans.Select(p => p.Name)));

            page.ClearSelection(); int month = plans.Plans[0].Id; plans.SelectPlan(month);
            Check(Order() == "ACDB" && plans is { Missing.Count: 0 } && plans.PlanId == month, "The plan was not selected in its order: " + Order());
            var second = new DataPieMaui.Services.WorkspaceController(desktop, Path.Combine(root, "procedure-order", "store.db")).Context;
            second.Form.SqlitePath = file; await second.ConnectionActions.ConnectSqliteAsync().WaitAsync(TimeSpan.FromSeconds(10)); await second.ProcedurePlans.LoadPlansAsync();
            second.Procedures.Remove(second.Procedures.Single(p => p.Name == "D")); second.ProcedurePlans.SelectPlan(month);
            Check(second.ProcedurePlans.Missing.SequenceEqual(["D"]) && string.Concat(second.Procedures.Where(p => p.Selected).OrderBy(p => p.SelectionOrder).Select(p => p.Name)) == "ACB", "A missing procedure was not reported");
            running = plans.DeletePlanAsync(); context.Dialogs.Complete(true); await running;
            Check(plans.Plans.Single().Name == "Two" && plans.PlanId == 0 && Order() == "ACDB", "Deleting the plan changed something else");
            plans.SelectPlan(0); Check(Order() == "", "Leaving the plan kept the selection");

            await using var htmlRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            Task<string> Html<T>(Dictionary<string, object?> parameters) where T : IComponent => htmlRenderer.Dispatcher.InvokeAsync(async () => (await htmlRenderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());
            context.Section = "Procedures"; string shown = await Html<Workspace>(new() { ["Controller"] = orderWorkspace });
            Check(shown.Contains("id=\"procedure-plan\"") && shown.Contains(">Two</option>"), "The page does not offer the plans");
            var output = new DBUtil.ProcedureOutput(); output.AddMessage("<b>printed</b>");
            using (var select = new SQLiteCommand("SELECT Name AS Title FROM Log", db)) using (var reader = select.ExecuteReader()) output.Add(reader);
            shown = await Html<DataPieMaui.Components.Shared.ProcedureReportView>(new() { ["Form"] = new DataPieMaui.Services.Shared.ProcedureReportForm("Total", "总计", [new("One", DataPieMaui.Services.Shared.ProcedureState.Succeeded, Output: output), new("Three", DataPieMaui.Services.Shared.ProcedureState.NotRun)]) { Files = new(desktop, () => null) } });
            Check(shown.Contains("&lt;b&gt;printed") && shown.Contains("Title") && shown.Contains("4 rows") && shown.Contains("Not run") && shown.Contains("data-copy-messages") && shown.Contains("data-export-results"), "The report is incomplete: " + shown);
        });
    }

    private static async Task CheckProcedureExecutionAsync()
    {
        await test("Workspace procedure execution waits for confirmation", async () =>
        {
            string converted = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "workspace-converted")).FullName, "converted.db");
            var convertedConnection = new SQLiteConnectionStringBuilder { DataSource = converted }.ToString();
            ConversionChecks.CreateConverted(converted);
            workspace.Context.Form.SqlitePath = converted;
            await workspace.Context.ConnectionActions.ConnectSqliteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(workspace.Context.Procedures.Count == 1 && workspace.Context.Results.Current == null
                && workspace.Context.ObjectResults.Current == null, "Schema/results did not refresh on database switch");
            workspace.Context.Procedures[0].Selected = true;
            var procedureItem = workspace.Context.Procedures.Single();
            var definitionTask = workspace.Context.Definitions.ShowAsync(procedureItem);
            for (int i = 0; i < 200 && workspace.Context.Dialogs.Current is null && !definitionTask.IsCompleted; i++) await Task.Delay(10);
            Check(workspace.Context.Dialogs.Current?.Sql?.Contains("INSERT") == true, "Procedure definition missing");
            Check(Count(convertedConnection) == 0, "Viewing definition executed the procedure");
            workspace.Context.Dialogs.Complete(true); await definitionTask;
            var running = proceduresPage.RunProceduresAsync();
            Check(workspace.Context.Dialogs.Current?.Title == "Run stored procedures" && Count(convertedConnection) == 0, "Procedure ran before confirmation");
            workspace.Context.Dialogs.Complete(false); await running;
            Check(Count(convertedConnection) == 0, "Canceled procedure changed data");
            running = proceduresPage.RunProceduresAsync(); workspace.Context.Dialogs.Complete(true); await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(convertedConnection) == 1, "Confirmed procedure did not execute");
            Check(workspace.Context.State.Status.StartsWith("Run stored procedures completed in ")
                && workspace.Context.State.ChineseStatus!.Contains("耗时"), "Procedure completion did not report elapsed time");
            using (var db = new SQLiteConnection(convertedConnection))
            {
                db.Open(); using var clear = new SQLiteCommand("DELETE FROM Items", db); clear.ExecuteNonQuery();
            }
            var schemaPage = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            await schemaPage.SelectAsync(procedureItem.DefinitionObject!);
            var other = new SelectableObject("Other checked procedure", "Procedure") { Selected = true };
            workspace.Context.Procedures.Add(other);
            try
            {
                running = schemaPage.RunSelectedProcedureAsync();
                Check(workspace.Context.Dialogs.Current?.Message.Contains(procedureItem.DefinitionObject!.DisplayName) == true && Count(convertedConnection) == 0, "Schema procedure ran before confirmation or target missing");
                workspace.Context.Dialogs.Complete(false); await running;
                Check(Count(convertedConnection) == 0, "Canceled schema procedure ran");
                running = schemaPage.RunSelectedProcedureAsync();
                workspace.Context.Dialogs.Complete(true); await running.WaitAsync(TimeSpan.FromSeconds(10));
                Check(Count(convertedConnection) == 1 && other.Selected && procedureItem.Selected, "Schema Run changed batch selection or ran the wrong procedure");
                Check(workspace.Context.State.ChineseStatus!.Contains("耗时"), "Object browser procedure completion did not report elapsed time");
            }
            finally { workspace.Context.Procedures.Remove(other); }
        });
    }
}
