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
