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
        static object? Scalar(string connection, string sql) { using var db = SQLiteConnections.Create(connection); db.Open(); using var command = db.Command(sql); return command.ExecuteScalar(); }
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
            await Within(workspace.Context.ConnectionActions.ConnectSqliteAsync()); Check(workspace.Context.State.IsConnected, "Connection failed");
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
            string result = "";
            void Answer() { if (context.Dialogs.Current is not { } dialog) return; if (dialog.Form is RestoreForm form) Check(form.Path == old && form.Backup.Enabled, "Defaults are wrong"); else result = dialog.ChineseMessage!; context.Dialogs.Complete(true); }
            context.Dialogs.Changed += Answer; await Within(context.Structure.RestoreDatabaseAsync()); context.Dialogs.Changed -= Answer;
            Check(context.State.ChineseStatus!.StartsWith("已从备份恢复") && context.Database.Schema!.Tables.Single().Name == "A", "Restore was not finished: " + context.State.Status);
            var saved = SQLiteBackup.List(db); Check(result.Contains(old) && result.Contains(saved[0].Path), "Result was not shown: " + result); Check(saved.Count == 2 && Convert.ToInt32(Scalar(new SQLiteConnectionStringBuilder { DataSource = saved[0].Path }.ToString(), "SELECT COUNT(*) FROM sqlite_master WHERE name='Later'")) == 1, "Current content was not saved");
            context.Structure.HasOpenEditors = () => true; string shown = ""; void Close() { if (context.Dialogs.Current is { } dialog) { shown = dialog.ChineseMessage!; context.Dialogs.Complete(true); } }
            context.Dialogs.Changed += Close; await Within(context.Structure.RestoreDatabaseAsync()); Check(shown.Contains("表编辑"), "Open editor was ignored"); shown = "";
            await Within(context.Structure.CompactDatabaseAsync()); Check(shown.Contains("表编辑"), "Open editor was ignored when compacting"); context.Dialogs.Changed -= Close;
        });

        await test("Procedures of version 3.1 are used from their folder until they are saved in the database, and then backed up with it", async () =>
        {
            string db = Create("legacy.db"), file = new SQLiteConnectionStringBuilder(db).DataSource; const string parameter = "\"Source\":\"dbo.Add\",\"Parameters\":[{\"Name\":\"@id\",\"Type\":12,\"HasDefault\":true,\"DefaultValue\":\"50000\"}]";
            string folder = LegacyProcedures.Write(file, ("Add", parameter, "INSERT INTO A(City) VALUES(@id);"), ("Find", "\"Source\":\"dbo.Find\",\"Warnings\":[\"no such table: main.X\"]", "SELECT 1;"), ("Failed", "\"Source\":\"dbo.Failed\",\"Error\":\"no\"", "-- UNSUPPORTED: no"));
            string empty = SQLiteBackup.Create(db, new DateTime(2026, 1, 1)); var workspace = await Open(db); var context = workspace.Context;
            string Names() => string.Join(",", context.Database.Schema!.DefinitionObjects.Where(o => o.Kind == "Procedure").Select(o => o.Name));
            bool Internal() => Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '_datapie%'")) > 0;
            DefinitionObject add = new("Procedure", "", "Add");
            Check(Names() == "Add,Find" && context.Database.Schema!.ProceduresInFiles == 2 && !Internal(), "Procedures: " + Names());
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(db, "SQLITE")) access.RunProcedure("Add");
            // A read-only connection can use them, but not save them.
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(db + ";Read Only=True", "SQLITE"))
            {
                Check(access.GetProcs().Count == 2 && access.RunProcedure("Find") >= -1, "Not readable");
                foreach (var refused in new Action[] { () => access.RunProcedure("Add"), () => access.SaveProcedureFiles() }) try { refused(); throw new Exception("Not refused"); } catch (ReadOnlyConnectionException) { }
            }
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM A WHERE City='50000'")) == 1 && !Internal(), "Not run once from the folder");
            // An edit that is refused saves nothing. An accepted one saves all procedures.
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(db, "SQLITE"))
            {
                var original = access.ReadDefinition(add);
                try { access.SaveDefinition(add, original, "AS SELECT * FROM Missing;"); throw new Exception("Not refused"); } catch (System.Data.Common.DbException) { }
                Check(!Internal(), "A refused change saved something");
                access.SaveDefinition(add, original, original.Sql.Replace("50000", "50001"));
            }
            await context.RefreshSchemaAsync();
            Check(Internal() && Names() == "Add,Find" && context.Database.Schema!.ProceduresInFiles == 0 && context.Database.Schema.Tables.Single().Name == "A" && File.ReadAllText(Path.Combine(folder, "Add.txt")).Contains("50000"), "After the edit: " + Names());
            Scalar(db, "DROP TABLE _datapie_procedures"); Scalar(db, "DROP TABLE _datapie_procedure_history"); await context.RefreshSchemaAsync();
            await Within(context.ProcedureActions.SaveFilesAsync()); Check(context.State.ChineseStatus!.Contains("已将 2 个存储过程存入数据库") && context.State.ChineseStatus.Contains("跳过 1 个") && context.Database.Schema!.ProceduresInFiles == 0 && Names() == "Add,Find", "Saved: " + context.State.ChineseStatus);

            // Backups, copies and renamed files have the procedures. The folder has another name.
            string backup = SQLiteBackup.Create(db, new DateTime(2026, 2, 1)), copy = file.Replace("legacy.db", "renamed.db"); File.Copy(backup, copy);
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString(), "SQLITE")) Check(access.RunProcedure("Add") == 1 && access.GetProcs().Count == 2, "The copy has no procedures");
            Check(SQLiteBackup.LostProcedures(db, backup) == (0, false) && SQLiteBackup.LostProcedures(db, empty) == (2, true) && SQLiteBackup.LostProcedures(new SQLiteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString(), empty) == (2, false), "Lost procedures");
            string question = ""; bool accept = false;
            void Answer() { if (context.Dialogs.Current is not { } dialog) return; if (dialog.Form is RestoreForm form) { form.Path = empty; context.Dialogs.Complete(true); return; } if (dialog.ChineseMessage!.Contains("没有存储过程")) { question = dialog.ChineseMessage; context.Dialogs.Complete(accept); } else context.Dialogs.Complete(true); }
            context.Dialogs.Changed += Answer; await Within(context.Structure.RestoreDatabaseAsync()); Check(question.Contains("2 个存储过程") && question.Contains("文件夹中的旧内容") && question.Contains("恢复前的备份") && Internal() && SQLiteBackup.List(db).Count == 2, "Not asked, or restored: " + question);
            accept = true; await Within(context.Structure.RestoreDatabaseAsync()); context.Dialogs.Changed -= Answer; Check(!Internal(), "Not restored: " + context.State.Status);
        });

        await test("Earlier texts and deleted procedures can be restored on the pages", async () =>
        {
            string db = Create("history.db"); var workspace = await Open(db); var context = workspace.Context; DefinitionObject item = new("Procedure", "", "Find");
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(db, "SQLITE")) access.CreateDefinition(item, "AS SELECT 1;");
            await context.RefreshSchemaAsync(); item = context.Database.Schema!.DefinitionObjects.Single();
            DefinitionEditorSession? editor = null; string shown = "";
            void Edit() { if (context.Dialogs.Current?.Form is DefinitionEditorSession session) editor = session; }
            context.Dialogs.Changed += Edit; var pending = context.Definitions.ShowAsync(item); for (int i = 0; editor == null && i < 200; i++) await Task.Delay(20);
            Check(editor!.Original.Earlier.Count == 0, "History without a change");
            editor.BeginEdit(); editor.Draft = "@n INTEGER = 1 AS SELECT @n;"; editor.Review(); await editor.ConfirmSaveAsync();
            Check(editor.Error == "" && context.Database.Schema!.DefinitionObjects.Single().HasParameters, "The new parameter is unknown: " + editor.Error);
            Check(editor.Original.Earlier.Single().Definition == "AS SELECT 1;", "No history"); editor.ShowEarlier(editor.Original.Earlier[0]);
            Check(editor.Difference().Any(line => line == ("added", "+ AS SELECT 1;")) && editor.Difference().Any(line => line.Kind == "removed"), "Difference");
            // Another program changes the procedure meanwhile.
            Scalar(db, "UPDATE _datapie_procedures SET definition = definition || ' '"); await editor.RestoreAsync(); Check(editor.ChineseError.Contains("刚刚被修改过") && editor.Earlier != null, "Overwritten: " + editor.ChineseError);
            Scalar(db, "UPDATE _datapie_procedures SET definition = rtrim(definition)"); await editor.RestoreAsync();
            Check(editor.Error == "" && editor.Earlier == null && editor.Original.Sql == "AS SELECT 1;" && editor.Original.Earlier.Single().Definition.StartsWith("@n") && !context.Database.Schema!.DefinitionObjects.Single().HasParameters, "Not restored: " + editor.Error);
            context.Dialogs.Complete(true); await Within(pending); context.Dialogs.Changed -= Edit; Check(context.Database.Schema!.DeletedProcedures == 0, "Nothing was deleted");
            bool accept = false; void Answer() { if (context.Dialogs.Current is not { } dialog) return; if (dialog.Form is DeletedProceduresForm form) { shown = form.Selected!.Name + form.Selected.Definition + form.Procedures.Count; context.Dialogs.Complete(accept); } else { shown = dialog.ChineseMessage!; context.Dialogs.Complete(true); } }
            context.Dialogs.Changed += Answer; await Within(context.Definitions.DropAsync(context.Database.Schema.DefinitionObjects.Single())); Check(shown.Contains("找回") && !shown.Contains("无法撤销") && context.Database.Schema!.DeletedProcedures == 1 && context.Database.Schema.DefinitionObjects.Count == 0, "Not deleted: " + shown);
            await Within(context.ProcedureActions.RestoreDeletedAsync()); Check(shown == "FindAS SELECT 1;1" && context.Database.Schema!.DeletedProcedures == 1, "Canceled: " + shown);
            accept = true; await Within(context.ProcedureActions.RestoreDeletedAsync()); context.Dialogs.Changed -= Answer;
            Check(context.State.ChineseStatus == "存储过程 Find 已找回。" && context.Database.Schema!.DeletedProcedures == 0 && context.Database.Schema.DefinitionObjects.Single().Name == "Find", "Not restored: " + context.State.ChineseStatus);
        });

        await test("Compacting frees unused space and keeps the data", async () =>
        {
            string db = Create("compact.db"), file = new SQLiteConnectionStringBuilder(db).DataSource; var workspace = await Open(db); var context = workspace.Context; string shown = "";
            void Close() { if (context.Dialogs.Current is { } dialog) { shown += dialog.ChineseMessage; context.Dialogs.Complete(true); } }
            context.Dialogs.Changed += Close; await Within(context.Structure.CompactDatabaseAsync()); Check(shown.Contains("不需要整理"), "A full file was compacted: " + shown);
            Scalar(db, "DELETE FROM A WHERE Id>1000"); long before = new FileInfo(file).Length; await Within(context.Structure.CompactDatabaseAsync());
            Check(shown.Contains("预计可释放") && shown.Contains("文件大小：") && new FileInfo(file).Length < before / 5 && Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM A")) == 1000, "File was not compacted: " + context.State.Status);
            Check(context.State.ChineseStatus!.StartsWith("数据库文件已整理"), "Result was not shown"); context.Dialogs.Changed -= Close;
            using var source = new CancellationTokenSource(); source.Cancel();
            try { SQLiteCompaction.Run(db, source.Token); throw new Exception("Compacting was not canceled"); } catch (OperationCanceledException) { }
            string secret = Create("compact-secret.db", "p1"); Scalar(secret, "DELETE FROM A"); long size = SQLiteCompaction.Measure(secret).Size; SQLiteCompaction.Run(secret); Check(SQLiteCompaction.Measure(secret) is var now && now.Free == 0 && now.Size < size / 5, "Encrypted file was not compacted");
        });

        if (TestServer.Connection() is { Length: > 0 } server)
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

        if (TestServer.Connection() is { Length: > 0 } logServer)
            await test("A SQL Server log is shrunk after changing the recovery model", async () =>
            {
                using var setup = new Microsoft.Data.SqlClient.SqlConnection(logServer); setup.Open();
                object? Server(string sql) { using var command = setup.CreateCommand(); command.CommandTimeout = 120; command.CommandText = sql; return command.ExecuteScalar(); }
                string name = "DataPie]Log'" + Guid.NewGuid().ToString("N")[..8], quoted = "[" + name.Replace("]", "]]") + "]", backup = Path.Combine(root, "log.bak");
                Server($"CREATE DATABASE {quoted}");
                try
                {
                    string db = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(logServer) { InitialCatalog = name }.ToString();
                    string file = (string)Server($"SELECT name FROM {quoted}.sys.database_files WHERE type=1")!;
                    Server($"ALTER DATABASE {quoted} SET RECOVERY FULL; ALTER DATABASE {quoted} MODIFY FILE (NAME=N'{file.Replace("'", "''")}', SIZE=700MB, FILEGROWTH=10%)");
                    var first = SqlServerLog.Read(db); Check(first is { RecoveryModel: "FULL", SizeMb: 700, GrowthPercent: 10, GrowthNeedsChange: true, CanSetSimple: true, BackupKnown: true, LastBackup: null, SuggestedMb: 350, LogFiles: 1, LogShipping: false }, "Log was not described: " + first);
                    Server($"BACKUP DATABASE {quoted} TO DISK=N'{backup.Replace("'", "''")}' WITH INIT");
                    Server($"USE {quoted}; CREATE TABLE A(Id int IDENTITY PRIMARY KEY, T char(4000) NOT NULL); INSERT INTO A(T) SELECT TOP 40000 'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b; DELETE FROM A; USE master");
                    var full = SqlServerLog.Read(db); Check(full.LastBackup != null && full.UsedMb > 150, "Used log or backup was not read: " + full);

                    var context = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, Guid.NewGuid() + ".store")).Context;
                    async Task Connect(bool readOnly) { await context.Database.ConnectAsync(new DatabaseConnectionInfo("SQLSERVER", ConnectionAccess.WithReadOnly(db, "SQLSERVER", readOnly), "log")); }
                    await Connect(false); LogShrinkForm? form = null; string shown = ""; bool accept = false;
                    void Answer() { if (context.Dialogs.Current is not { } dialog) return; if (dialog.Form is LogShrinkForm f) form = f; else shown = dialog.ChineseMessage!; context.Dialogs.Complete(accept); }
                    context.Dialogs.Changed += Answer;
                    await Within(context.LogShrink.RunAsync());
                    Check(form is { SetSimple: true, Shrink: true, SetGrowth: true, CanRun: true } && form.Sql.Contains("[DataPie]]Log'") && form.Sql.Contains("SHRINKFILE (N'DataPie]Log''"), "Defaults or SQL are wrong: " + form?.Sql);
                    form!.TargetMb = 10; Check(!form.CanRun, "Too small a target was accepted"); form.TargetMb = full.SizeMb; Check(!form.CanRun, "A target without effect was accepted");
                    Check(SqlServerLog.Read(db) is { RecoveryModel: "FULL" } same && same.SizeMb == full.SizeMb, "Declining changed the log");

                    // An open transaction keeps the log.
                    using (var blocker = new Microsoft.Data.SqlClient.SqlConnection(db))
                    {
                        blocker.Open(); using var hold = blocker.CreateCommand(); hold.CommandTimeout = 120; hold.CommandText = "BEGIN TRAN; INSERT INTO A(T) SELECT TOP 90000 'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b"; hold.ExecuteNonQuery();
                        accept = true; await Within(context.LogShrink.RunAsync());
                        Check(shown.Contains("一直没有结束") && form.Status.OpenTransaction != null && SqlServerLog.Read(db).IsSimple, "Open transaction was not reported: " + shown + context.State.Status);
                        hold.CommandText = "ROLLBACK"; hold.ExecuteNonQuery();
                    }
                    shown = ""; await Within(context.LogShrink.RunAsync()); var after = SqlServerLog.Read(db);
                    Check(shown.StartsWith("日志文件：") && !shown.Contains("没有收缩到") && after.SizeMb <= form.TargetMb * 11 / 10 && after is { IsSimple: true, GrowthMb: 256, GrowthNeedsChange: false } && !form.SetSimple && context.State.ChineseStatus!.StartsWith("日志文件："), "Log was not shrunk: " + after + shown + context.State.Status);
                    Check(Convert.ToInt32(Server($"SELECT COUNT(*) FROM {quoted}.dbo.A")) == 0, "Data changed");
                    Check(!LogShrinkService.Missed(after with { SizeMb = 1130, ReuseWait = "NOTHING" }, 1024) && LogShrinkService.Missed(after with { SizeMb = 1130, ReuseWait = "LOG_BACKUP" }, 1024)
                        && LogShrinkService.Missed(after with { SizeMb = 1600, ReuseWait = "NOTHING" }, 1024), "A result near the target was judged wrongly");
                    SqlServerLog.Run(db, after, false, false, 256); await Within(context.LogShrink.RunAsync()); Check(shown.Contains("不需要收缩"), "A small log was offered: " + shown);
                    shown = ""; await Connect(true); await Within(context.LogShrink.RunAsync()); Check(shown.Contains("只读"), "Read-only connection was changed: " + shown);
                    try { SqlServerLog.Read(logServer); throw new Exception("System database was accepted"); } catch (RefusedOperationException) { }
                    context.Dialogs.Changed -= Answer;
                }
                finally { Microsoft.Data.SqlClient.SqlConnection.ClearAllPools(); Server($"USE master; ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quoted}"); }
            });
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
