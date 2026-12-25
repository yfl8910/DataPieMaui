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
