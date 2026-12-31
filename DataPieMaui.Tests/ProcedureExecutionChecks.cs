using System.Data;
using Microsoft.Data.SqlClient;
using DBUtil;
using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;

internal static class ProcedureExecutionChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Reject(Action action)
    {
        try { action(); } catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { return; }
        throw new Exception("Invalid parameter accepted");
    }
    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        await test("Procedure parameter binding preserves explicit types, NULL, empty strings and range checks", () =>
        {
            var text = new ProcedureParameter("@Name", SqlDbType.NVarChar, 3, 0, 0, ParameterDirection.Input);
            Check((string)text.Bind("Value", "").Value == "", "Empty string became NULL");
            Check(text.Bind("NULL", "ignored").Value == DBNull.Value, "NULL was not bound");
            Reject(() => text.Bind("Value", "long"));
            var integer = new ProcedureParameter("@Id", SqlDbType.Int, 0, 0, 0, ParameterDirection.Input);
            Check(integer.Bind("Value", "42").Value is int i && i == 42, "Integer became a string");
            Reject(() => integer.Bind("Value", "2147483648"));
            Reject(() => integer.Bind("Value", "1; DROP TABLE Items"));
            var number = new ProcedureParameter("@Amount", SqlDbType.Decimal, 0, 5, 2, ParameterDirection.InputOutput);
            var bound = number.Bind("Value", "123.45");
            Check(bound.Precision == 5 && bound.Scale == 2 && bound.Direction == ParameterDirection.InputOutput, "Metadata lost");
            Reject(() => number.Bind("Value", "1000")); Reject(() => number.Bind("Value", "1.001"));
            Reject(() => (integer with { Type = SqlDbType.Float }).Bind("Value", "NaN"));
            Reject(() => (integer with { Type = SqlDbType.Time }).Bind("Value", "25:00:00"));
            Reject(() => (integer with { Type = SqlDbType.Structured }).Bind("NULL", ""));
            Check(SqlServerDbAccess.QualifiedProcedureName(new("Procedure", "a]b", "p.name")) == "[a]]b].[p.name]", "Identifier escaping failed");
            return Task.CompletedTask;
        });
        await test("Procedure execution requires review, snapshots parameters and blocks duplicate submissions", async () =>
        {
            var completion = new TaskCompletionSource<ProcedureExecutionResult>();
            int calls = 0;
            SqlParameter[] submitted = [];
            var specs = new[] { new ProcedureParameter("@Id", SqlDbType.Int, 0, 0, 0, ParameterDirection.Input), new ProcedureParameter("@Optional", SqlDbType.NVarChar, 20, 0, 0, ParameterDirection.Input) };
            var session = new ProcedureExecutionSession("server / db", new("Procedure", "dbo", "Run"), specs, (values, _) => { calls++; submitted = values.ToArray(); return completion.Task; });
            await session.ConfirmAsync(); Check(calls == 0, "Execution bypassed review");
            session.Inputs[0].Text = "bad"; session.Review(); Check(!session.Reviewing && session.Error.Contains("@Id"), "Bad input accepted");
            session.Inputs[0].Text = "7"; session.Inputs[1].Mode = "Omit"; session.Review();
            session.Inputs[0].Text = "99";
            var pending = session.ConfirmAsync(); await session.ConfirmAsync();
            Check(calls == 1 && session.Running && submitted.Length == 1 && (int)submitted[0].Value == 7, "Duplicate execution or changed approved values");
            completion.SetResult(new(-1, 5, new Dictionary<string, object> { ["@Out"] = 42 })); await pending;
            Check(session.Result?.ReturnValue == 5 && (int)session.Result.Outputs["@Out"] == 42 && !session.Running, "Output not retained");
            session.Review(); await session.ConfirmAsync(); Check(calls == 1, "Completed procedure executed again");
        });
        await test("Procedure execution keeps inputs after failure and rejects unsupported types", async () =>
        {
            var spec = new ProcedureParameter("@Id", SqlDbType.Int, 0, 0, 0, ParameterDirection.Input);
            var session = new ProcedureExecutionSession("db", new("Procedure", "dbo", "Run"), [spec], (_, _) => throw new InvalidOperationException("SQL failure"));
            session.Inputs[0].Text = "10"; session.Review(); await session.ConfirmAsync();
            Check(session.Inputs[0].Text == "10" && session.Error.Contains("partially") && !session.Running && !session.Reviewing, "Failure lost draft or left running state");
            var unsupported = new ProcedureExecutionSession("db", new("Procedure", "dbo", "Run"), [spec with { Type = SqlDbType.Structured }], (_, _) => throw new Exception("Must not run"));
            unsupported.Review(); await unsupported.ConfirmAsync(); Check(!unsupported.Supported && !unsupported.Reviewing, "Unsupported parameter allowed");
        });
        await test("Running with parameters can be canceled and run again", async () =>
        {
            int calls = 0;
            var session = new ProcedureExecutionSession("db", new("Procedure", "dbo", "Run"), [], async (_, cancellation) =>
            {
                if (calls++ == 0) await Task.Delay(Timeout.Infinite, cancellation);
                return new(1, 0, new Dictionary<string, object>());
            });
            session.Cancel(); session.Review(); var run = session.ConfirmAsync();
            Check(session.Running && session.CanCancel, "A running procedure cannot be canceled");
            session.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(5));
            Check(session is { Canceled: true, CanCancel: false, Running: false, Result: null } && session.Error.StartsWith("Run canceled"), "Cancellation was not reported");
            session.Review(); await session.ConfirmAsync();
            Check(session is { Canceled: false, Error: "", Result: not null }, "The procedure cannot run after a cancellation");
        });
        await test("Canceling SQLite procedures changes nothing and lists what did not run", async () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "procedure-cancel")).FullName, database = Path.Combine(folder, "converted.db");
            Proc Procedure(string name) => new() { Name = name, SchemaName = "dbo", CreateSql = $"CREATE PROCEDURE dbo.{name} AS BEGIN INSERT INTO dbo.Items (Id) VALUES (1); END" };
            SqlServerToSQLite.CreateSQLiteDatabase(new DbSchema
            {
                Name = "Converted", Procedures = new() { Procedure("First"), Procedure("Second"), Procedure("Third") },
                Tables = new() { new TableStruct { Name = "Items", TableSchemaName = "dbo", Columns = new List<Column> { new Column { Name = "Id", Type = "int", Default = "" } } } }
            }, database, null, true);
            string connection = new DBConfig { ProviderName = "SQLITE", DataBase = database }.GetConstring();
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(connection, "SQLITE"))
            {
                access.ExecuteSql("CREATE VIEW Endless AS WITH RECURSIVE n(Id) AS (SELECT 1 UNION ALL SELECT Id + 1 FROM n WHERE Id < 2000000000) SELECT Id FROM n");
                var second = access.ShowDbSchema().DefinitionObjects.Single(o => o.Name == "Second");
                access.SaveDefinition(second, access.ReadDefinition(second), "AS INSERT INTO Items(Id) VALUES(2); INSERT INTO Items(Id) SELECT Id FROM Endless;");
            }
            long Count() { using var access = DbAccessFactory.Create(connection, "SQLITE"); return Convert.ToInt64(access.Rows("SELECT COUNT(*) FROM Items").Rows[0][0]); }
            var context = await Open(new("SQLITE", connection, "Data"), folder);
            DefinitionObject[] Named(params string[] names) => names.Select(n => context.Database.Schema!.DefinitionObjects.Single(o => o.Kind == "Procedure" && o.Name == n)).ToArray();
            await CancelRun(context, Named("Second"));
            Check(context.Dialogs.Current == null && Count() == 0 && context.State.Status == "Procedure Second was canceled. Nothing was changed.", "Canceling one procedure: " + context.State.Status);
            var run = await CancelRun(context, Named("First", "Second", "Third"), () => context.State.Status.Contains("Second (2 of 3)"));
            var report = ((ProcedureReportForm)context.Dialogs.Current!.Form!).Outcomes;
            Check(report.Select(o => o.Name + " " + o.State).SequenceEqual(["First Succeeded", "Second Canceled", "Third NotRun"]) && report[1].Details == "Nothing was changed.", "Report: " + string.Join(" / ", report));
            context.Dialogs.Complete(true); await run.WaitAsync(TimeSpan.FromSeconds(5));
            Check(Count() == 1 && !context.State.Busy && context.State.Status == "Running the procedures was canceled.", "Canceling several procedures: " + Count() + " " + context.State.Status);
            run = context.ProcedureActions.RunProceduresAsync(Named("First")); await Until(() => context.Dialogs.Current != null, "Not asked"); context.Dialogs.Complete(true); await run;
            Check(Count() == 2, "A procedure cannot run after a cancellation: " + context.State.Status);
        });
        await test("Converted procedures show their results, also after a failure", async () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "procedure-output")).FullName, database = Path.Combine(folder, "converted.db");
            Proc Procedure(string name) => new() { Name = name, SchemaName = "dbo", CreateSql = $"CREATE PROCEDURE dbo.{name} AS BEGIN INSERT INTO dbo.Items (Id) VALUES (1); END" };
            SqlServerToSQLite.CreateSQLiteDatabase(new DbSchema
            {
                Name = "Output", Procedures = new() { Procedure("Lists"), Procedure("Breaks"), Procedure("Quiet") },
                Tables = new() { new TableStruct { Name = "Items", TableSchemaName = "dbo", Columns = new List<Column> { new Column { Name = "Id", Type = "int", Default = "" } } } }
            }, database, null, true);
            string connection = new DBConfig { ProviderName = "SQLITE", DataBase = database }.GetConstring();
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(connection, "SQLITE"))
            {
                void Save(string name, string sql) { var item = access.ShowDbSchema().DefinitionObjects.Single(o => o.Name == name); access.SaveDefinition(item, access.ReadDefinition(item), "AS " + sql); }
                // The statements after a result that is cut off must run too.
                Save("Lists", "WITH RECURSIVE n(Id) AS (SELECT 1 UNION ALL SELECT Id + 1 FROM n WHERE Id < 500) SELECT Id FROM n; INSERT INTO Items(Id) VALUES(7); SELECT Id, 'x' AS Name FROM Items;");
                // The overflow is found only while it runs.
                Save("Breaks", "SELECT 5 AS Five; INSERT INTO Items(Id) SELECT abs(-9223372036854775807 - 1);");
            }
            var context = await Open(new("SQLITE", connection, "Data"), folder);
            DefinitionObject[] Named(params string[] names) => names.Select(n => context.Database.Schema!.DefinitionObjects.Single(o => o.Kind == "Procedure" && o.Name == n)).ToArray();
            async Task<ProcedureReportForm?> Report(params string[] names)
            {
                var run = context.ProcedureActions.RunProceduresAsync(Named(names)); var question = context.Dialogs.Current; context.Dialogs.Complete(true);
                await Until(() => run.IsCompleted || context.Dialogs.Current is { } dialog && dialog != question, "Did not end"); var form = context.Dialogs.Current?.Form as ProcedureReportForm;
                if (form != null) context.Dialogs.Complete(true); await run.WaitAsync(TimeSpan.FromSeconds(10)); return form;
            }
            Check(await Report("Quiet") == null && context.State.Status.StartsWith("Run stored procedures completed"), "A window opened without anything to show: " + context.State.Status);
            var lists = (await Report("Lists"))!.Outcomes.Single();
            Check(lists is { State: ProcedureState.Succeeded, Output.Results: [{ RowCount: ProcedureOutput.MaxRows, Truncated: true }, { RowCount: 2, Truncated: false }] } && lists.Output.Results[1].FormatCell(1, 0) == "7", "Results are missing: " + lists.Output!.Results.Count);
            var broken = (await Report("Breaks", "Quiet"))!.Outcomes;
            Check(broken[0] is { State: ProcedureState.Failed, Output.Results: [{ RowCount: 1 }] } && broken[1].State == ProcedureState.NotRun && context.State.Status.StartsWith("Procedure batch stopped"), "The result before the failure was lost: " + context.State.Status);
        });
        await test("Procedure results are exported completely, and saving them never stops the procedure", async () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "procedure-export")).FullName, path = Path.Combine(folder, "results.xlsx");
            DataTable Numbers(int rows) { var table = new DataTable(); table.Columns.Add("Id", typeof(int)); table.Columns.Add("Text"); for (int i = 1; i <= rows; i++) table.Rows.Add(i, new string('x', 600)); return table; }
            using var data = new DataSet(); data.Tables.Add(Numbers(500)); data.Tables.Add(Numbers(0)); data.Tables.Add(Numbers(3));
            var output = new ProcedureOutput(); output.AddMessage("one"); output.AddMessage("two");
            using (var reader = data.CreateDataReader()) output.ReadAll(reader);
            Check(output.Results.Select(r => r.RowCount).SequenceEqual([100, 0, 3]) && output.Results.Select(output.TotalRows).SequenceEqual([500L, 0L, 3L]) && output.Results.All(output.CanExport), "Results are incomplete");
            var desktop = new Desktop { Save = path }; var files = new ProcedureOutputFiles(desktop, () => ExcelStyle.Grid);
            await files.CopyMessagesAsync(output); Check(files.Copied && desktop.Copied == "one" + Environment.NewLine + "two", "Messages were not copied: " + desktop.Copied);
            await files.ExportAsync(output, "dbo.Lists", number => "结果 " + number, () => { });
            Check(files is { Error: null, Exporting: null, Copied: false } && files.Path == path && files.Last == output, "Export failed: " + files.Error);
            using (var book = System.IO.Compression.ZipFile.OpenRead(path))
            {
                string Part(string name) { using var text = new StreamReader(book.GetEntry(name)!.Open()); return text.ReadToEnd(); }
                int Rows(int sheet) => System.Text.RegularExpressions.Regex.Matches(Part($"xl/worksheets/sheet{sheet}.xml"), "<row ").Count;
                Check((Rows(1), Rows(2), Rows(3)) == (501, 1, 4) && Part("xl/worksheets/sheet1.xml").Contains(new string('x', 600)) && Part("xl/workbook.xml").Contains("结果 3"), $"Rows: {Rows(1)} {Rows(2)} {Rows(3)}");
            }
            // Canceling keeps the earlier file.
            byte[] before = File.ReadAllBytes(path);
            await files.ExportAsync(output, "", number => { files.Cancel(); return "R" + number; }, () => { });
            Check(files.Error is UserException && files.Path == null && File.ReadAllBytes(path).SequenceEqual(before) && Directory.GetFiles(folder).Length == 1, "A canceled export changed something: " + files.Error);
            desktop.Save = null; await files.ExportAsync(output, "", number => "R", () => { }); Check(files is { Error: null, Path: null, Exporting: null }, "Choosing no file is no error");
            output.Dispose(); Check(output.Results.Select(output.CanExport).SequenceEqual([false, true, false]), "The saved result was not released");
            // Without space, the first rows of all results are still shown.
            using var small = new ProcedureOutput { SpaceLeft = 1000 };
            using (var reader = data.CreateDataReader()) small.ReadAll(reader);
            Check(small is { OmittedResults: 0 } && small.Results.Select(r => r.RowCount).SequenceEqual([100, 0, 3]) && small.TotalRows(small.Results[0]) == null && !small.CanExport(small.Results[0]) && small.CanExport(small.Results[2]), "A result without space was handled wrongly");
        });
        await test("Only SQL Server commands that can be canceled have no time limit", () =>
        {
            using var source = new CancellationTokenSource(); using var server = new SqlConnection(); using var file = new System.Data.SQLite.SQLiteConnection();
            Check(DbCommandCancellation.TimeLimit(server, source.Token, 9) == 0 && DbCommandCancellation.TimeLimit(server, default, 9) == 9, "SQL Server limit");
            Check(DbCommandCancellation.TimeLimit(file, source.Token, 9) == 9, "SQLite would not wait for a locked file");
            return Task.CompletedTask;
        });
        if (TestServer.Connection() is { Length: > 0 } outputServer) await test("SQL Server procedures show messages and results and still run to the end", async () =>
        {
            string name = "DataPieOutput_" + Guid.NewGuid().ToString("N")[..8], cs = new SqlConnectionStringBuilder(outputServer) { InitialCatalog = name }.ToString();
            using var master = new SqlConnection(outputServer); master.Open();
            void Master(string sql) { using var command = new SqlCommand(sql, master); command.ExecuteNonQuery(); }
            Master($"CREATE DATABASE [{name}]");
            try
            {
                using var access = (SqlServerDbAccess)DbAccessFactory.Create(cs, "SQLSERVER");
                access.ExecuteSql("CREATE TABLE Items(Id int PRIMARY KEY)\nGO\n"
                    + "CREATE PROC Talks AS PRINT N'开始'; SELECT TOP 5000 a.object_id, REPLICATE(CONVERT(varchar(max),'x'),9000) AS Long, CONVERT(decimal(38,10),1.5) AS D, NULL AS N FROM sys.all_objects a CROSS JOIN sys.all_objects b; INSERT Items VALUES(1); SELECT 2 AS Two WHERE 1=0; RAISERROR('note',10,1); PRINT 'end'\nGO\n"
                    // Without TRY, SQL Server goes on after this error.
                    + "CREATE PROC Fails AS PRINT 'before'; SELECT 1 AS One; INSERT Items VALUES(1); INSERT Items VALUES(2); PRINT 'after'\nGO\n"
                    + "CREATE PROC Early AS INSERT Items VALUES(1); INSERT Items VALUES(3); SELECT 3 AS Three\nGO\n"
                    + "CREATE PROC WithOut @n int, @twice int OUTPUT AS PRINT 'with'; SELECT @n AS N; SET @twice=@n*2; RETURN 4\nGO\n"
                    + "CREATE PROC Many AS SET NOCOUNT ON; DECLARE @i int=0; WHILE @i<1200 BEGIN PRINT @i; IF @i<25 SELECT @i AS I; SET @i+=1 END; INSERT Items VALUES(9)");
                long Count(int id) { using var other = DbAccessFactory.Create(cs, "SQLSERVER"); return Convert.ToInt64(other.Rows($"SELECT COUNT(*) FROM Items WHERE Id={id}").Rows[0][0]); }
                using (var source = new CancellationTokenSource())
                foreach (bool cancelable in new[] { false, true })
                {
                    var token = cancelable ? source.Token : default;
                    access.ExecuteSql("DELETE FROM Items"); var talks = new ProcedureOutput();
                    int affected = access.RunProcedure("dbo.Talks", token, talks);
                    Check(affected == 1 && Count(1) == 1 && talks.Messages.SequenceEqual(["开始", "note", "end"]), $"Messages: {affected} " + string.Join("|", talks.Messages));
                    Check(talks.Results is [{ RowCount: 100, ColumnCount: 4, Truncated: true, ValuesShortened: true }, { RowCount: 0 }] && talks.Results[0].FormatCell(0, 2).StartsWith("1.5") && talks.Results[0].IsNull(0, 3), "Results are wrong");
                    Check(talks.TotalRows(talks.Results[0]) == 5000 && talks.CanExport(talks.Results[0]), "The complete result was not saved"); talks.Dispose();
                    var fails = new ProcedureOutput();
                    try { access.RunProcedure("dbo.Fails", token, fails); throw new Exception("No error"); } catch (SqlException ex) { Check(ex.Number == 2627, ex.Message); }
                    Check(fails.Messages.Contains("before") && fails.Results.Count == 1 && Count(2) == 1, "Statements after an error did not run, or its output was lost: " + string.Join("|", fails.Messages));
                    try { access.RunProcedure("dbo.Early", token, new()); throw new Exception("No error"); } catch (SqlException) { }
                    Check(Count(3) == 1, "A statement after the first error did not run");
                    var many = new ProcedureOutput(); access.RunProcedure("dbo.Many", token, many);
                    Check(many is { Messages.Count: 1000, OmittedMessages: 200, Results.Count: 20, OmittedResults: 5 } && Count(9) == 1, $"Limits are wrong: {many.Messages.Count} {many.OmittedMessages} {many.Results.Count} {many.OmittedResults}");
                }
                var context = await Open(new("SQLSERVER", cs, "Server"), Directory.CreateDirectory(Path.Combine(root, "output-server")).FullName);
                var run = context.ProcedureActions.RunWithParametersAsync(context.Database.Schema!.DefinitionObjects.Single(o => o.Name == "WithOut")); await Until(() => context.Dialogs.Current != null, "No parameter window: " + context.State.Status);
                var session = (ProcedureExecutionSession)context.Dialogs.Current!.Form!; session.Inputs[0].Text = "21"; session.Review(); await session.ConfirmAsync();
                Check(session is { Result.ReturnValue: 4, Output: { Messages: ["with"], Results: [{ RowCount: 1 }] } } && (int)session.Result.Outputs["@twice"] == 42, "Output with parameters: " + session.Error);
                context.Dialogs.Complete(true); await run;
            }
            finally { SqlConnection.ClearAllPools(); Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
        });
        if (TestServer.Connection() is { Length: > 0 } server) await test("Canceling a SQL Server procedure rolls back its transaction and frees its locks", async () =>
        {
            string name = "DataPieProcedure_" + Guid.NewGuid().ToString("N")[..8], cs = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
            using var master = new SqlConnection(server); master.Open();
            void Master(string sql) { using var command = new SqlCommand(sql, master); command.ExecuteNonQuery(); }
            Master($"CREATE DATABASE [{name}]");
            try
            {
                using (var access = DbAccessFactory.Create(cs, "SQLSERVER")) access.ExecuteSql("CREATE TABLE Items(Id int)\nGO\nCREATE PROC Slow AS INSERT Items VALUES(1); BEGIN TRAN; INSERT Items VALUES(2); WAITFOR DELAY '00:01:00'; COMMIT\nGO\nCREATE PROC SlowWith @n int AS BEGIN TRAN; INSERT Items VALUES(@n); WAITFOR DELAY '00:01:00'; COMMIT");
                string Ids() { using var access = DbAccessFactory.Create(cs, "SQLSERVER"); return string.Join(",", access.Rows("SET LOCK_TIMEOUT 3000; SELECT Id FROM Items ORDER BY Id").Rows.Cast<DataRow>().Select(r => r[0])); }
                var context = await Open(new("SQLSERVER", cs, "Server"), Directory.CreateDirectory(Path.Combine(root, "procedure-server")).FullName);
                DefinitionObject Named(string n) => context.Database.Schema!.DefinitionObjects.Single(o => o.Kind == "Procedure" && o.Name == n);
                await CancelRun(context, [Named("Slow")]);
                Check(Ids() == "1" && context.State.Status.Contains("was canceled. Check the database"), "Canceled procedure: " + Ids() + " " + context.State.Status);

                var run = context.ProcedureActions.RunWithParametersAsync(Named("SlowWith")); await Until(() => context.Dialogs.Current != null, "No parameter window: " + context.State.Status);
                var session = (ProcedureExecutionSession)context.Dialogs.Current!.Form!; session.Inputs[0].Text = "7"; session.Review(); var execution = session.ConfirmAsync();
                await Task.Delay(1000); Check(session.CanCancel, "Not running: " + session.Error); session.Cancel(); await execution.WaitAsync(TimeSpan.FromSeconds(10));
                Check(session.Canceled && Ids() == "1", "Canceled procedure with parameters: " + session.Error + Ids());
                context.Dialogs.Complete(true); await run;
                Check(context.State.Status.Contains("was canceled. Check the database"), "Status: " + context.State.Status);
            }
            finally { SqlConnection.ClearAllPools(); Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
        });
    }

    private static async Task Until(Func<bool> reached, string message)
    {
        for (int i = 0; i < 1000 && !reached(); i++) await Task.Delay(10);
        Check(reached(), message);
    }
    private static async Task<WorkspaceContext> Open(DatabaseConnectionInfo saved, string folder)
    {
        var context = new DataPieMaui.Services.WorkspaceController(new Desktop(), Path.Combine(folder, "store.db")).Context;
        await context.Database.ConnectAsync(saved); context.State.DatabaseType = saved.DatabaseType;
        return context;
    }
    // Confirms, cancels once it runs for a moment, and waits for the end or for the window with the results.
    private static async Task<Task> CancelRun(WorkspaceContext context, DefinitionObject[] targets, Func<bool>? ready = null)
    {
        var run = context.ProcedureActions.RunProceduresAsync(targets);
        await Until(() => context.Dialogs.Current != null, "Not asked: " + context.State.Status); context.Dialogs.Complete(true);
        await Until(() => run.IsCompleted || context.Operations.CanCancel && ready?.Invoke() != false, "Cannot be canceled: " + context.State.Status);
        await Task.Delay(700); Check(!run.IsCompleted, "Ended early: " + context.State.Status);
        var watch = System.Diagnostics.Stopwatch.StartNew(); context.Operations.Cancel();
        await Until(() => run.IsCompleted || context.Dialogs.Current != null, "Did not stop");
        Check(watch.Elapsed.TotalSeconds < 5, "Stopping was slow: " + watch.Elapsed);
        return run;
    }
    private sealed class Desktop : IDesktopServices
    {
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult<string?>(null);
        public string? Save, Copied;
        public Task<string?> SaveAsync(string name, string extension) => Task.FromResult(Save);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) { Copied = text; return Task.CompletedTask; }
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
