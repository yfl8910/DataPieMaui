using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using Microsoft.Data.SqlClient;

internal static class BatchedChangeChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        await test("Only one simple DELETE or UPDATE is accepted for batches", () =>
        {
            var delete = BatchedStatement.Parse("-- old\nDELETE FROM [dbo].[My ]]Orders] WHERE A < 1 /* x */ AND Note <> 'a;b -- WHERE' -- end\n;");
            Check(delete is { IsDelete: true, Table: "[dbo].[My ]]Orders]", HasSubquery: false } && delete.Condition == "A < 1 /* x */ AND Note <> 'a;b -- WHERE'", "DELETE was misread: " + delete);
            Check(BatchedStatement.NameParts(delete.Table).SequenceEqual(["dbo", "My ]Orders"]), "Name parts are wrong");
            // SQL Server reads /*/ inside a comment as the start of a nested one, so this comment ends at the last */.
            Check(BatchedStatement.Parse("/* a /*/ b */ c */ DELETE FROM dbo.T WHERE A = 1").Table == "dbo.T"
                && SQLiteTableSql.Tokenize("/* a /*/ b */", sqlServer: false).Count == 3, "Nested comment");
            var update = BatchedStatement.Parse("update dbo.T set A = CASE WHEN B = 1 THEN 2 ELSE f(1, 2) END, [B] += 1, T.C = 'x' where Id IN (SELECT Id FROM Old)");
            Check(!update.IsDelete && update.HasSubquery && update.AssignedColumns.SequenceEqual(["A", "B", "C"]) && update.Assignments.EndsWith("T.C = 'x'"), "UPDATE was misread: " + string.Join("|", update.AssignedColumns));
            foreach (string sql in new[] { "", "SELECT 1", "DELETE FROM T", "DELETE T WHERE", "DELETE TOP (5) FROM T WHERE A=1", "DELETE t FROM T t WHERE A=1", "DELETE FROM T WITH (TABLOCK) WHERE A=1", "DELETE FROM T OUTPUT deleted.* WHERE A=1",
                "DELETE FROM #T WHERE A=1", "DELETE FROM T WHERE A=@a", "DELETE FROM T WHERE A=1; DROP TABLE T", "DELETE FROM T WHERE A=1 DELETE FROM U WHERE A=1", "DELETE FROM T WHERE A=1) OR (1=1", "DELETE FROM T WHERE (A=1", "DELETE FROM T WHERE A='x",
                "DELETE FROM T WHERE A=1 OPTION (RECOMPILE)", "DELETE FROM T WHERE CURRENT OF c", "UPDATE T WHERE A=1", "UPDATE T SET WHERE A=1", "UPDATE T SET A=1 FROM T JOIN U ON 1=1", "UPDATE T SET A=(SELECT MAX(A) FROM T) WHERE A=1", "WITH c AS (SELECT 1 a) DELETE FROM c WHERE a=1", "DELETE FROM T WHERE A=1\nGO" })
                Refused(() => BatchedStatement.Parse(sql), sql);
            return Task.CompletedTask;
        });

        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is not { Length: > 0 } server) return;
        string name = "DataPieBatch" + Guid.NewGuid().ToString("N")[..8], db = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
        object? Server(string sql, string? target = null) { using var connection = new SqlConnection(target ?? db); connection.Open(); using var command = connection.CreateCommand(); command.CommandTimeout = 120; command.CommandText = sql; return command.ExecuteScalar(); }
        long Count(string sql) => Convert.ToInt64(Server(sql));
        Server($"CREATE DATABASE {name}", server);
        try
        {
            void Fill(string table, string key) => Server($"DROP TABLE IF EXISTS {table}; CREATE TABLE {table}(Id int NOT NULL {key}, Price decimal(18,4) NOT NULL, State int NOT NULL CHECK (State < 100)); INSERT INTO {table} SELECT TOP 10000 n, n, n % 2 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x ORDER BY x.n");

            await test("Batches change every matching row exactly once", () =>
            {
                Fill("T", "PRIMARY KEY");
                // The new price still matches the condition, so a simple loop would change it again.
                var plan = BatchedChange.Prepare(db, "UPDATE T SET Price = Price + 1000000 WHERE Price > 100 -- all but 100");
                Check(plan is { Rows: 9900, ByKey: true, RecoveryModel: not "" } && Count("SELECT COUNT(*) FROM T WHERE Price > 100000") == 0, "Checking changed data or miscounted: " + plan.Rows);
                var steps = new List<BatchedProgress>();
                var done = BatchedChange.Run(db, plan, 700, 0, steps.Add);
                Check(done is { Stopped: false, Error: null, Progress: { Affected: 9900, Processed: 9900, Batches: 15, BatchCount: 15, Percent: 100, Skipped: 0, LogSizeMb: > 0 } } && steps.Count == 16, "Update result is wrong: " + done);
                Check(Count("SELECT COUNT(*) FROM T WHERE Price = Id + CASE WHEN Id > 100 THEN 1000000 ELSE 0 END") == 10000, "A row was changed twice or not at all");

                // The average drops while rows are removed; the rows are chosen once.
                Fill("T", "PRIMARY KEY");
                var average = BatchedChange.Prepare(db, "DELETE FROM dbo.T WHERE Price > (SELECT AVG(Price) FROM T)");
                Check(BatchedChange.Run(db, average, 300, 0).Progress.Affected == 5000 && Count("SELECT MAX(Id) FROM T") == 5000 && Count("SELECT COUNT(*) FROM T") == 5000, "A condition was evaluated again for later batches");

                Fill("H", "");
                Check(BatchedChange.Run(db, BatchedChange.Prepare(db, "DELETE H WHERE State = 1 OR State = 7"), 999, 0) is { Error: null, Progress: { Affected: 5000, Batches: 6 } } && Count("SELECT COUNT(*) FROM H") == 5000, "Deleting without a key is wrong");

                Server("CREATE TABLE [Odd ]]T](B nvarchar(9) COLLATE Latin1_General_BIN NOT NULL, [A ]]k] int NOT NULL, V int, CONSTRAINT PK_Odd PRIMARY KEY ([A ]]k], B)); INSERT INTO [Odd ]]T] SELECT CASE Id%2 WHEN 0 THEN N'x' ELSE N'X' END, Id/2, 0 FROM T");
                Check(BatchedChange.Run(db, BatchedChange.Prepare(db, "UPDATE [Odd ]]T] SET V += 1"), 64, 0) is { Error: null, LastKey: null, Progress.Affected: 5000 } && Count("SELECT COUNT(*) FROM [Odd ]]T] WHERE V=1") == 5000, "A key of two columns is wrong");

                // A trigger must not disturb the counts.
                Server("CREATE TABLE L(Id int)"); Server("CREATE TRIGGER TR ON T AFTER DELETE AS INSERT INTO L SELECT Id FROM deleted CROSS JOIN (SELECT 1 a UNION ALL SELECT 2) x");
                Check(BatchedChange.Run(db, BatchedChange.Prepare(db, "DELETE T WHERE Id <= 1000"), 400, 0).Progress.Affected == 1000 && Count("SELECT COUNT(*) FROM L") == 2000, "Trigger rows were counted");
                return Task.CompletedTask;
            });

            await test("Batches keep the log smaller than one statement", () =>
            {
                Server($"ALTER DATABASE {name} SET RECOVERY SIMPLE");
                long LogAfter(Action delete)
                {
                    Server("DROP TABLE IF EXISTS Wide; CREATE TABLE Wide(Id int IDENTITY PRIMARY KEY, T char(2000) NOT NULL); INSERT INTO Wide WITH (TABLOCK) SELECT TOP 60000 'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b; CHECKPOINT");
                    for (int i = 0; i < 3; i++) Server($"CHECKPOINT; DBCC SHRINKFILE (N'{name}_log', 8) WITH NO_INFOMSGS");
                    delete();
                    Check(Count("SELECT COUNT(*) FROM Wide") == 0, "Rows were left");
                    return SqlServerLog.Read(db).SizeMb;
                }
                long single = LogAfter(() => Server("DELETE FROM Wide WHERE Id > 0")), batched = LogAfter(() => BatchedChange.Run(db, BatchedChange.Prepare(db, "DELETE FROM Wide WHERE Id > 0"), 4000, 0));
                Console.WriteLine($"Log after one statement: {single} MB, after batches: {batched} MB");
                Check(batched * 2 < single, $"The log did not stay smaller: {batched} MB instead of {single} MB");
                return Task.CompletedTask;
            });

            await test("Unsuitable tables are refused before batches change anything", () =>
            {
                Fill("T", "PRIMARY KEY"); Fill("H", ""); Server("CREATE VIEW W AS SELECT * FROM T");
                foreach (string sql in new[] { "DELETE FROM Missing WHERE Id=1", "DELETE FROM W WHERE Id=1", "UPDATE H SET State=2 WHERE Id=1", "UPDATE T SET State=2, [id] = Id + 1 WHERE Id>1", "DELETE FROM H WHERE Price > (SELECT AVG(Price) FROM H)", $"DELETE FROM {name}.dbo.T WHERE Id=1" })
                    Refused(() => BatchedChange.Prepare(db, sql), sql);
                foreach (string sql in new[] { "DELETE FROM T WHERE Wrong=1", "UPDATE T SET Wrong=1", "UPDATE T SET State=1 garbage", "DELETE FROM T WHERE Id=1 SET NOCOUNT ON" })
                    try { BatchedChange.Prepare(db, sql); throw new Exception("Accepted: " + sql); } catch (SqlException) { }
                Refused(() => BatchedChange.Prepare(ConnectionAccess.WithReadOnly(db, "SQLSERVER", true), "DELETE FROM T WHERE Id=1"), "read-only");
                Check(Count("SELECT COUNT(*) FROM T WHERE Price=Id") == 10000 && Count("SELECT COUNT(*) FROM H") == 10000, "Data changed");
                return Task.CompletedTask;
            });

            await test("Stopped and failed batches keep the finished rows and report them", async () =>
            {
                Fill("T", "PRIMARY KEY");
                var plan = BatchedChange.Prepare(db, "UPDATE T SET Price = -Price WHERE Id > 1000");
                using (var stop = new CancellationTokenSource())
                {
                    var stopped = BatchedChange.Run(db, plan, 500, 0, p => { if (p.Batches == 3) stop.Cancel(); }, stop.Token);
                    Check(stopped is { Stopped: true, Error: null, LastKey: "2500", Progress: { Affected: 1500, Batches: 3, Total: 9000 } } && Count("SELECT COUNT(*) FROM T WHERE Price<0 AND Id BETWEEN 1001 AND 2500") == 1500 && Count("SELECT COUNT(*) FROM T WHERE Price<0") == 1500, "Stop between batches is wrong: " + stopped);
                }
                // Another connection holds a row of the second batch, so the stop happens inside it.
                Fill("T", "PRIMARY KEY");
                using (var other = new SqlConnection(db)) using (var stop = new CancellationTokenSource())
                {
                    other.Open(); using var hold = other.CreateCommand(); hold.CommandText = "BEGIN TRAN; UPDATE T SET State=State WHERE Id=1700";
                    var running = Task.Run(() => BatchedChange.Run(db, plan, 500, 0, p => { if (p.Batches == 1) { hold.ExecuteNonQuery(); stop.CancelAfter(700); } }, stop.Token));
                    var stopped = await running.WaitAsync(TimeSpan.FromSeconds(20));
                    hold.CommandText = "ROLLBACK"; hold.ExecuteNonQuery();
                    Check(stopped is { Stopped: true, LastKey: "1500", Progress: { Affected: 500, Elapsed.TotalMilliseconds: > 600 } } && Count("SELECT COUNT(*) FROM T WHERE Price<0") == 500, "Stop inside a batch lost its count: " + stopped);
                }
                Fill("T", "PRIMARY KEY");
                var failed = BatchedChange.Run(db, BatchedChange.Prepare(db, "UPDATE T SET State = CASE WHEN Id = 1300 THEN 500 ELSE 9 END"), 500, 0);
                Check(failed is { Stopped: false, Error: SqlException, LastKey: "1000", Progress.Affected: 1000 } && Count("SELECT COUNT(*) FROM T WHERE State=9") == 1000, "Failure is wrong: " + failed);

                // Rows changed by others in the meantime no longer match.
                Fill("T", "PRIMARY KEY");
                var skipped = BatchedChange.Run(db, BatchedChange.Prepare(db, "DELETE FROM T WHERE State = 1"), 1000, 0, p => { if (p.Batches == 1) Server("UPDATE T SET State=5 WHERE Id=9999; INSERT INTO T VALUES(20000,1,1)"); });
                Check(skipped.Progress is { Affected: 4999, Skipped: 1 } && Count("SELECT COUNT(*) FROM T WHERE Id IN (9999,20000)") == 2, "Changed rows were removed: " + skipped);
            });

            await test("The batch window reports its result and keeps the history", async () =>
            {
                Fill("T", "PRIMARY KEY");
                var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(testRoot, Guid.NewGuid() + ".store")); var context = workspace.Context;
                await context.Database.ConnectAsync(new DatabaseConnectionInfo("SQLSERVER", db, "batch"));
                BatchedChangeSession? session = null; string shown = "";
                context.Dialogs.Changed += () => { if (context.Dialogs.Current is not { } dialog) return; if (dialog.Form is BatchedChangeSession opened) session = opened; else { shown = dialog.ChineseMessage!; context.Dialogs.Complete(true); } };
                async Task<Task> Open(string sql) { session = null; var run = context.Batches.RunAsync(sql, (_, zh) => zh); for (int i = 0; i < 200 && session == null && !run.IsCompleted; i++) await Task.Delay(50); return run; }
                async Task End(Task run) => await run.WaitAsync(TimeSpan.FromSeconds(30));

                var closed = await Open("DELETE FROM T WHERE Id > 5000"); Check(session is { Rows: 4000, Valid: true } && workspace.CanClose, "Settings are wrong"); context.Dialogs.Complete(true); await End(closed);
                Check(Count("SELECT COUNT(*) FROM T") == 10000 && context.SqlHistory.Items.Count == 0, "Closing the window changed data");

                var run = await Open("DELETE FROM T WHERE Id > 5000"); session!.Rows = 0; await session.StartAsync(); Check(session is { Valid: false, Outcome: null }, "Invalid settings were run");
                session.Rows = 1000; session.Pause = 1; var work = session.StartAsync(); for (int i = 0; i < 1500 && session.Progress is not { Batches: > 0 }; i++) await Task.Delay(20);
                Check(session.Running && !workspace.CanClose && !context.Dialogs.TryCancelUnavailable(context.Dialogs.Current!), "A running window could be closed");
                session.Stop(); await End(work); await End(run);
                Check(session.Outcome is { Stopped: true } && Count("SELECT COUNT(*) FROM T") == 10000 - session.Progress!.Affected && context.State.ChineseStatus!.StartsWith("分批执行已停止"), "Stopping is wrong: " + context.State.ChineseStatus);

                run = await Open("DELETE FROM T WHERE Id > 5000"); work = session!.StartAsync(); await End(work); context.Dialogs.Complete(true); await End(run);
                Check(Count("SELECT COUNT(*) FROM T") == 5000 && context.SqlHistory.Items is [{ Outcome: SqlHistoryEntry.Changed }] && context.SqlWorkbench.Queries.Active.Message.StartsWith("分批执行完成"), "Result was not recorded");
                run = await Open("UPDATE T SET Price = 0"); session!.Rows = 1000; session.Pause = 5; work = session.StartAsync(); for (int i = 0; i < 100 && session.Progress?.Batches != 1; i++) await Task.Delay(20);
                session.Stop(); await End(work); context.Dialogs.Complete(true); await End(run);
                Check(session.RemainingCondition == "Id > 1000" && context.SqlWorkbench.Queries.Active.Message.EndsWith("Id > 1000") && Count("SELECT MIN(Id) FROM T WHERE Price<>0") == 1001, "The condition to continue is wrong: " + session.RemainingCondition);
                await End(await Open("DELETE FROM T WHERE Id > 5000")); Check(shown.Contains("没有符合条件的行"), "No rows were not reported: " + shown);
                await End(await Open("DELETE FROM T")); Check(shown.Contains("清空数据"), "Clear data was not suggested: " + shown);
            });

            await test("Saved SQL runs in batches and is shown again after going back", async () =>
            {
                Fill("T", "PRIMARY KEY");
                string path = Path.Combine(testRoot, Guid.NewGuid() + ".store");
                var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), path); var context = workspace.Context;
                await context.Database.ConnectAsync(new DatabaseConnectionInfo("SQLSERVER", db, "saved"));
                string key = context.Database.Connection!.Key;
                var store = new SavedSqlStore(path);
                store.Save(key, null, "a", "/* old */ DELETE FROM T WHERE Id > {{from}}", false); store.Save(key, null, "b", "SELECT * FROM T", false); store.Save(key, null, "c", "DELETE T OUTPUT deleted.Id WHERE Id=1", false);

                string shown = ""; var steps = new Queue<Action<SavedSqlForm>>(); var windows = new Queue<Func<BatchedChangeSession, Task>>();
                context.Dialogs.Changed += async () =>
                {
                    if (context.Dialogs.Current is not { } dialog) return;
                    if (dialog.Form is SavedSqlForm form) { steps.Dequeue()(form); context.Dialogs.Complete(form.Action != SavedSqlAction.None); }
                    else if (dialog.Form is BatchedChangeSession opened) { Check(opened.CanReturn, "Going back is not offered"); await windows.Dequeue()(opened); context.Dialogs.Complete(true); }
                    else { shown += dialog.ChineseMessage; context.Dialogs.Complete(true); }
                };
                void Batch(string from, SavedSqlForm form) { Check(form.Selected!.Name == "a" && form.CanBatch, "Batches are not offered"); form.Values["from"] = from; form.Action = SavedSqlAction.Batch; }
                async Task Choose() => Check(await context.SavedSql.ChooseAsync("", (_, zh) => zh).WaitAsync(TimeSpan.FromSeconds(30)) == null && steps.Count == 0 && windows.Count == 0 && !context.State.Busy, $"The flow is wrong: {steps.Count}, {windows.Count}");

                // Without a value it cannot run; no rows, unsupported SQL and going back lead to the list again.
                steps.Enqueue(form => { Check(form is { CanBatch: true, Ready: false }, "A missing value was ignored"); form.Action = SavedSqlAction.Batch; });
                steps.Enqueue(form => Batch("99999", form));
                steps.Enqueue(form => { Check(shown.Contains("没有符合条件的行") && form.Values["from"] == "99999", "No rows were not reported: " + shown); shown = ""; form.Select(form.Items[1]); Check(!form.CanBatch, "A query was offered in batches"); form.Select(form.Items[2]); Check(form.CanBatch, "DELETE was not offered"); form.Action = SavedSqlAction.Batch; });
                steps.Enqueue(form => { Check(shown.Contains("OUTPUT") && form.Selected!.Name == "c", "Unsupported SQL was not explained: " + shown); form.Select(form.Items[0]); Batch("5000", form); });
                windows.Enqueue(_ => Task.CompletedTask);
                steps.Enqueue(form => { Check(form.Values["from"] == "5000" && Count("SELECT COUNT(*) FROM T") == 10000 && context.SqlHistory.Items.Count == 0, "Going back is wrong"); Batch("6000", form); });
                windows.Enqueue(session => session.StartAsync());
                context.Form.Sql = "SELECT 'editor'";
                await Choose();
                Check(Count("SELECT COUNT(*) FROM T") == 6000 && context.Form.Sql == "SELECT 'editor'" && context.SqlHistory.Items is [{ Outcome: SqlHistoryEntry.Changed }] && context.SqlWorkbench.Queries.Active.Message.StartsWith("分批执行完成"), "Result was not recorded");
                Check(!new SavedSqlForm("SQLITE", false).CanBatch && !BatchedStatement.CanOffer("DELETE 'x"), "Batches are offered where they cannot run");
            });
        }
        finally { SqlConnection.ClearAllPools(); Server($"ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {name}", server); }
    }

    private static void Refused(Action action, string what)
    {
        try { action(); }
        catch (Exception ex) when (ex is ILocalizedError) { return; }
        throw new Exception("Accepted: " + what);
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
