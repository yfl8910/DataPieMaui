using System.Data;
using System.Text;
using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DataPieMaui.ViewModels;
using DBUtil;
using Microsoft.Data.SqlClient;

/// <summary>Stopping imports and exports. Nothing half-finished may stay behind.</summary>
internal static class CancelTransferChecks
{
    private const string Endless = "WITH RECURSIVE n(Id) AS (SELECT 1 UNION ALL SELECT Id + 1 FROM n WHERE Id < 2000000000) SELECT Id, 'text ' || Id AS Word FROM n";
    private sealed class EndsWhenCanceled(CancellationTokenSource cancellation) : ForwardingDataReader
    {
        protected override IDataReader Reader => null!;
        public override bool Read() { cancellation.Cancel(); return false; }
        public override void Dispose() { }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task Until(Func<bool> reached, string message)
    {
        for (int i = 0; i < 2000 && !reached(); i++) await Task.Delay(10);
        Check(reached(), message);
    }

    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        root = Path.Combine(root, "cancel"); Directory.CreateDirectory(root);
        string path = Path.Combine(root, "data.db"), connection = new DBConfig { ProviderName = "SQLITE", DataBase = path }.GetConstring();
        System.Data.SQLite.SQLiteConnection.CreateFile(path);
        using (var access = DbAccessFactory.Create(connection, "SQLITE"))
            access.ExecuteSql($"CREATE TABLE Items(Id INTEGER, Word TEXT); INSERT INTO Items VALUES(1,'a'); CREATE VIEW Endless AS {Endless}; CREATE VIEW Waiting AS SELECT COUNT(*) N FROM ({Endless})");
        long Count(string where = "") { using var access = DbAccessFactory.Create(connection, "SQLITE"); return Convert.ToInt64(access.Rows("SELECT COUNT(*) FROM Items" + where).Rows[0][0]); }
        var desktop = new Desktop();
        async Task<WorkspaceController> Open()
        {
            var controller = new WorkspaceController(desktop, Path.Combine(root, "store.db")); var context = controller.Context;
            await context.Database.ConnectAsync(new("SQLITE", connection, "Data")); context.State.DatabaseType = "SQLITE"; context.LoadExportObjects(false);
            return controller;
        }
        // Stops the operation once it runs for a moment.
        async Task Stop(WorkspaceContext context, Task run, string what, Func<bool>? ready = null)
        {
            await Until(() => context.Operations.CanCancel && ready?.Invoke() != false || run.IsCompleted, what + " cannot be canceled");
            await Task.Delay(150); Check(!run.IsCompleted, what + " ended early: " + context.State.Status);
            var watch = System.Diagnostics.Stopwatch.StartNew(); context.Operations.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(20));
            Check(watch.Elapsed.TotalSeconds < 5 && !context.Operations.CanCancel && context.Dialogs.Current == null && !context.State.Busy, what + " did not stop properly");
        }

