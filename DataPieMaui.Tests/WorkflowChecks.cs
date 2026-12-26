using System.Data;
using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DBUtil;
using Microsoft.Data.SqlClient;

/// <summary>Imports, converted procedures and lists as the pages use them.</summary>
internal static class WorkflowChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static string Expect(Action action)
    {
        try { action(); } catch (Exception ex) when (ex is ILocalizedError localized) { return ex.Message + " / " + localized.ChineseMessage; }
        throw new Exception("Not refused");
    }

    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "workflow")).FullName;
        string Csv(string name, string text) { string path = Path.Combine(folder, name); File.WriteAllText(path, text); return path; }

        await test("SQLite import refuses values that are not numbers and keeps the table unchanged", () =>
        {
            using var target = Create(Path.Combine(folder, "numbers.db"), "CREATE TABLE Stock(Sku TEXT, Qty INTEGER, Price DECIMAL(10,2), Weight REAL, Made DATE, Active BOOLEAN)");
            string Count() => Convert.ToString(target.Rows("SELECT COUNT(*) FROM Stock").Rows[0][0])!;
            string Refused(string row) => Expect(() => DatabaseOperations.Import(Csv("bad.csv", "Sku,Qty,Price,Weight,Made,Active\nA,1,1,1,,1\n" + row + "\n"), "Stock", target));
            foreach (var (row, column, reason) in new[]
            {
                ("B,abc,1,1,,1", "Qty", "“abc”不是数字"), ("B,5.5,1,1,,1", "Qty", "5.5 不是整数"), ("B,99999999999999999999,1,1,,1", "Qty", "超出整数范围"),
                ("B,1,\"1,234\",1,,1", "Price", "“1,234”不是数字"), ("B,1,1,12%,,1", "Weight", "“12%”不是数字"), ("B,1,1,NaN,,1", "Weight", "“NaN”不是数字")
            })
            {
                string message = Refused(row);
                Check(message.Contains($"data row 2 (header not counted), column {column}") && message.Contains($"第 2 行数据（不含表头），{column} 列") && message.Contains(reason) && Count() == "0", message + " " + Count());
            }
            Check(DatabaseOperations.Import(Csv("good.csv", "Sku,Qty,Price,Weight,Made,Active\nA, 7 ,-1.25,1e3,2026-01-05,true\n007,5.0,.5,+2,,\nC,,,,,\n"), "Stock", target) == 3, "Row count");
            var rows = target.Rows("SELECT typeof(Sku)||typeof(Qty)||typeof(Price)||typeof(Weight), Sku, Qty FROM Stock ORDER BY rowid").Rows;
            Check((string)rows[0][0] == "textintegerrealreal" && (string)rows[1][1] == "007" && Convert.ToInt32(rows[1][2]) == 5 && (string)rows[2][0] == "textnullnullnull", "Stored values differ: " + rows[0][0]);
            using var typed = new DataTable { Columns = { { "Qty", typeof(object) } } }; typed.Rows.Add(5m); typed.Rows.Add(true); typed.Rows.Add(new DateTime(2026, 1, 5));
            using (var reader = typed.CreateDataReader()) Check(Expect(() => target.BulkInsert("Stock", reader)).Contains("第 3 行数据（不含表头），Qty 列。原因：2026-01-05 00:00:00 是日期"), "A date was accepted as a number");
            using (var reader = new DataTable { Columns = { "Sku" } }.CreateDataReader()) Check(target.BulkInsert("Stock", reader) == 0, "Empty import");
            return Task.CompletedTask;
        });

        await test("SQLite import stores dates that can be read again and refuses others", () =>
        {
            using var target = Create(Path.Combine(folder, "dates.db"), "CREATE TABLE Visits(Id INTEGER, Day DATE, At DATETIME, Clock TIME, Later datetime2(7), Note TEXT)");
            foreach (var (row, column) in new[] { ("1,abc,,,,", "Day"), ("1,2026-02-30,,,,", "Day"), ("1,1/5/2026,,,,", "Day"), ("1,46027,,,,", "Day"), ("1,,10:20,,,", "At"), ("1,,0000-00-00,,,", "At"), ("1,,,25:00,,", "Clock"), ("1,,,,tomorrow,", "Later") })
            {
                string message = Expect(() => DatabaseOperations.Import(Csv("bad-date.csv", "Id,Day,At,Clock,Later,Note\n0,2026-01-05,,,,\n" + row + "\n"), "Visits", target));
                Check(message.Contains($"第 2 行数据（不含表头），{column} 列") && message.Contains(column == "Clock" ? "不是有效的时间" : "不是有效的日期") && Convert.ToInt32(target.Rows("SELECT COUNT(*) FROM Visits").Rows[0][0]) == 0, message);
            }
            string good = Csv("dates.csv", "Id,Day,At,Clock,Later,Note\n1,2026/1/5,2026/1/5 9:05,9:05,2026-1-5 9:05:07.5,abc\n2,2026-01-05,2026-01-05T10:20:30, 13:45 ,2026年1月5日,2026/1/5\n3,20260105,2026-01-05 10:20:30+08:00,,2026.1.5,\n4,,,,,\n");
            Check(DatabaseOperations.Import(good, "Visits", target) == 4, "Row count");
            string stored = string.Join(" ; ", target.Rows("SELECT ifnull(Day||'','-')||'|'||ifnull(At||'','-')||'|'||ifnull(Clock||'','-')||'|'||ifnull(Later||'','-')||'|'||Note FROM Visits ORDER BY Id").Rows.Cast<DataRow>().Select(r => r[0]));
            Check(stored == "2026-01-05|2026-01-05 09:05:00|09:05:00|2026-01-05 09:05:07.5|abc ; 2026-01-05|2026-01-05T10:20:30|13:45:00|2026-01-05|2026/1/5 ; 20260105|2026-01-05 10:20:30+08:00|-|2026-01-05| ; -|-|-|-|", stored);
            var rows = target.Rows("SELECT * FROM Visits ORDER BY Id").Rows;
            Check(rows.Count == 4 && rows.Cast<DataRow>().Take(3).All(r => (DateTime)r["Day"] == new DateTime(2026, 1, 5)) && (DateTime)rows[0]["At"] == new DateTime(2026, 1, 5, 9, 5, 0), "Dates cannot be read");
            using var typed = new DataTable { Columns = { { "Day", typeof(object) } } }; typed.Rows.Add(new DateTime(2026, 1, 5)); typed.Rows.Add(46027d);
            using (var reader = typed.CreateDataReader()) Check(Expect(() => target.BulkInsert("Visits", reader)).Contains("第 2 行数据（不含表头），Day 列。原因：“46027”不是有效的日期"), "A number was accepted as a date");
            return Task.CompletedTask;
        });

        await test("An import reports the number of rows", async () =>
        {
            using (Create(Path.Combine(folder, "rows.db"), "CREATE TABLE Stock(Sku TEXT, Qty INTEGER)")) { }
            var context = await Open(Path.Combine(folder, "rows.db"));
            var table = context.Database.Schema!.Tables.Single();
            string one = Csv("one.csv", "Sku,Qty\n" + string.Concat(Enumerable.Range(0, 1200).Select(i => $"A{i},{i}\n")));
            await context.Operations.RunAsync("Import file", async watch => { watch.Start(); await context.TableActions.ImportIntoAsync(one, table, false, default, watch); });
            Check(context.State.Status.StartsWith("Import completed · 1,200 rows · ") && context.State.ChineseStatus!.StartsWith("数据导入完成 · 共 1,200 行 · 耗时"), context.State.Status + context.State.ChineseStatus);
            string many = Directory.CreateDirectory(Path.Combine(folder, "many")).FullName;
            File.WriteAllText(Path.Combine(many, "a.csv"), "Sku,Qty\nA,1\nB,2\n"); File.WriteAllText(Path.Combine(many, "b.csv"), "Sku,Qty\nC,x\n");
            var run = context.TableActions.ImportDirectoryAsync(many, table, false, default);
            await Until(() => context.Dialogs.Current != null, "A wrong file was accepted");
            Check(context.Dialogs.Current!.ChineseMessage!.Contains("“x”不是数字"), context.Dialogs.Current.ChineseMessage!); context.Dialogs.Complete(true); await run;
            File.WriteAllText(Path.Combine(many, "b.csv"), "Sku,Qty\nC,3\n");
            await context.TableActions.ImportDirectoryAsync(many, table, false, default);
            Check(context.State.ChineseStatus!.StartsWith("批量导入完成 · 2 个文件 · 共 3 行 · 耗时"), context.State.ChineseStatus);
        });

        await test("A converted procedure asks for its parameters and offers their default values", async () =>
        {
            string path = Path.Combine(folder, "procedures.db");
            var schema = new DbSchema
            {
                Name = "Source", ViewNames = new(),
                Tables = new() { new TableStruct { Name = "T", TableSchemaName = "dbo", Columns = new() { new Column { Name = "Id", Type = "int", Default = "", IsPrimaryKey = true }, new Column { Name = "S", Type = "nvarchar", Default = "", MaxLength = 50, IsNullable = true } } } },
                Procedures = new()
                {
                    new Proc { Name = "Add", SchemaName = "dbo", CreateSql = "CREATE PROCEDURE dbo.[Add] @id int, @s nvarchar(20) = N'已完成', @n int = NULL AS INSERT INTO dbo.T (Id, S) VALUES (@id, @s); INSERT INTO dbo.T (Id, S) SELECT @n, 'n' WHERE @n > 0" },
                    new Proc { Name = "Loop", SchemaName = "dbo", CreateSql = "CREATE PROCEDURE dbo.Loop AS INSERT INTO dbo.T (Id, S) VALUES (100, 'loop'); WHILE 1 = 1 BREAK" }
                }
            };
            SqlServerToSQLite.CreateSQLiteDatabase(schema, path, null, true);
            string Rows() { using var access = DbAccessFactory.Create(Connection(path), "SQLITE"); return string.Join(" ", access.Rows("SELECT Id || S FROM T ORDER BY Id").Rows.Cast<DataRow>().Select(r => r[0])); }
            var context = await Open(path);
            DefinitionObject Named(string name) => context.Database.Schema!.DefinitionObjects.Single(o => o.Kind == "Procedure" && o.Name == name);
            Check(Named("Add").HasParameters && !Named("Loop").HasParameters, "Parameters are not known");
            async Task<ProcedureExecutionSession> Ask()
            {
                Check(context.Dialogs.Current == null, "A window is still open");
                running = context.ProcedureActions.RunSingleAsync(Named("Add"));
                await Until(() => context.Dialogs.Current != null, "No parameter window: " + context.State.Status);
                return (ProcedureExecutionSession)context.Dialogs.Current!.Form!;
            }
            var form = await Ask();
            Check(form.Inputs.Select(i => $"{i.Parameter.Name} {i.Parameter.Description} {i.Mode} {i.CanOmit} {i.OmitText.Chinese}").SequenceEqual(new[]
                { "@id INTEGER Value False 省略（如有默认值则使用）", "@s TEXT Omit True 默认值：\"已完成\"", "@n INTEGER Omit True 默认值：NULL" }), string.Join("; ", form.Inputs.Select(i => $"{i.Parameter.Name} {i.Parameter.Description} {i.Mode} {i.CanOmit} {i.OmitText.Chinese}")));
            form.Inputs[0].Text = "x"; form.Review(); Check(form.ChineseError == "@id：“x”不是有效的 INTEGER 值。", form.ChineseError);
            form.Inputs[0].Text = "1"; form.Review(); Check(form.ChineseSummary.Contains("@s = \"已完成\"［默认值］"), form.ChineseSummary);
            await form.ConfirmAsync(); Check(form.Result is { RowsAffected: 1, ReturnValue: null } && Rows() == "1已完成", "Defaults: " + form.Error + Rows());
            context.Dialogs.Complete(true); await running!;
            Check(context.State.ChineseStatus!.StartsWith("存储过程 Add 已完成"), context.State.ChineseStatus);
            form = await Ask(); form.Inputs[0].Text = "2"; form.Inputs[1].Mode = "NULL"; form.Inputs[2].Mode = "Value"; form.Inputs[2].Text = "1"; form.Review(); await form.ConfirmAsync();
            Check(form.ChineseError == "T.Id 的值重复。 未修改任何数据。" && Rows() == "1已完成", "A failed run changed data: " + form.ChineseError + Rows());
            context.Dialogs.Complete(true); await running!; Check(context.State.ChineseStatus!.EndsWith("未修改任何数据。"), context.State.ChineseStatus);
            form = await Ask(); form.Inputs[0].Text = "2"; form.Inputs[1].Mode = "Value"; form.Inputs[2].Mode = "Value"; form.Inputs[2].Text = "3"; form.Review(); await form.ConfirmAsync();
            context.Dialogs.Complete(true); await running!; Check(Rows() == "1已完成 2 3n", "Entered values: " + Rows());

            // The other procedure runs at once, and its report is translated.
            running = context.ProcedureActions.RunSingleAsync(Named("Loop")); await Until(() => context.Dialogs.Current != null, "Not asked"); context.Dialogs.Complete(true);
            await Until(() => context.Dialogs.Current != null || running.IsCompleted, "No report");
            Check(context.Dialogs.Current is { ChineseMessage: "Loop · 已跳过部分语句：不支持这里的流程语句（例如循环、TRY 或事务），从此处到结尾都已跳过" }, context.Dialogs.Current?.ChineseMessage ?? "none"); context.Dialogs.Complete(true); await running;
            using var definitions = DbAccessFactory.Create(Connection(path), "SQLITE");
            var definition = ((IDefinitionReader)definitions).ReadDefinition(Named("Loop"));
            Check(definition.ChineseNotice.StartsWith("这是转换后的 SQLite 脚本。") && definition.ChineseNotice.Contains("转换说明：不支持这里的流程语句") && definition.Notice.StartsWith("Converted SQLite script."), definition.ChineseNotice);
            Check((definition with { EditRestriction = "x" }).ChineseNotice == definition.ChineseNotice, "The translation was lost");
        });

        await test("Internal tables are hidden, and SQL that changes the schema updates the lists", async () =>
        {
            string path = Path.Combine(folder, "lists.db");
            using (var access = Create(path, "CREATE TABLE Items(Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT); CREATE TABLE sqliteNotes(Id INTEGER)"))
                Check(access.ShowTables().Select(t => t.Name).Order().SequenceEqual(new[] { "Items", "sqliteNotes" }), "ShowTables lists internal tables");
            var context = await Open(path);
            string Exports() => string.Join(",", context.Exports.Select(e => e.Name).Order());
            context.LoadExportObjects(false); Check(Exports() == "Items,sqliteNotes", Exports());
            context.Exports[0].Selected = true;
            async Task Confirm(Task run) { await Until(() => context.Dialogs.Current != null || run.IsCompleted, "Not asked"); if (context.Dialogs.Current != null) context.Dialogs.Complete(true); await run; }
            await Confirm(context.SqlRuns.QueryAsync("CREATE VIEW Names AS SELECT Name FROM Items", (_, zh) => zh));
            Check(Exports() == "Items,Names,sqliteNotes" && context.Exports.Count(e => e.Selected) == 1 && context.Database.Schema!.ViewNames.Contains("Names"), "New view: " + Exports() + context.SqlWorkbench.Queries.Active.Error);
            Check(context.State.ChineseStatus!.StartsWith("执行完成"), "The result was replaced: " + context.State.ChineseStatus);
            var before = context.Database.Schema; await Confirm(context.SqlRuns.QueryAsync("INSERT INTO Items(Name) VALUES('CREATE TABLE')", (_, zh) => zh)); Check(ReferenceEquals(before, context.Database.Schema), "Reading again was not needed");
            await Confirm(context.SqlRuns.ExecuteAsync("DROP VIEW Names; CREATE TABLE Other(A)", (_, zh) => zh)); Check(Exports() == "Items,Other,sqliteNotes", "Changed objects: " + Exports());
            await Confirm(context.SqlRuns.ExecuteAsync("CREATE TABLE More(A); CREATE TABLE \"Items\"(A)", (_, zh) => zh));
            Check(context.SqlWorkbench.Queries.Active.Error == "表 Items 已存在，请换一个名称。", "Message: " + context.SqlWorkbench.Queries.Active.Error);
            using (var access = DbAccessFactory.Create(Connection(path), "SQLITE")) Check(access.ShowTables().Count == context.Exports.Count, "The lists differ after an error: " + Exports());
            Check(SqlRisk.MayChangeSchema("SELECT * INTO B FROM A", "SQLSERVER") && SqlRisk.MayChangeSchema("SELECT 1\nGO\nCREATE TABLE dbo.T(A int)", "SQLSERVER") && SqlRisk.MayChangeSchema("EXEC sp_rename 'a','b'", "SQLSERVER")
                && !SqlRisk.MayChangeSchema("CREATE TABLE #t(A int); INSERT INTO #t VALUES(1); SELECT * INTO #u FROM A; DROP TABLE IF EXISTS #t; INSERT INTO T SELECT 'DROP TABLE x' -- CREATE", "SQLSERVER"), "Schema changes are recognized wrongly");
        });

        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server) await test("SQL Server import names the wrong value and reports the rows", () =>
        {
            string name = "DataPieWorkflow_" + Guid.NewGuid().ToString("N")[..8], cs = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
            using var master = new SqlConnection(server); master.Open();
            void Master(string sql) { using var command = new SqlCommand(sql, master); command.ExecuteNonQuery(); }
            Master($"CREATE DATABASE [{name}]");
            try
            {
                using var target = DbAccessFactory.Create(cs, "SQLSERVER"); target.ExecuteSql("CREATE TABLE Stock(Sku nvarchar(20), Qty int)");
                string bad = Csv("server.csv", "Sku,Qty\nA,1\nB,2\nC,abc\nD,4\n"), good = Csv("server-good.csv", "Sku,Qty\nA,1\nB,\n");
                foreach (bool cancelable in new[] { false, true })
                {
                    using var source = new CancellationTokenSource(); var token = cancelable ? source.Token : default;
                    string message = Expect(() => DatabaseOperations.Import(bad, "dbo.Stock", target, false, null, default, token));
                    Check(message == "Import into dbo.Stock failed at data row 3 (header not counted), column Qty: \"abc\" is not a valid int value. / 导入 dbo.Stock 失败，出错位置：第 3 行数据（不含表头），Qty 列。原因：“abc”不是有效的 int 值。", message);
                    Check(Convert.ToInt32(target.Rows("SELECT COUNT(*) FROM Stock").Rows[0][0]) == (cancelable ? 2 : 0), "Rows were kept");
                    Check(DatabaseOperations.Import(good, "dbo.Stock", target, true, null, default, token) == 2, "Row count");
                }
                string longText = Expect(() => DatabaseOperations.Import(Csv("server-long.csv", "Sku,Qty\nA,1\n" + new string('长', 21) + ",2\n"), "dbo.Stock", target));
                Check(longText.Contains("too long for the column") && longText.Contains("第 2 行数据（不含表头），Sku 列。原因：") && longText.Contains("太长，超过了此列的长度上限"), longText);
                try { target.ExecuteSql("CREATE TABLE Stock(A int)"); throw new Exception("Created twice"); }
                catch (SqlException ex) { Check(DatabaseMessages.Chinese(ex) == "数据库中已有名为 Stock 的对象，请换一个名称。", DatabaseMessages.Chinese(ex)); }
            }
            finally { SqlConnection.ClearAllPools(); Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
            return Task.CompletedTask;
        });
    }

    private static Task? running;
    private static string Connection(string path) => new SQLiteConnectionStringBuilder { DataSource = path }.ToString();
    private static IDbAccess Create(string path, string sql)
    {
        var access = DbAccessFactory.Create(Connection(path), "SQLITE"); access.ExecuteSql(sql);
        return access;
    }
    private static async Task Until(Func<bool> reached, string message)
    {
        for (int i = 0; i < 1000 && !reached(); i++) await Task.Delay(10);
        Check(reached(), message);
    }
    private static async Task<WorkspaceContext> Open(string path)
    {
        var context = new WorkspaceController(new Desktop(), path + ".store").Context;
        await context.Database.ConnectAsync(new("SQLITE", Connection(path), "Test")); context.State.DatabaseType = "SQLITE";
        return context;
    }
    private sealed class Desktop : IDesktopServices
    {
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveAsync(string name, string extension) => Task.FromResult<string?>(null);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
