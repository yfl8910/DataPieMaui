using System.Data.SQLite;
using System.Diagnostics;
using DataPieCore;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DBUtil;

internal static class MultiResultChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "multi-results"); Directory.CreateDirectory(root);
        string file = Path.Combine(root, "shop.db"), connection = new DBConfig { ProviderName = "SQLITE", DataBase = file }.GetConstring();
        SQLiteConnection.CreateFile(file);
        object? Scalar(string sql) { using var db = new SQLiteConnection(connection); db.Open(); using var command = new SQLiteCommand(sql, db); return command.ExecuteScalar(); }
        Scalar("CREATE TABLE A(Id INTEGER); WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x<250) INSERT INTO A SELECT x FROM c; CREATE TABLE B(Name TEXT); INSERT INTO B VALUES('b'),('a')");
        static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(20));
        async Task<(QueryPage Page, WorkspaceContext Context)> Open(string path)
        {
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, Guid.NewGuid() + ".store")); workspace.Context.Form.SqlitePath = path;
            await Within(workspace.Context.ConnectionActions.ConnectSqliteAsync()); Check(workspace.Context.State.IsConnected, "Connection failed");
            return (new QueryPage { Workspace = workspace }, workspace.Context);
        }

        await test("SQL is split only when it contains independent queries", () =>
        {
            string[]? Split(string sql, bool server) => QueryBatch.SplitQueries(sql, server)?.ToArray();
            foreach (bool server in new[] { true, false })
            {
                Check(Split("SELECT ';' ; -- a;b\n WITH c AS (SELECT 1 x) SELECT * FROM c;;", server)!.SequenceEqual(["SELECT ';'", "WITH c AS (SELECT 1 x) SELECT * FROM c"]), "Queries were split wrongly");
                Check(Split("SELECT 1 UNION ALL SELECT 2 EXCEPT SELECT 3;SELECT 4", server)!.Length == 2 && Split("\nSELECT 1;", server)!.Single() == "\nSELECT 1;", "A combined or single query was changed");
                foreach (string sql in new[] { "", "SELECT 1; DELETE FROM A", "WITH c AS (SELECT 1 x) DELETE FROM A", "SELECT 'open" }) Check(Split(sql, server) == null, "SQL was split: " + sql);
            }
            foreach (string sql in new[] { "SELECT 1 SELECT 2; SELECT 3", "DECLARE @a int=1; SELECT @a", "SELECT 1; SELECT @@ROWCOUNT", "SELECT 1 INTO #t; SELECT 2", "SELECT 1; EXEC p", "SELECT 1 SET NOCOUNT ON; SELECT 2" })
                Check(Split(sql, true) == null, "Batch was split: " + sql);
            Check(QueryBatch.ExpectedResults("DECLARE @a int; SELECT @a = 1; SELECT @a") == 1 && QueryBatch.ExpectedResults("SELECT 1 SELECT 2 UNION SELECT 3") == 2, "Results were counted wrongly");
            foreach (string sql in new[] { "EXEC p", "IF 1=1 SELECT 1", "UPDATE t SET a=1; SELECT 1", "DECLARE c CURSOR FOR SELECT 1; FETCH NEXT FROM c" }) Check(QueryBatch.ExpectedResults(sql) == int.MaxValue, "Later statements could be skipped: " + sql);
            return Task.CompletedTask;
        });

        await test("A result that was read completely is exported without running again", async () =>
        {
            var (page, context) = await Open(file); var query = context.SqlWorkbench.Queries.Active;
            query.Sql = "SELECT 1 AS Id, 'a,\"b\"' AS T, x'00FF' AS B, 1.25 AS N, NULL AS E UNION ALL SELECT 2, '中文', NULL, -3, 'e'"; await Within(page.PreviewTextAsync(null));
            var small = query.Results.Current!; Check(small is { CanExport: true, HasArchive: false, RowCount: 2 }, "A complete result cannot be exported");
            string direct = Path.Combine(root, "direct.csv"), loaded = Path.Combine(root, "loaded.csv"), excel = Path.Combine(root, "direct.xlsx");
            small.Export(direct, true); small.Export(excel, false); small.Export(direct, true);
            await query.Results.LoadFullWithin(small, context); Check(query.Results.Current is { HasArchive: true }, "Full result was not loaded"); query.Results.Current!.Export(loaded, true);
            Check(File.ReadAllBytes(direct).SequenceEqual(File.ReadAllBytes(loaded)) && File.ReadAllLines(direct).Length == 3 && File.ReadAllText(direct).Contains("00FF") && new FileInfo(excel).Length > 0, "Direct export differs: " + File.ReadAllText(direct));
            query.Sql = "SELECT Id FROM A LIMIT 100"; await Within(page.PreviewTextAsync(null)); Check(query.Results.Current is { CanExport: true, RowCount: 100 }, "Exactly 100 rows are complete");
            query.Sql = "SELECT Id FROM A"; await Within(page.PreviewTextAsync(null)); Check(query.Results.Current is { CanExport: false, Truncated: true }, "An incomplete result can be exported");
            try { query.Results.Current!.Export(direct, true); throw new Exception("An incomplete result was exported"); } catch (UserException) { }
        });

        await test("Every result of a SQL text is shown, searched and loaded by itself", async () =>
        {
            var (page, context) = await Open(file); var query = context.SqlWorkbench.Queries.Active;
            query.Sql = "SELECT CAST(Id AS TEXT) Id FROM A ORDER BY A.Id; SELECT Name FROM B; SELECT 1 WHERE 0"; await Within(page.PreviewTextAsync(null));
            var results = query.Results;
            Check(results.Items.Count == 3 && results.Items.Select(r => r.RowCount).SequenceEqual([100, 2, 0]) && results.Items[0].Truncated && ReferenceEquals(results.Current, results.Items[0]), "Results were lost");
            Check(query.Message.Contains("3 results") && context.State.ChineseStatus!.Contains("共 3 个结果"), "Results were not announced");

            using var view = new PreviewHarness { Preview = results, Desktop = new TableStructureChecks.NoDesktop() }; view.Reload();
            await results.LoadFullWithin(results.Items[0], context); view.Reload(); var full = results.Items[0];
            Check(full is { HasArchive: true, TotalRows: 250 } && results.Items.Count == 3 && ReferenceEquals(results.Current, full), "Full result was not kept beside the others");
            await view.SearchAsync(("0", "24")); view.Sort(0); view.Sort(0); var filtered = view.Shown(0); Check(filtered.Length == 13 && Convert.ToInt32(filtered[0]) == 249, "Full result was not searched: " + string.Join(",", filtered) + view.Error);
            results.Show(results.Items[1]); view.Reload(); Check(view.Shown(0).SequenceEqual(["b", "a"]), "Second result was not shown"); view.Sort(0); Check(view.Shown(0).SequenceEqual(["a", "b"]), "Second result was not sorted");
            results.Show(full); view.Reload(); Check(view.Shown(0).SequenceEqual(filtered), "Search was lost by looking at another result");
            results.Show(results.Items[1]); view.Reload(); Check(view.Shown(0).SequenceEqual(["a", "b"]), "Sorting was lost by looking at another result");
            // A result can be loaded while another one is shown.
            await results.LoadFullWithin(results.Items[1], context); view.Reload(); Check(results.Items[1].TotalRows == 2 && view.Shown(0).SequenceEqual(["b", "a"]), "The wrong SQL was loaded");
            string csv = Path.Combine(root, "one.csv"); results.Items[1].Export(csv, true); Check(File.ReadAllText(csv).Contains("Name") && File.ReadAllLines(csv).Length == 3, "Another result was exported");
            context.ClearResults(); Check(results.Items.Count == 0 && results.Current == null, "Results were not cleared");
            try { full.Export(csv, true); throw new Exception("A removed result kept its file"); } catch (ObjectDisposedException) { }

            query.Sql = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c) SELECT x FROM c"; await Within(page.PreviewTextAsync(null));
            var endless = results.Items[0].LoadFullResult!(results.Items[0]); for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10); context.Dialogs.Complete(true);
            for (int i = 0; i < 500 && !results.Items[0].IsCapturing; i++) await Task.Delay(10); context.Preview.Cancel(); await Within(endless);
            Check(results.Items.Single() is { HasArchive: false, IsCapturing: false, RowCount: 100 } && context.State.ChineseStatus == "已取消读取完整结果。", "Canceled loading still looked busy: " + context.State.Status);

            // One statement behaves as before.
            query.Sql = "SELECT Name FROM B"; await Within(page.PreviewTextAsync(null)); Check(results.Items.Count == 1 && query.Message == "2 rows", "Single result changed");
        });

        await test("Results around changes, failures and the limit are kept and every statement runs", async () =>
        {
            var (page, context) = await Open(file); var query = context.SqlWorkbench.Queries.Active; var results = query.Results;
            async Task Confirmed() { var run = page.PreviewTextAsync(null); for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10); context.Dialogs.Complete(true); await Within(run); }
            query.Sql = "SELECT Id FROM A; INSERT INTO B VALUES('c'); SELECT COUNT(*) N FROM B"; await Confirmed();
            Check(results.Items.Count == 2 && Convert.ToInt32(results.Items[1].GetValue(0, 0)) == 3 && Convert.ToInt32(Scalar("SELECT COUNT(*) FROM B")) == 3, "Statement after a long result did not run once");
            query.Sql = "SELECT 7 X; SELECT Name FROM B; SELECT * FROM Missing; SELECT 8"; await Within(page.PreviewTextAsync(null));
            Check(results.Items.Count == 2 && query.Error!.Contains("Missing") && query.Tab == "messages" && query.Message.Contains("2"), "Results before a failure were lost");
            query.Sql = "SELECT * FROM Missing"; await Within(page.PreviewTextAsync(null)); Check(results.Items.Count == 2 && query.Error != null && query.Message == "", "A failure without results was reported wrongly");
            query.Sql = string.Join(";", Enumerable.Range(1, 23).Select(i => "SELECT " + i)); await Within(page.PreviewTextAsync(null));
            Check(results.Items.Count == QueryBatch.MaxResults && results.Omitted == 3 && query.Message.Contains("3 more"), "Too many results were kept or not announced");

            // The results show what the transaction did, but its changes are gone.
            query.Sql = "BEGIN; DELETE FROM B; SELECT COUNT(*) N FROM B"; await Confirmed();
            Check(query.Error!.Contains("without COMMIT") && results.Items.Count == 1 && Convert.ToInt32(results.Items[0].GetValue(0, 0)) == 0 && Convert.ToInt32(Scalar("SELECT COUNT(*) FROM B")) == 3, "A missing COMMIT was not reported: " + query.Error);
            query.Sql = "BEGIN; DELETE FROM B WHERE Name='c'; COMMIT"; await Confirmed(); Check(query.Error == null && Convert.ToInt32(Scalar("SELECT COUNT(*) FROM B")) == 2, "A complete transaction was refused");

            // Nothing shows when the first result is ready, so a slow computer gets more time.
            foreach (int wait in new[] { 500, 2000, 8000 })
            {
                query.Sql = "SELECT 1; WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c) SELECT count(*) FROM c"; var pending = page.PreviewTextAsync(null); await Task.Delay(wait);
                context.Preview.Cancel(); await Within(pending); if (results.Items.Count == 1) break;
            }
            Check(results.Items.Count == 1 && query.Error == null && query.Message.Contains("canceled") && query.Message.Contains("1"), "Canceling lost the finished result");
        });

        await test("Running SQL without the COMMIT of its transaction is reported and changes nothing", () =>
        {
            foreach (string password in new[] { "", "pw" })
            {
                var text = new System.Data.SQLite.SQLiteConnectionStringBuilder { DataSource = Path.Combine(root, "open-transaction" + password + ".db"), Pooling = false, FailIfMissing = false }; if (password.Length > 0) text.Password = password;
                using var access = DBUtil.DbAccessFactory.Create(text.ToString(), "SQLITE");
                access.ExecuteSql("CREATE TABLE T(A INTEGER); INSERT INTO T VALUES(1),(2)");
                long Rows() { using var reader = access.GetDataReader("SELECT COUNT(*) FROM T"); reader.Read(); return reader.GetInt64(0); }
                foreach (string open in new[] { "BEGIN; DELETE FROM T", "SAVEPOINT s; DELETE FROM T" })
                {
                    try { access.ExecuteSql(open); throw new Exception("Not reported: " + open); } catch (RefusedOperationException ex) { Check(ex.ChineseMessage.Contains("COMMIT"), "Wrong message"); }
                    Check(Rows() == 2, "The open transaction was kept");
                }
                access.ExecuteSql("BEGIN; DELETE FROM T WHERE A=1; COMMIT"); access.ExecuteSql("BEGIN; DELETE FROM T; ROLLBACK");
                Check(Rows() == 1, "A complete transaction was handled wrongly");
            }
            return Task.CompletedTask;
        });
        await test("A backup reports progress and can be canceled without leaving a file", async () =>
        {
            string big = Path.Combine(root, "big.db"), cipher = Path.Combine(root, "big-cipher.db"), password = "p;'w";
            const string fill = "CREATE TABLE T(A INTEGER, B BLOB); WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x<4000) INSERT INTO T SELECT x, randomblob(12000) FROM c";
            using (var db = new SQLiteConnection("Data Source=" + big + ";Pooling=False")) { db.Open(); using var command = new SQLiteCommand(fill, db); command.ExecuteNonQuery(); }
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = cipher, Password = password, Pooling = false }.ToString()))
            { db.Open(); using var command = db.CreateCommand(); command.CommandText = fill; command.ExecuteNonQuery(); }
            foreach (var (path, secret) in new[] { (big, ""), (cipher, password) })
            {
                string text = new DBConfig { ProviderName = "SQLITE", DataBase = path, UserPwd = secret }.GetConstring(); var seen = new List<int>();
                int Files() => Directory.GetFiles(root, Path.GetFileNameWithoutExtension(path) + ".backup-*").Length;
                string copy = SQLiteBackup.Create(text, DateTime.Now, seen.Add);
                Check(seen.Count > 5 && seen[^1] == 100 && seen.SequenceEqual(seen.Order()) && Files() == 1, "Progress was not reported: " + string.Join(",", seen));
                using (var access = DbAccessFactory.Create(new DBConfig { ProviderName = "SQLITE", DataBase = copy, UserPwd = secret }.GetConstring(), "SQLITE")) Check(Convert.ToInt32(access.Rows("SELECT COUNT(*) FROM T").Rows[0][0]) == 4000, "Backup lost rows");
                foreach (int at in new[] { 0, 40, 100 })
                {
                    using var source = new CancellationTokenSource(); int last = 0;
                    try { SQLiteBackup.Create(text, DateTime.Now.AddDays(1), percent => { last = percent; if (percent >= at) source.Cancel(); }, source.Token); throw new Exception("Backup was not canceled at " + at); }
                    catch (OperationCanceledException) { }
                    Check(last < 100 || at == 100, "Copying went on after canceling"); Check(Files() == 1 && !Directory.GetFiles(root).Any(f => f.Contains(".partial")), "A canceled backup left a file");
                }
            }
        });

        await test("Canceling a backup also cancels the action that asked for it", async () =>
        {
            string path = Path.Combine(root, "cancel.db"); File.Copy(Path.Combine(root, "big.db"), path);
            var (page, context) = await Open(path); var table = context.Database.Schema!.Tables.Single(t => t.Name == "T");
            long Rows() { using var db = new SQLiteConnection("Data Source=" + path + ";Pooling=False"); db.Open(); using var command = new SQLiteCommand("SELECT COUNT(*) FROM T", db); return (long)command.ExecuteScalar()!; }
            // Cancels as soon as the backup starts.
            void Stop() { if (context.Operations is { IsBackingUp: true, CanCancel: true }) context.Operations.Cancel(); }
            async Task Canceled(Func<Task> action, bool confirm)
            {
                context.Changed += Stop;
                try
                {
                    var run = action();
                    if (confirm) { for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10); context.Dialogs.Current!.Backup!.Enabled = true; context.Dialogs.Complete(true); }
                    await Within(run);
                }
                finally { context.Changed -= Stop; }
                Check(context.State.ChineseStatus == (confirm ? "已取消备份，未保留备份文件，也没有执行后续操作。" : "已取消备份，未保留备份文件。") && !context.Operations.IsBackingUp && !context.State.Busy && context.Dialogs.Current == null, "Cancellation was not reported: " + context.State.ChineseStatus);
                Check(Rows() == 4000 && Directory.GetFiles(root, "cancel*").Length == 1, "The action went on, or a file was left");
            }
            await Canceled(context.Structure.BackupDatabaseAsync, false);
            await Canceled(() => context.TableActions.ClearAsync(table), true); await Canceled(() => context.TableActions.DropAsync(table), true);
            context.Form.Sql = "DELETE FROM T WHERE A>5"; await Canceled(() => page.ExecuteTextAsync(null), true); await Canceled(() => page.PreviewTextAsync(null), true);
            await Within(context.Structure.BackupDatabaseAsync()); Check(context.State.ChineseStatus!.StartsWith("数据库已备份到") && Directory.GetFiles(root, "cancel*").Length == 2, "Backup after a cancellation failed");
        });

        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server) await test("SQL Server batches show every result and do not wait for large ones", async () =>
        {
            await Task.Yield();
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(server) { Pooling = false, InitialCatalog = "tempdb" }; string text = builder.ToString();
            const string large = "SELECT CAST(a.object_id AS decimal(38,0)) N FROM sys.all_columns a CROSS JOIN sys.all_columns b CROSS JOIN sys.all_columns c";
            var watch = Stopwatch.StartNew();
            QueryBatchResult Load(string sql, CancellationToken token = default) => QueryBatch.Load(text, "SQLSERVER", sql, 100, token);
            var two = Load(large + "; SELECT geography::Point(1,2,4326) G, CAST('99999999999999999999999999999999999999' AS decimal(38,0)) D; " + large);
            Check(two.Error == null && two.Items.Count == 3 && two.Items[0].Data.Truncated && two.Items[1].Data.GetColumnType(0) == typeof(byte[]) && two.Items[1].Data.FormatCell(0, 1) == "99999999999999999999999999999999999999", "Independent queries were read wrongly: " + two.Error);
            var declared = Load("DECLARE @n int = 1; SELECT @n = 2; SELECT @n N; " + large); Check(declared.Error == null && declared.Items.Count == 2 && Convert.ToInt32(declared.Items[0].Data.GetValue(0, 0)) == 2, "Variables were lost: " + declared.Error);
            Check(watch.Elapsed < TimeSpan.FromSeconds(20), "Reading waited for the rest of a large result");
            // Changes after a long result must run, and values are read by the columns of their own result.
            var mixed = Load("CREATE TABLE #t(A int); SELECT TOP 5000 object_id FROM sys.all_columns; INSERT #t VALUES(1); SELECT hierarchyid::Parse('/1/') H, COUNT(*) N FROM #t; SELECT CAST('99999999999999999999999999999999999999' AS decimal(38,0)) D");
            Check(mixed.Error == null && mixed.Items.Count == 3 && Convert.ToInt32(mixed.Items[1].Data.GetValue(0, 1)) == 1 && mixed.Items[2].Data.FormatCell(0, 0).StartsWith("9999"), "Mixed batch was read wrongly: " + mixed.Error);
            var failed = Load("SELECT 1 A; SELECT 1/0 B; SELECT 3 C"); Check(failed.Items.Count == 1 && failed.Error!.Message.Contains("zero", StringComparison.OrdinalIgnoreCase), "Failure was not reported after the first result");
            var again = QueryPreview.LoadFull(text, "SQLSERVER", mixed.Items[2].Sql, 100, null, default, mixed.Items[2].Index); using (again.Archive) Check(again.Preview.GetColumnName(0) == "D" && again.Archive.RowCount == 1, "Another result was loaded");
            // The server sends a small result only together with what follows.
            using var stop = new CancellationTokenSource(3000); var canceled = Load("SELECT TOP 5000 name FROM sys.all_columns; PRINT 'x'; WAITFOR DELAY '00:00:30'; SELECT 2 B", stop.Token); Check(canceled.Items.Count == 1 && canceled.Error is OperationCanceledException, "Canceling lost the finished result");
        });
    }

    private static async Task LoadFullWithin(this QueryResultSession results, QueryResultSnapshot snapshot, WorkspaceContext context)
    {
        var load = snapshot.LoadFullResult!(snapshot);
        for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
        context.Dialogs.Complete(true); await load.WaitAsync(TimeSpan.FromSeconds(20));
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
