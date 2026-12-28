using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DBUtil;
using Microsoft.Data.SqlClient;

internal static class SqlProtectionChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Blocked(Action action, string message)
    {
        try { action(); }
        catch (ReadOnlyConnectionException) { return; }
        throw new Exception(message + " was not blocked");
    }

    public static async Task Run(string root, Func<string, Func<Task>, Task> test, IDesktopServices desktop)
    {
        root = Path.Combine(root, "protection"); Directory.CreateDirectory(root);
        await test("Risky SQL is recognized without flagging conditions, definitions, variables or quoted text", () =>
        {
            void Risk(string sql, string expected, string type = "SQLSERVER")
            {
                string actual = string.Join("; ", SqlRisk.Analyze(sql, type).Select(w => w.Kind + " " + w.Target));
                Check(actual == expected, $"{sql} => {actual}");
            }
            Risk("delete from dbo.Orders", "DeleteAll dbo.Orders");
            Risk("DELETE [dbo].[Order Items];", "DeleteAll [dbo].[Order Items]");
            Risk("DELETE TOP (10) FROM T", "DeleteAll T");
            Risk("UPDATE T SET A=1, B=(SELECT MAX(X) FROM U WHERE U.Id=1)", "UpdateAll T");
            Risk("UPDATE T SET A=1 UPDATE U SET B=2 WHERE Id=1", "UpdateAll T");
            Risk("UPDATE T SET A=1 SELECT * FROM U WHERE Id=1", "UpdateAll T");
            Risk("IF 1=1 BEGIN DELETE FROM T END ELSE SELECT 1 WHERE 1=2", "DeleteAll T");
            Risk("DELETE FROM T -- WHERE Id=1", "DeleteAll T");
            Risk("DELETE FROM T /* a /* b */ WHERE Id=1 */", "DeleteAll T");
            Risk("DELETE FROM T WHERE 1 = 1", "DeleteAll T"); Risk("DELETE FROM T WHERE true", "DeleteAll T", "SQLITE");
            Risk("WITH c AS (SELECT * FROM T WHERE Id=1) DELETE FROM c", "DeleteAll c");
            Risk("TRUNCATE TABLE T; DROP TABLE IF EXISTS A, dbo.B; DROP VIEW V", "Truncate T; Drop TABLE A; Drop TABLE dbo.B; Drop VIEW V");
            Risk("ALTER TABLE T DROP COLUMN A", "Drop COLUMN A"); Risk("ALTER TABLE T DROP A", "Drop A", "SQLITE");
            Risk("UPDATE OR ROLLBACK T SET A=1", "UpdateAll T", "SQLITE");
            foreach (string safe in new[]
            {
                "DELETE FROM T WHERE Id=1", "UPDATE T SET A=CASE WHEN B=1 THEN 2 ELSE 3 END WHERE Id=1", "UPDATE o SET A=1 FROM O o JOIN P p ON p.Id=o.Id WHERE p.X=1",
                "SELECT 'DELETE FROM T', [UPDATE] FROM T -- DROP TABLE T", "DELETE FROM #t; DROP TABLE #t; DELETE @rows; TRUNCATE TABLE ##g", "UPDATE STATISTICS T",
                "CREATE TABLE C(P int REFERENCES T(Id) ON DELETE CASCADE ON UPDATE NO ACTION)", "CREATE OR ALTER PROCEDURE P AS DELETE FROM T", "DROP INDEX I ON T",
                "MERGE T USING S ON T.Id=S.Id WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT(Id) VALUES(S.Id);", "GRANT DELETE, UPDATE ON T TO U", "SELECT @update", "DELETE FROM T WHERE CURRENT OF c", "SELECT 'open", ""
            }) Risk(safe, "");
            Risk("INSERT INTO T(Id) VALUES(1) ON CONFLICT(Id) DO UPDATE SET A=2", "", "SQLITE");
            Risk("CREATE TRIGGER R AFTER UPDATE ON T BEGIN UPDATE T SET A=CASE WHEN 1 THEN 1 END; DELETE FROM U; END; DELETE FROM V", "DeleteAll V", "SQLITE");
            return Task.CompletedTask;
        });
        await test("Statements that may change the database are recognized for both databases", () =>
        {
            foreach (string sql in new[] { "SELECT * FROM T", "WITH c AS (SELECT replace(A,'x','y') FROM T) SELECT * FROM c", "VALUES(1)", "EXPLAIN DELETE FROM T", "PRAGMA table_info(T)", "SELECT 'a;DELETE', \"update\" FROM T; -- DROP\n;", "BEGIN; SELECT 1; COMMIT", "SELECT 'open", "" })
                Check(!SqlRisk.MayChange(sql, "SQLITE"), "Read was reported as a change: " + sql);
            foreach (string sql in new[] { "UPDATE T SET A=1 WHERE Id=1", "INSERT INTO T VALUES(1)", "REPLACE INTO T VALUES(1)", "SELECT 1; DELETE FROM T WHERE Id=1", "WITH c AS (SELECT 1 a) DELETE FROM T WHERE Id IN c", "WITH c AS (SELECT 1 a) REPLACE INTO T SELECT * FROM c", "CREATE TABLE U(Id)", "ALTER TABLE T ADD B", "PRAGMA user_version=5", "VACUUM", "/* x */ insert into T values(1)" })
                Check(SqlRisk.MayChange(sql, "SQLITE"), "Change was not recognized: " + sql);
            Check(!SqlRisk.MayChange("SELECT TOP 5 * FROM T", "SQLSERVER") && !SqlRisk.MayChange("SELECT 'open", "SQLSERVER") && !SqlRisk.MayChange("", "SQLSERVER")
                && SqlRisk.MayChange("INSERT T VALUES(1)", "SQLSERVER") && SqlRisk.MayChange("EXEC P", "SQLSERVER"), "SQL Server statements were classified incorrectly");
            return Task.CompletedTask;
        });
        await test("SQL Server read-only checks allow reads and reject every kind of change", () =>
        {
            foreach (string sql in new[] { "SELECT * FROM T", "WITH c AS (SELECT 1 a) SELECT * FROM c", "DECLARE @i int=1; SELECT @i", "(SELECT 1) UNION SELECT 2", "SELECT [Delete], create_date, 'DROP' FROM T", "-- UPDATE\nSELECT 1", "SET ROWCOUNT 5; SELECT 1" })
                Check(SqlRisk.ReadsOnly(sql), "Read was rejected: " + sql);
            foreach (string sql in new[] { "DELETE FROM T WHERE Id=1", "SELECT * INTO #x FROM T", "EXEC P", "sp_rename 'a','b'", "[dbo].[P]", "WITH c AS (SELECT 1 a) DELETE c", "SELECT 1 DROP TABLE T", "DECLARE @s nvarchar(9)='x' EXECUTE(@s)", "SELECT NEXT VALUE FOR S", "DISABLE TRIGGER R ON T", "SET NOCOUNT ON; DISABLE TRIGGER R ON T", "SELECT * FROM OPENQUERY(L,'DELETE T')", "SELECT 1; COMMIT", "SELECT 'open" })
                Check(!SqlRisk.ReadsOnly(sql), "Change was accepted: " + sql);
            return Task.CompletedTask;
        });

        string path = Path.Combine(root, "data.db"), connection = new DBConfig { ProviderName = "SQLITE", DataBase = path }.GetConstring();
        SQLiteConnection.CreateFile(path);
        long Scalar(string sql) { using var db = new SQLiteConnection(connection); db.Open(); using var command = new SQLiteCommand(sql, db); return Convert.ToInt64(command.ExecuteScalar()); }
        Scalar("CREATE TABLE T(Id INTEGER PRIMARY KEY, A TEXT); INSERT INTO T VALUES(1,'a'),(2,'b'); CREATE VIEW V AS SELECT * FROM T");

        await test("Read-only flag is saved with the connection and can be removed", () =>
        {
            foreach (var record in new[]
            {
                new Dbinfo { Dbname = "S", Dbtype = "SQLSERVER", ConnectionStrings = "Data Source=s;Initial Catalog=d;User ID=u;Password=\"p;w\"" },
                new Dbinfo { Dbname = "L", Dbtype = "SQLITE", ConnectionStrings = connection }
            })
            {
                var draft = new ConnectionDraft(record) { ReadOnly = true };
                var locked = draft.ToRecord();
                Check(draft.ReadOnlyChanged && ConnectionAccess.IsReadOnly(new DatabaseConnectionInfo(locked.Dbtype, locked.ConnectionStrings, "x").ConnectionString, locked.Dbtype), "Read-only flag was not stored");
                if (record.Dbtype == "SQLITE") Check(ConnectionAccess.IsReadOnly(ConnectionCredentials.WithSqlitePassword(locked.ConnectionStrings, "pw"), "SQLITE"), "Entering a password removed the read-only flag");
                else Check(new SqlConnectionStringBuilder(locked.ConnectionStrings).Password == "p;w", "Password was lost");
                var again = new ConnectionDraft(locked);
                Check(again.ReadOnly && !again.ReadOnlyChanged, "Read-only flag was not loaded");
                again.ReadOnly = false;
                Check(!ConnectionAccess.IsReadOnly(again.ToRecord().ConnectionStrings, record.Dbtype), "Read-only flag could not be removed");
            }
            return Task.CompletedTask;
        });
        await test("New connections can be read-only and recently used connections come first", async () =>
        {
            string storePath = Path.Combine(root, "recent.db"), other = Path.Combine(root, "other.db"); SQLiteConnection.CreateFile(other);
            // A file from an earlier version.
            using (var old = new SQLiteConnection("Data Source=" + storePath + ";Pooling=False"))
            {
                old.Open(); using var command = new SQLiteCommand("CREATE TABLE Dbinfo(Id INTEGER PRIMARY KEY AUTOINCREMENT, Dbname varchar(50) NOT NULL, ConnectionStrings varchar(255) NOT NULL, Dbtype varchar(20) NOT NULL); INSERT INTO Dbinfo(Dbname,ConnectionStrings,Dbtype) VALUES('One','Data Source=one.db','SQLITE'),('Two',@two,'SQLITE')", old);
                command.Parameters.AddWithValue("@two", new DBConfig { ProviderName = "SQLITE", DataBase = other }.GetConstring()); command.ExecuteNonQuery();
            }
            var store = new ConnectionStore(storePath); string Names() => string.Join(",", store.Load().Select(c => c.Dbname));
            Check(Names() == "One,Two" && store.Load().All(c => c.LastUsed == null), "Earlier connections were lost or reordered");
            var context = new WorkspaceController(desktop, storePath); var page = new ConnectionsPage { Workspace = context }; var form = context.Context.Form;
            form.ConnectionTab = "Saved"; await page.InitializeAsync(); context.Context.ConnectionActions.Select(2); await context.Context.ConnectionActions.ConnectSavedAsync();
            Check(Names() == "Two,One" && store.Load()[0].LastUsed is { } used && Math.Abs((DateTime.Now - used).TotalMinutes) < 5 && context.Context.Connections[0].Dbname == "Two", "Used connection did not move to the top");
            form.SqlitePath = path; form.NewReadOnly = true; await context.Context.ConnectionActions.ConnectSqliteAsync();
            Check(context.Context.Database.IsReadOnly && !form.NewReadOnly && Names() == "data,Two,One" && ConnectionAccess.IsReadOnly(store.Load()[0].ConnectionStrings, "SQLITE"), "New connection was not saved read-only");
            form.SqlitePath = other; await context.Context.ConnectionActions.ConnectSqliteAsync();
            Check(!context.Context.Database.IsReadOnly && Names() == "Two,data,One", "Connecting again did not reuse the saved entry");
            // Renaming is not using.
            var renamed = store.Load()[2]; renamed.Dbname = "Renamed"; store.Save(renamed); Check(Names() == "Two,data,Renamed", "Editing changed the order");
        });
        await test("Read-only SQLite connections read and back up but cannot change anything", () =>
        {
            string locked = ConnectionAccess.WithReadOnly(connection, "SQLITE", true);
            using var access = (SQLiteDbAccess)DbAccessFactory.Create(locked, "SQLITE");
            Check(QueryPreview.Load(locked, "SQLITE", "SELECT * FROM T", 10).RowCount == 2, "Read failed");
            Blocked(() => access.ExecuteSql("DELETE FROM T"), "Execute"); Blocked(() => access.TruncateTable("T"), "Clear");
            using (var rows = new System.Data.DataTable { Columns = { "A" } }.CreateDataReader()) Blocked(() => access.BulkInsert("T", rows), "Import");
            var view = new DefinitionObject("View", "main", "V");
            Blocked(() => access.SaveDefinition(view, access.ReadDefinition(view), "CREATE VIEW V AS SELECT 1"), "Definition");
            var structure = new TableStructure(locked, "SQLITE", null, "T");
            Blocked(() => structure.Execute(structure.DropColumn("A")), "Structure");
            using (var session = TableEditorSession.Open(locked, "SQLITE", "", "T"))
                Check(session is { ConnectionReadOnly: true, CanEdit: false, CanInsert: false } && session.Data.Rows.Count == 2, "Table editor allowed changes");
            bool rejected = false;
            // Free-form SQL reaches SQLite, which refuses it.
            try { QueryPreview.Load(locked, "SQLITE", "DELETE FROM T RETURNING Id", 10); } catch (System.Data.Common.DbException) { rejected = true; }
            Check(rejected && Scalar("SELECT COUNT(*) FROM T") == 2, "Query changed a read-only database");
            Check(File.Exists(SQLiteBackup.Create(locked, DateTime.Now)), "Backup was not created");
            return Task.CompletedTask;
        });
        await test("Run query and execute SQL warn about risky statements and offer a backup", async () =>
        {
            var workspace = new WorkspaceController(desktop, Path.Combine(root, "store.db")); var context = workspace.Context;
            async Task ConnectAsync(string value) { await context.Database.ConnectAsync(new("SQLITE", value, "data")); context.State.DatabaseType = "SQLITE"; await context.RefreshSchemaAsync(); }
            async Task<WorkspaceDialog> Dialog()
            {
                for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
                return context.Dialogs.Current ?? throw new Exception("Dialog did not open");
            }
            int Backups() => Directory.GetFiles(root, "data.backup-*").Length;
            await ConnectAsync(connection);
            var page = new QueryPage { Workspace = workspace };
            await Microsoft.AspNetCore.Components.Dispatcher.CreateDefault().InvokeAsync(async () =>
            {
                context.Form.Sql = "DELETE FROM T";
                var run = page.PreviewTextAsync(null);
                Check((await Dialog()) is { Danger: true, Backup.Enabled: false } dialog && dialog.Message.Contains("DELETE T has no WHERE") && dialog.ChineseMessage!.Contains("会删除所有行"), "Run query did not warn");
                context.Dialogs.Complete(false); await run;
                Check(Scalar("SELECT COUNT(*) FROM T") == 2 && context.State.Status.EndsWith("canceled."), "Canceled statement ran");

                context.Form.Sql = "SELECT * FROM T"; await page.PreviewTextAsync(null);
                Check(context.Dialogs.Current == null && context.Results.Current!.RowCount == 2, "Reading asked for confirmation");

                context.Form.Sql = "UPDATE T SET A='q' WHERE Id=1"; run = page.PreviewTextAsync(null);
                Check((await Dialog()) is { Danger: false, Backup.Enabled: false, Sql: "UPDATE T SET A='q' WHERE Id=1", ChineseTitle: "运行修改语句" }, "Change with a condition ran without asking");
                context.Dialogs.Complete(false); await run; Check(Scalar("SELECT COUNT(*) FROM T WHERE A='q'") == 0, "Declined change ran");
                run = page.PreviewTextAsync(null); await Dialog(); context.Dialogs.Complete(true); await run;
                Check(Scalar("SELECT COUNT(*) FROM T WHERE A='q'") == 1, "Confirmed change did not run");
                int before = Backups(); context.Form.Sql = "UPDATE T SET A='z'";
                run = page.ExecuteTextAsync(null); (await Dialog()).Backup!.Enabled = true; context.Dialogs.Complete(true); await run;
                Check(Scalar("SELECT COUNT(*) FROM T WHERE A='z'") == 2 && Backups() == before + 1, "Confirmed statement did not run after a backup");
                context.Form.Sql = "UPDATE T SET A='y' WHERE Id=1";
                run = page.ExecuteTextAsync(null);
                Check((await Dialog()) is { Danger: false, Backup.Enabled: false }, "Ordinary statement was reported as risky");
                context.Dialogs.Complete(false); await run;

                await ConnectAsync(ConnectionAccess.WithReadOnly(connection, "SQLITE", true));
                run = page.ExecuteTextAsync(null);
                Check((await Dialog()).ChineseMessage!.Contains("只读"), "Read-only connection did not explain why execution stopped");
                context.Dialogs.Complete(true); await run;
                context.Form.Sql = "UPDATE T SET A=1 WHERE Id=1"; await page.PreviewTextAsync(null); Check(context.Dialogs.Current == null, "Read-only connection asked before refusing");
                context.Form.Sql = "DELETE FROM T"; await page.PreviewTextAsync(null);
                Check(context.SqlWorkbench.Error?.Contains("connection is read-only") == true && Scalar("SELECT COUNT(*) FROM T") == 2, "Read-only query changed data");
                var clear = context.TableActions.ClearAsync(context.Database.Schema!.Tables.Single());
                Check((await Dialog()) is { CanCancel: false }, "Clear asked for confirmation on a read-only connection");
                context.Dialogs.Complete(true); await clear;
            });
        });
        const string slow = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x<4000000000) INSERT INTO C SELECT count(*) FROM c;";
        await test("Canceling SQL rolls back unfinished changes and keeps committed statements", async () =>
        {
            string encrypted = Path.Combine(root, "cancel-cipher.db");
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = encrypted, Password = "pw", Pooling = false }.ToString())) { db.Open(); using var create = db.CreateCommand(); create.CommandText = "CREATE TABLE C(A INTEGER)"; create.ExecuteNonQuery(); }
            Scalar("CREATE TABLE C(A INTEGER)");
            foreach (string value in new[] { connection, ConnectionCredentials.WithSqlitePassword("Data Source=" + encrypted, "pw") })
            {
                // Watching the files shows how far a script is. Querying the database would compete for its locks.
                string file = (string)new System.Data.Common.DbConnectionStringBuilder { ConnectionString = value }["Data Source"], journal = file + "-journal";
                byte[] FirstPage() { using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); var page = new byte[4096]; stream.ReadAtLeast(page, page.Length, throwOnEndOfStream: false); return page; }
                byte[] last = []; int changes = 0;
                // Every commit changes the first page before the journal is removed.
                bool Changed(int times) { var page = FirstPage(); if (!page.SequenceEqual(last)) { last = page; changes++; } return changes >= times; }
                long Rows() { using var access = DbAccessFactory.Create(value, "SQLITE"); return Convert.ToInt64(access.Rows("SELECT COUNT(*) FROM C").Rows[0][0]); }
                // Cancels once the script has got far enough, however slow the computer is.
                async Task<bool> Canceled(string sql, Func<bool> reached)
                {
                    using var source = new CancellationTokenSource(); last = FirstPage(); changes = 0;
                    var run = Task.Run(() => { using var access = DbAccessFactory.Create(value, "SQLITE"); return access.ExecuteSql(sql, source.Token); });
                    await Until(() => run.IsCompleted || reached()); source.Cancel();
                    try { await run.WaitAsync(TimeSpan.FromSeconds(10)); return false; } catch (OperationCanceledException) { return true; }
                }
                Check(await Canceled("INSERT INTO C VALUES(1);" + slow, () => Changed(1) && !File.Exists(journal)) && Rows() == 1, "The finished statement was lost or the canceled one was kept");
                Check(await Canceled("BEGIN; INSERT INTO C VALUES(2);" + slow + "COMMIT;", () => File.Exists(journal)) && Rows() == 1, "An open transaction was kept");
                Check(await Canceled(string.Concat(Enumerable.Repeat("INSERT INTO C VALUES(3);", 100_000)), () => Changed(3)) && Rows() is > 1 and < 100_001, "A script of short statements did not stop");
                using (var access = DbAccessFactory.Create(value, "SQLITE")) using (var source = new CancellationTokenSource())
                {
                    access.ExecuteSql("DELETE FROM C WHERE A=3", source.Token); Check(Rows() == 1, "A statement that was not canceled failed");
                    source.Cancel(); try { access.ExecuteSql("DELETE FROM C", source.Token); throw new Exception("Canceled statement ran"); } catch (OperationCanceledException) { }
                }
                Check(Rows() == 1, "A statement ran after being canceled");
            }
        });
        await test("A failing SQLite statement is reported and stops the script, also after a query and with a password", () =>
        {
            foreach (string value in new[] { "Data Source=" + Path.Combine(root, "late-error.db"), ConnectionCredentials.WithSqlitePassword("Data Source=" + Path.Combine(root, "cancel-cipher.db"), "pw") })
            {
                int Run(string sql, bool cancelable) { using var source = new CancellationTokenSource(); using var access = DbAccessFactory.Create(value, "SQLITE"); return access.ExecuteSql(sql, cancelable ? source.Token : default); }
                Run("CREATE TABLE IF NOT EXISTS E(A INTEGER)", false);
                foreach (bool cancelable in new[] { false, true })
                {
                    foreach (string sql in new[] { "SELECT 1; INSERT INTO Missing VALUES(1)", "INSERT INTO E VALUES(1); SELECT * FROM E; SELEC 1" })
                        try { Run(sql, cancelable); throw new Exception("The error was hidden: " + sql); } catch (System.Data.Common.DbException) { }
                    Check(Run("SELECT 1; INSERT INTO E VALUES(1),(2); SELECT 2; INSERT INTO E VALUES(3)", cancelable) == 3, "Rows after a query were not counted");
                }
                long Count() { using var access = DbAccessFactory.Create(value, "SQLITE"); return (long)access.Rows("SELECT COUNT(*) FROM E").Rows[0][0]; }
                Run("CREATE UNIQUE INDEX IF NOT EXISTS UE ON E(A) WHERE A=100; INSERT INTO E VALUES(100)", false); long before = Count();
                foreach (string sql in new[] { "SELECT 1; INSERT INTO E VALUES(100); DELETE FROM E;", "BEGIN; INSERT INTO E VALUES(5); SELECT 1; INSERT INTO E VALUES(100); COMMIT;" })
                {
                    try { Run(sql, true); throw new Exception("The error was hidden: " + sql); } catch (System.Data.Common.DbException) { }
                    Check(Count() == before, "Statements after an error ran: " + sql);
                    var batch = DataPieCore.QueryBatch.Load(value, "SQLITE", sql, 100, default);
                    Check(batch is { Error: System.Data.Common.DbException, Items.Count: 1 } && Count() == before, "Statements after an error ran in a query: " + sql);
                    try { DataPieCore.QueryPreview.LoadFull(value, "SQLITE", sql + "SELECT 2;", 100, _ => { }, default, 1).Archive.Dispose(); throw new Exception("The error was hidden while reading again"); } catch (System.Data.Common.DbException) { }
                    Check(Count() == before, "Statements after an error ran while reading again: " + sql);
                }
            }
            return Task.CompletedTask;
        });
        await test("A failed script shows which statement failed and where it is in the editor", async () =>
        {
            foreach (string password in new[] { "", "pw" })
            {
                string file = Path.Combine(root, $"error-place{password}.db"), value = "Data Source=" + file;
                if (password != "") value = ConnectionCredentials.WithSqlitePassword(value, password);
                using (var access = DbAccessFactory.Create(value + ";FailIfMissing=False", "SQLITE")) access.ExecuteSql("CREATE TABLE P(A INTEGER PRIMARY KEY)");
                SqlErrorPlace? Find(string sql, string editor, int? start, bool query)
                {
                    Exception? error = null;
                    if (query) { try { error = DataPieCore.QueryBatch.Load(value, "SQLITE", sql, 100, default).Error; } catch (Exception ex) { error = ex; } }
                    else try { using var access = DbAccessFactory.Create(value, "SQLITE"); access.ExecuteSql(sql); } catch (Exception ex) { error = ex; }
                    Check(error is System.Data.Common.DbException, "No database error for " + sql);
                    return SqlErrorPlace.Find(error!, sql, editor, start);
                }
                foreach (bool query in new[] { false, true })
                {
                    const string script = "DELETE FROM P;\r\n;-- one; '\r\nINSERT INTO P VALUES(1);\r\n/* two; */ INSERT\r\n INTO P VALUES(1); DELETE FROM P;";
                    var place = Find(script, script, 0, query);
                    Check(place is { Statement: 3, Line: 4, KeepsEarlier: true, Preview: "INSERT INTO P VALUES(1);" } && place.IsIn(script) && !place.IsIn(script + " "), "Wrong place: " + place);
                    Check(script.Replace("\r\n", "\n").Substring(place!.Start!.Value, place.Length) == "INSERT\n INTO P VALUES(1);", "The wrong text would be selected");
                    // A text area has only \n, the text of a file may have \r\n.
                    string part = "INSERT INTO P VALUES(9);\nINSERT INTO Missing VALUES(1);", editor = "SELECT 1;\r\n\r\n" + part.Replace("\n", "\r\n") + "\r\nSELECT 2;";
                    using (var access = DbAccessFactory.Create(value, "SQLITE")) access.ExecuteSql("DELETE FROM P");
                    place = Find(part, editor, 11, query);
                    Check(place is { Statement: 2, Line: 4, Start: 36, Length: 30 }, "Wrong place in a selection: " + place);
                    using (var access = DbAccessFactory.Create(value, "SQLITE")) access.ExecuteSql("DELETE FROM P");
                    Check(Find(part, "SELECT 5", null, query) is { Statement: 2, Line: 2, Start: null } && Find("INSERT INTO Missing VALUES(1);", "", 0, query) == null, "SQL from elsewhere or a single statement was located wrongly");
                }
                Check(Find("SELECT 1;\nSELECT * FROM Missing;", "", null, true) is { Statement: 2, Line: 2, KeepsEarlier: false }, "Failed queries were not located");
            }
            string path = Path.Combine(root, "error-page"); Directory.CreateDirectory(path);
            using (var access = DbAccessFactory.Create("Data Source=" + Path.Combine(path, "data.db"), "SQLITE")) access.ExecuteSql("CREATE TABLE T(Id INTEGER PRIMARY KEY)");
            var workspace = new WorkspaceController(desktop, Path.Combine(path, "store.db")); var context = workspace.Context;
            await context.Database.ConnectAsync(new("SQLITE", "Data Source=" + Path.Combine(path, "data.db"), "data")); context.State.DatabaseType = "SQLITE"; await context.RefreshSchemaAsync();
            var page = new QueryPage { Workspace = workspace }; var tab = context.SqlWorkbench.Queries.Active;
            await Microsoft.AspNetCore.Components.Dispatcher.CreateDefault().InvokeAsync(async () =>
            {
                context.Form.Sql = "SELECT 1;\nSELECT * FROM Missing"; await page.PreviewTextAsync(null);
                Check(tab is { Error: not null, ErrorPlace: { Statement: 2, Line: 2, Start: 10 } }, "The page lost the place of a query error: " + tab.Error + tab.ErrorPlace);
                var run = page.ExecuteTextAsync("SELECT 1; SELECT * FROM Missing");
                for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
                context.Dialogs.Complete(true); await run;
                Check(tab is { Error: not null, ErrorPlace: { Statement: 2, Start: null } }, "SQL that is not in the editor could be selected");
                await page.PreviewTextAsync("SELECT 1"); Check(tab is { Error: null, ErrorPlace: null }, "An old place stayed after a successful query");
            });
        });
        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } placeServer) await test("SQL Server errors show the line in the script", () =>
        {
            SqlErrorPlace? Find(string sql, bool query, string? editor = null, int start = 0)
            {
                Exception? error = null;
                try { if (query) error = QueryBatch.Load(placeServer, "SQLSERVER", sql, 100, default).Error; else { using var access = DbAccessFactory.Create(placeServer, "SQLSERVER"); access.ExecuteSql(sql); } }
                catch (Exception ex) { error = ex; }
                Check(error is SqlException, "No database error for " + sql);
                return SqlErrorPlace.Find(error!, sql, editor ?? sql, start);
            }
            foreach (bool query in new[] { false, true })
            {
                Check(Find("DECLARE @a int = 1;\r\n\r\n  SELECT @a / 0;\r\nSELECT 2;", query) is { Statement: 0, Line: 3, Start: 23, Length: 14, Preview: "", KeepsEarlier: false }, "Wrong line of a runtime error");
                Check(Find("SELECT 1;\nSELEC 2 FROM;", query, "-- a\nSELECT 1;\nSELEC 2 FROM;", 5) is { Line: 3, Start: 15 }, "Wrong line of a selection");
                Check(Find("SELECT 1/0", query) == null && Find("SELECT 1;\nEXEC('SELECT 1\n\n/0')", query) == null && Find("CREATE TABLE #x(a int);\nEXEC sp_rename 'NoSuchTable', 'b'", query) == null, "A line of another text was shown");
            }
            // Independent queries run one by one.
            Check(Find("SELECT 1;\n\nSELECT 2; SELECT 3 AS A,\n  1/0 AS B;", true) is { Line: 3 or 4 } && Find("SELECT 1;\n\nSELECT Missing FROM sys.objects;", true) is { Line: 3 }, "Wrong line in separate queries");
            return Task.CompletedTask;
        });
        await test("SQLite scripts are split only between statements and long ones run quickly", () =>
        {
            const string trigger = "CREATE TEMP TRIGGER R AFTER INSERT ON S BEGIN INSERT INTO N VALUES(CASE WHEN 1 THEN ';END;' END); DELETE FROM N WHERE A=';'; END;";
            string[] parts = ["/* a; */ SELECT ';', \"b;\", [c;], `d;`;", " -- e;\n" + trigger, "EXPLAIN QUERY PLAN SELECT 1;", "BEGIN;", "SELECT 'open; "];
            var split = DataPieCore.SQLiteScript.Split(string.Concat(parts));
            Check(split.SequenceEqual(parts), "Script was split in a wrong place: " + string.Join(" ## ", split));
            Check(DataPieCore.SQLiteScript.Split("SELECT 1;; -- end").SequenceEqual(["SELECT 1;"]) && DataPieCore.SQLiteScript.Split(" -- only").SequenceEqual([" -- only"]), "Comments were handled wrongly");
            string file = "Data Source=" + Path.Combine(root, "long-script.db");
            object? Value(string sql) { using var access = DbAccessFactory.Create(file, "SQLITE"); return access.Rows(sql).Rows[0][0]; }
            int Run(string sql) { using var access = DbAccessFactory.Create(file, "SQLITE"); return access.ExecuteSql(sql); }
            Run("CREATE TABLE S(A INTEGER, B TEXT)");
            string inserts = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"INSERT INTO S VALUES({i},'text; {i}');"));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Check(Run("BEGIN;" + inserts + "COMMIT;") == 20_000 && Equals(Value("SELECT COUNT(*) FROM S"), 20_000L), "Long script lost rows or their count");
            Check(watch.Elapsed.TotalSeconds < 8, $"Long script took {watch.Elapsed.TotalSeconds:F1} s");
            try { Run("DELETE FROM S WHERE A=0; BEGIN;" + inserts + "INSERT INTO Missing VALUES(1); COMMIT;"); throw new Exception("Expected a failure"); }
            catch (System.Data.Common.DbException ex) { Check(ex.Message.Contains("Missing"), ex.Message); }
            Check(Equals(Value("SELECT COUNT(*) FROM S"), 19_999L), "A failed script kept its open transaction or lost committed statements");
            var batch = DataPieCore.QueryBatch.Load(file, "SQLITE", "SELECT 'first' X; BEGIN;" + inserts + "COMMIT; SELECT COUNT(*) FROM S;", 100, default);
            Check(batch is { Error: null, Affected: 20_000, Items: [{ Index: 0 }, { Index: 1 }] } && Equals(batch.Items[1].Data.GetValue(0, 0), 39_999L) && batch.Items[1].Sql.StartsWith("SELECT 'first'"), "Results of a long script are wrong");
            var (again, archive) = DataPieCore.QueryPreview.LoadFull(file, "SQLITE", "SELECT 1; SELECT A FROM S WHERE A=7; DELETE FROM S;", 100, _ => { }, default, 1);
            using (archive) Check(Equals(again.GetValue(0, 0), 7L) && Equals(Value("SELECT COUNT(*) FROM S"), 39_999L), "Reading a result again was wrong or ran the statements behind it");
            return Task.CompletedTask;
        });
        await test("Execute SQL can be canceled from the workspace", async () =>
        {
            var workspace = new WorkspaceController(desktop, Path.Combine(root, "store.db")); var context = workspace.Context; var runner = context.Operations;
            await context.Database.ConnectAsync(new("SQLITE", connection, "data")); context.State.DatabaseType = "SQLITE"; await context.RefreshSchemaAsync();
            var page = new QueryPage { Workspace = workspace }; object? before = Scalar("SELECT COUNT(*) FROM C");
            await Microsoft.AspNetCore.Components.Dispatcher.CreateDefault().InvokeAsync(async () =>
            {
                context.Form.Sql = slow; var run = page.ExecuteTextAsync(null);
                for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
                Check(!runner.CanCancel, "Canceling was offered before the confirmation"); context.Dialogs.Complete(true);
                for (int i = 0; i < 500 && !runner.CanCancel; i++) await Task.Delay(10);
                Check(runner.CanCancel && context.State.ChineseStatus == "正在执行 SQL…", "Canceling was not offered"); await Task.Delay(100);
                runner.Cancel(); Check(!runner.CanCancel, "Canceling was offered twice"); await run.WaitAsync(TimeSpan.FromSeconds(10));
                Check(context.State.ChineseStatus == "SQL 执行已取消。" && context.SqlWorkbench is { Error: null, Tab: "messages" } bench && bench.Message.Contains("rolled back") && !runner.IsRunning && !context.State.Busy, "Cancellation was not reported");
                Check(Equals(Scalar("SELECT COUNT(*) FROM C"), before), "Canceled SQL changed data");
                context.Form.Sql = "INSERT INTO C VALUES(9)"; run = page.ExecuteTextAsync(null);
                for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
                context.Dialogs.Complete(true); await run; Check(context.SqlWorkbench.Message.Contains("1") && !runner.CanCancel, "SQL did not run after a cancellation");
                // Statements that were committed before the cancellation may have changed the list of objects.
                context.Form.Sql = "CREATE TABLE BeforeStop(X INTEGER); " + slow; run = page.ExecuteTextAsync(null);
                for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
                context.Dialogs.Complete(true);
                for (int i = 0; i < 500 && (!runner.CanCancel || Scalar("SELECT COUNT(*) FROM sqlite_schema WHERE name='BeforeStop'") is 0L); i++) await Task.Delay(10);
                runner.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(10));
                Check(context.State.ChineseStatus == "SQL 执行已取消。" && context.Database.Schema!.Tables.Any(t => t.Name == "BeforeStop"), "A table created before the cancellation is not in the list");
            });
        });
        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server) await test("Read-only SQL Server connections read but cannot change anything", () => SqlServer(server));
    }

    private static async Task Until(Func<bool> reached)
    {
        for (int i = 0; i < 1500 && !reached(); i++) await Task.Delay(20);
        Check(reached(), "The SQL did not get far enough to be canceled");
    }

    private static async Task SqlServer(string server)
    {
        string name = "DataPieReadOnly_" + Guid.NewGuid().ToString("N")[..8];
        var builder = new SqlConnectionStringBuilder(server) { Pooling = false };
        object? On(string database, string sql)
        {
            builder.InitialCatalog = database;
            using var db = new SqlConnection(builder.ToString()); db.Open(); using var command = new SqlCommand(sql, db); return command.ExecuteScalar();
        }
        On("master", $"CREATE DATABASE [{name}]");
        try
        {
            On(name, "CREATE TABLE T(Id int PRIMARY KEY, A int DEFAULT 1); INSERT INTO T VALUES(1,1),(2,2)"); On(name, "CREATE PROCEDURE P @x int=1 AS DELETE FROM T"); On(name, "CREATE VIEW V AS SELECT * FROM T");
            string locked = ConnectionAccess.WithReadOnly(builder.ToString(), "SQLSERVER", true);
            using var access = (SqlServerDbAccess)DbAccessFactory.Create(locked, "SQLSERVER");
            var schema = access.ShowDbSchema();
            Check(schema.Tables.Count == 1 && access.ShowTables().Count == 1 && access.ReadTable("dbo", "T").Columns.Count == 2, "Schema could not be read");
            On(name, "CREATE SCHEMA s"); On(name, "CREATE TABLE s.T(K2 nvarchar(20) NOT NULL, K1 int IDENTITY(5,1), V decimal(9,3) NULL DEFAULT 7, W AS (K1*2), CONSTRAINT PK_sT PRIMARY KEY(K1,K2)); CREATE UNIQUE INDEX IX ON s.T(V)");
            string details = string.Join(",", access.ReadTable("s", "T").Columns.Select(c => $"{c.Name}:{c.DisplayType("SQLSERVER")}:{(c.IsPrimaryKey ? "P" : "")}{(c.IsIdentity ? "I" : "")}{(c.IsNullable ? "N" : "")}{(c.IsComputed == true ? "C" : "")}{c.Default}"));
            Check(details == "K2:nvarchar(20):P,K1:int:PI,V:decimal(9,3):N((7)),W:int:NC", "Columns are wrong: " + details);
            string update = DataPieCore.SqlWriter.WriteUpdate(access.ReadTable("s", "T"), "SQLSERVER"); Check(update.Contains("[V] = decimal(9,3)"), "UPDATE template has a wrong type: " + update);
            update = DataPieCore.SqlWriter.WriteUpdate(new TableStruct { Name = "T", TableSchemaName = "dbo", Columns = [new() { Name = "A", Type = "nvarchar", MaxLength = 100 }, new() { Name = "B", Type = "varchar", MaxLength = -1 }] }, "SQLSERVER"); Check(update.Contains("[A] = nvarchar(50)") && update.Contains("[B] = varchar(max)"), "UPDATE template has a wrong length: " + update);
            try { access.ReadTable("s", "Missing"); throw new Exception("Missing table was read"); } catch (InvalidOperationException) { }
            // A canceled script must not leave its transaction or locks behind, even in a pooled connection.
            string pooled = new SqlConnectionStringBuilder(builder.ToString()) { Pooling = true, InitialCatalog = name }.ToString();
            foreach (string sql in new[] { "UPDATE T SET A=50 WHERE Id=1; WAITFOR DELAY '00:01:00'", "BEGIN TRAN; UPDATE T SET A=60; WAITFOR DELAY '00:01:00'; COMMIT" })
            {
                using var source = new CancellationTokenSource(); bool canceled = false;
                var run = Task.Run(() => { using var writer = DbAccessFactory.Create(pooled, "SQLSERVER"); writer.ExecuteSql(sql, source.Token); });
                await Until(() => run.IsCompleted || Convert.ToInt32(On(name, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE wait_type='WAITFOR' AND database_id=DB_ID()")) > 0);
                var watch = System.Diagnostics.Stopwatch.StartNew(); source.Cancel();
                try { await run; } catch (OperationCanceledException) { canceled = true; }
                Check(canceled && watch.Elapsed.TotalSeconds < 15 && Convert.ToInt32(On(name, "SET LOCK_TIMEOUT 2000; SELECT SUM(A) FROM T")) == 52, "Canceled SQL Server script left changes or locks");
            }
            var structure = new TableStructure(locked, "SQLSERVER", "dbo", "T");
            Check(structure.ReadIndexes().Count == 1 && QueryPreview.Load(locked, "SQLSERVER", "SELECT * FROM T", 10).RowCount == 2, "Read failed");
            using (var session = TableEditorSession.Open(locked, "SQLSERVER", "dbo", "T")) Check(!session.CanEdit && !session.CanInsert && session.Data.Rows.Count == 2, "Table editor allowed changes");
            var procedure = schema.DefinitionObjects.Single(o => o.Kind == "Procedure"); var view = schema.DefinitionObjects.Single(o => o.Kind == "View");
            Check(!access.ReadDefinition(view).CanEdit, "Definition was editable");
            Blocked(() => access.ExecuteSql("DELETE FROM T WHERE Id=1"), "Execute"); Blocked(() => access.TruncateTable("T"), "Clear"); Blocked(() => access.RunProcedure("P"), "Procedure");
            Blocked(() => access.ExecuteProcedure(procedure, access.ReadProcedureParameters(procedure), []), "Procedure with parameters");
            Blocked(() => QueryPreview.Load(locked, "SQLSERVER", "DELETE FROM T OUTPUT deleted.Id WHERE Id=1", 10), "Query"); Blocked(() => QueryPreview.LoadFull(locked, "SQLSERVER", "P", 10, _ => { }, default), "Full query");
            Blocked(() => access.GetDataReader("EXEC P"), "Export"); Blocked(() => structure.Execute(structure.DropColumn("A")), "Structure");
            using (var rows = new System.Data.DataTable { Columns = { "A" } }.CreateDataReader()) Blocked(() => access.BulkInsert("T", rows), "Import");
            Check(Convert.ToInt32(On(name, "SELECT COUNT(*) FROM T")) == 2, "Data was changed");
        }
        finally { On("master", $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
    }
}
