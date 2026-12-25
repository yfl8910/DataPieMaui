using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DBUtil;

internal static class DatabaseFileChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "database-files"); Directory.CreateDirectory(root);
        static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(30));
        static object? Scalar(string connection, string sql) { using var db = SQLiteConnections.Create(connection); db.Open(); using var command = SQLiteConnections.Command(sql, db); return command.ExecuteScalar(); }
        string Create(string name, string password = "")
        {
            string file = Path.Combine(root, name);
            var text = new SQLiteConnectionStringBuilder { DataSource = file, Pooling = false, FailIfMissing = false }; if (password.Length > 0) text.Password = password;
            Scalar(text.ToString(), "CREATE TABLE A(Id INTEGER PRIMARY KEY, Name TEXT, City TEXT); CREATE INDEX IX_City ON A(City); WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x<20000) INSERT INTO A SELECT x, hex(randomblob(300)), 'c'||(x%50) FROM c");
            return text.ToString();
        }
        async Task<WorkspaceController> Open(string connection, bool readOnly = false)
        {
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, Guid.NewGuid() + ".store"));
            workspace.Context.Form.SqlitePath = new SQLiteConnectionStringBuilder(connection).DataSource;
            await Within(new ConnectionsPage { Workspace = workspace }.ConnectSqliteAsync()); Check(workspace.Context.State.IsConnected, "Connection failed");
            return workspace;
        }

        await test("A SQLite plan is shown without running the SQL", () =>
        {
            string db = Create("plan.db");
            IReadOnlyList<QueryPlanStep> Plan(string sql) => QueryPlan.Explain(db, "SQLITE", sql).Single().Steps;
            Check(Plan("SELECT * FROM A WHERE Name='x'").Single() is { Chinese: "扫描 A", ChineseNote: "读取整张表", Slow: true }, "Table scan was not marked");
            Check(Plan("SELECT * FROM A WHERE City='x'").Single() is { Chinese: "查找 A", ChineseNote: "使用索引 IX_City", Slow: false }, "Index was not shown");
            Check(Plan("SELECT * FROM A WHERE Id=1").Single() is { ChineseNote: "使用主键", Slow: false }, "Primary key was not shown");
            Check(Plan("SELECT * FROM A WHERE Id=1 ORDER BY Name").Count > 0 && Plan("SELECT * FROM A ORDER BY Name").Any(s => s is { Chinese: "排序", Slow: true }), "Sort was not marked");
            Check(Plan("WITH c AS MATERIALIZED (SELECT City, COUNT(*) n FROM A GROUP BY City) SELECT * FROM c x JOIN c y ON x.n=y.n").Any(s => s.Depth > 0), "Nesting was lost");
            Check(Plan("INSERT INTO A(Name) VALUES('x')").Count == 0, "A simple insert has steps");
            var both = QueryPlan.Explain(db, "SQLITE", "DELETE FROM A; UPDATE A SET Name=';' WHERE Id=2;"); Check(both.Count == 2 && both[1].Steps.Count == 1, "Statements were not separated");
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM A")) == 20000, "Explaining changed the data");
            foreach (string sql in new[] { "PRAGMA user_version=7", "DROP TABLE A", "SELECT 1; VACUUM", "CREATE TABLE B(x)", "EXPLAIN SELECT 1", "ATTACH 'x.db' AS x" })
                try { QueryPlan.Explain(db, "SQLITE", sql); throw new Exception("Explained: " + sql); } catch (RefusedOperationException) { }
            Check(Convert.ToInt32(Scalar(db, "PRAGMA user_version")) == 0, "Explaining ran a statement");
            string secret = Create("plan-secret.db", "p1"); Check(QueryPlan.Explain(secret, "SQLITE", "SELECT * FROM A").Single().Steps.Single().Slow, "Encrypted plan failed");
            return Task.CompletedTask;
        });

        await test("A plan opens as a closable result tab and keeps the results", async () =>
        {
            var workspace = await Open(Create("plan-page.db")); var context = workspace.Context; var page = new QueryPage { Workspace = workspace }; var query = context.SqlWorkbench.Queries.Active;
            query.Sql = "SELECT * FROM A"; await Within(page.PreviewTextAsync(null)); await Within(page.ExplainTextAsync(null));
            Check(query is { Tab: "plan", Plan.Count: 1, Error: null } && query.Results.Current?.RowCount == 100 && !context.State.Busy, "Plan was not shown");
            query.ClosePlan(); Check(query is { Tab: "results", Plan: null }, "Plan was not closed");
            await Within(page.ExplainTextAsync("SELECT * FROM Missing")); Check(query is { Tab: "messages", Plan: null } && query.Error!.Contains("Missing"), "Error was not shown");
            await Within(page.ExplainTextAsync("DROP TABLE A")); Check(query.Error!.Contains("SELECT"), "Refusal was not shown");
            await Within(page.ExplainTextAsync(null)); context.ClearResults(); Check(query.Plan == null && query.Tab == "results", "Plan outlived its results");
        });

        foreach (string password in new[] { "", "p1" })
            await test("A backup replaces the content " + (password.Length > 0 ? "of an encrypted database" : "of the database") + ", completely or not at all", () =>
            {
                string db = Create("restore" + password + ".db", password); var stamp = new DateTime(2026, 1, 2, 3, 4, 5);
                string first = SQLiteBackup.Create(db, stamp), second = SQLiteBackup.Create(db, stamp), newest = SQLiteBackup.Create(db, stamp.AddDays(1));
                File.WriteAllText(Path.Combine(root, "restore" + password + ".backup-other.db"), "x");
                Check(SQLiteBackup.List(db).Select(b => b.Path).SequenceEqual([newest, second, first]) && SQLiteBackup.List(db)[2].At == stamp, "Backups were not listed");
                Scalar(db, "UPDATE A SET Name='changed'; CREATE TABLE Later(x)");
                using (var source = new CancellationTokenSource())
                {
                    try { SQLiteBackup.Restore(db, first, percent => { if (percent > 0) source.Cancel(); }, source.Token); throw new Exception("Restore was not canceled"); } catch (OperationCanceledException) { }
                    Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM A WHERE Name='changed'")) == 20000 && Equals(Scalar(db, "PRAGMA integrity_check"), "ok"), "Canceled restore changed the database");
                }
                string bad = Path.Combine(root, "bad" + password + ".db"); File.WriteAllText(bad, new string('x', 5000));
                try { SQLiteBackup.Restore(db, bad); throw new Exception("Damaged file was restored"); } catch (RestoreSourceException) { }
                foreach (string wrong in new[] { new SQLiteConnectionStringBuilder(db).DataSource, Path.Combine(root, "none.db") })
                    try { SQLiteBackup.Restore(db, wrong); throw new Exception("Wrong file was restored"); } catch (RefusedOperationException) { }
                // A backup of a database with another protection cannot be read with this password.
                string other = Create("other" + password + ".db", password.Length > 0 ? "" : "p2");
                try { SQLiteBackup.Restore(db, new SQLiteConnectionStringBuilder(other).DataSource); throw new Exception("Backup with another password was restored"); } catch (RestoreSourceException) { }
                try { SQLiteBackup.Restore(ConnectionAccess.WithReadOnly(db, "SQLITE", true), first); throw new Exception("Read-only database was replaced"); } catch (ReadOnlyConnectionException) { }
                Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM A WHERE Name='changed'")) == 20000, "Refused restore changed the database");
                var seen = new List<int>(); SQLiteBackup.Restore(db, first, seen.Add);
                Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM A WHERE Name<>'changed'")) == 20000 && Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name='Later'")) == 0 && seen[^1] == 100, "Backup was not restored");
                Check(File.Exists(first) && SQLiteBackup.List(db).Count == 3, "Restoring removed a backup");
                Scalar(db, "PRAGMA journal_mode=WAL"); Scalar(db, "DELETE FROM A"); SQLiteBackup.Restore(db, first); Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM A")) == 20000, "Restore with WAL failed");
                return Task.CompletedTask;
            });

        await test("Restoring from the page saves the current content first", async () =>
        {
            string db = Create("page.db"); var workspace = await Open(db); var context = workspace.Context; string old = SQLiteBackup.Create(db, new DateTime(2026, 1, 1));
            Scalar(db, "CREATE TABLE Later(x)");
            void Answer() { if (context.Dialogs.Current is { Restore: { } form }) { Check(form.Path == old && form.Backup.Enabled, "Defaults are wrong"); context.Dialogs.Complete(true); } }
            context.Dialogs.Changed += Answer; await Within(context.Structure.RestoreDatabaseAsync()); context.Dialogs.Changed -= Answer;
            Check(context.State.ChineseStatus!.StartsWith("已从备份恢复") && context.Database.Schema!.Tables.Single().Name == "A", "Restore was not finished: " + context.State.Status);
            var saved = SQLiteBackup.List(db); Check(saved.Count == 2 && Convert.ToInt32(Scalar(new SQLiteConnectionStringBuilder { DataSource = saved[0].Path }.ToString(), "SELECT COUNT(*) FROM sqlite_master WHERE name='Later'")) == 1, "Current content was not saved");
            context.Structure.HasOpenEditors = () => true; string shown = ""; void Close() { if (context.Dialogs.Current is { } dialog) { shown = dialog.ChineseMessage!; context.Dialogs.Complete(true); } }
            context.Dialogs.Changed += Close; await Within(context.Structure.RestoreDatabaseAsync()); Check(shown.Contains("表编辑"), "Open editor was ignored"); shown = "";
            await Within(context.Structure.CompactDatabaseAsync()); Check(shown.Contains("表编辑"), "Open editor was ignored when compacting"); context.Dialogs.Changed -= Close;
        });

        await test("Compacting frees unused space and keeps the data", async () =>
        {
            string db = Create("compact.db"), file = new SQLiteConnectionStringBuilder(db).DataSource; var workspace = await Open(db); var context = workspace.Context; string shown = "";
            void Close() { if (context.Dialogs.Current is { } dialog) { shown = dialog.ChineseMessage!; context.Dialogs.Complete(true); } }
            context.Dialogs.Changed += Close; await Within(context.Structure.CompactDatabaseAsync()); Check(shown.Contains("不需要整理"), "A full file was compacted: " + shown);
            Scalar(db, "DELETE FROM A WHERE Id>1000"); long before = new FileInfo(file).Length; await Within(context.Structure.CompactDatabaseAsync());
            Check(shown.Contains("预计可释放") && new FileInfo(file).Length < before / 5 && Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM A")) == 1000, "File was not compacted: " + context.State.Status);
            Check(context.State.ChineseStatus!.StartsWith("数据库文件已整理"), "Result was not shown"); context.Dialogs.Changed -= Close;
            using var source = new CancellationTokenSource(); source.Cancel();
            try { SQLiteCompaction.Run(db, source.Token); throw new Exception("Compacting was not canceled"); } catch (OperationCanceledException) { }
            string secret = Create("compact-secret.db", "p1"); Scalar(secret, "DELETE FROM A"); long size = SQLiteCompaction.Measure(secret).Size; SQLiteCompaction.Run(secret); Check(SQLiteCompaction.Measure(secret) is var now && now.Free == 0 && now.Size < size / 5, "Encrypted file was not compacted");
        });

        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server)
            await test("A SQL Server plan is shown without running the SQL", () =>
            {
                using var setup = new Microsoft.Data.SqlClient.SqlConnection(server); setup.Open();
                object? Server(string sql) { using var command = setup.CreateCommand(); command.CommandText = sql; return command.ExecuteScalar(); }
                string name = "DataPiePlan" + Guid.NewGuid().ToString("N")[..8]; Server($"CREATE DATABASE {name}");
                try
                {
                    Server($"USE {name}; CREATE TABLE A(Id int IDENTITY PRIMARY KEY, Name nvarchar(200), City nvarchar(20)); CREATE INDEX IX_City ON A(City); INSERT INTO A(Name,City) SELECT TOP 2000 name, CAST(object_id % 500 AS nvarchar(20)) FROM sys.all_objects");
                    string db = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
                    IReadOnlyList<QueryPlanStatement> Plan(string sql) => QueryPlan.Explain(db, "SQLSERVER", sql);
                    Check(Plan("SELECT * FROM A WHERE Name='x' ORDER BY Name").Single().Steps is var scan && scan.Any(s => s.Chinese == "扫描 A" && s.Slow && s.ChineseNote.StartsWith("读取整张表")), "Scan was not marked: " + string.Join("|", scan.Select(s => s.Chinese + s.ChineseNote)));
                    var seek = Plan("SELECT Name FROM A WHERE City='7'").Single().Steps; Check(seek.Any(s => s.ChineseNote.StartsWith("使用索引 IX_City")) && seek.Any(s => s.Chinese == "回表读取 A" && !s.Slow) && seek.Max(s => s.Depth) > 0, "Index was not shown: " + string.Join("|", seek.Select(s => s.Chinese + s.ChineseNote)));
                    var several = Plan("DECLARE @x int=1; IF @x=1 DELETE FROM A; SELECT COUNT(*) FROM A"); Check(several.Count(s => s.Steps.Count > 0) >= 2, "Statements were lost");
                    Check(Convert.ToInt32(Server("SELECT COUNT(*) FROM A")) == 2000, "Explaining changed the data");
                    try { Plan("SELECT * FROM Missing"); throw new Exception("Missing table was explained"); } catch (Microsoft.Data.SqlClient.SqlException) { }
                    try { Plan("SET SHOWPLAN_XML OFF; DELETE FROM A"); } catch (Microsoft.Data.SqlClient.SqlException) { }
                    Check(Convert.ToInt32(Server("SELECT COUNT(*) FROM A")) == 2000, "Explaining could be switched off");
                    // A user who may read, but not see plans.
                    Server("CREATE USER reader WITHOUT LOGIN; ALTER ROLE db_datareader ADD MEMBER reader");
                    try { Plan("EXECUTE AS USER='reader'; SELECT * FROM A"); } catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or RefusedOperationException) { }
                }
                finally { Microsoft.Data.SqlClient.SqlConnection.ClearAllPools(); Server($"USE master; ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {name}"); }
                return Task.CompletedTask;
            });
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
