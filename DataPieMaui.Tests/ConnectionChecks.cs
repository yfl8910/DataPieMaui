using System.Data;
using System.Data.SQLite;
using System.Text;
using DataPieCore;
using DataPieMaui.Services;
using DBUtil;
using static TestDatabase;

/// <summary>Saved connections and connection strings.</summary>
internal static class ConnectionChecks
{
    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        var path = Path.Combine(root, "source.db");
        await test("Connection CRUD and duplicate prevention", () =>
        {
            var destination = new ConnectionStore(Path.Combine(root, "connections.db"));
            var record = new Dbinfo { Dbname = "Fixture", Dbtype = "SQLITE", ConnectionStrings = Connection(path) };
            destination.Save(record, true); destination.Save(record, true);
            var records = destination.Load(); Check(records.Count == 1, "Duplicate saved connection");
            Check(records[0].ConnectionStrings == record.ConnectionStrings, "Connection string changed");
            records[0].Dbname = "Renamed"; destination.Save(records[0]);
            Check(destination.Load().Single().Dbname == "Renamed", "Update failed");
            destination.Delete(records[0].Id); Check(destination.Load().Count == 0, "Delete failed");
            return Task.CompletedTask;
        });
        await test("Connecting sorts the objects, leaves the import target open and marks the saved connection", async () =>
        {
            string first = Path.Combine(root, "marked-a.db"), second = Path.Combine(root, "marked-b.db");
            foreach (var file in new[] { first, second })
            {
                SQLiteConnection.CreateFile(file); using var db = new SQLiteConnection(Connection(file)); db.Open();
                using var command = new SQLiteCommand("CREATE TABLE Zebra(Id INTEGER); CREATE TABLE apple(Id INTEGER); CREATE TABLE Mango(Id INTEGER); CREATE VIEW Late AS SELECT 1 A; CREATE VIEW Early AS SELECT 1 A", db);
                command.ExecuteNonQuery();
            }
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, "marked-store.db"));
            var context = workspace.Context; var actions = context.ConnectionActions;
            string Current() => string.Join(",", context.Connections.Where(actions.IsCurrent).Select(c => c.Dbname));
            async Task Connect(string file, bool save) { context.Form.SqlitePath = file; await actions.ConnectSqliteAsync(save).WaitAsync(TimeSpan.FromSeconds(20)); }

            workspace.Navigate("About"); Check(context.State.Status.StartsWith("Select or create"), "The first hint was cleared before connecting");
            await Connect(first, true);
            Check(string.Join(",", context.Database.Schema!.Tables.Select(t => t.Name)) == "apple,Mango,Zebra", "Tables are not sorted");
            Check(string.Join(",", context.Exports.Select(x => x.Name)) == "apple,Mango,Zebra,Early,Late" && string.Join(",", context.SqlObjects.All.Select(x => x.Name)) == "apple,Mango,Zebra,Early,Late", "Pages list objects in another order");
            Check(context.Form.ImportTable == "", "An import target was preselected");
            Check(Current() == "marked-a", "A newly saved connection was not marked");

            var migration = workspace.Conversion;
            var showing = migration.ShowResultAsync(new(context.Desktop, "Done", "完成", "Copied", "已复制", first, []));
            context.Dialogs.Complete(true);
            await showing;

            context.Form.ImportTable = "Zebra"; workspace.Navigate("Import");
            Check(context.State.Status == "Ready." && context.State.ChineseStatus == "就绪。", "The message of the previous page remained");
            context.State.SetStatus("Kept"); workspace.Navigate("Import"); Check(context.State.Status == "Kept", "Staying on the page cleared its message");
            var connected = context.Database.Connection;
            string timing = context.Database.ConnectionTiming;
            var previousSchema = context.Database.Schema;
            await context.RefreshSchemaAsync();
            Check(context.Form.ImportTable == "Zebra" && ReferenceEquals(connected, context.Database.Connection)
                && context.Database.ConnectionTiming == timing && !ReferenceEquals(previousSchema, context.Database.Schema)
                && Current() == "marked-a", "Refreshing changed the active connection, timing or import target");
            var reading = new TaskCompletionSource(); var read = context.Operations.RunReadAsync("Read", async watch => { watch.Start(); await reading.Task; });
            workspace.Navigate("Export"); Check(context.State.Status == "Read…", "Changing pages hid a running read"); reading.SetResult(); await read;

