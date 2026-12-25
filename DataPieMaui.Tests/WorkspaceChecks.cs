using System.Data.SQLite;
using DataPieMaui.Components;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.ViewModels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

internal static class WorkspaceChecks
{
    public static async Task Run(string root, Func<string, Func<Task>, Task> test, bool renderUi)
    {
        var path = Path.Combine(root, "workspace.db");
        SQLiteConnection.CreateFile(path);
        string connection = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();
        using (var access = new SQLiteConnection(connection))
        {
            access.Open();
            using var command = new SQLiteCommand("CREATE TABLE Items(Id INTEGER, Name TEXT); INSERT INTO Items VALUES(1, 'first'), (2, 'second'); CREATE VIEW ItemNames AS SELECT Name FROM Items; CREATE VIEW ManyRows AS WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<1001) SELECT n FROM numbers;", access);
            command.ExecuteNonQuery();
        }
        await test("Workspace suppresses redundant refreshes but preserves explicit operation status", async () =>
        {
            var context = new DataPieMaui.Services.Shared.WorkspaceContext(new FakeDesktop(), Path.Combine(root, "state-check.db"));
            int changes = 0;
            context.Changed += () => changes++;
            context.State.DatabaseType = "SQLITE";
            context.State.DatabaseType = "SQLITE";
            context.State.Converting = false;
            Check(context.State.IsConnected && changes == 1, "Duplicate workspace refresh");
            await context.Operations.RunAsync("Review", _ =>
            {
                context.State.SetStatus(context.State.Status, "检查完成");
                return Task.CompletedTask;
            });
            Check(!context.State.Busy && context.State.ChineseStatus == "检查完成", "Explicit status was overwritten");
        });
        var desktop = new FakeDesktop();
        var workspace = new WorkspaceController(desktop, Path.Combine(root, "workspace-connections.db"));
        var connectionsPage = new ConnectionsPage { Workspace = workspace };
        var queryPage = new QueryPage { Workspace = workspace };
        var importPage = new ImportPage { Workspace = workspace };
        var exportPage = new ExportPage { Workspace = workspace };
        var proceduresPage = new ProceduresPage { Workspace = workspace };
        await test("Connection tabs defer loading saved connections until first use", async () =>
        {
            string storePath = Path.Combine(root, "lazy-connections.db");
            var controller = new WorkspaceController(desktop, storePath);
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                int id = await renderer.Mount(new CascadingValue<WorkspaceController>(), new()
                {
                    ["Value"] = controller,
                    ["ChildContent"] = (RenderFragment)(builder => { builder.OpenComponent<ConnectionsPage>(0); builder.CloseComponent(); })
                });
                Task Click(string tab) => renderer.Fire(id, "data-connection-tab", tab, "onclick", new MouseEventArgs());
                await Click("Sqlite");
                Check(!File.Exists(storePath) && !controller.Context.ConnectionsInitialized, "Startup accessed the saved connection store");
                new ConnectionStore(storePath).Save(new Dbinfo { Dbname = "Fixture", Dbtype = "SQLITE", ConnectionStrings = connection });
                await Click("Saved");
                var saved = controller.Context.Connections;
                Check(saved.Single().Dbname == "Fixture", "First visit did not load saved connections");
                await Click("Sqlite");
                await Click("Saved");
                Check(ReferenceEquals(saved, controller.Context.Connections), "Tab switch reloaded saved connections");
            });
        });
        await test("Import target search distinguishes SQL Server schemas and commits only a clicked result", async () =>
        {
            const string original = "[dbo].[订单]";
            const string target = "[sales].[订单]";
            string selected = original;
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var picker = new DataPieMaui.Components.Shared.ImportTargetPicker();
                int id = await renderer.Mount(picker, new()
                {
                    ["Tables"] = new DBUtil.TableStruct[]
                    {
                        new() { TableSchemaName = "dbo", Name = "订单" },
                        new() { TableSchemaName = "sales", Name = "订单" }
                    },
                    ["Provider"] = "SQLSERVER",
                    ["SelectedKey"] = original,
                    ["SelectedKeyChanged"] = EventCallback.Factory.Create<string>(new object(), key => selected = key)
                });
                await renderer.Fire(id, "aria-label", "Search tables", "oninput", new ChangeEventArgs { Value = " missing " });
                Check(selected == original, "Typing an unmatched search changed the target");
                await renderer.Fire(id, "aria-label", "Clear table search", "onclick", new MouseEventArgs());
                Check(selected == original, "Clearing the search changed the target");
                await renderer.Fire(id, "aria-label", "Search tables", "oninput", new ChangeEventArgs { Value = " SALES.订单 " });
                Check(selected == original, "Filtering to one match changed the target");
                await renderer.Fire(id, "data-import-target", target, "onclick", new MouseEventArgs());
                Check(selected == target, "Choosing the matching row did not commit its qualified table key");
            });
        });
        await test("SQL designer canvas callbacks retain positions and expose editable join fields", async () =>
        {
            var design = new DataPieMaui.Services.Shared.SqlQueryDesign();
            var first = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Customers", Columns = [new("Id", typeof(long)), new("Name", typeof(string)), new("Notes", typeof(string))] };
            var second = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Orders", Columns = [new("CustomerId", typeof(long))] };
            design.Tables.AddRange([first, second]);
            var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new NoopJs());
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            DesignerHarness? component = null;
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var root = await renderer.RenderComponentAsync<DesignerHarness>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Design"] = design, ["Capture"] = (Action<DesignerHarness>)(value => component = value)
                }));
                component!.MoveTable(first.Id, 73, 25);
                Check(first.X == 72 && first.Y == 24, "Canvas position was not retained on the design");
                component.MoveTables([new(first.Id, 81, -7), new(second.Id, 322, 35), new(first.Id, double.NaN, 0), new(Guid.NewGuid(), 0, 0)]);
                Check(first.X == 80 && first.Y == 0 && second.X == 320 && second.Y == 32, "Batch layout lost positions or accepted invalid coordinates");
                component.ConnectFields(second.Id, "CustomerId", first.Id, "Id");
                Check(second.Joins.Count == 1 && second.Joins[0].LeftTable == first.Id && second.Joins[0].LeftField == "Id",
                    "Dragging backwards created an invalid join order");
                string html = root.ToHtmlString();
                Check(html.Contains("sql-design-wires") && html.Contains("data-join-left") && html.Contains("Join settings")
                    && html.Contains("Left field") && html.Contains("Right field") && html.Contains("Remove join"),
                    "Canvas did not expose a visible wire host and editable join dialog");
                component.MoveWireMenu(203, 79);
                html = root.ToHtmlString();
                Check(html.Contains("left:200px;top:80px") && second.Joins.Count == 1, "Moving join settings lost its position or association");
                design.Outputs.Add(new() { Table = first.Id, Field = "Id" });
                component.SetJoinType(second.Id, "LEFT");
                component.Render();
                html = root.ToHtmlString();
                Check(second.KeepLeftRows && html.Contains("value=\"LEFT\" selected")
                    && DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE").Contains("LEFT JOIN"),
                    "Selecting LEFT JOIN did not update the dropdown and generated SQL");
                component.SetJoinType(second.Id, "INNER");
                component.Render();
                Check(!second.KeepLeftRows && root.ToHtmlString().Contains("value=\"INNER\" selected")
                    && DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE").Contains("INNER JOIN"),
                    "Selecting INNER JOIN did not restore the dropdown and SQL");
                component.SetJoinType(second.Id, "invalid");
                Check(!second.KeepLeftRows, "Invalid join type changed the design");
                component.ConnectFields(first.Id, "Id", second.Id, "CustomerId");
                Check(second.Joins.Count == 1, "Reconnecting fields duplicated the join");
                component.DismissWireMenu();
                Check(!root.ToHtmlString().Contains("Join settings"), "Join settings did not close");
                component.SetFieldSearch(first.Id, "Name");
                Check(component.VisibleColumns(first).Select(c => c.Name).SequenceEqual(["Id", "Name"]), "Field search hid a joined field or retained unrelated fields");
                component.ToggleCompact(first.Id);
                Check(component.VisibleColumns(first).Select(c => c.Name).SequenceEqual(["Id"]), "Compact view retained unselected fields");
                design.Outputs.Add(new() { Table = first.Id, Field = "Name" });
                Check(component.VisibleColumns(first).Select(c => c.Name).SequenceEqual(["Id", "Name"]), "Compact view hid a selected field");
                component.OpenPanel("outputs"); component.Render();
                Check(root.ToHtmlString().Contains("sql-design-drawer") && root.ToHtmlString().Contains("Output alias"), "Output settings did not open on demand");
                component.OpenPanel("outputs"); component.Render();
                Check(!root.ToHtmlString().Contains("sql-design-drawer"), "Output settings remained visible after closing");
                design.Outputs.Add(new() { Table = second.Id, Field = "CustomerId", Alias = "notes" });
                design.Outputs[1].Alias = "T1_Notes";
                component.AddOutputs(first, first.Columns);
                component.AddOutputs(first, first.Columns);
                Check(design.Outputs.Count == 4 && design.Outputs[1].Alias == "T1_Notes" && design.Outputs[3].Alias == "t1_Notes_2",
                    "Select all duplicated fields or failed to preserve unique output aliases");
            });
        });
        await test("SQL designer suggests unique compatible key fields and leaves ambiguous matches unjoined", () =>
        {
            var design = new DataPieMaui.Services.Shared.SqlQueryDesign();
            var customers = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Customers", Columns = [new("Id", typeof(long)), new("Name", typeof(string))] };
            var orders = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Orders", Columns = [new("Id", typeof(long)), new("CustomerId", typeof(int)), new("Name", typeof(string))] };
            design.Tables.AddRange([customers, orders]);
            var join = DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(design, orders);
            Check(join is { Suggested: true, LeftField: "Id", RightField: "CustomerId" } && join.LeftTable == customers.Id, "CustomerId was not linked to Customers.Id");
            var other = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Other", Columns = [new("Id", typeof(long)), new("Name", typeof(string))] };
            design.Tables.Add(other);
            Check(DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(design, other) == null, "Generic Id/Name fields were automatically joined");
            var products = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Products", Columns = [new("SKU", typeof(string))] };
            var stock = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Stock", Columns = [new("sku", typeof(string))] };
            var keys = new DataPieMaui.Services.Shared.SqlQueryDesign(); keys.Tables.AddRange([products, stock]);
            Check(DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(keys, stock) is { LeftField: "SKU", RightField: "sku" }, "Case-insensitive shared key was not recognized");
            var more = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "More", Columns = [new("Sku", typeof(string))] };
            keys.Tables.Add(more);
            Check(DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(keys, more) == null, "Ambiguous shared keys were guessed");
            var incompatible = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "BadStock", Columns = [new("SKU", typeof(long))] };
            var bad = new DataPieMaui.Services.Shared.SqlQueryDesign(); bad.Tables.AddRange([products, incompatible]);
            Check(DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(bad, incompatible) == null, "Incompatible key types were linked");
            return Task.CompletedTask;
        });
        await test("Object browser keeps its context for the current schema and resets stale selections", () =>
        {
            var state = new DataPieMaui.Services.Shared.ObjectBrowserState();
            var schema = new DBUtil.DbSchema();
            state.Bind(schema);
            var selected = new DBUtil.DefinitionObject("Table", "main", "Items");
            state.Search = "Items"; state.SidebarHidden = true; state.Selected = selected;
            state.Bind(schema);
            Check(state.Search == "Items" && state.SidebarHidden && ReferenceEquals(state.Selected, selected), "Returning to the same schema lost browser context");
            state.Bind(new DBUtil.DbSchema());
            Check(state.Selected == null, "Changing schema retained a stale selected object");
            return Task.CompletedTask;
        });
        await test("Visual SQL design builds executable joins, typed filters and ordered outputs", () =>
        {
            var design = new DataPieMaui.Services.Shared.SqlQueryDesign();
            var first = new DataPieMaui.Services.Shared.SqlDesignTable
            {
                Name = "Items", Schema = "dbo", Label = "Items",
                Columns = [new("Id", typeof(long)), new("Name", typeof(string))]
            };
            var second = new DataPieMaui.Services.Shared.SqlDesignTable
            {
                Name = "Items", Schema = "dbo", Label = "Items",
                Columns = first.Columns, KeepLeftRows = true
            };
            design.Tables.AddRange([first, second]);
            second.Joins.Add(new() { LeftTable = first.Id, LeftField = "Id", RightField = "Id" });
            design.Outputs.Add(new() { Table = first.Id, Field = "Id", Alias = "RecordId", Sort = "DESC" });
            design.Outputs.Add(new() { Table = second.Id, Field = "Name", Alias = "DisplayName" });
            design.Conditions.Add(new() { Table = first.Id, Field = "Id", Operator = ">=", Value = "2" });
            string sql = DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE");
            using var db = new SQLiteConnection(connection);
            db.Open();
            using var command = new SQLiteCommand(sql, db);
            using (var reader = command.ExecuteReader())
            {
                Check(reader.Read() && reader.GetInt64(0) == 2 && reader.GetString(1) == "second" && !reader.Read(), "Designed query returned the wrong join/filter result");
            }
            design.Conditions.Clear();
            design.Conditions.Add(new() { Table = second.Id, Field = "Name", Value = "O'Brien" });
            Check(DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLSERVER").Contains("N'O''Brien'"), "Designer did not quote a string literal");
            design.Conditions[0].Table = first.Id; design.Conditions[0].Field = "Id"; design.Conditions[0].Value = "1 OR 1=1";
            try { DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE"); throw new Exception("Invalid numeric filter accepted"); }
            catch (InvalidOperationException) { }
            design.Conditions.Clear();
            second.Joins.Clear();
            try { DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE"); throw new Exception("Unjoined table accepted"); }
            catch (InvalidOperationException) { }
            return Task.CompletedTask;
        });
        await test("SQL workbench escapes highlighted text and bounds query history", () =>
        {
            string html = DataPieMaui.Components.Shared.SqlHighlighter.Html("SELECT '<script>alert(1)</script>' -- comment");
            Check(!html.Contains("<script>") && html.Contains("&lt;script&gt;") && html.Contains("sql-keyword"), "SQL highlighting did not escape markup");
            string Coloured(string sql) => string.Join(",", System.Text.RegularExpressions.Regex.Matches(DataPieMaui.Components.Shared.SqlHighlighter.Html(sql), "<span class=\"sql-(keyword|function)\">([^<]+)").Select(m => (m.Groups[1].Value == "keyword" ? "" : "f:") + m.Groups[2].Value));
            string coloured = Coloured("CREATE PROC P AS EXEC Q\n go 5 -- x\nSELECT o.Key, go FROM o\nGO") + ";" + Coloured("REPLACE INTO T VALUES(REPLACE (a, 1, 2))");
            Check(coloured == "CREATE,PROC,AS,EXEC,go,SELECT,FROM,GO;REPLACE,INTO,VALUES,f:REPLACE", "Keywords are coloured wrongly: " + coloured);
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
        await test("Startup lists saved connections and connects from a row", async () =>
        {
            string storePath = Path.Combine(root, "startup-connections.db");
            var controller = new WorkspaceController(desktop, storePath);
            new ConnectionStore(storePath).Save(new Dbinfo { Dbname = "Missing", Dbtype = "SQLITE", ConnectionStrings = "Data Source=" + Path.Combine(root, "missing.db") + ";FailIfMissing=True" });
            new ConnectionStore(storePath).Save(new Dbinfo { Dbname = "Fixture", Dbtype = "SQLITE", ConnectionStrings = connection });
            string status = controller.Context.State.Status;
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                int id = await renderer.Mount(new ConnectionsPage { Workspace = controller }, []);
                Check(controller.Context.Form.ConnectionTab == "Saved" && controller.Context.Connections.Count == 2, "Startup did not open the saved list");
                Check(controller.Context.State.Status == status, "Loading the list replaced the startup guidance");
                var failing = renderer.Fire(id, "aria-label", "Connect Missing", "onclick", new MouseEventArgs());
                for (int i = 0; i < 500 && controller.Context.Dialogs.Current == null; i++) await Task.Delay(10);
                Check(controller.Context.Dialogs.Current != null, "Failed connection was not reported");
                controller.Context.Dialogs.Complete(true); await failing;
                Check(!controller.Context.State.IsConnected && renderer.HasElement(id, "type", "password"), "Failed SQLite connection did not offer its password");
                controller.Context.Form.SqlitePassword = "for the first row";
                await renderer.Fire(id, "aria-label", "Connect Fixture", "onclick", new MouseEventArgs());
                Check(controller.Context.State.IsConnected && controller.Context.Section == "Query"
                    && controller.Context.State.Connection.StartsWith("Fixture"), "Row connected to the wrong database or reused another row's password");
                controller.Navigate("Connections");
                await renderer.Mount(new ConnectionsPage { Workspace = controller }, []);
                Check(controller.Context.Form.ConnectionTab == "Saved", "Returning after connecting did not show the list");
            });
        });
        await test("Editing a saved connection keeps its identity, settings and stored password", async () =>
        {
            string storePath = Path.Combine(root, "edit-connections.db");
            var store = new ConnectionStore(storePath);
            store.Save(new Dbinfo { Dbname = "Sales", Dbtype = "SQLSERVER", ConnectionStrings = "Data Source=one;Initial Catalog=db;User ID=reader;Password=\"p;w\";Connect Timeout=77" });
            var record = store.Load().Single();
            var draft = new DataPieMaui.Services.Shared.ConnectionDraft(record) { Name = " Renamed " };
            Check(draft.Server == "one" && draft.Database == "db" && draft.UserName == "reader" && draft.Password == "", "Draft lost its settings or exposed the password");
            var renamed = draft.ToRecord();
            Check(renamed.Id == record.Id && renamed.Dbname == "Renamed" && renamed.ConnectionStrings == record.ConnectionStrings, "Renaming rewrote the connection");
            draft.Server = "two";
            var moved = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(draft.ToRecord().ConnectionStrings);
            Check(moved.DataSource == "two" && moved.Password == "p;w" && moved.ConnectTimeout == 77, "Blank password or unrelated settings were not kept");
            draft.Password = "new;pw";
            Check(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(draft.ToRecord().ConnectionStrings).Password == "new;pw", "Password was not replaced");
            draft.Authentication = "Windows";
            var windows = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(draft.ToRecord().ConnectionStrings);
            Check(windows.IntegratedSecurity && windows.UserID == "" && windows.Password == "", "Windows authentication kept the old credentials");
            store.Save(renamed);
            store.Save(new Dbinfo { Dbname = "db", Dbtype = "SQLSERVER", ConnectionStrings = record.ConnectionStrings }, true);
            Check(store.Load().Single().Dbname == "Renamed", "Saving a renamed connection again created a duplicate");
            var damaged = new DataPieMaui.Services.Shared.ConnectionDraft(new Dbinfo { Id = 5, Dbname = "Broken", Dbtype = "SQLSERVER", ConnectionStrings = "not a connection" }) { Server = "s", Database = "d" };
            Check(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(damaged.ToRecord().ConnectionStrings).DataSource == "s", "Damaged entry could not be repaired");

            store.Save(new Dbinfo { Dbname = "Local", Dbtype = "SQLITE", ConnectionStrings = connection });
            var controller = new WorkspaceController(desktop, storePath);
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                int id = await renderer.Mount(new ConnectionsPage { Workspace = controller }, []);
                await renderer.Fire(id, "data-edit-connection", "Local", "onclick", new MouseEventArgs());
                await renderer.Fire(id, "aria-label", "Connection name", "oninput", new ChangeEventArgs { Value = "" });
                var invalid = renderer.Fire(id, "class", "connection-details", "onsubmit", EventArgs.Empty);
                Check(controller.Context.Dialogs.Current != null, "Blank name was accepted");
                controller.Context.Dialogs.Complete(true); await invalid;
                Check(renderer.HasElement(id, "aria-label", "Connection name"), "Validation discarded the draft");
                await renderer.Fire(id, "aria-label", "Connection name", "oninput", new ChangeEventArgs { Value = "Local copy" });
                await renderer.Fire(id, "class", "connection-details", "onsubmit", EventArgs.Empty);
                Check(!renderer.HasElement(id, "aria-label", "Connection name") && controller.Context.Connections.Any(c => c.Dbname == "Local copy"), "Saved name was not shown");
                await renderer.Fire(id, "aria-label", "Connect Local copy", "onclick", new MouseEventArgs());
                Check(controller.Context.State.IsConnected && controller.Context.State.Connection.StartsWith("Local copy"), "Renamed connection did not open");
            });
            Check(store.Load().Count == 2, "Editing added or removed an entry");
        });
        await test("Blank SQLite creation connects without saving configuration and never overwrites files", async () =>
        {
            var blankPath = Path.Combine(root, "new-blank.db");
            var picker = new FakeDesktop();
            var blankWorkspace = new WorkspaceController(picker, Path.Combine(root, "blank-connections.db"));
            var page = new ConnectionsPage { Workspace = blankWorkspace };
            await page.InitializeAsync();
            await blankWorkspace.Context.ConnectionActions.CreateSqliteAsync((english, _) => english);
            Check(!File.Exists(blankPath) && !blankWorkspace.Context.State.IsConnected, "Canceled picker created or connected a database");
            picker.NewSave = () => Task.FromResult<string?>(blankPath);
            picker.Save = () => throw new Exception("Creation must not use the file-creating save picker" );
            await blankWorkspace.Context.ConnectionActions.CreateSqliteAsync((english, _) => english).WaitAsync(TimeSpan.FromSeconds(10));
            Check(File.Exists(blankPath) && new FileInfo(blankPath).Length > 0, "SQLite file was not initialized");
            Check(blankWorkspace.Context.State.IsConnected && blankWorkspace.Context.Section == "Query" && blankWorkspace.Context.Form.SqlitePath == blankPath, "New database was not connected");
            Check(blankWorkspace.Context.Database.Schema!.Tables.Count == 0 && blankWorkspace.Context.Exports.Count == 0 && blankWorkspace.Context.Connections.Count == 0, "Database not empty or connection unexpectedly saved");
            Check(new ConnectionStore(Path.Combine(root, "blank-connections.db")).Load().Count == 0, "Connection configuration was persisted");
            using (var db = new SQLiteConnection(new SQLiteConnectionStringBuilder { DataSource = blankPath, Pooling = false }.ToString()))
            {
                db.Open(); using var integrity = new SQLiteCommand("PRAGMA integrity_check", db); Check(Convert.ToString(integrity.ExecuteScalar()) == "ok", "Created database is invalid");
                using var create = new SQLiteCommand("CREATE TABLE KeepMe(Id INTEGER); INSERT INTO KeepMe VALUES(1)", db); create.ExecuteNonQuery();
            }
            var bytes = File.ReadAllBytes(blankPath);
            var previous = blankWorkspace.Context.State.Connection;
            var pending = blankWorkspace.Context.ConnectionActions.CreateSqliteAsync((english, _) => english);
            for (int i = 0; i < 100 && blankWorkspace.Context.Dialogs.Current == null; i++) await Task.Delay(10);
            Check(blankWorkspace.Context.Dialogs.Current?.Title == "File already exists", "Existing destination did not produce a friendly notice");
            blankWorkspace.Context.Dialogs.Complete(true); await pending;
            Check(File.ReadAllBytes(blankPath).SequenceEqual(bytes) && blankWorkspace.Context.State.Connection == previous, "Existing database or current connection was changed");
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
                (workbench.ObjectKind, workbench.Search, workbench.Collapsed, workbench.Design, workbench.DesignerOpen, workbench.DesignSchema) = ("Table", "", true, new(), true, context.Database.Schema);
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
                    Check(!workbench.Collapsed, "The table list did not open");
                    await Click("data-add-table", key);
                    Check(workbench.Design.Tables.Single().Name == "Items", "The table was not added");
                    await Click("data-toggle-results", "True");
                    Check(workbench.DesignResults, "Results were not shown");
                    await Click("data-toggle-results", "True");
                    Check(!workbench.DesignResults, "Results were not hidden");
                    await context.SqlRuns.PreviewDesignAsync("SELECT Id FROM Items", (en, _) => en);
                    Check(workbench.DesignResults && context.Results.Current!.RowCount > 0, "A preview did not show its results");
                }
                finally { (workbench.ObjectKind, workbench.Collapsed, workbench.Design, workbench.DesignerOpen, workbench.DesignResults) = (kind, false, new(), false, false); }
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
        await test("Excel worksheet SQL supports sheet names, types and reviewed table creation", async () =>
        {
            var excel = Path.Combine(root, "structure.xlsx");
            var rows = new[] { new Dictionary<string, object> { ["Code"] = "00123", ["Quantity"] = 4, ["Rate"] = 1.5, ["Odd]Name"] = "value" } };
            MiniExcelLibs.MiniExcel.SaveAs(excel, rows, sheetName: "Orders");
            Check(DataPieCore.ExcelTableSql.Sheets(excel).SequenceEqual(new[] { "Orders" }), "Worksheet names missing");
            var sqlServer = DataPieCore.ExcelTableSql.Generate(excel, "Orders", "SQLSERVER");
            Check(sqlServer.Contains("CREATE TABLE [Orders]") && sqlServer.Contains("[Code] NVARCHAR(255)") && sqlServer.Contains("[Quantity] INT") && sqlServer.Contains("[Rate] FLOAT") && sqlServer.Contains("[Odd]]Name]"), "Incorrect types or quoting");
            workspace.Context.Form.CreateTablePath = excel;
            workspace.Context.Form.CreateTableSheet = "Orders";
            var page = new TableDesignPage { Workspace = workspace };
            await page.GenerateAsync();
            Check(workspace.Context.Form.CreateTableSql.Contains("CREATE TABLE \"Orders\""), "Sheet name not used as table name");
            workspace.Context.Form.CreateTableSql = workspace.Context.Form.CreateTableSql.Replace("\"Orders\"", "\"ReviewedOrders\"");
            string draft = workspace.Context.Form.CreateTableSql;
            workspace.Context.Form.CreateTableSheet = "AnotherSheet";
            var stale = page.CreateAsync();
            Check(workspace.Context.Dialogs.Current is { Title: "Use previous SQL draft" } staleDialog && staleDialog.Sql == draft,
                "Changing the worksheet did not identify the old SQL draft");
            workspace.Context.Dialogs.Complete(false);
            await stale;
            Check(workspace.Context.Form.CreateTableSql == draft && !workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "ReviewedOrders"),
                "Canceling the stale draft action lost the edit or executed it");
            workspace.Context.Form.CreateTableSheet = "Orders";
            var pending = page.CreateAsync();
            Check(workspace.Context.Dialogs.Current?.Title == "Create table" && !workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "ReviewedOrders"), "Creation did not await confirmation");
            workspace.Context.Dialogs.Complete(false); await pending;
            Check(!workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "ReviewedOrders"), "Cancellation created table");
            pending = page.CreateAsync(); workspace.Context.Dialogs.Complete(true); await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "ReviewedOrders") && workspace.Context.Exports.Any(x => x.Name == "ReviewedOrders"), "Reviewed SQL was not executed or schema not refreshed");
            using var db = new SQLiteConnection(connection); db.Open();
            using var drop = new SQLiteCommand("DROP TABLE ReviewedOrders", db); drop.ExecuteNonQuery();
            await workspace.Context.Database.ConnectAsync(workspace.Context.Database.Connection!);
            workspace.Context.Exports.RemoveAll(x => x.Name == "ReviewedOrders");
        });
        await test("Excel SQL types respect INT ranges and UTF-16 length boundaries across all rows", () =>
        {
            var excel = Path.Combine(root, "type-boundaries.xlsx");
            var rows = new[]
            {
                new Dictionary<string, object?> { ["IntMax"] = int.MaxValue, ["IntMin"] = int.MinValue, ["Above"] = 1, ["Below"] = 1, ["Len255"] = new string('x',255), ["Len256"] = "short", ["Emoji255"] = string.Concat(Enumerable.Repeat("😀",127)) + "x", ["Emoji256"] = string.Concat(Enumerable.Repeat("😀",128)), ["Mixed"] = 42, ["Empty"] = null },
                new Dictionary<string, object?> { ["IntMax"] = 0, ["IntMin"] = 0, ["Above"] = (long)int.MaxValue + 1, ["Below"] = (long)int.MinValue - 1, ["Len255"] = "short", ["Len256"] = new string('x',256), ["Emoji255"] = "short", ["Emoji256"] = "short", ["Mixed"] = new string('x',256), ["Empty"] = null }
            };
            MiniExcelLibs.MiniExcel.SaveAs(excel, rows, sheetName: "Types");
            var sql = DataPieCore.ExcelTableSql.Generate(excel, "Types", "SQLSERVER");
            foreach (var name in new[] { "IntMax", "IntMin" }) Check(sql.Contains("["+name+"] INT NULL"), "INT boundary failed: "+name);
            foreach (var name in new[] { "Above", "Below" }) Check(sql.Contains("["+name+"] BIGINT NULL"), "BIGINT overflow detection failed: "+name);
            foreach (var name in new[] { "Len255", "Emoji255", "Empty" }) Check(sql.Contains("["+name+"] NVARCHAR(255) NULL"), "255-unit boundary failed: "+name);
            foreach (var name in new[] { "Len256", "Emoji256", "Mixed" }) Check(sql.Contains("["+name+"] NVARCHAR(MAX) NULL"), "Long or mixed text failed: "+name);
            var sqlite = DataPieCore.ExcelTableSql.Generate(excel, "Types", "SQLITE");
            Check(sqlite.Contains("\"Above\" INTEGER NULL") && sqlite.Contains("\"Len255\" TEXT NULL"), "SQLite types changed");
            return Task.CompletedTask;
        });
        await test("Excel inference ignores blank strings and stops after 1000 data rows", () =>
        {
            var excel = Path.Combine(root, "inference-sample.xlsx");
            var rows = Enumerable.Range(1, 1001).Select(i => new Dictionary<string, object?>
            {
                ["Numeric"] = i == 1001 ? "not numeric" : i <= 3 ? new[] { "", "   ", "\t\r\n" }[i-1] : i,
                ["Range"] = i == 1001 ? (long)int.MaxValue + 1 : 1,
                ["Text"] = i == 1001 ? new string('x',256) : "short",
                ["LastSample"] = i == 1000 ? "text at boundary" : i
            }).ToArray();
            MiniExcelLibs.MiniExcel.SaveAs(excel, rows, sheetName: "Sample");
            var sql = DataPieCore.ExcelTableSql.Generate(excel, "Sample", "SQLSERVER");
            Check(sql.Contains("[Numeric] INT NULL"), "Blank strings changed numeric inference");
            Check(sql.Contains("[Range] INT NULL") && sql.Contains("[Text] NVARCHAR(255) NULL"), "Inference read row 1001");
            Check(sql.Contains("[LastSample] NVARCHAR(255) NULL"), "Inference excluded data row 1000");
            var shorter = Path.Combine(root, "inference-short.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(shorter, rows.Take(4).ToArray(), sheetName: "Sample");
            Check(DataPieCore.ExcelTableSql.Generate(shorter, "Sample", "SQLSERVER").Contains("[Numeric] INT NULL"), "Short worksheet ignored numeric values after blanks");
            return Task.CompletedTask;
        });
        await test("Excel inference recognizes native dates and unambiguous date text", () =>
        {
            var excel = Path.Combine(root, "date-types.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(excel, new[]
            {
                new Dictionary<string, object?> { ["NativeDate"] = new DateTime(2026,10,12), ["TextDate"] = "2026-10-12", ["Combined"] = new DateTime(2026,10,12), ["ChineseDate"] = "2026年10月12日", ["Timestamp"] = "2026-10-12T09:30:15.1234567", ["Midnight"] = "2026-10-12 00:00:00", ["NativeTime"] = new DateTime(2026,10,12), ["Invalid"] = "2026-02-30", ["NumberCode"] = "20261012", ["Mixed"] = "2026-10-12", ["Ambiguous"] = "10/12/2026" },
                new Dictionary<string, object?> { ["NativeDate"] = null, ["TextDate"] = "  ", ["Combined"] = "2026/10/13", ["ChineseDate"] = "2026年1月2日", ["Timestamp"] = "2026-10-13 08:15:00", ["Midnight"] = "2026-10-13", ["NativeTime"] = new DateTime(2026,10,13,9,30,0), ["Invalid"] = "bad", ["NumberCode"] = "00123", ["Mixed"] = "not a date", ["Ambiguous"] = "11/12/2026" }
            }, sheetName: "Dates");
            var sql = DataPieCore.ExcelTableSql.Generate(excel, "Dates", "SQLSERVER");
            foreach (var name in new[] { "NativeDate", "TextDate", "Combined", "ChineseDate" })
                Check(sql.Contains("["+name+"] DATE NULL"), "Date inference failed for " + name + ": " + sql);
            foreach (var name in new[] { "Timestamp", "Midnight", "NativeTime" })
                Check(sql.Contains("["+name+"] DATETIME2 NULL"), "Time information lost for " + name);
            foreach (var name in new[] { "Invalid", "NumberCode", "Mixed", "Ambiguous" })
                Check(sql.Contains("["+name+"] NVARCHAR(255) NULL"), "Non-date text was converted: " + name);
            var sqlite = DataPieCore.ExcelTableSql.Generate(excel, "Dates", "SQLITE");
            Check(sqlite.Contains("\"TextDate\" TEXT NULL"), "SQLite date should remain TEXT");
            return Task.CompletedTask;
        });
        await test("Excel Id columns generate identity primary keys and SQLite assigns IDs", async () =>
        {
            foreach (var header in new[] { "Id", "ID", "id" })
            {
                var excel = Path.Combine(root, "identity-" + Guid.NewGuid().ToString("N") + ".xlsx");
                MiniExcelLibs.MiniExcel.SaveAs(excel, new[] { new Dictionary<string, object> { [header] = "source-id", ["Name"] = "example" } }, sheetName: "IdentityRows");
                var sqlServer = DataPieCore.ExcelTableSql.Generate(excel, "IdentityRows", "SQLSERVER");
                Check(sqlServer.Contains("[" + header + "] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY"), "SQL Server Id was inferred from Excel values instead of using identity");
                var sqlite = DataPieCore.ExcelTableSql.Generate(excel, "IdentityRows", "SQLITE");
                Check(sqlite.Contains("\"" + header + "\" INTEGER PRIMARY KEY AUTOINCREMENT"), "SQLite identity missing");
                using var db = new SQLiteConnection("Data Source=:memory:"); db.Open();
                using var create = new SQLiteCommand(sqlite, db); create.ExecuteNonQuery();
                using var insert = new SQLiteCommand("INSERT INTO IdentityRows(Name) VALUES('first'),('second'); DELETE FROM IdentityRows WHERE " + header + "=2; INSERT INTO IdentityRows(Name) VALUES('third');", db); insert.ExecuteNonQuery();
                using var checkId = new SQLiteCommand("SELECT MAX(" + header + ") FROM IdentityRows", db);
                Check(Convert.ToInt64(checkId.ExecuteScalar()) == 3, "SQLite did not generate monotonically increasing IDs");
            }
        });
        await test("Connection page recreation preserves loaded configuration and status", async () =>
        {
            var connections = workspace.Context.Connections;
            var status = workspace.Context.State.Status;
            connectionsPage = new ConnectionsPage { Workspace = workspace };
            await connectionsPage.InitializeAsync();
            Check(ReferenceEquals(connections, workspace.Context.Connections), "Recreated page reloaded connection configuration");
            Check(workspace.Context.State.Status == status && !workspace.IsOperationRunning, "Recreated page changed operation status");
        });
        await test("Import opens table editor and export previews preserve page inputs and selection", async () =>
        {
            string sql = workspace.Context.Form.Sql;
            workspace.Navigate("Import");
            workspace.Context.Form.ImportTable = "Items";
            var previousResult = workspace.Context.Results.Current;
            await importPage.EditImportTableAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(desktop.TableEditor?.TableName == "Items" && desktop.TableEditor.Data.Rows.Count == 2, "Wrong import target editor");
            Check(ReferenceEquals(workspace.Context.Results.Current, previousResult), "Import edit replaced query preview");
            desktop.TableEditor!.Data.Dispose();
            Check(workspace.Context.Section == "Import" && workspace.Context.Form.Sql == sql, "Edit changed navigation or SQL editor");
            var captureWorkbench = workspace.Context.Results.LoadFullAsync();
            workspace.Context.Dialogs.Complete(true);
            await captureWorkbench.WaitAsync(TimeSpan.FromSeconds(10));
            var workbenchArchive = workspace.Context.Results.Current!;
            Check(workbenchArchive.HasArchive, "Workbench did not save its full result");
            workspace.Navigate("Export");
            var view = workspace.Context.Exports.Single(x => x.Name == "ItemNames"); view.Selected = true;
            await exportPage.PreviewItemAsync(view).WaitAsync(TimeSpan.FromSeconds(10));
            Check(workspace.Context.ObjectResults.Current?.Source == "View · ItemNames" && workspace.Context.ObjectResults.Current.ColumnCount == 1 && workspace.Context.ObjectResults.Current.GetColumnName(0) == "Name", "Wrong view preview");
            Check(view.Selected && workspace.Context.Form.Sql == sql && workspace.Context.Form.ImportTable == "Items" && workspace.Context.Section == "Export", "Preview changed user choices");
            view.Selected = false;
            await exportPage.PreviewItemAsync(workspace.Context.Exports.Single(x => x.Name == "ManyRows")).WaitAsync(TimeSpan.FromSeconds(10));
            var limited = workspace.Context.ObjectResults.Current!;
            Check(limited is { Truncated: true, RowCount: 100, HasArchive: false, LoadFullResult: not null },
                "Object preview should defer capturing the complete result");
            var load = limited.LoadFullResult!(limited);
            Check(workspace.Context.Dialogs.Current?.Sql == "SELECT * FROM `ManyRows`", "Full result did not use the active object's SQL");
            workspace.Context.Dialogs.Complete(true);
            await load.WaitAsync(TimeSpan.FromSeconds(10));
            var complete = workspace.Context.ObjectResults.Current!;
            Check(complete is { HasArchive: true, TotalRows: 1001, LoadFullResult: null }, "Complete object result was not captured");
            var match = complete.SearchFull(get => Convert.ToInt64(get("0")) == 1001);
            Check(match.RowCount == 1 && Convert.ToInt64(match.GetValue(0, 0)) == 1001, "Complete result search missed a row outside the preview");
            string fullCsv = Path.Combine(root, "full-object-preview.csv");
            complete.Export(fullCsv, csv: true);
            Check(File.ReadLines(fullCsv).Count() == 1002, "Complete result export lost rows");
            Check(ReferenceEquals(workbenchArchive, workspace.Context.Results.Current), "Object preview replaced the workbench result");
            workbenchArchive.Export(Path.Combine(root, "independent-workbench-preview.csv"), csv: true);
            queryPage.ClearSql();
            Check(workspace.Context.Results.Current == null && ReferenceEquals(complete, workspace.Context.ObjectResults.Current),
                "Clearing the workbench affected the object result");
            workspace.Context.Form.Sql = sql;
            await queryPage.PreviewTextAsync(null);
            await limited.LoadFullResult(limited).WaitAsync(TimeSpan.FromSeconds(10));
            Check(ReferenceEquals(complete, workspace.Context.ObjectResults.Current), "A stale preview replaced the current result");
            var pending = exportPage.PreviewItemAsync(new("not in schema", "Table"));
            Check(workspace.Context.Dialogs.Current?.Title == "Query data failed", "Unknown object was not rejected");
            workspace.Context.Dialogs.Complete(true); await pending;
            workspace.Navigate("Query");
        });
        await test("Export tabs retain selections and select only the active category", () =>
        {
            exportPage.ChangeTab("Table"); exportPage.SelectAll(true);
            Check(workspace.Context.Exports.Where(x => x.Kind == "Table").All(x => x.Selected), "Tables not selected");
            Check(workspace.Context.Exports.Where(x => x.Kind == "View").All(x => !x.Selected), "Hidden views selected");
            exportPage.ChangeTab("View"); exportPage.SelectAll(true); exportPage.SelectAll(false);
            Check(workspace.Context.Exports.Where(x => x.Kind == "Table").All(x => x.Selected), "View clear changed table selection");
            workspace.Navigate("Query"); workspace.Navigate("Export");
            Check(workspace.Context.Form.ExportTab == "View", "Export tab lost during navigation");
            exportPage.ChangeTab("Table"); exportPage.SelectAll(false); workspace.Navigate("Query");
            return Task.CompletedTask;
        });
        await test("Batch export includes hidden selections in both Excel formats and CSV", async () =>
        {
            string output = Path.Combine(root, "batch-standard.xlsx");
            var selected = workspace.Context.Exports.Where(x => x.Kind == "Table" && x.Name == "Items" || x.Kind == "View" && x.Name == "ItemNames").ToArray();
            Check(selected.Length == 2, "Test table and view not found");
            foreach (var item in workspace.Context.Exports) item.Selected = selected.Contains(item);
            desktop.Save = () => Task.FromResult<string?>(output);
            try
            {
                exportPage.ChangeTab("View");
                workspace.Context.Form.ExportSearch = "no matching objects";
                await exportPage.ExportBatchAsync("standard");
                Check(File.Exists(output) && workspace.Context.State.Status.Contains(output), "Standard export did not complete");
                using var zip = System.IO.Compression.ZipFile.OpenRead(output);
                using var book = zip.GetEntry("xl/workbook.xml")!.Open();
                System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                var names = System.Xml.Linq.XDocument.Load(book).Descendants(ns + "sheet").Select(s => (string)s.Attribute("name")!).ToArray();
                Check(names.OrderBy(n => n).SequenceEqual(new[] { "ItemNames", "Items" }), "Standard export lost selected table or view");
                foreach (string name in new[] { "sheet1", "sheet2" })
                {
                    using var stream = zip.GetEntry("xl/worksheets/" + name + ".xml")!.Open();
                    var xml = System.Xml.Linq.XDocument.Load(stream);
                    Check(xml.Descendants(ns + "row").Count() == 3 && !xml.Descendants(ns + "autoFilter").Any(), "Batch data or plain mode incorrect");
                }

                string formattedOutput = Path.Combine(root, "batch-formatted.xlsx");
                desktop.Save = () => Task.FromResult<string?>(formattedOutput);
                await exportPage.ExportBatchAsync("formatted");
                using (var formattedZip = System.IO.Compression.ZipFile.OpenRead(formattedOutput))
                foreach (string name in new[] { "sheet1", "sheet2" })
                {
                    using var stream = formattedZip.GetEntry("xl/worksheets/" + name + ".xml")!.Open();
                    var xml = System.Xml.Linq.XDocument.Load(stream);
                    Check(xml.Descendants(ns + "row").Count() == 3 && xml.Descendants(ns + "autoFilter").Any(), "Formatted batch export lost rows or formatting");
                }

                string miniOutput = Path.Combine(root, "batch-mini.xlsx");
                desktop.Save = () => Task.FromResult<string?>(miniOutput);
                await exportPage.ExportBatchAsync("mini");
                Check(DataPieCore.ExcelTableSql.Sheets(miniOutput).OrderBy(n => n).SequenceEqual(new[] { "ItemNames", "Items" }),
                    "MiniExcel export lost a selection outside the search results");

                string csvFolder = Path.Combine(root, "batch-search-csv");
                Directory.CreateDirectory(csvFolder);
                desktop.Folder = csvFolder;
                await exportPage.ExportBatchAsync("csv");
                Check(Directory.GetFiles(csvFolder).Select(Path.GetFileName).OrderBy(n => n).SequenceEqual(new[] { "ItemNames.csv", "Items.csv" }),
                    "CSV export lost a selection outside the search results");
            }
            finally
            {
                workspace.Context.Form.ExportSearch = "";
                exportPage.ChangeTab("Table");
                desktop.Save = () => Task.FromResult<string?>(null);
                desktop.Folder = null;
                foreach (var item in workspace.Context.Exports) item.Selected = false;
            }
        });
        await test("Batch export search preserves selections outside the matches", async () =>
        {
            var form = workspace.Context.Form;
            var items = workspace.Context.Exports.Single(x => x.Name == "Items");
            var names = workspace.Context.Exports.Single(x => x.Name == "ItemNames");
            var many = workspace.Context.Exports.Single(x => x.Name == "ManyRows");
            await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            try
            {
                await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var page = new ExportPage { Workspace = workspace };
                    int id = await renderer.Mount(page, []);
                    await renderer.Fire(id, "aria-label", "Search tables", "oninput", new ChangeEventArgs { Value = " iTeM " });
                    Check(form.ExportSearch == " iTeM ", "Typing did not update the keyword");
                    page.SelectAll(true);
                    Check(items.Selected && !names.Selected, "Selecting table matches crossed categories");
                    many.Selected = true;
                    page.ChangeTab("View");
                    Check(form.ExportSearch == " iTeM ", "Changing tabs cleared the keyword");
                    page.SelectAll(true);
                    Check(names.Selected, "The keyword was not applied in the views tab");
                    page.SelectAll(false);
                    Check(items.Selected && many.Selected && !names.Selected, "Clearing matches removed a hidden selection");
                });
            }
            finally
            {
                form.ExportSearch = "";
                exportPage.ChangeTab("Table");
                foreach (var item in workspace.Context.Exports) item.Selected = false;
            }
        });
        await test("Confirmation prevents execution and concurrent operations; cancel is safe", async () =>
        {
            workspace.Context.Form.Sql = "INSERT INTO Items VALUES(3, 'third')";
            var running = queryPage.ExecuteTextAsync(null);
            Check(workspace.Context.Dialogs.Current?.CanCancel == true && workspace.Context.State.Busy, "Missing confirmation or busy guard");
            Check(Count(connection) == 2, "SQL ran before confirmation");
            int calls = desktop.ResultWindows;
            await queryPage.PreviewTextAsync(null);
            await importPage.ImportFileAsync();
            await exportPage.ExportBatchAsync("csv");
            Check(workspace.Context.Dialogs.Current?.Title == "Run SQL", "Page actions do not share the confirmation/operation guard");
            workspace.Navigate("Export");
            Check(desktop.ResultWindows == calls && workspace.Context.Section == "Query", "Concurrent action bypassed guard");
            workspace.Context.Dialogs.Complete(false);
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 2 && !workspace.Context.State.Busy && workspace.Context.State.Status == "Run SQL canceled.", "Cancel reported completion or changed data");
            running = queryPage.ExecuteTextAsync(null);
            workspace.Context.Dialogs.Complete(true);
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 3 && workspace.Context.State.Status.Contains("rows affected"), "Confirmed SQL did not run");
        });
        await test("Save picker cancellation, CSV overwrite confirmation and export", async () =>
        {
            workspace.Context.Form.Sql = "SELECT * FROM Items";
            await queryPage.PreviewTextAsync(null);
            var full = workspace.Context.Results.LoadFullAsync(); workspace.Context.Dialogs.Complete(true); await full;
            Task Export() => workspace.Context.Preview.ExportAsync(workspace.Context.Results, workspace.Context.Results.Current!, csv: true);
            desktop.Save = () => Task.FromResult<string?>(null);
            await Export();
            Check(workspace.Context.State.Status == "Export preview canceled.", "Picker cancellation reported success");
            var export = Path.Combine(root, "workspace-export.csv");
            desktop.Save = () => Task.FromResult<string?>(export);
            await Export().WaitAsync(TimeSpan.FromSeconds(10));
            Check(File.ReadAllText(export).Contains("third"), "Query export incomplete");
            Check(workspace.Context.State.Status == "Exported to " + export && workspace.Context.State.StatusFiles.SequenceEqual([Path.GetFullPath(export)]), "Query export status missing completion or file path");
            var folder = Path.Combine(root, "workspace-exports"); Directory.CreateDirectory(folder);
            var existing = Path.Combine(folder, "Items.csv"); File.WriteAllText(existing, "keep me");
            desktop.Folder = folder; exportPage.SelectAll(false);
            workspace.Context.Exports.Single(x => x.Name == "Items").Selected = true;
            var running = exportPage.ExportBatchAsync("csv");
            Check(workspace.Context.Dialogs.Current?.Title == "Replace CSV files", "Missing overwrite confirmation");
            workspace.Context.Dialogs.Complete(false); await running;
            Check(File.ReadAllText(existing) == "keep me", "Cancel overwrote the file");
            running = exportPage.ExportBatchAsync("csv"); workspace.Context.Dialogs.Complete(true); await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(File.ReadAllText(existing).Contains("third"), "Batch CSV export failed");
            Check(workspace.Context.State.Status.Contains("Batch export completed in")
                && workspace.Context.State.Status.Contains(Path.GetFullPath(existing)), "Batch export status missing completion or file path");
        });
        await test("Failed connection preserves workspace and releases operation guard", async () =>
        {
            string before = workspace.Context.State.Connection;
            workspace.Context.Form.SqlitePath = Path.Combine(root, "missing-workspace.db");
            var running = workspace.Context.ConnectionActions.ConnectSqliteAsync();
            Check(workspace.Context.Dialogs.Current?.Title.Contains("failed") == true, "No error dialog");
            Check(workspace.CanClose, "Error dialog prevents closing app");
            workspace.Context.Dialogs.Complete(true); await running;
            Check(workspace.Context.State.Connection == before && workspace.Context.Results.Current != null && !workspace.IsOperationRunning, "Failure discarded workspace or left it locked");
            workspace.Context.Form.SqlitePath = path;
        });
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
                proceduresPage.ChangeTab("WithoutParameters"); workspace.Context.Form.ProcedureSearch = "missing"; proceduresPage.ClearSelection(); Check(!plain.Selected, "Selection hidden by the search was not cleared"); workspace.Context.Form.ProcedureSearch = "";
            }
            finally
            {
                workspace.Context.Procedures.Clear(); workspace.Context.Procedures.AddRange(previous);
                workspace.Context.State.DatabaseType = "SQLITE"; workspace.Context.Form.ProcedureTab = "WithoutParameters";
            }
        });
        await test("Saved connections default to encrypted certificate trust without changing identity", () =>
        {
            var previous = workspace.Context.Connections;
            int previousId = workspace.Context.Form.SelectedConnectionId;
            var first = new Dbinfo { Id = 9001, Dbname = "first", Dbtype = "SQLSERVER", ConnectionStrings = "Server=one;Database=db;Integrated Security=true;Encrypt=Strict" };
            var second = new Dbinfo { Id = 9002, Dbname = "second", Dbtype = "SQLSERVER", ConnectionStrings = "Server=two;Database=db;Integrated Security=true" };
            try
            {
                workspace.Context.Connections = [first, second];
                workspace.Context.ConnectionActions.Select(first.Id);
                var draft = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(workspace.Context.Form.ConnectionString);
                Check(draft.TrustServerCertificate && draft.Encrypt == Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Mandatory, "Strict encryption prevented explicit certificate trust");
                Check(first.ConnectionStrings.Contains("Encrypt=Strict"), "Unsaved setting changed stored record");
                workspace.Context.ConnectionActions.Select(second.Id);
                var next = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(workspace.Context.Form.ConnectionString);
                Check(next.TrustServerCertificate && next.DataSource == "two", "Saved connection defaults or identity incorrect");
            }
            finally { workspace.Context.Connections = previous; workspace.Context.ConnectionActions.Select(previousId); }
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
                workspace.Context.ObjectBrowser.SidebarHidden = true;
                var restored = await renderer.RenderComponentAsync<SchemaHarness>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["HostWorkspace"] = workspace
                }));
                Check(restored.ToHtmlString().Contains("sidebar-hidden") && restored.ToHtmlString().Contains("value=\"Items\"")
                    && restored.ToHtmlString().Contains("object-browser-preview"), "Recreating the browser did not restore its search, selection and sidebar");
                workspace.Context.ObjectBrowser.Search = ""; workspace.Context.ObjectBrowser.SidebarHidden = false;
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
                await browser.Browser.SelectAsync(view); browser.Render();
                Check(component.ToHtmlString().Contains("View definition"), "Definition action missing");
                var pending = browser.Browser.ShowDefinitionAsync();
                for (int i = 0; i < 200 && workspace.Context.Dialogs.Current == null; i++) await Task.Delay(10);
                Check(!string.IsNullOrEmpty(workspace.Context.Dialogs.Current?.Sql), "Definition not read on demand");
                workspace.Context.Dialogs.Complete(true); await pending;
                await browser.Browser.RefreshAsync(); browser.Render();
                Check(component.ToHtmlString().Contains("Select a table, view or procedure"), "Refresh retained stale selection");
            });
        });
        await test("Blazor pages render, encode input and show accessible confirmations", async () =>
        {
            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<IJSRuntime, NoopJs>();
            services.AddSingleton<IErrorBoundaryLogger, BoundaryLogger>();
            await using var provider = services.BuildServiceProvider();
            workspace.Context.Form.Sql = "SELECT '<script>alert(1)</script>'";
            var pages = new[]
            {
                ("Connections", "Connect to SQL Server", "Windows 身份验证"), ("Connections", "connection-row", "新建连接"), ("Query", "SQL editor", "SQL 编辑器"),
                ("TableDesign", "Excel worksheet", "忽略空单元格"),
                ("DatabaseSchema", "Database objects", "按名称或架构搜索对象"), ("Import", "Source folder", "源文件夹"),
                ("Export", "Search views", "搜索视图"), ("Procedures", "Run selected procedures", "运行选中的存储过程"),
                ("Migration", "Choose destination and convert", "可以在发布前取消"),
                ("Migration", "Choose destination and generate script", "转换以当前 SQLite .txt 文件内容为准"),
                ("About", "Blazor Hybrid", "在同一个桌面工作台中")
            };
            // Render the conversion page without connecting to an external SQL Server.
            workspace.Context.State.DatabaseType = "SQLSERVER";
            foreach (var (section, expected, expectedChinese) in pages)
            {
                workspace.Navigate(section);
                if (section == "Export") exportPage.ChangeTab("View");
                if (section == "Import") workspace.Context.Form.ImportOptions.Batch = true;
                if (section == "Migration") workspace.Context.State.DatabaseType = expected == "Choose destination and generate script" ? "SQLITE" : "SQLSERVER";
                if (section == "Connections") workspace.Context.Form.ConnectionTab = expected == "connection-row" ? "Saved" : "SqlServer";
                await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
                string html = await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await renderer.RenderComponentAsync<Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Controller"] = workspace }));
                    return component.ToHtmlString();
                });
                Check(html.Contains(expected), "Missing content for " + section);
                if (section == "Migration")
                {
                    string otherAction = expected == "Choose destination and generate script" ? "Choose destination and convert" : "Choose destination and generate script";
                    Check(!html.Contains(otherAction) && !html.Contains("Database migration direction"), "Migration shows an irrelevant direction or direction tabs");
                    Check(html.Contains("<h2>SQL Server object script</h2>") == (expected == "Choose destination and convert"), "SQL Server object script action shown for wrong provider");
                }
                if (section == "Import") Check(!html.Contains("Drop table"), "Deletion remains on import page" );
                if (section == "TableDesign") Check(html.Contains("Generate SQL") && !html.Contains("Drop table"), "Create page is missing its form or still offers deletion");
                if (section == "Import") Check(html.Contains(">Query&amp;Edit</button>") && !html.Contains("Query data"), "Import edit button missing or old preview button retained");
                if (section == "Query")
                {
                    Check(!html.Contains(">Query&amp;Edit</button>") && !html.Contains("Run and export"), "SQL workbench retained removed menu actions");
                    Check(html.Contains("Clear editor") && html.Contains("Execute SQL"), "SQL workbench menu lost its core actions");
                    Check(!html.Contains("Show fields") && !html.Contains("Insert name") && !html.Contains("sql-object-fields"),
                        "SQL object list retained field expansion or insertion controls");
                }
                if (section == "Export") Check(html.Contains("Query data"), "Object query button missing in " + section);
                if (section == "Procedures") Check(!html.Contains("object-preview"), "Procedures incorrectly offer table preview");
                if (section == "Export") Check(html.Contains("View definition") && !html.Contains("SQL definition"), "Definition action missing or SQL eagerly shown");
                Check(!html.Contains("<script>alert(1)</script>"), "SQL rendered as markup");
                Check(!html.Contains("workspace-body\" inert"), "Idle workspace is inert");
                string chinese = await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await renderer.RenderComponentAsync<Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        ["Controller"] = workspace, ["InitialLanguage"] = "zh-CN"
                    }));
                    return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
                });
                Check(chinese.Contains("lang=\"zh-CN\"") && chinese.Contains("界面语言")
                    && chinese.Contains(expectedChinese), "Missing Chinese content for " + section);
                Check(workspace.Context.Form.Sql == "SELECT '<script>alert(1)</script>'", "Localization changed the SQL draft");
                if (renderUi) SaveHtml(section, html);
            }
            await using (var definitionRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string definitionHtml = await definitionRenderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await definitionRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.SqlDefinitionView>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Sql"] = "SELECT '<script>alert(1)</script>'" }));
                    return component.ToHtmlString();
                });
                Check(!definitionHtml.Contains("<script>") && definitionHtml.Contains("&lt;script&gt;") && definitionHtml.Contains("Copy SQL"), "Definition is not encoded or copy action missing");
            }
            var editSession = new DataPieMaui.Services.Shared.DefinitionEditorSession(
                new DBUtil.DefinitionObject("View", "dbo", "Example", 1),
                new DBUtil.ObjectDefinition("CREATE VIEW dbo.Example AS SELECT 1 AS Id") { CanEdit = true },
                "Test server / database", (_, _) => throw new Exception("Rendering must not save"));
            editSession.BeginEdit(); editSession.Draft = "CREATE VIEW dbo.Example AS SELECT '<script>bad</script>' AS Id";
            var editDialog = workspace.Context.Dialogs.ShowDefinitionAsync("dbo.Example", editSession.Original.Sql, "", editSession);
            Check(!workspace.CanClose, "Native window close ignored dirty draft");
            workspace.NotifyCloseBlocked(); Check(editSession.DiscardAction == "close", "Window close did not prompt");
            editSession.KeepEditing(); editSession.Review();
            await using (var editorRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string editorHtml = await editorRenderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await editorRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.WorkspaceDialogView>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Dialogs"] = workspace.Context.Dialogs }));
                    return component.ToHtmlString();
                });
                Check(editorHtml.Contains("Confirm save") && editorHtml.Contains("Test server / database") && editorHtml.Contains("definition-diff"), "Save review missing target or diff");
                Check(!editorHtml.Contains("<script>bad</script>"), "Draft SQL rendered as markup");
                if (renderUi) SaveHtml("DefinitionEdit", editorHtml);
            }
            workspace.Context.Dialogs.Complete(false); await editDialog;
            var procedureCompletion = new TaskCompletionSource<DBUtil.ProcedureExecutionResult>();
            var procedureSession = new DataPieMaui.Services.Shared.ProcedureExecutionSession("server / db", new("Procedure", "dbo", "Run"),
                [new("@Text", System.Data.SqlDbType.NVarChar, 100, 0, 0, System.Data.ParameterDirection.Input)], (_, _) => procedureCompletion.Task);
            procedureSession.Inputs[0].Text = "<script>bad</script>";
            procedureSession.Review();
            var procedureDialog = workspace.Context.Dialogs.ShowAsync(procedureSession);
            await using (var procedureRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string html = await procedureRenderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await procedureRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.WorkspaceDialogView>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Dialogs"] = workspace.Context.Dialogs }));
                    return component.ToHtmlString();
                });
                Check(html.Contains("Confirm run") && html.Contains("server / db") && !html.Contains("<script>bad</script>"), "Procedure confirmation target or encoding failed");
            }
            var runningProcedure = procedureSession.ConfirmAsync();
            Check(!workspace.CanClose, "Native window allowed closing during procedure execution");
            procedureCompletion.SetResult(new(-1, 0, new Dictionary<string, object>())); await runningProcedure;
            Check(workspace.CanClose, "Native close remained blocked after execution");
            workspace.Context.Dialogs.Complete(true); await procedureDialog;
            workspace.Context.State.DatabaseType = "SQLITE";
            workspace.Navigate("Query");
            // Initialization has already completed, so a static render can display a pending dialog.
            var dialogTask = workspace.Context.Dialogs.ConfirmAsync("Confirm test", "<script>not markup</script>", "Run");
            await using (var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string html = await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await renderer.RenderComponentAsync<Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Controller"] = workspace }));
                    return component.ToHtmlString();
                });
                Check(html.Contains("<dialog") && html.Contains("aria-labelledby=\"dialog-title\"") && html.Contains(" inert"), "Modal accessibility contract missing");
                Check(!html.Contains("<script>not markup</script>"), "Dialog message rendered as markup");
                if (renderUi) SaveHtml("Dialog", html);
            }
            workspace.Context.Dialogs.Complete(false); Check(!await dialogTask, "Dialog cancellation failed");
        });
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
            var pending = schemaPage.DropSelectedTableAsync();
            Check(workspace.Context.Dialogs.Current?.Title == "Drop table" && workspace.Context.Database.Schema!.Tables.Any(t => t.Name == target), "Table deleted before confirmation");
            workspace.Context.Dialogs.Complete(false); await pending;
            Check(workspace.Context.Database.Schema!.Tables.Any(t => t.Name == target), "Cancel deleted table");
            pending = schemaPage.DropSelectedTableAsync(); workspace.Context.Dialogs.Complete(true); await pending.WaitAsync(TimeSpan.FromSeconds(10));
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
                using var exported = MiniExcelLibs.MiniExcel.QueryAsDataTable(output, useHeaderRow: true);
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
            pending = page.DropSelectedTableAsync();
            Check(workspace.Context.Dialogs.Current?.Title == "Drop table", "Drop skipped confirmation");
            workspace.Context.Dialogs.Complete(false); await pending;
            Check(workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "SchemaActions"), "Cancel deleted the table");
            pending = page.DropSelectedTableAsync(); workspace.Context.Dialogs.Complete(true); await pending.WaitAsync(TimeSpan.FromSeconds(10));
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
        await test("Workspace file and folder import use the selected target", async () =>
        {
            workspace.Context.Form.ImportPath = Path.Combine(root, "workspace-export.csv");
            await importPage.ImportFileAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 3, "Single-file import failed");
            workspace.Context.Form.ImportFolder = Path.Combine(root, "workspace-exports");
            await importPage.ImportDirectoryAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 6 && workspace.Context.State.Status.StartsWith("Batch import completed"), "Batch import or completion status failed");

            string retryFolder = Directory.CreateDirectory(Path.Combine(root, "retry-import")).FullName;
            File.WriteAllText(Path.Combine(retryFolder, "a.csv"), "Id,Name\n10,first\n");
            File.WriteAllText(Path.Combine(retryFolder, "b.csv"), "InvalidColumn\nbroken\n");
            File.WriteAllText(Path.Combine(retryFolder, "c.csv"), "Id,Name\n12,last\n");
            workspace.Context.Form.ImportFolder = retryFolder;
            workspace.Context.Form.ImportOptions.SampleCsv = true;
            var failed = importPage.ImportDirectoryAsync();
            for (int i = 0; i < 200 && workspace.Context.Dialogs.Current == null && !failed.IsCompleted; i++) await Task.Delay(10);
            var report = workspace.Context.Dialogs.Current?.Message;
            workspace.Context.Dialogs.Complete(false);
            await failed.WaitAsync(TimeSpan.FromSeconds(10));
            Check(report?.Contains("Imported: a.csv\nFailed: b.csv\nPending: c.csv") == true && Count(connection) == 7,
                "Batch failure did not report which files had committed");
            File.WriteAllText(Path.Combine(retryFolder, "b.csv"), "Id,Name\n11,fixed\n");
            await importPage.ImportDirectoryAsync().WaitAsync(TimeSpan.FromSeconds(10));
            workspace.Context.Form.ImportOptions.SampleCsv = false;
            Check(Count(connection) == 9, "Retry did not resume from the failed file");
        });
        await test("Low-memory XLSX import preserves text IDs alongside CSV files in a batch", async () =>
        {
            var options = workspace.Context.Form.ImportOptions;
            Check(options.LowMemoryXlsx && !options.ReadOptions.UseMiniExcel, "Low-memory XLSX import must be enabled by default");
            string folder = Directory.CreateDirectory(Path.Combine(root, "mixed-import")).FullName;
            File.WriteAllText(Path.Combine(folder, "a.csv"), "Id,Name\n21,CSV\n");
            MiniExcelLibs.MiniExcel.SaveAs(Path.Combine(folder, "b.xlsx"), new[] { new { Id = 22, Name = "00123" } });
            workspace.Context.Form.ImportFolder = folder;
            await importPage.ImportDirectoryAsync().WaitAsync(TimeSpan.FromSeconds(10));
            using var db = new SQLiteConnection(connection);
            db.Open();
            using var check = new SQLiteCommand("SELECT COUNT(*) FROM Items WHERE (Id=21 AND Name='CSV') OR (Id=22 AND Name='00123')", db);
            Check(Convert.ToInt64(check.ExecuteScalar()) == 2, "Mixed import changed text or skipped a file");
        });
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
            }
            finally { workspace.Context.Procedures.Remove(other); }
        });
    }

    private static void SaveHtml(string name, string html)
    {
        string directory = Path.Combine(Environment.CurrentDirectory, "tmp", "ui-review"); Directory.CreateDirectory(directory);
        string css = File.ReadAllText(Path.Combine(Environment.CurrentDirectory, "DataPieMaui", "wwwroot", "workspace.css"));
        File.WriteAllText(Path.Combine(directory, name + ".html"), "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><style>" + css + "</style><body>" + html + "</body></html>");
    }
    private static long Count(string connection)
    {
        using var access = new SQLiteConnection(connection); access.Open();
        using var command = new SQLiteCommand("SELECT COUNT(*) FROM Items", access); return (long)command.ExecuteScalar();
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    public sealed class SchemaHarness : DatabaseSchemaView
    {
        [Parameter] public WorkspaceController HostWorkspace { get; set; } = default!;
        [Parameter] public Action<SchemaHarness>? Capture { get; set; }
        protected override void OnInitialized() { Workspace = HostWorkspace; Capture?.Invoke(this); }
        public void Render() => StateHasChanged();
    }
    public sealed class DesignerHarness : DataPieMaui.Components.Shared.SqlDesigner
    {
        [Parameter] public Action<DesignerHarness>? Capture { get; set; }
        protected override void OnInitialized() => Capture?.Invoke(this);
        public void Render() => StateHasChanged();
    }
    private sealed class FakeDesktop : IDesktopServices
    {
        public int ResultWindows { get; private set; }
        public DataPieCore.TableEditorSession? TableEditor { get; private set; }
        public Task ShowTableEditorAsync(DataPieCore.TableEditorSession session, string connectionLabel) { TableEditor = session; return Task.CompletedTask; }
        public Func<Task<string?>> Save { get; set; } = () => Task.FromResult<string?>(null);
        public Func<Task<string?>> NewSave { get; set; } = () => Task.FromResult<string?>(null);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => NewSave();
        public string? Folder { get; set; }
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveAsync(string name, string extension) => Save();
        public Task<string?> FolderAsync() => Task.FromResult(Folder);
        public Task ShowTablePreviewAsync(QueryResultSession session) { ResultWindows++; return Task.CompletedTask; }
    }
    private sealed class NoopJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken token, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }
    private sealed class BoundaryLogger : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.FromException(exception);
    }
}
