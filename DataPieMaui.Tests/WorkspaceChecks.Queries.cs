using System.Data.SQLite;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

/// <summary>The SQL query page, its previews and the tabs beside it.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckQueriesAsync()
    {
        await test("SQL workbench escapes highlighted text and bounds query history", () =>
        {
            string html = DataPieMaui.Components.Shared.SqlHighlighter.Html("SELECT '<script>alert(1)</script>' -- comment");
            Check(!html.Contains("<script>") && html.Contains("&lt;script&gt;") && html.Contains("sql-keyword"), "SQL highlighting did not escape markup");
            string Coloured(string sql) => string.Join(",", System.Text.RegularExpressions.Regex.Matches(DataPieMaui.Components.Shared.SqlHighlighter.Html(sql), "<span class=\"sql-(keyword|function)\">([^<]+)").Select(m => (m.Groups[1].Value == "keyword" ? "" : "f:") + m.Groups[2].Value));
            string coloured = Coloured("CREATE PROC P AS EXEC Q\n go 5 -- x\nSELECT o.Key, go FROM o\nGO") + ";" + Coloured("REPLACE INTO T VALUES(REPLACE (a, 1, 2))");
            Check(coloured == "CREATE,PROC,AS,EXEC,go,SELECT,FROM,GO;REPLACE,INTO,VALUES,f:REPLACE", "Keywords are coloured wrongly: " + coloured);
            // Every line stands alone, so that the page can replace only the changed ones.
            const string lines = "SELECT 'a\nb' /* c\n\nd */\nFROM T\n";
            var drawn = DataPieMaui.Components.Shared.SqlHighlighter.Lines(lines).Select(line => line.Value).ToArray();
            Check(drawn.Length == 6 && drawn.All(line => line.Split("<span").Length == line.Split("</span>").Length) && !DataPieMaui.Components.Shared.SqlHighlighter.Lines("").Skip(1).Any()
                && System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(string.Concat(drawn), "<[^>]+>", "")) == lines + " ", "Coloured lines differ from the SQL: " + string.Join("|", drawn));
            var kept = new DataPieMaui.Components.Shared.SqlLines();
            string Numbers(string sql) => string.Join(",", kept.Update(sql).Select(line => line.Number));
            string numbers = string.Join(";", new[] { "a\nb\nb\nc", "a\nb\nb\nb\nc", "a\nb\nx\nb\nc", "a\nc", "", "a" }.Select(Numbers));
            Check(numbers == "1,2,3,4;1,2,3,5,4;1,2,6,5,4;1,4;7;8", "Unchanged lines are drawn again: " + numbers);
            var history = new DataPieMaui.Services.Shared.SqlWorkbenchState();
            for (int i = 0; i < 25; i++) history.Remember("Test", "SELECT " + i, i, i);
            Check(history.History.Count == 20 && history.History[0].Sql == "SELECT 24", "Query history grew beyond its limit");
            history.Remember("Test", "SELECT 20", 1, 1);
            Check(history.History.Count == 20 && history.History[0].Sql == "SELECT 20", "Repeated SQL duplicated history");
            return Task.CompletedTask;
        });
        await test("Workspace tabs reuse query previews and protect open table editors", () =>
        {
            var tabs = new DataPieMaui.Services.Shared.WorkspaceTabs();
            var results = new QueryResultSession();
            try
            {
                tabs.ShowPreview(results);
                var preview = tabs.Items.Single();
                var editor = DataPieCore.TableEditorSession.Open(connection, "SQLITE", "", "Items");
                tabs.ShowEditor(editor, "SQLite");
                var edit = tabs.Active!;
                editor.HasDraft = true;
                var redundant = DataPieCore.TableEditorSession.Open(connection, "SQLITE", "main", "Items", deferCount: true);
                tabs.ShowEditor(redundant, "Renamed connection");
                Check(tabs.Items.Count == 2 && tabs.Active == edit && edit.Editor == editor && editor.HasDraft,
                    "Reopening a source duplicated its editor or discarded the draft");
                Check(tabs.TryActivateEditor(connection, "SQLITE", "main", "Items")
                    && !tabs.TryActivateEditor(connection + ";Pooling=False", "SQLITE", "main", "Items"),
                    "Editor source lookup ignored the bound connection");
                tabs.ShowPreview(results);
                Check(tabs.Items.Count == 2 && tabs.Active == preview, "A second query created another tab");
                tabs.Close(edit, discardDraft: false);
                Check(tabs.HasPendingEdits && tabs.Items.Contains(edit), "Closing discarded an unconfirmed draft");
                editor.IsBusy = true;
                tabs.Close(edit, discardDraft: true);
                Check(tabs.Items.Contains(edit), "Closing released an editor during an operation");
                editor.IsBusy = false;
                tabs.Activate(edit);
                Check(tabs.Active?.Editor == editor && editor.HasDraft, "Switching tabs lost the editor session");
                tabs.Close(edit, discardDraft: true);
                Check(!tabs.HasPendingEdits && tabs.Active == preview && tabs.Items.Count == 1, "Closing did not restore the remaining tab");
                tabs.Close(preview, discardDraft: false);
                Check(tabs.Active == null && tabs.Items.Count == 0, "Closing the last tab did not return to the workspace");
            }
            finally { tabs.Release(); }
            return Task.CompletedTask;
        });
        await test("Blazor workspace connects, previews and keeps inputs across pages", async () =>
        {
            await connectionsPage.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(10));
            workspace.Context.Form.SqlitePath = path;
            await workspace.Context.ConnectionActions.ConnectSqliteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(workspace.Context.State.IsConnected && workspace.Context.Section == "Query", "Connection did not open query page");
            Check(workspace.Context.Connections.Count == 1 && workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "Items"), "Connection/schema missing");
            workspace.Context.Form.Sql = "SELECT * FROM Items ORDER BY Id";
            await queryPage.PreviewTextAsync(null).WaitAsync(TimeSpan.FromSeconds(10));
            Check(workspace.Context.Results.Current?.RowCount == 2 && desktop.ResultWindows == 0, "SQL workbench did not keep its preview inline");
            Check(workspace.Context.SqlWorkbench.History.Count == 1 && workspace.Context.SqlWorkbench.History[0].Rows == 2, "Successful SQL was not recorded in history");
            workspace.Navigate("Import"); workspace.Context.Form.ImportPath = "remember.csv"; workspace.Navigate("Query");
            Check(workspace.Context.Form.Sql.Contains("ORDER BY Id") && workspace.Context.Form.ImportPath == "remember.csv", "Navigation lost inputs");
            queryPage = new QueryPage { Workspace = workspace };
            Check(workspace.Context.Results.Current?.RowCount == 2, "Navigation lost the preview");
        });
        await test("SQL query buttons recover when the running operation finishes", async () =>
        {
            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<IJSRuntime, NoopJs>();
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                const string enabled = "<button>Designer</button>";
                workspace.Context.State.Busy = true;
                try
                {
                    var page = await renderer.RenderComponentAsync<CascadingValue<WorkspaceController>>(ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        ["Value"] = workspace,
                        ["ChildContent"] = (RenderFragment)(builder => { builder.OpenComponent<QueryPage>(0); builder.CloseComponent(); })
                    }));
                    Check(!page.ToHtmlString().Contains(enabled), "Buttons were enabled during an operation");
                    workspace.Context.State.Busy = false;
                    Check(page.ToHtmlString().Contains(enabled), "Buttons stayed disabled after the operation finished");
                }
                finally { workspace.Context.State.Busy = false; }
            });
        });
        await test("The designer adds tables from the list and hides earlier results", async () =>
        {
            var context = workspace.Context; var workbench = context.SqlWorkbench;
            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<IJSRuntime, NoopJs>();
            await using var provider = services.BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            string key = "table:" + DataPieMaui.Services.Shared.TableSelection.Key(context.Database.Schema!.Tables.Single(t => t.Name == "Items"), "SQLITE");
            string kind = workbench.ObjectKind;
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                await queryPage.PreviewTextAsync("SELECT * FROM Items");
                (workbench.ObjectKind, workbench.Search, context.Panels.Hidden, workbench.Design, workbench.DesignerOpen, workbench.DesignSchema) = ("Table", "", DataPieMaui.Services.Shared.SidePanels.SqlTables, new(), true, context.Database.Schema);
                try
                {
                    var (id, _) = await renderer.Mount<CascadingValue<WorkspaceController>>(new()
                    {
                        ["Value"] = workspace,
                        ["ChildContent"] = (RenderFragment)(builder => { builder.OpenComponent<QueryPage>(0); builder.CloseComponent(); })
                    });
                    Task Click(string attribute, string value) => renderer.Fire(id, attribute, value, "onclick", new MouseEventArgs());
                    Check(context.Results.Current!.RowCount > 0 && !workbench.DesignResults, "Earlier results are shown in the designer");
                    await Click("data-show-tables", "True");
                    Check(!context.Panels.IsHidden(DataPieMaui.Services.Shared.SidePanels.SqlTables), "The table list did not open");
                    await Click("data-add-table", key);
                    Check(workbench.Design.Tables.Single().Name == "Items", "The table was not added");
                    await Click("data-toggle-results", "True");
                    Check(workbench.DesignResults, "Results were not shown");
                    await Click("data-toggle-results", "True");
                    Check(!workbench.DesignResults, "Results were not hidden");
                    await context.SqlRuns.PreviewDesignAsync("SELECT Id FROM Items", (en, _) => en);
                    Check(workbench.DesignResults && context.Results.Current!.RowCount > 0, "A preview did not show its results");
                }
                finally { (workbench.ObjectKind, context.Panels.Hidden, workbench.Design, workbench.DesignerOpen, workbench.DesignResults) = (kind, default, new(), false, false); }
            });
        });
        await test("SQL object templates list table and view columns", async () =>
        {
            var table = workspace.Context.Database.Schema!.Tables.Single(t => t.Name == "Items");
            await queryPage.GenerateObjectAsync("table:" + DataPieMaui.Services.Shared.TableSelection.Key(table, "SQLITE"), "SELECT");
            Check(workspace.Context.State.Status.StartsWith("Generate SQL completed"), "Successful SQL generation was reported as canceled");
            Check(workspace.Context.Form.Sql == "SELECT `Id`, `Name` FROM `Items` LIMIT 1000", "Table template did not include its columns");
            var view = workspace.Context.Database.Schema.DefinitionObjects.Single(o => o.Kind == "View" && o.Name == "ItemNames");
            await queryPage.GenerateObjectAsync("view:" + view.Schema + "." + view.Name, "SELECT");
            Check(workspace.Context.Form.Sql == "SELECT `Name` FROM `ItemNames`", "View template did not include its columns");
            await queryPage.PreviewTextAsync(null);
            Check(workspace.Context.Results.Current?.RowCount == 2, "Generated view query did not execute");
        });
        await test("Quick preview only archives rows after explicit full-result confirmation", async () =>
        {
            workspace.Context.Form.Sql = "SELECT * FROM ManyRows";
            await queryPage.PreviewTextAsync(null);
            Check(workspace.Context.Results.Current is { RowCount: 100, HasArchive: false, Truncated: true }, "Quick preview captured too much data");
            var preview = workspace.Context.Results.Current;
            var pending = workspace.Context.Results.LoadFullAsync();
            Check(workspace.Context.Dialogs.Current != null, "Full capture did not explain reexecution");
            workspace.Context.Dialogs.Complete(false); await pending;
            Check(ReferenceEquals(preview, workspace.Context.Results.Current), "Canceled capture replaced preview");
            pending = workspace.Context.Results.LoadFullAsync();
            workspace.Context.Dialogs.Complete(true); await pending;
            Check(workspace.Context.Results.Current is { HasArchive: true, TotalRows: 1001, RowCount: 100 }, "Full capture lost rows");
            workspace.Context.Form.Sql = "SELECT * FROM Items ORDER BY Id";
            await queryPage.PreviewTextAsync(null);
        });
        await test("Read reservations allow navigation and independent reads but guard writes and close", async () =>
        {
            var isolated = new WorkspaceController(new FakeDesktop(), Path.Combine(root, "read-lock.db"));
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = isolated.Context.Operations.RunReadAsync("Read", async _ => await release.Task);
            Check(!isolated.Context.State.Busy && isolated.IsOperationRunning && !isolated.CanClose, "Read locked the whole UI or lost close protection");
            isolated.Navigate("About");
            Check(isolated.Context.Section == "About", "Read blocked navigation");
            bool read = false, write = false;
            await isolated.Context.Operations.RunReadAsync("Other read", _ => { read = true; return Task.CompletedTask; });
            await isolated.Context.Operations.RunAsync("Write", _ => { write = true; return Task.CompletedTask; });
            Check(read && !write, "Read/write reservation violated");
            release.SetResult(); await task;
            await isolated.Context.Operations.RunAsync("Write", _ => { write = true; return Task.CompletedTask; });
            Check(write && !isolated.IsOperationRunning && isolated.CanClose, "Read reservation was not released");
        });
        await test("A superseded read failure leaves the foreground dialog and status intact", async () =>
        {
            var isolated = new WorkspaceController(new FakeDesktop(), Path.Combine(root, "parallel-reading.db"));
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldRead = isolated.Context.Operations.RunReadAsync("Background read", async _ =>
            {
                await finish.Task;
                throw new InvalidOperationException("Background error");
            });
            var foreground = isolated.Context.Operations.RunReadAsync("Foreground read", async watch =>
            {
                watch.Start();
                await isolated.Context.Dialogs.AlertAsync("Result", "Foreground result");
            });
            finish.SetResult();
            await oldRead.WaitAsync(TimeSpan.FromSeconds(5));
            Check(isolated.Context.Dialogs.Current?.Title == "Result"
                && isolated.Context.State.Status == "Foreground read…", "An older read interrupted the foreground operation");
            isolated.Context.Dialogs.Complete(true);
            await foreground.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!isolated.IsOperationRunning && isolated.Context.State.Status == "Foreground read completed.",
                "The foreground read did not publish its own completion");
        });
        await test("Deferred editor counts complete independently and ignore obsolete filters", async () =>
        {
            using var editor = DataPieCore.TableEditorSession.Open(connection, "SQLITE", "main", "Items", deferCount: true);
            Check(editor.Data.Rows.Count == 2, "Deferred count prevented page loading");
            await editor.CountTask;
            Check(editor.CountKnown && editor.TotalRows == 2 && !editor.CountPending, "Deferred total did not complete");
            editor.Search("Name", "first"); var old = editor.CountTask;
            editor.Search("Name", "second");
            await Task.WhenAll(old, editor.CountTask);
            Check(editor.CountKnown && editor.TotalRows == 1 && (string)editor.Data.Rows[0]["Name"] == "second", "Stale count replaced current filter");
            editor.Search("Name", "missing"); await editor.CountTask;
            Check(editor.CountKnown && editor.TotalRows == 0 && editor.Data.Rows.Count == 0, "Zero count was treated as unknown");
        });
        await test("On-demand editor counts only when requested and follows the current filter", async () =>
        {
            string path = Path.Combine(root, "on-demand-count.db");
            string countConnection = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();
            using (var database = new SQLiteConnection(countConnection))
            {
                database.Open();
                using var command = new SQLiteCommand("""
                    CREATE TABLE CountRows(Id INTEGER PRIMARY KEY, Label TEXT);
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<301)
                    INSERT INTO CountRows SELECT i, CASE WHEN i<=150 THEN 'first' ELSE 'second' END FROM n;
                    """, database);
                command.ExecuteNonQuery();
            }
            using var editor = DataPieCore.TableEditorSession.Open(countConnection, "SQLITE", "main", "CountRows", countOnDemand: true);
            Check(editor.HasNext && !editor.CountKnown && !editor.CountPending && editor.CountTask.IsCompleted, "Opening a large table started an automatic count");
            editor.NavigateToPage(1);
            Check(editor.Page == 1 && editor.HasNext && !editor.CountKnown && !editor.CountPending, "Paging required an exact count");
            await editor.RequestCountAsync();
            Check(editor.CountKnown && editor.TotalRows == 301, "Requested count omitted rows outside the current page");
            editor.Search("Label", "first");
            Check(!editor.CountKnown && !editor.CountPending, "A new filter retained or automatically refreshed the count");
            await editor.RequestCountAsync();
            Check(editor.CountKnown && editor.TotalRows == 150, "Requested count ignored the active filter");
            editor.Search("Label", "second");
            var old = editor.RequestCountAsync();
            editor.Search("Label", "missing");
            await old;
            Check(editor.CountKnown && editor.TotalRows == 0 && !editor.CountPending, "An empty first page did not provide its exact count");
        });
        await test("Clearing SQL through the menu or typing clears preview data and stale query status", async () =>
        {
            var capture = workspace.Context.Results.LoadFullAsync();
            workspace.Context.Dialogs.Complete(true); await capture;
            string originalSql = workspace.Context.Form.Sql;
            var snapshot = workspace.Context.Results.Current!;
            int historyCount = workspace.Context.SqlWorkbench.History.Count;
            workspace.Context.SqlWorkbench.Error = "Previous error";
            workspace.Context.SqlWorkbench.Message = "Previous query";
            workspace.Context.SqlWorkbench.Tab = "messages";
            workspace.Context.State.Busy = true;
            queryPage.ClearSql();
            Check(ReferenceEquals(workspace.Context.Results.Current, snapshot) && workspace.Context.Form.Sql == originalSql,
                "Clearing bypassed the running-operation guard");
            workspace.Context.State.Busy = false;
            queryPage.ClearSql();
            Check(workspace.Context.Form.Sql == "" && workspace.Context.Results.Current == null, "Clear editor left previous preview data");
            Check(workspace.Context.SqlWorkbench.Error == null && workspace.Context.SqlWorkbench.Message == ""
                && workspace.Context.SqlWorkbench.Tab == "results",
                "Clear editor left stale query messages");
            try
            {
                snapshot.Export(Path.Combine(root, "cleared-preview.csv"), csv: true);
                throw new Exception("Cleared preview retained its disk snapshot");
            }
            catch (ObjectDisposedException) { }
            Check(workspace.Context.SqlWorkbench.History.Count == historyCount, "Clearing erased query history");
            queryPage.SaveSql(originalSql);
            await queryPage.PreviewTextAsync(null);
            queryPage.SaveSql(" \n\t");
            Check(workspace.Context.Results.Current == null, "Deleting SQL text left preview data");
            queryPage.SaveSql(originalSql);
            await queryPage.PreviewTextAsync(null);
        });
    }
}
