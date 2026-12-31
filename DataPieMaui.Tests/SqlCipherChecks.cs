using System.Data;
using System.Data.Common;
using System.Text;
using DataPieCore;
using DBUtil;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using DataPieMaui.Services;
using Microsoft.Data.Sqlite;

internal static class SqlCipherChecks
{
    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        string path = Path.Combine(root, "cipher.db");
        const string password = "  密码;'\"=test  ";
        string connectionString = new DBConfig { ProviderName = "SQLITE", DataBase = path, UserPwd = password }.GetConstring();
        void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
        await test("SQLCipher opens encrypted files and rejects incorrect or missing passwords", async () =>
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Password = password, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA cipher_version";
                Check(Convert.ToString(command.ExecuteScalar())?.StartsWith("4.") == true, "SQLCipher 4 native library missing");
                command.CommandText = "CREATE TABLE Items(Id INTEGER PRIMARY KEY, Label TEXT UNIQUE, Amount INTEGER); INSERT INTO Items VALUES(1,'first',10); CREATE VIEW ItemView AS SELECT * FROM Items";
                command.ExecuteNonQuery();
            }
            Check(!Encoding.ASCII.GetString(File.ReadAllBytes(path), 0, 16).StartsWith("SQLite format"), "Fixture was not encrypted");
            var database = new DatabaseOperations();
            var info = new DatabaseConnectionInfo("SQLITE", connectionString, "cipher");
            await database.ConnectAsync(info);
            var table = database.Schema!.Tables.Single(t => t.Name == "Items");
            Check(!table.ColumnsLoaded && table.Columns.Count == 0, "Encrypted login loaded all columns");
            await database.EnsureColumnsAsync(table);
            Check(table.ColumnsLoaded && table.Columns.Count == 3, "Encrypted schema missing");
            foreach (string key in new[] { "wrong", "" })
            {
                string invalid = new DBConfig { ProviderName = "SQLITE", DataBase = path, UserPwd = key }.GetConstring();
                bool failed = false;
                try { await database.ConnectAsync(new DatabaseConnectionInfo("SQLITE", invalid, "invalid")); }
                catch (DbException) { failed = true; }
                Check(failed && database.Connection == info, "Invalid key accepted or previous connection lost");
            }
            string missing = Path.Combine(root, "missing-cipher.db");
            using var absent = DbAccessFactory.Create(new DBConfig { ProviderName = "SQLITE", DataBase = missing, UserPwd = password }.GetConstring(), "SQLITE");
            bool rejected = false;
            try { absent.conn.Open(); } catch (DbException) { rejected = true; }
            Check(rejected && !File.Exists(missing), "Connecting created an unintended encrypted file");
        });
        await test("The SQLite password appears only when it is needed", async () =>
        {
            string plain = Path.Combine(root, "plain-login.db"), empty = Path.Combine(root, "empty-login.db"); File.WriteAllBytes(empty, []);
            using (var db = new System.Data.SQLite.SQLiteConnection("Data Source=" + plain + ";Pooling=False")) { db.Open(); using var command = new System.Data.SQLite.SQLiteCommand("CREATE TABLE T(A)", db); command.ExecuteNonQuery(); }
            Check(ConnectionCredentials.MayBeEncrypted(path) && !ConnectionCredentials.MayBeEncrypted(plain) && !ConnectionCredentials.MayBeEncrypted(empty)
                && !ConnectionCredentials.MayBeEncrypted(Path.Combine(root, "nowhere.db")) && !ConnectionCredentials.MayBeEncrypted(""), "Encrypted files were not recognized");
            var controller = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, "cipher-login.db")); var form = controller.Context.Form; form.NewConnectionTab = "Sqlite";
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var page = new ConnectionsPage { Workspace = controller }; int id = await renderer.Mount(page, []);
                Check(renderer.HasElement(id, "type", "checkbox") && !renderer.HasElement(id, "type", "password"), "The password was shown by default");
                form.SqlitePath = path; await controller.Context.ConnectionActions.ConnectSqliteAsync();
                Check(form.SqliteEncrypted && !controller.Context.State.IsConnected && controller.Context.Dialogs.Current == null, "The password was not requested");
                int again = await renderer.Mount(new ConnectionsPage { Workspace = controller }, []);
                Check(renderer.HasElement(again, "type", "password"), "The password field did not open");
                form.SqlitePassword = "x"; form.SqliteEncrypted = false; Check(form.SqlitePassword == "", "A hidden password was kept");
                form.SqliteEncrypted = true; form.SqlitePassword = password; await controller.Context.ConnectionActions.ConnectSqliteAsync();
                Check(controller.Context.State.IsConnected && !form.SqliteEncrypted && form.SqlitePassword == "", "The encrypted file did not open or its password was kept");
                form.SqlitePath = plain; await controller.Context.ConnectionActions.ConnectSqliteAsync(); Check(controller.Context.State.Connection.StartsWith("plain-login"), "A plain file did not open directly");
            });
        });
        await test("SQLCipher supports queries, bulk import, editing, search and exports after reopening", () =>
        {
            using var access = (SQLiteDbAccess)DbAccessFactory.Create(connectionString, "SQLITE");
            using var data = access.Rows("SELECT * FROM Items; SELECT COUNT(*) FROM Items");
            Check(data.Rows.Count == 1, "Reading rows failed");
            using var source = new DataTable(); source.Columns.Add("Label"); source.Columns.Add("Amount", typeof(long)); source.Rows.Add("second", 20L);
            using (var reader = source.CreateDataReader()) access.BulkInsert("Items", reader);
            var editor = TableEditorSession.Open(connectionString, "SQLITE", "main", "Items");
            Check(editor.TotalRows == 2, "Editor reopen failed");
            editor.Search("Label", "second");
            Check(editor.Data.Rows.Count == 1, "Parameterized search failed");
            editor.Save(editor.Data.Rows[0], new Dictionary<string, object> { ["Label"] = "changed" });
            editor.Search("Label", "changed");
            Check(editor.Data.Rows.Count == 1, "Editing did not persist");
            string export = Path.Combine(root, "cipher-export.xlsx"); editor.ExportExcel(export);
            Check(File.Exists(export) && new FileInfo(export).Length > 0, "Excel export failed");
            Check(SQLiteSqlServerExporter.Generate(connectionString).Sql.Contains("CREATE TABLE"), "SQL Server schema export failed");
            var view = new DefinitionObject("View", "main", "ItemView");
            var original = access.ReadDefinition(view);
            access.SaveDefinition(view, original, "CREATE VIEW ItemView AS SELECT Label FROM Items");
            Check(access.ReadDefinition(view).Sql.Contains("SELECT Label"), "Definition edit failed");
            editor.Delete(editor.Data.Rows.Cast<DataRow>().ToArray());
            editor.Search(null, ""); Check(editor.TotalRows == 1, "Delete failed");
            return Task.CompletedTask;
        });
        await test("GUID parameters of procedures match and store bytes in plain and encrypted files", () =>
        {
            var id = new Guid("11111111-2222-3333-4444-5555555555ab");
            string stored = "X'" + Convert.ToHexString(id.ToByteArray()) + "'";
            foreach (string key in new[] { "", password })
            {
                string file = Path.Combine(root, "guid" + key.Length + ".db");
                using (var created = SQLiteConnections.Create(new System.Data.SQLite.SQLiteConnectionStringBuilder { DataSource = file, Password = key, Pooling = false, FailIfMissing = false }.ToString())) created.Open();
                using var access = (SQLiteDbAccess)DbAccessFactory.Create(new DBConfig { ProviderName = "SQLITE", DataBase = file, UserPwd = key }.GetConstring(), "SQLITE");
                access.ExecuteSql($"CREATE TABLE T(Id INTEGER, G UNIQUEIDENTIFIER); INSERT INTO T VALUES(1,{stored})");
                var procedure = new DefinitionObject("Procedure", "", "Find");
                access.CreateDefinition(procedure, $"@g UNIQUEIDENTIFIER = '{id}' AS\nDECLARE @found UNIQUEIDENTIFIER;\nSET (@found) = SELECT G FROM T WHERE G = @g;\nINSERT INTO T VALUES(2, @g), (3, @found);");
                foreach (var values in new[] { new IDataParameter[] { new System.Data.SQLite.SQLiteParameter("@g", id) }, [] })
                {
                    access.ExecuteProcedure(procedure, access.ReadProcedureParameters(procedure), values);
                    using (var reader = access.GetDataReader("SELECT group_concat(quote(G)) FROM T WHERE Id > 1"))
                        Check(reader.Read() && reader.GetString(0) == stored + "," + stored, (key.Length > 0 ? "Encrypted: " : "Plain: ") + reader.GetValue(0));
                    access.ExecuteSql("DELETE FROM T WHERE Id > 1");
                }
            }
            return Task.CompletedTask;
        });
        await test("Dates that cannot be read later are refused when editing an encrypted file", () =>
        {
            using (var access = DbAccessFactory.Create(connectionString, "SQLITE"))
                access.ExecuteSql("CREATE TABLE Days(Id INTEGER PRIMARY KEY, D DATETIME, E DATE NOT NULL, Note TEXT); INSERT INTO Days VALUES(1,'2026-01-01 08:00:00','3/4/2026','a')");
            string Stored() { using var access = DbAccessFactory.Create(connectionString, "SQLITE"); using var reader = access.GetDataReader("SELECT quote(D)||' '||quote(E)||' '||Note FROM Days"); reader.Read(); return reader.GetString(0); }
            void Edit(params (string Column, string Text)[] edits)
            {
                using var session = TableEditorSession.Open(connectionString, "SQLITE", "main", "Days"); var draft = new RecordDraft(session, session.Data.Rows[0]);
                foreach (var (column, value) in edits) draft[column] = value;
                draft.Prepare()();
            }
            string Refused(params (string, string)[] edits) { try { Edit(edits); } catch (FieldValueException ex) { return ex.ChineseMessage; } return "saved " + Stored(); }
            foreach (string value in new[] { "3/4/2026", "abc" }) Check(Refused(("D", value)) == $"D：“{value}”不是有效的日期，请使用 2026-01-31 这样的写法。", Refused(("D", value)));
            // The old invalid date in E stays until it is edited.
            Edit(("D", "2026/1/31"), ("Note", "b")); Check(Stored() == "'2026-01-31' '3/4/2026' b", Stored());
            Edit(("D", "")); Check(Stored() == "NULL '3/4/2026' b", Stored());
            Check(Refused(("E", "")).Contains("不是有效的日期"), "An empty date was accepted"); Edit(("E", "2026-03-04 05:06")); Check(Stored() == "NULL '2026-03-04 05:06' b", Stored());
            return Task.CompletedTask;
        });
        await test("SQLCipher parameterized procedure scripts retain credentials", () =>
        {
            using var access = (SQLiteDbAccess)DbAccessFactory.Create(connectionString, "SQLITE");
            using (var connection = SQLiteConnections.Create(connectionString))
            {
                connection.Open();
                var schema = new DbSchema
                {
                    Tables = new() { new TableStruct { Name = "Items", TableSchemaName = "dbo" } },
                    Procedures = new() { new Proc { Name = "SetAmount", SchemaName = "dbo", CreateSql = "CREATE PROCEDURE dbo.SetAmount @amount int AS BEGIN UPDATE dbo.Items SET Amount=@amount; END" } }
                };
                Check(SQLiteProcedureScripts.Export(connection, path, schema).Count == 0, "Encrypted script validation failed");
            }
            access.RunProcedure("SetAmount", new IDataParameter[] { new System.Data.SQLite.SQLiteParameter("@amount", 42) });
            using var values = access.Rows("SELECT Amount FROM Items");
            Check(Convert.ToInt64(values.Rows[0][0]) == 42, "Procedure parameters failed across providers");
            var definition = new DefinitionObject("Procedure", "", "SetAmount");
            var original = access.ReadDefinition(definition);
            access.SaveDefinition(definition, original, original.Sql.Replace("Amount", "[Amount]"));
            return Task.CompletedTask;
        });
    }
}