        await test("A canceled export leaves no file and keeps the previous one, for every way to export", async () =>
        {
            var controller = await Open(); var context = controller.Context; string folder = Path.Combine(root, "out"); Directory.CreateDirectory(folder); desktop.Folder = folder;
            string old = Path.Combine(folder, "old.xlsx"), csv = Path.Combine(folder, "Items.csv"); File.WriteAllText(old, "old"); File.WriteAllText(csv, "old");
            void Clean(string what)
            {
                Check(Directory.GetFiles(folder).Order().SequenceEqual(new[] { csv, old }.Order()) && File.ReadAllText(old) == "old" && File.ReadAllText(csv) == "old", what + " left or changed files: " + string.Join(", ", Directory.GetFiles(folder)));
                Check(context.State.Status == "Export canceled. No file was written." && context.State.StatusFiles.Count == 0, what + " reported: " + context.State.Status);
            }
            var page = new DataPieMaui.Components.Pages.ExportPage { Workspace = controller };
            foreach (string name in new[] { "Endless", "Waiting" })
            {
                foreach (var item in context.Exports) item.Selected = item.Name == "Items" || item.Name == name;
                desktop.Save = old;
                foreach (string mode in new[] { "standard", "formatted", "mini", "csv" })
                {
                    var run = page.ExportBatchAsync(mode);
                    if (mode == "csv") { await Until(() => context.Dialogs.Current != null, "Replacing was not asked"); context.Dialogs.Complete(true); }
                    await Stop(context, run, $"Batch {mode} {name}", () => context.State.Status.StartsWith("Writing ")); Clean($"Batch {mode} {name}");

                    var export = context.Exporting; context.ExportPlans.Begin(); export.Output.Folder = folder; export.Output.Csv = mode == "csv"; if (mode != "csv") export.Output.Engine = mode;
                    export.Output.Separate = mode == "mini"; export.Output.FileName = "old";
                    foreach (var item in context.Exports) item.Selected = item.Name == "Items" || item.Name == name;
                    run = export.ExportAsync();
                    if (mode != "mini") { await Until(() => context.Dialogs.Current != null, "Replacing was not asked"); context.Dialogs.Complete(true); }
                    await Stop(context, run, $"Custom {mode} {name}", () => context.State.Status.StartsWith("Writing ")); Clean($"Custom {mode} {name}"); Check(export.Files.Count == 0, "Canceled files can be opened");
                }
            }
            // The same export works afterwards.
            foreach (var item in context.Exports) item.Selected = item.Name == "Items";
            await page.ExportBatchAsync("standard"); Check(new FileInfo(old).Length > 1000 && context.State.StatusFiles.Count == 1, "Exporting after a cancellation failed: " + context.State.Status);
        });
        await test("Canceling batch export preparation interrupts SQLite date validation and keeps existing files", async () =>
        {
            using (var access = DbAccessFactory.Create(connection, "SQLITE"))
                access.ExecuteSql("CREATE VIEW Dated AS SELECT Id, '2026-01-01' || substr(Word, 1, 0) AS Day FROM Endless");
            var context = (await Open()).Context;
            var export = context.Exporting;
            var item = context.Exports.Single(x => x.Name == "Dated");
            item.Selected = true;
            item.Export = new() { FilterColumn = "Day", Operation = "ThisYear" };
            export.Output.Folder = Directory.CreateDirectory(Path.Combine(root, "prepare")).FullName;
            export.Output.FileName = "old";
            string path = Path.Combine(export.Output.Folder, "old.xlsx");
            File.WriteAllText(path, "keep me");

            var run = export.ExportAsync();
            await Stop(context, run, "Export preparation", () => context.State.Status.StartsWith("Preparing Dated"));
            Check(context.State.Status == "Export preparation canceled. No file was written."
                && export.Files.Count == 0 && context.State.StatusFiles.Count == 0
                && Directory.GetFiles(export.Output.Folder).SequenceEqual([path]) && File.ReadAllText(path) == "keep me",
                "Canceled preparation changed files or reported the wrong state: " + context.State.Status);
        });
        await test("Reading that is canceled never ends as if it were complete", () =>
        {
            // SQLite sometimes reports the end of the rows instead of an interruption, about once in 200 times.
            int canceled = 0, ended = 0; var watch = System.Diagnostics.Stopwatch.StartNew();
            Parallel.For(0, 4, _ =>
            {
                while (watch.Elapsed.TotalSeconds < 5)
                {
                    using var stop = new CancellationTokenSource(); using var access = DbAccessFactory.Create(connection, "SQLITE");
                    try
                    {
                        using var reader = access.GetDataReader("SELECT Id, Word FROM Endless", stop.Token); stop.CancelAfter(Random.Shared.Next(1, 6));
                        while (reader.Read()) reader.GetValue(1);
                        Interlocked.Increment(ref ended);
                    }
                    catch (OperationCanceledException) { Interlocked.Increment(ref canceled); }
                }
            });
            Check(ended == 0 && canceled > 0, $"{ended} of {ended + canceled} canceled queries looked complete");
            using var cancellation = new CancellationTokenSource();
            using var rows = new CancelableDataReader(new EndsWhenCanceled(cancellation), cancellation.Token);
            try { rows.Read(); throw new Exception("A canceled copy looked complete"); } catch (OperationCanceledException) { }
            return Task.CompletedTask;
        });
        await test("A canceled import adds nothing, and a folder keeps its finished files and continues", async () =>
        {
            string folder = Path.Combine(root, "in"); Directory.CreateDirectory(folder);
            string big = Path.Combine(folder, "b.csv"), small = Path.Combine(folder, "a.csv"); File.WriteAllText(small, "Id,Word\n100,small\n");
            using (var writer = new StreamWriter(big)) { writer.WriteLine("Id,Word"); for (int i = 0; i < 1_500_000; i++) writer.WriteLine($"{i + 1000},some words for row {i}"); }
            var context = (await Open()).Context; var table = context.Database.Schema!.Tables.Single(t => t.Name == "Items");
            context.Form.ImportTable = "Items"; context.Form.ImportPath = big;
            await Stop(context, context.Operations.RunAsync("Import file", async watch => { watch.Start(); await context.TableActions.ImportIntoAsync(big, table, false, default, watch); }), "Import");
            Check(Count() == 1 && context.State.Status == "Import canceled. No data was added.", "A canceled import changed data: " + context.State.Status);
            await Stop(context, context.TableActions.ImportDirectoryAsync(folder, table, false, default), "Folder import", () => context.State.Status.Contains("2/2"));
            Check(Count() == 2 && context.State.Status.StartsWith("Import canceled. 1 of 2 files") && context.TableActions.HasPendingBatch(folder, "Items"), "Finished files were lost: " + context.State.Status);
            File.WriteAllText(big, "Id,Word\n200,later\n");
            using (var retrySession = TableEditorSession.Open(connection, "SQLITE", "", "Items"))
            using (var retryEditor = new DataPieMaui.Components.TableEditor { Session = retrySession, Desktop = desktop, BatchImports = context.BatchImports })
            {
                retrySession.Search([new("Word", "later")]);
                retryEditor.BeginImport();
                retryEditor.ImportOptions!.Batch = true;
                retryEditor.ImportOptions.Folder = folder;
                await retryEditor.CompleteImportAsync(true);
                Check(Count() == 3 && Count(" WHERE Id=100") == 1 && retrySession.Data.Rows.Count == 1
                    && (string)retrySession.Data.Rows[0]["Word"] == "later" && !context.TableActions.HasPendingBatch(folder, "Items")
                    && retryEditor.StatusMessage.Contains("This attempt ") && retryEditor.StatusMessage.Contains("Total "),
                    "The editor did not resume the canceled workspace batch, refresh its search or report both durations: " + retryEditor.StatusMessage);
            }

            // The table editor has its own button.
            using (var access = DbAccessFactory.Create(connection, "SQLITE")) access.ExecuteSql("CREATE TABLE Many(Id INTEGER PRIMARY KEY, Word TEXT); INSERT INTO Many SELECT * FROM Endless LIMIT 1000000");
            using var session = TableEditorSession.Open(connection, "SQLITE", "", "Many");
            string output = Path.Combine(root, "editor.xlsx"); File.WriteAllText(output, "old"); desktop.Save = output;
            using var editor = new DataPieMaui.Components.TableEditor { Session = session, Desktop = desktop };
            var export = editor.ExportExcelAsync(); await Task.Delay(300); Check(!export.IsCompleted, "The editor export was too short"); editor.Stop(); await export.WaitAsync(TimeSpan.FromSeconds(5));
            Check(File.ReadAllText(output) == "old" && Directory.GetFiles(root, "editor*").Length == 1 && !session.IsBusy, "The editor export left files or stayed busy");
        });
        await test("The table editor imports files, continues a failed folder and reports a cancellation", async () =>
        {
            using (var access = DbAccessFactory.Create(connection, "SQLITE")) access.ExecuteSql("CREATE TABLE Loaded(Id INTEGER PRIMARY KEY, Word TEXT UNIQUE)");
            string folder = Path.Combine(root, "editor-in"), bad = Path.Combine(folder, "b.csv"); Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "a.csv"), "Id,Word\n1,one\n"); File.WriteAllText(bad, "Id,Word\n2,two\n3,two\n");
            using var session = TableEditorSession.Open(connection, "SQLITE", "", "Loaded"); desktop.Folder = folder;
            var import = new TableEditorImport(session, desktop, new()); import.Options.Batch = true; await import.Options.BrowseAsync();
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            try { import.Run(default); throw new Exception("A duplicate key was imported"); } catch (BatchImportException ex) { Check(ex.Message.Contains("Imported: a.csv") && ex.Message.Contains("Failed: b.csv") && import.Attempted, "Failed folder: " + ex.Message); }
            try { import.Run(new CancellationToken(true)); throw new Exception("Not canceled"); } catch (OperationCanceledException) { Check(import.Stopped.English.Contains("1 of 2 files"), "Stopped: " + import.Stopped.English); }
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(250);
            waiting.Stop();
            File.WriteAllText(bad, "Id,Word\n2,two\n"); Check(import.Run(default) == (2, 2), "The folder did not continue");
            Check(import.BatchTiming is { IsRetry: true } timing && timing.Previous > TimeSpan.Zero && timing.Current > TimeSpan.Zero
                && timing.Total > timing.Current && elapsed.Elapsed - timing.Total >= waiting.Elapsed && !import.HasPendingBatch,
                "The editor lost time from earlier attempts or included the wait before retrying");
            import.Options.Batch = false; import.Options.Path = Path.Combine(folder, "missing.csv");
            try { import.Run(default); throw new Exception("A missing file was accepted"); } catch (UserException) { Check(!import.Attempted, "A missing file reached the database"); }
            using var editor = new DataPieMaui.Components.TableEditor { Session = session, Desktop = desktop };
            File.WriteAllText(Path.Combine(folder, "c.csv"), "Id,Word\n3,three\n"); desktop.Open = Path.Combine(folder, "c.csv");
            editor.BeginImport(); await editor.ImportOptions!.BrowseAsync(); await editor.CompleteImportAsync(true);
            Check(session.Data.Rows.Count == 3 && !session.IsBusy, "The editor did not show the imported rows: " + session.Data.Rows.Count);
            editor.BeginAdd(); Check(!session.HasDraft, "An empty new record counts as changed"); editor.SetDraft("Word", "x"); Check(session.HasDraft, "The draft was not noticed"); editor.RequestClose(); Check(session.HasDraft, "The draft was discarded without asking"); editor.DiscardDraft(); Check(!session.HasDraft, "The draft was kept");
        });
        await test("Canceling a slow search or page keeps the rows and the search of the table editor", async () =>
        {
            foreach (string password in new[] { "", "pw" })
            {
                string value = "Data Source=" + Path.Combine(root, $"slow{password}.db");
                if (password != "") value = ConnectionCredentials.WithSqlitePassword(value, password);
                // Every row builds a long text, so that looking through them takes much longer than the test waits.
                using (var access = DbAccessFactory.Create(value + ";FailIfMissing=False", "SQLITE"))
                    access.ExecuteSql("CREATE TABLE Slow(Id INTEGER PRIMARY KEY, Name TEXT, Word TEXT GENERATED ALWAYS AS (hex(zeroblob(20000))) VIRTUAL); WITH RECURSIVE n(Id) AS (SELECT 1 UNION ALL SELECT Id + 1 FROM n WHERE Id < 200000) INSERT INTO Slow(Id, Name) SELECT Id, 'name ' || Id FROM n");
                using var session = TableEditorSession.Open(value, "SQLITE", "", "Slow", countOnDemand: true);
                session.Search([new("Name", "name 1")]); session.NavigateToPage(1);
                var data = session.Data; string first = session.Data.Rows[0]["Name"].ToString()!;
                void Same(string what) => Check(ReferenceEquals(session.Data, data) && session.Page == 1 && session.HasNext && session.Conditions.Single().Text == "name 1" && session.AdvancedFilters == null, what + " changed the page or the search");
                var filter = new AnalysisFilterConfig([new([new("w", "Word", "Contains", ["x"])])]);
                foreach (var load in new Action<CancellationToken>[] { stop => session.Search([new("Word", "x")], stop), stop => session.SearchAdvanced(filter, stop) })
                {
                    using var stop = new CancellationTokenSource(400); var watch = System.Diagnostics.Stopwatch.StartNew();
                    try { load(stop.Token); throw new Exception("Not canceled"); } catch (OperationCanceledException) { }
                    Check(watch.Elapsed.TotalSeconds is > 0.3 and < 5, "The search did not stop in time: " + watch.Elapsed); Same("A canceled search");
                }
                foreach (var load in new Action<CancellationToken>[] { stop => session.LoadPage(0, stop), stop => session.NavigateToPage(2, stop) })
                    try { load(new CancellationToken(true)); throw new Exception("Not canceled"); } catch (OperationCanceledException) { Same("A canceled page"); }
                session.NavigateToPage(2, new CancellationTokenSource().Token); Check(session.Page == 2 && session.Data.Rows[0]["Name"].ToString() != first, "Paging stopped working after a cancellation");
                if (password != "") continue;
                // The editor offers to stop only when it takes a moment, and says what is shown afterwards.
                using var editor = new DataPieMaui.Components.TableEditor { Session = session, Desktop = desktop };
                data = session.Data; var run = editor.ApplyAdvancedAsync(filter); editor.Stop(); await Task.Delay(1000); Check(!run.IsCompleted && session.IsBusy, "The search stopped before that was offered");
                editor.Stop(); await run.WaitAsync(TimeSpan.FromSeconds(5)); Check(!session.IsBusy && ReferenceEquals(session.Data, data) && session.AdvancedFilters == null, "The canceled search changed the editor");
            }
        });
        await test("Canceling stops while a workbook is still being opened", () =>
        {
            string file = Path.Combine(root, "open.xlsx");
            using (var access = DbAccessFactory.Create(connection, "SQLITE")) using (var reader = access.GetDataReader("SELECT * FROM Items")) ExcelIO.SaveMiniExcel(file, reader, "Items");
            var stopped = new CancellationToken(true);
            foreach (var read in new Action[] { () => ExcelTableSql.Sheets(file, stopped), () => ExcelTableSql.Generate(file, "Items", "SQLITE", stopped),
                () => ExcelIO.ReadImportHeaders(file, "Items", new(false, false), stopped), () => ExcelIO.ReadImportHeaders(file, "Items", new(false, true), stopped) })
                try { read(); throw new Exception("Not canceled"); } catch (OperationCanceledException) { }
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) Check(ExcelTableSql.Sheets(file).Single() == "Items", "A workbook that is open elsewhere cannot be read");
            long before = Count();
            foreach (bool mini in new[] { false, true })
                using (var access = DbAccessFactory.Create(connection, "SQLITE"))
                    try { DatabaseOperations.Import(file, "Items", access, false, "Items", new(false, mini), new CancellationToken(true)); throw new Exception("Not canceled"); }
                    catch (OperationCanceledException ex) { Check(ex.StackTrace!.Contains("CancelableFileStream"), "The workbook was read before stopping: " + ex.StackTrace); }
            string csv = Path.Combine(root, "open.csv"); File.WriteAllText(csv, "Id,Word\n100,small\n");
            using (var access = DbAccessFactory.Create(connection, "SQLITE"))
                try { DatabaseOperations.Import(csv, "Items", access, false, "Items", new(false, false), new CancellationToken(true)); throw new Exception("Not canceled"); }
                catch (OperationCanceledException ex) { Check(ex.StackTrace!.Contains("CancelableFileStream"), "The CSV file was read before stopping: " + ex.StackTrace); }
            Check(Count() == before, "A canceled import added rows"); File.Delete(file); File.Delete(csv);
            return Task.CompletedTask;
        });
        await test("Canceling between rows rolls back the import in plain and encrypted databases", () =>
        {
            foreach (string password in new[] { "", "pw" })
            {
                string file = Path.Combine(root, $"rows{password}.db"), value = "Data Source=" + file;
                if (password != "") value = ConnectionCredentials.WithSqlitePassword(value, password);
                using (var access = DbAccessFactory.Create(value + ";FailIfMissing=False", "SQLITE")) access.ExecuteSql("CREATE TABLE Items(Id INTEGER, Word TEXT)");
                using (var access = DbAccessFactory.Create(value, "SQLITE")) Rows(access, 700, "Items");
                using (var access = DbAccessFactory.Create(value, "SQLITE")) Check(Convert.ToInt64(access.Rows("SELECT COUNT(*) FROM Items").Rows[0][0]) == 0, "Canceled rows were kept");
            }
            return Task.CompletedTask;
        });
        if (TestServer.Connection() is { Length: > 0 } server) await test("Canceling SQL Server imports and exports rolls back and leaves no locks", async () =>
        {
            string name = "DataPieCancel_" + Guid.NewGuid().ToString("N")[..8], cs = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
            using var master = new SqlConnection(server); master.Open();
            void Master(string sql) { using var command = new SqlCommand(sql, master); command.ExecuteNonQuery(); }
            Master($"CREATE DATABASE [{name}]");
            try
            {
                using (var access = DbAccessFactory.Create(cs, "SQLSERVER")) access.ExecuteSql("CREATE TABLE Items(Id int, Word nvarchar(50))\nGO\nCREATE TABLE Numbers(Id int, Word float)\nGO\nCREATE VIEW Large AS SELECT a.object_id Id, a.name Word FROM sys.all_columns a CROSS JOIN sys.all_columns b CROSS JOIN sys.all_columns c");
                int Rows0(string table) { using var access = DbAccessFactory.Create(cs, "SQLSERVER"); return Convert.ToInt32(access.Rows("SET LOCK_TIMEOUT 3000; SELECT COUNT(*) FROM " + table).Rows[0][0]); }
                foreach (string table in new[] { "Items", "Numbers" })
                    foreach (int rows in new[] { 0, 700, 60_000 })
                    {
                        using (var access = DbAccessFactory.Create(cs, "SQLSERVER")) Rows(access, rows, table);
                        Check(Rows0(table) == 0, "Canceled rows were kept in " + table);
                    }
                // Another connection locks the table.
                using (var other = new SqlConnection(cs))
                {
                    other.Open();
                    // The first lock already stops reading the columns, the second one only the rows.
                    foreach (string hint in new[] { "TABLOCKX", "TABLOCK, HOLDLOCK" })
                    {
                        using var hold = other.BeginTransaction(); using (var command = new SqlCommand($"SELECT COUNT(*) FROM Items WITH ({hint})", other, hold)) command.ExecuteNonQuery();
                        using var access = DbAccessFactory.Create(cs, "SQLSERVER"); using var stop = new CancellationTokenSource(1500); var watch = System.Diagnostics.Stopwatch.StartNew();
                        try { access.BulkInsert("Items", new CountingReader(5000, -1, null!), stop.Token); throw new Exception("Not canceled"); } catch (OperationCanceledException) { }
                        Check(watch.Elapsed.TotalSeconds is > 1 and < 10, $"Canceling waited for a lock ({hint}): " + watch.Elapsed);
                    }
                }
                // Another connection locks one row, so that only the writing itself waits. That cannot be canceled, but it ends.
                using (var other = new SqlConnection(cs))
                {
                    other.Open(); using (var command = new SqlCommand("CREATE TABLE Keyed(Id int PRIMARY KEY, Word nvarchar(50))", other)) command.ExecuteNonQuery();
                    foreach (int rows in new[] { 5, 200_000 })
                    {
                        using var hold = other.BeginTransaction(); using (var command = new SqlCommand("INSERT Keyed VALUES(5, 'x')", other, hold)) command.ExecuteNonQuery();
                        using var access = (SqlServerDbAccess)DbAccessFactory.Create(cs, "SQLSERVER"); access.LockWaitSeconds = 2; using var stop = new CancellationTokenSource(); var watch = System.Diagnostics.Stopwatch.StartNew();
                        var run = Task.Run(() => access.BulkInsert("Keyed", new CountingReader(rows, -1, null!), stop.Token));
                        bool ended = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))) == run; var seconds = watch.Elapsed;
                        hold.Rollback(); string message = ""; try { await run; } catch (SqlException ex) { message = ex.Number + " " + ex.Chinese(); }
                        Check(ended && seconds.TotalSeconds > 1.5 && message.StartsWith("1222 ") && Rows0("Keyed") == 0, $"Importing {rows} rows waited too long for a locked row or kept rows: {seconds} {message}");
                    }
                }
                using (var access = DbAccessFactory.Create(cs, "SQLSERVER")) { access.BulkInsert("Items", new CountingReader(5000, -1, null!), new CancellationTokenSource().Token); }
                Check(Rows0("Items") == 5000, "Rows were lost by an import that can be canceled");
                using (var session = TableEditorSession.Open(cs, "SQLSERVER", "dbo", "Items", countOnDemand: true))
                using (var other = new SqlConnection(cs))
                {
                    other.Open(); using var hold = other.BeginTransaction(); using (var command = new SqlCommand("SELECT COUNT(*) FROM Items WITH (TABLOCKX)", other, hold)) command.ExecuteNonQuery();
                    using var stop = new CancellationTokenSource(800); var watch = System.Diagnostics.Stopwatch.StartNew(); var data = session.Data;
                    try { session.Search([new("Word", "1")], stop.Token); throw new Exception("Not canceled"); } catch (OperationCanceledException) { }
                    Check(watch.Elapsed.TotalSeconds is > 0.6 and < 6 && ReferenceEquals(session.Data, data) && session.Conditions.Count == 0, "Canceling a search waited for a lock or changed the page: " + watch.Elapsed);
                    hold.Rollback(); session.Search([new("Word", "12")], new CancellationTokenSource().Token); Check(session.Data.Rows.Count > 0 && session.Conditions.Count == 1, "Searching stopped working after a cancellation");
                }
                // A plain file database is copied without a wrapper.
                using (var source = DbAccessFactory.Create(connection, "SQLITE")) using (var target = DbAccessFactory.Create(cs, "SQLSERVER")) using (var stop = new CancellationTokenSource(700))
                {
                    try { using var reader = source.GetDataReader("SELECT Id, Word FROM Endless", stop.Token); target.BulkInsert("Items", reader, stop.Token); throw new Exception("Not canceled"); } catch (OperationCanceledException) { }
                }
                Check(Rows0("Items") == 5000, "A canceled copy was kept");
                // Converting to SQLite: a lock on the structure, a destination in use, and an ordinary cancellation.
                string folder = Path.Combine(root, "convert"), converted = Path.Combine(folder, "old.db"); Directory.CreateDirectory(folder); File.WriteAllText(converted, "old");
                var controller = new WorkspaceController(desktop, Path.Combine(root, "store.db")); var context = controller.Context;
                await context.Database.ConnectAsync(new("SQLSERVER", cs, "Server")); context.State.DatabaseType = "SQLSERVER";
                Task Migrate() => context.Operations.RunAsync("Convert", watch => controller.Conversion.ConvertAsync(converted, watch));
                void Unchanged(string what) => Check(Directory.GetFileSystemEntries(folder).SequenceEqual([converted]) && File.ReadAllText(converted) == "old" && !context.State.Converting, what + " left or changed files: " + string.Join(", ", Directory.GetFileSystemEntries(folder)));
                using (var other = new SqlConnection(cs))
                {
                    other.Open(); using var hold = other.BeginTransaction(); using (var command = new SqlCommand("ALTER TABLE Numbers ADD Extra int", other, hold)) command.ExecuteNonQuery();
                    var run = Migrate(); await Task.Delay(1500); Check(!run.IsCompleted, "The conversion did not wait for the lock"); await controller.Conversion.CancelConversion();
                    await run.WaitAsync(TimeSpan.FromSeconds(5)); Unchanged("A canceled conversion");
                    Check(context.State.Status == "Conversion canceled. No file was written.", "Canceled conversion: " + context.State.Status);
                }
                using (var used = new FileStream(converted, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var run = Migrate(); await Until(() => context.Dialogs.Current != null, "A destination in use was not reported");
                    Check(context.Dialogs.Current!.ChineseMessage!.Contains("目标文件正在使用"), "Destination in use: " + context.Dialogs.Current.ChineseMessage); context.Dialogs.Complete(true); await run;
                }
                Unchanged("A refused conversion");
                foreach (string sql in new[] { "SELECT * FROM Large", "SELECT COUNT(*) N FROM Large", "SELECT Id, Word FROM Large ORDER BY Word" })
                {
                    string output = Path.Combine(root, "server.csv"); using var stop = new CancellationTokenSource(800); var watch = System.Diagnostics.Stopwatch.StartNew();
                    try { using var access = DbAccessFactory.Create(cs, "SQLSERVER"); using var reader = access.GetDataReader(sql, stop.Token); CsvExporter.SaveCsv(reader, output); throw new Exception("Not canceled: " + sql); } catch (OperationCanceledException) { }
                    Check(watch.Elapsed.TotalSeconds < 10 && Directory.GetFiles(root, "server*").Length == 0, "The canceled export was slow or left a file: " + sql);
                }
            }
            finally { SqlConnection.ClearAllPools(); Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
            await Task.CompletedTask;
        });
    }

    /// <summary>Imports rows and cancels after some of them.</summary>
    private static void Rows(IDbAccess access, int cancelAfter, string table)
    {
        using var source = new CancellationTokenSource();
        try { access.BulkInsert(table, new CountingReader(200_000, cancelAfter, source.Cancel), source.Token); }
        catch (OperationCanceledException) { return; }
        throw new Exception($"The import into {table} was not canceled after {cancelAfter} rows");
    }

    private sealed class CountingReader(int rows, int stopAfter, Action stop) : ForwardingDataReader
    {
        private readonly DataTableReader shape = Shape();
        private int row;
        private static DataTableReader Shape() { var table = new DataTable(); table.Columns.Add("Id", typeof(int)); table.Columns.Add("Word", typeof(string)); return table.CreateDataReader(); }
        protected override IDataReader Reader => shape;
        public override bool Read() { if (row == stopAfter) stop(); return row++ < rows; }
        public override object GetValue(int i) => i == 0 ? row : row.ToString();
        public override bool IsDBNull(int i) => false;
        public override void Dispose() => shape.Dispose();
    }

    private sealed class Desktop : IDesktopServices
    {
        public string? Save, Folder, Open;
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult(Open);
        public Task<string?> SaveAsync(string name, string extension) => Task.FromResult(Save);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult(Folder);
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
