using System.Data.SQLite;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Saved connections, and how the workspace keeps its state when connecting.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckConnectionsAsync()
    {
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
    }

    private static async Task CheckConnectionPageAsync()
    {
        await test("Connection page recreation preserves loaded configuration and status", async () =>
        {
            var connections = workspace.Context.Connections;
            var status = workspace.Context.State.Status;
            connectionsPage = new ConnectionsPage { Workspace = workspace };
            await connectionsPage.InitializeAsync();
            Check(ReferenceEquals(connections, workspace.Context.Connections), "Recreated page reloaded connection configuration");
            Check(workspace.Context.State.Status == status && !workspace.IsOperationRunning, "Recreated page changed operation status");
        });
    }

    private static async Task CheckFailedConnectionsAsync()
    {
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
    }
}
