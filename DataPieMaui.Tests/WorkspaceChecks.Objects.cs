using System.Data.SQLite;
using DataPieMaui.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

/// <summary>The database object page.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckObjectBrowserAsync()
    {
        await test("Object browser keeps its context for the current schema and resets stale selections", () =>
        {
            var state = new DataPieMaui.Services.Shared.ObjectBrowserState();
            var schema = new DBUtil.DbSchema();
            state.Bind(schema);
            var selected = new DBUtil.DefinitionObject("Table", "main", "Items");
            state.Search = "Items"; state.Selected = selected;
            state.Bind(schema);
            Check(state.Search == "Items" && ReferenceEquals(state.Selected, selected), "Returning to the same schema lost browser context");
            state.Bind(new DBUtil.DbSchema());
            Check(state.Selected == null, "Changing schema retained a stale selected object");
            return Task.CompletedTask;
        });
        await test("Schema browser shows cached objects, reads table details and loads definitions only on request", async () =>
        {
            var services = new ServiceCollection().AddLogging();
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                SchemaHarness? browser = null;
                var component = await renderer.RenderComponentAsync<SchemaHarness>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["HostWorkspace"] = workspace, ["Capture"] = (Action<SchemaHarness>)(value => browser = value)
                }));
                Check(component.ToHtmlString().Contains("Search objects") && component.ToHtmlString().Contains("ItemNames"), "Objects or search missing");
                int loadedDefinitions = workspace.Context.Database.Schema!.ViewDefinitions.Count;
                await browser!.Browser.SelectAsync(new DBUtil.DefinitionObject("Table", "main", "Items")); browser.Render();
                var html = component.ToHtmlString();
                Check(html.Contains("Show structure") && !html.Contains("Nullable") && !html.Contains("table-structure\" class="), "Table structure was displayed before request");
                Check(html.Contains("object-browser-sidebar") && html.Contains("object-browser-preview") && html.Contains("Hide objects"),
                    "Object browser did not render a collapsible list and inline data preview");
                workspace.Context.ObjectBrowser.Search = "Items";
                workspace.Context.Panels.Hidden = DataPieMaui.Services.Shared.SidePanels.Objects;
                var restored = await renderer.RenderComponentAsync<SchemaHarness>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["HostWorkspace"] = workspace
                }));
                Check(restored.ToHtmlString().Contains("sidebar-hidden") && restored.ToHtmlString().Contains("value=\"Items\"")
                    && restored.ToHtmlString().Contains("object-browser-preview"), "Recreating the browser did not restore its search, selection and sidebar");
                workspace.Context.ObjectBrowser.Search = ""; workspace.Context.Panels.Hidden = default;
                await browser.Browser.ToggleStructureAsync(); browser.Render();
                html = component.ToHtmlString();
                Check(html.Contains("Nullable") && html.Contains("Default") && html.Contains("Indexes") && html.Contains("Add column"), "Column metadata or structure actions missing");
                await browser.Browser.ToggleStructureAsync(); browser.Render();
                Check(workspace.Context.State.Status == "Read table structure completed.", "Hiding the structure was reported as canceled");
                Check(!component.ToHtmlString().Contains("Primary key"), "Hide structure retained grid");
                await browser.Browser.ToggleStructureAsync(); browser.Render();
                await browser.Browser.SelectAsync(new DBUtil.DefinitionObject("Table", "main", "Items")); browser.Render();
                Check(!component.ToHtmlString().Contains("Primary key"), "Object selection did not reset structure visibility");
                Check(workspace.Context.Database.Schema.ViewDefinitions.Count == loadedDefinitions, "Selecting table eagerly loaded SQL definitions");
                var view = workspace.Context.Database.Schema.DefinitionObjects.First(o => o.Kind == "View");
                var exportItem = workspace.Context.Exports.Single(o => o.Kind == "View" && o.Name == view.Name);
                await workspace.Context.Exporting.LoadColumnsAsync(exportItem);
                Check(exportItem.Export.Available?.Any(column => column.Name == "Name") == true, "Export did not load the original view fields");
                exportItem.Selected = true;
                await browser.Browser.SelectAsync(view); browser.Render();
                Check(component.ToHtmlString().Contains("View definition"), "Definition action missing");
                var pending = browser.Browser.ShowDefinitionAsync();
                for (int i = 0; i < 200 && workspace.Context.Dialogs.Current == null; i++) await Task.Delay(10);
                Check(!string.IsNullOrEmpty(workspace.Context.Dialogs.Current?.Sql), "Definition not read on demand");
                Check(workspace.Context.Dialogs.Current?.Form is DataPieMaui.Services.Shared.DefinitionEditorSession { Original.CanEdit: true }, "The object page cannot edit the definition");
                async Task<string> Hints() => string.Join(",", (await workspace.Context.SqlCompletion.SuggestAsync($"SELECT * FROM {view.Name} v WHERE v.", $"SELECT * FROM {view.Name} v WHERE v.".Length, false))?.Items.Select(i => i.Label) ?? []);
                Check(!(await Hints()).Contains("Renamed"), "Unexpected column");
                var definition = (DataPieMaui.Services.Shared.DefinitionEditorSession)workspace.Context.Dialogs.Current!.Form!;
                string before = definition.Original.Sql;
                definition.BeginEdit(); definition.Draft = $"CREATE VIEW {view.Name} AS SELECT Id AS Renamed FROM Items"; definition.Review(); await definition.ConfirmSaveAsync();
                Check(definition.Error == "", definition.Error);
                workspace.Context.Dialogs.Complete(true); await pending;
                browser.Render();
                Check(component.ToHtmlString().Contains("Renamed"), "The preview kept the old columns of the view");
                Check((await Hints()) == "Renamed", "The suggestions kept the old columns of the view");
                var refreshedExport = workspace.Context.Exports.Single(o => o.Kind == "View" && o.Name == view.Name);
                Check(refreshedExport.Selected && refreshedExport.Export.Available == null, "View save lost the export selection or kept its field cache");
                await workspace.Context.Exporting.LoadColumnsAsync(refreshedExport);
                Check(refreshedExport.Export.Available?.Select(column => column.Name).SequenceEqual(["Renamed"]) == true,
                    "Batch export did not read the renamed field");
                string previousSql = workspace.Context.Form.Sql;
                var query = workspace.Context.SqlObjects.All.Single(o => o.Kind == "View" && o.Name == view.Name);
                await workspace.Context.SqlObjects.GenerateAsync(query.Key, "SELECT");
                Check(workspace.Context.Form.Sql == $"SELECT `Renamed` FROM `{view.Name}`",
                    "SQL query generated a template using the previous view definition");
                workspace.Context.Form.Sql = previousSql;
                refreshedExport.Selected = false;
                pending = browser.Browser.ShowDefinitionAsync();
                for (int i = 0; i < 200 && workspace.Context.Dialogs.Current == null; i++) await Task.Delay(10);
                definition = (DataPieMaui.Services.Shared.DefinitionEditorSession)workspace.Context.Dialogs.Current!.Form!;
                definition.BeginEdit(); definition.Draft = before; definition.Review(); await definition.ConfirmSaveAsync();
                Check(definition.Error == "", definition.Error);
                workspace.Context.Dialogs.Complete(true); await pending;
                await browser.Browser.RefreshAsync(); browser.Render();
                Check(component.ToHtmlString().Contains("Select a table, view or procedure"), "Refresh retained stale selection");
            });
        });
    }

    private static async Task CheckObjectActionsAsync()
    {
        await test("Import tabs retain inputs and Drop table requires confirmation and refreshes schema", async () =>
        {
            Check(!workspace.Context.Form.ImportOptions.ValidateLengths, "Import length validation should default to off");
            var file = workspace.Context.Form.ImportPath;
            var folder = workspace.Context.Form.ImportFolder;
            workspace.Context.Form.ImportOptions.Batch = false; workspace.Context.Form.ImportOptions.Batch = true;
            Check(!workspace.Context.Form.ImportOptions.ValidateLengths, "Batch tab enabled validation automatically");
            workspace.Context.Form.ImportOptions.ValidateLengths = true;
            workspace.Context.Form.ImportOptions.Batch = false; workspace.Context.Form.ImportOptions.Batch = true;
            Check(workspace.Context.Form.ImportOptions.ValidateLengths, "Tabs discarded validation choice");
            workspace.Context.Form.ImportOptions.ValidateLengths = false;
            Check(workspace.Context.Form.ImportPath == file && workspace.Context.Form.ImportFolder == folder, "Tabs discarded import inputs");
            const string target = "Drop ` odd.name";
            using (var db = new SQLiteConnection(connection))
            {
                db.Open(); using var create = new SQLiteCommand("CREATE TABLE `Drop `` odd.name`(Id INTEGER); INSERT INTO `Drop `` odd.name` VALUES(1)", db); create.ExecuteNonQuery();
            }
            await workspace.Context.RefreshSchemaAsync();
            var originalImport = workspace.Context.Form.ImportTable;
            var originalQuery = workspace.Context.Form.QueryTable;
            workspace.Context.Form.ImportTable = workspace.Context.Form.QueryTable = target;
            var schemaPage = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            await schemaPage.SelectAsync(new DBUtil.DefinitionObject("Table", "main", target));
            var pending = schemaPage.DropSelectedTableAsync(); await UntilAskedAsync(workspace.Context, pending);
            Check(workspace.Context.Dialogs.Current?.Title == "Drop table" && workspace.Context.Database.Schema!.Tables.Any(t => t.Name == target), "Table deleted before confirmation");
            workspace.Context.Dialogs.Complete(false); await pending;
            Check(workspace.Context.Database.Schema!.Tables.Any(t => t.Name == target), "Cancel deleted table");
            pending = schemaPage.DropSelectedTableAsync(); await UntilAskedAsync(workspace.Context, pending); workspace.Context.Dialogs.Complete(true); await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!workspace.Context.Database.Schema!.Tables.Any(t => t.Name == target) && !workspace.Context.Exports.Any(x => x.Name == target), "Deleted table remained in lists");
            Check(workspace.Context.Form.ImportTable == "" && workspace.Context.Form.QueryTable == "" && workspace.Context.Results.Current == null, "Stale selection or result remained");
            using (var db = new SQLiteConnection(connection))
            {
                db.Open(); using var query = new SQLiteCommand("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Drop ` odd.name'", db);
                Check(Convert.ToInt64(query.ExecuteScalar()) == 0, "DROP TABLE did not remove structure");
            }
            Check(DataPieCore.SqlQueryBuilder.BuildDropTable("[dbo].[Odd]]Name]", "SQLSERVER") == "DROP TABLE [dbo].[Odd]]Name]", "SQL Server table name quoting failed");
            workspace.Context.Form.ImportTable = originalImport; workspace.Context.Form.QueryTable = originalQuery;
            workspace.Context.Form.ImportOptions.Batch = false;
        });
        await test("Schema view Query data shares the preview window and row limit", async () =>
        {
            var page = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            var view = workspace.Context.Database.Schema!.DefinitionObjects.Single(o => o.Kind == "View" && o.Name == "ManyRows");
            await page.SelectAsync(view);
            int before = desktop.ResultWindows;
            await page.QuerySelectedViewAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(desktop.ResultWindows == before + 1 && workspace.Context.ObjectResults.Current is
                { RowCount: 100, Truncated: true, HasArchive: false, LoadFullResult: not null }, "Schema view did not use the limited shared preview");
            Check(workspace.Context.ObjectResults.Current!.Source.EndsWith("· " + view.Name), "Preview source lost view identity");
        });
        await test("Schema table details open the editor without a standalone Table Edit menu", async () =>
        {
            workspace.Navigate("DatabaseSchema");
            var page = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            await page.SelectAsync(new DBUtil.DefinitionObject("Table", "main", "Items"));
            await page.EditSelectedTableAsync();
            Check(desktop.TableEditor?.TableName == "Items" && desktop.TableEditor.Data.Rows.Count > 0, "Schema editor did not receive selected table");
            Check(workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "Items"), "Edit removed table");
            desktop.TableEditor!.Data.Dispose();
        });
        await test("Schema table double-click loads the inline preview", async () =>
        {
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var page = new DatabaseSchemaView { Workspace = workspace };
                int id = await renderer.Mount(page, []);
                await renderer.Fire(id, "title", "Items", "ondblclick", new MouseEventArgs { Detail = 2 });
                Check(workspace.Context.ObjectBrowser.Selected is { Kind: "Table", Name: "Items" }
                    && renderer.HasElement(id, "class", "object-browser-preview"), "Double-click did not render the table preview");
            });
        });
        await test("Large object lists defer rows to the viewport", async () =>
        {
            using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new NoopJs()).BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                RenderFragment<string> row = value => builder => builder.AddContent(0, value);
                async Task<string> Render(string[] items)
                {
                    var component = await renderer.RenderComponentAsync<DataPieMaui.Components.Shared.ObjectListViewport<string>>(
                        ParameterView.FromDictionary(new Dictionary<string, object?> { ["Items"] = items, ["Row"] = row }));
                    return component.ToHtmlString();
                }
                Check((await Render(["SmallListItem"])).Contains("SmallListItem"), "A small list failed to render its rows");
                var html = await Render(Enumerable.Range(1, 5000).Select(i => $"LargeListItem{i:D5}").ToArray());
                Check(html.Split("LargeListItem", StringSplitOptions.None).Length <= 101
                    && !html.Contains("LargeListItem05000"), "The large list rendered rows outside the initial viewport");
            });
        });
        await test("Switching database objects interrupts a slow inline preview", async () =>
        {
            using (var db = new SQLiteConnection(connection))
            {
                db.Open();
                using var create = new SQLiteCommand("CREATE VIEW SlowObjectPreview AS WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<1000000000) SELECT SUM(i) AS Total FROM n;", db);
                create.ExecuteNonQuery();
            }
            await workspace.Context.RefreshSchemaAsync();
            var slowView = workspace.Context.Database.Schema!.DefinitionObjects.Single(item => item.Name == "SlowObjectPreview");
            using var page = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            var slow = page.SelectAsync(slowView);
            await Task.Delay(150);
            Check(!slow.IsCompleted, "The slow preview completed before it could be canceled");
            var fast = new DBUtil.DefinitionObject("Table", "main", "Items");
            await page.SelectAsync(fast).WaitAsync(TimeSpan.FromSeconds(5));
            await slow.WaitAsync(TimeSpan.FromSeconds(5));
            Check(workspace.Context.ObjectBrowser.Selected == fast && !workspace.Context.Operations.IsReadRunning,
                "The old preview retained the read reservation or replaced the current selection");
            using (var db = new SQLiteConnection(connection))
            {
                db.Open();
                using var drop = new SQLiteCommand("DROP VIEW SlowObjectPreview;", db);
                drop.ExecuteNonQuery();
            }
            await workspace.Context.RefreshSchemaAsync();
        });
        await test("Schema table actions import without length validation by default, export all rows and confirm deletion", async () =>
        {
            using (var db = new SQLiteConnection(connection))
            {
                db.Open(); using var create = new SQLiteCommand("CREATE TABLE SchemaActions(Id INTEGER, Name TEXT)", db); create.ExecuteNonQuery();
            }
            await workspace.Context.RefreshSchemaAsync();
            var page = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            var item = new DBUtil.DefinitionObject("Table", "main", "SchemaActions");
            string input = Path.Combine(root, "schema-import.csv");
            File.WriteAllText(input, "Id,Name\n1,imported\n2,second\n");
            var dispatcher = Dispatcher.CreateDefault();
            await dispatcher.InvokeAsync(async () =>
            {
                var preview = page.SelectAsync(item);
                Check(workspace.Context.Operations.IsReadRunning && ReferenceEquals(preview, page.SelectAsync(item)),
                    "Double-click started a second preview");
                var import = page.ImportSelectedTableAsync();
                Check(!import.IsCompleted && workspace.Context.Dialogs.Current == null, "Import did not wait for preview");
                await preview.WaitAsync(TimeSpan.FromSeconds(10));
                await WaitForImportDialogAsync();
                var options = workspace.Context.Dialogs.Current?.Form as DataPieMaui.Services.Shared.TableImportOptions;
                Check(options != null && options.Table == "SchemaActions" && !options.ValidateLengths, "Wrong target or length validation enabled by default");
                workspace.Context.Dialogs.Complete(false);
                await import.WaitAsync(TimeSpan.FromSeconds(10));
            });
            var pending = page.ImportSelectedTableAsync();
            ((DataPieMaui.Services.Shared.TableImportOptions)workspace.Context.Dialogs.Current!.Form!).Path = input;
            workspace.Context.Dialogs.Complete(true); await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(workspace.Context.Dialogs.Current == null, "Schema import failed");
            string output = Path.Combine(root, "schema-export.xlsx");
            var previousSave = desktop.Save;
            try
            {
                desktop.Save = () => Task.FromResult<string?>(output);
                await dispatcher.InvokeAsync(async () =>
                {
                    await page.SelectAsync(new DBUtil.DefinitionObject("Table", "main", "Items"));
                    var preview = page.SelectAsync(item);
                    var export = page.ExportSelectedTableAsync();
                    Check(workspace.Context.Operations.IsReadRunning && !export.IsCompleted && !File.Exists(output),
                        "Export did not wait for preview");
                    await Task.WhenAll(preview, export).WaitAsync(TimeSpan.FromSeconds(10));
                });
                Check(File.Exists(output) && workspace.Context.State.Status.Contains(output), "Schema export or output path missing");
                using var exported = TestWorkbook.Load(output, useHeaderRow: true);
                Check(exported.Rows.Count == 2 && Convert.ToString(exported.Rows[0]["Name"]) == "imported", "Schema export did not contain imported rows");
            }
            finally { desktop.Save = previousSave; }
            string batchFolder = Path.Combine(root, "schema-batch-import");
            Directory.CreateDirectory(batchFolder);
            File.Copy(input, Path.Combine(batchFolder, "rows.csv"));
            pending = page.ImportSelectedTableAsync();
            var batchOptions = (DataPieMaui.Services.Shared.TableImportOptions)workspace.Context.Dialogs.Current!.Form!;
            batchOptions.Path = input;
            batchOptions.Batch = true;
            var previousFolder = desktop.Folder;
            try
            {
                desktop.Folder = batchFolder;
                await batchOptions.BrowseAsync();
                Check(batchOptions.Folder == batchFolder && batchOptions.Path == input && !batchOptions.ValidateLengths, "Batch switch lost paths or enabled length validation");
            }
            finally { desktop.Folder = previousFolder; }
            workspace.Context.Dialogs.Complete(true);
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(workspace.Context.State.Status.StartsWith("Batch import completed"), "Schema batch import did not use shared completion status");
            using (var db = new SQLiteConnection(connection))
            {
                db.Open(); using var count = new SQLiteCommand("SELECT COUNT(*) FROM SchemaActions", db);
                Check(Convert.ToInt64(count.ExecuteScalar()) == 4, "Schema batch import appended to the wrong table");
            }
            pending = page.DropSelectedTableAsync(); await UntilAskedAsync(workspace.Context, pending);
            Check(workspace.Context.Dialogs.Current?.Title == "Drop table", "Drop skipped confirmation");
            workspace.Context.Dialogs.Complete(false); await pending;
            Check(workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "SchemaActions"), "Cancel deleted the table");
            pending = page.DropSelectedTableAsync(); await UntilAskedAsync(workspace.Context, pending); workspace.Context.Dialogs.Complete(true); await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "SchemaActions"), "Dropped table remained in schema");

            async Task WaitForImportDialogAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (workspace.Context.Dialogs.Current == null)
                    await Task.Delay(10, timeout.Token);
            }
        });
        await test("SQLite Drop table rejects foreign-key references without deleting data", async () =>
        {
            using (var db = new SQLiteConnection(connection))
            {
                db.Open(); using var create = new SQLiteCommand("CREATE TABLE DropParent(Id INTEGER PRIMARY KEY); CREATE TABLE DropChild(ParentId INTEGER REFERENCES DropParent(Id) ON DELETE CASCADE); INSERT INTO DropParent VALUES(1); INSERT INTO DropChild VALUES(1)", db); create.ExecuteNonQuery();
            }
            await workspace.Context.RefreshSchemaAsync();
            try { await workspace.Context.Database.DropTableAsync("DropParent"); throw new Exception("Expected foreign key rejection"); }
            catch (InvalidOperationException) { }
            using (var db = new SQLiteConnection(connection))
            {
                db.Open(); using var count = new SQLiteCommand("SELECT COUNT(*) FROM DropChild", db); Check(Convert.ToInt64(count.ExecuteScalar()) == 1, "Referenced data was deleted");
                using var clean = new SQLiteCommand("DROP TABLE DropChild; DROP TABLE DropParent", db); clean.ExecuteNonQuery();
            }
            await workspace.Context.RefreshSchemaAsync();
        });
        await test("Clear table confirmation resets the result snapshot", async () =>
        {
            var running = importPage.ClearTableAsync();
            workspace.Context.Dialogs.Complete(false); await running;
            Check(Count(connection) == 3, "Canceled clear changed data");
            running = importPage.ClearTableAsync(); workspace.Context.Dialogs.Complete(true); await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 0 && workspace.Context.Results.Current == null, "Clear left data or stale results");
        });
    }
}