            Check(migration.Report != null && migration.OutputPath == Path.GetFullPath(first), "Navigation or refresh lost the migration report");
            await Connect(second, false); Check(Current() == "" && context.Form.ImportTable == "", "An unsaved database was marked as a saved connection");
            Check(migration is { Report: null, OutputPath: null, Summary: null, ChineseSummary: null } && File.Exists(first),
                "Switching connections must clear the migration result and keep its file");
            await Connect(second, true); Check(Current() == "marked-b", "The mark did not follow the connection");
            var copy = context.Connections.Single(c => c.Dbname == "marked-b"); context.ConnectionStore.Save(new Dbinfo { Dbname = "copy", Dbtype = copy.Dbtype, ConnectionStrings = copy.ConnectionStrings });
            await actions.LoadAsync(); actions.Select(context.Connections.Single(c => c.Dbname == "copy").Id); await actions.ConnectSavedAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Check(Current() == "copy", "Two saved connections to one database were not told apart");
        });
        await test("SQLite passwords are quoted, session-only and hidden in connection details", () =>
        {
            const string password = " secret;Password=other;quote=\"value\" ";
            var config = new DBConfig { ProviderName = "SQLITE", DataBase = path, UserPwd = password };
            var parsed = new SQLiteConnectionStringBuilder(config.GetConstring());
            Check(parsed.Password == password && parsed.DataSource == path && parsed.FailIfMissing, "SQLite password or file path was not preserved safely");
            var store = new ConnectionStore(Path.Combine(root, "password-connections.db"));
            var record = new Dbinfo { Dbname = "Secret", Dbtype = "SQLITE", ConnectionStrings = config.GetConstring() };
            store.Save(record, true);
            config.UserPwd = "changed"; record.ConnectionStrings = config.GetConstring(); store.Save(record, true);
            var saved = store.Load().Single();
            Check(!saved.ConnectionStrings.Contains("password", StringComparison.OrdinalIgnoreCase) && new SQLiteConnectionStringBuilder(saved.ConnectionStrings).DataSource == path, "SQLite password persisted or produced duplicate connections");
            var display = DataPieMaui.Services.Shared.ConnectionCredentials.Display(config.GetConstring());
            Check(!display.Contains("changed") && display.Contains("********"), "Connection details exposed password");
            var resumed = DataPieMaui.Services.Shared.ConnectionCredentials.WithSqlitePassword(saved.ConnectionStrings, password);
            Check(new SQLiteConnectionStringBuilder(resumed).Password == password && !saved.ConnectionStrings.Contains(password), "Reconnect changed the saved configuration");
            config.UserPwd = ""; Check(!new SQLiteConnectionStringBuilder(config.GetConstring()).ContainsKey("Password"), "Empty password changed ordinary SQLite connection behavior");
            return Task.CompletedTask;
        });
        await test("SQL Server authentication string construction", () =>
        {
            var config = new DBConfig { ProviderName = "SQLSERVER", ServerName = "localhost", DataBase = "sample", ValidataType = "Windows" };
            var integrated = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(config.GetConstring());
            Check(integrated.IntegratedSecurity && integrated.InitialCatalog == "sample", "Windows auth failed");
            Check(integrated.Encrypt == Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Mandatory && integrated.TrustServerCertificate, "Secure connection defaults changed");
            Check(!new Microsoft.Data.SqlClient.SqlConnectionStringBuilder().MultiSubnetFailover, "Servers that only offer Named Pipes cannot be reached");
            foreach (var value in new[] { config.GetConstring(), config.GetSQLmasterConstring() })
            {
                var trusted = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(value);
                Check(trusted.TrustServerCertificate && trusted.Encrypt == Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Mandatory, "Certificate option not applied to database and master connections");
            }
            const string explicitSettings = "Server=localhost;Database=sample;Integrated Security=true;Encrypt=Optional;TrustServerCertificate=false";
            var savedConnection = new DatabaseConnectionInfo("SQLSERVER", explicitSettings, "saved");
            Check(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(savedConnection.ConnectionString).TrustServerCertificate, "Saved connection did not trust certificate by default");
            config.ValidataType = "SQL Server"; config.UserName = "test"; config.UserPwd = "a;b=\"c";
            var sqlAuth = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(config.GetConstring());
            Check(!sqlAuth.IntegratedSecurity && sqlAuth.Password == config.UserPwd, "Password escaping failed");
            return Task.CompletedTask;
        });
    }
}
