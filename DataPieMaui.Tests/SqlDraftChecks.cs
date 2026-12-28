using System.Data.SQLite;
using System.Text;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;

internal static class SqlDraftChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "sql-drafts"); Directory.CreateDirectory(root);
        string first = Path.Combine(root, "first.db"), second = Path.Combine(root, "second.db"), store = Path.Combine(root, "store.db");
        foreach (var file in new[] { first, second }) SQLiteConnection.CreateFile(file);
        long Drafts() { using var db = new SQLiteConnection("Data Source=" + store + ";Pooling=False"); db.Open(); using var command = new SQLiteCommand("SELECT COUNT(*) FROM SqlDraftTab", db); return (long)command.ExecuteScalar()!; }
        static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(20));
        async Task<WorkspaceDialog> Dialog(WorkspaceContext context)
        {
            for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
            return context.Dialogs.Current ?? throw new Exception("Dialog did not open");
        }

        await test("SQL drafts are kept for each database, across restarts and without waiting", async () =>
        {
            async Task Connect(WorkspaceController workspace, string file)
            {
                workspace.Context.Form.SqlitePath = file; await Within(workspace.Context.ConnectionActions.ConnectSqliteAsync());
                Check(workspace.Context.State.IsConnected && workspace.Context.Dialogs.Current == null, "Connection failed");
            }
            var app = new WorkspaceController(new TableStructureChecks.NoDesktop(), store); var form = app.Context.Form;
            await Connect(app, first); Check(form.Sql == "", "A new database started with SQL");
            form.Sql = "SELECT 1"; form.Sql = "SELECT 'one'";
            // Switching at once must not lose the last characters.
            await Connect(app, second); Check(form.Sql == "" && Drafts() == 1, "Draft was not saved before switching");
            form.Sql = "SELECT 'two'"; await Connect(app, first); Check(form.Sql == "SELECT 'one'", "Draft of the first database was lost");
            await Connect(app, first); Check(form.Sql == "SELECT 'one'", "Reconnecting cleared the editor");
            form.Sql = "SELECT 'closing'"; app.Context.SqlDrafts.Flush();

            var restarted = new WorkspaceController(new TableStructureChecks.NoDesktop(), store); var context = restarted.Context;
            await Connect(restarted, first); Check(context.Form.Sql == "SELECT 'closing'" && context.Results.Current == null, "Draft was not restored after a restart, or it ran");
            await Connect(restarted, second); Check(context.Form.Sql == "SELECT 'two'", "Second draft was not restored");
            context.Form.Sql = "SELECT 'typed'"; for (int i = 0; i < 400 && new SqlHistoryStore(store).LoadDrafts(context.Database.Connection!.Key).FirstOrDefault()?.Sql != "SELECT 'typed'"; i++) await Task.Delay(10);
            Check(new SqlHistoryStore(store).LoadDrafts(context.Database.Connection!.Key).FirstOrDefault()?.Sql == "SELECT 'typed'", "Typing was not saved after a pause");
            context.Form.Sql = ""; context.SqlDrafts.Flush(); Check(Drafts() == 1, "Clearing kept the draft");

            await context.SqlHistory.LoadAsync(); context.Form.Sql = "SELECT 'private'";
            var stop = context.SqlHistory.SetSavedAsync(false); Check((await Dialog(context)).ChineseMessage!.Contains("草稿"), "Deleting drafts was not announced"); context.Dialogs.Complete(true); await Within(stop);
            context.Form.Sql = "SELECT 'secret'"; context.SqlDrafts.Flush(); Check(Drafts() == 0, "Drafts were saved although saving is off");
            await Connect(restarted, first); await Connect(restarted, second); Check(context.Form.Sql == "SELECT 'secret'", "Session draft was lost while saving is off");
            await Within(context.SqlHistory.SetSavedAsync(true)); Check(Drafts() == 1, "Turning saving on did not keep the current draft");

            // Drafts are optional when the store cannot be used.
            var broken = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, "missing", "store.db"));
            await broken.Context.Database.ConnectAsync(new("SQLITE", "Data Source=" + first, "first")); await Within(broken.Context.SqlDrafts.OpenAsync());
            broken.Context.Form.Sql = "SELECT 5"; broken.Context.SqlDrafts.Flush(); Check(broken.Context.Form.Sql == "SELECT 5", "Store failure changed the editor");
            // The last text is saved once the store works again, without another change.
            Check(broken.Context.SqlDrafts.Error != null, "A failed save was not reported"); Directory.CreateDirectory(Path.Combine(root, "missing")); broken.Context.SqlDrafts.Flush();
            var saved = new SqlHistoryStore(broken.Context.StorePath).LoadDrafts(broken.Context.Database.Connection!.Key);
            Check(broken.Context.SqlDrafts.Error == null && saved.Single().Sql == "SELECT 5", "A draft was lost after a failed save");
            string large = new('x', 1_200_000); broken.Context.Form.Sql = large; broken.Context.SqlDrafts.Flush();
            Check(new SqlHistoryStore(broken.Context.StorePath).LoadDrafts(broken.Context.Database.Connection!.Key).Single().Sql == large, "A long draft was not saved");
        });

        await test("SQL queries keep their own text, results and place for each database", async () =>
        {
            string path = Path.Combine(root, "tabs.db"), third = Path.Combine(root, "third.db"); SQLiteConnection.CreateFile(third);
            string key = ""; void Store(string sql) { using var db = new SQLiteConnection("Data Source=" + path + ";Pooling=False"); db.Open(); using var command = new SQLiteCommand(sql, db); command.Parameters.AddWithValue("@key", key); command.ExecuteNonQuery(); }
            async Task Connect(WorkspaceController workspace, string file) { workspace.Context.Form.SqlitePath = file; await Within(workspace.Context.ConnectionActions.ConnectSqliteAsync()); Check(workspace.Context.Dialogs.Current == null, "Connection failed"); }
            var app = new WorkspaceController(new TableStructureChecks.NoDesktop(), path); var context = app.Context; var queries = context.SqlWorkbench.Queries; var page = new QueryPage { Workspace = app };
            await Connect(app, first); key = context.Database.Connection!.Key;
            var one = queries.Active; context.Form.Sql = "SELECT 1 A"; await Within(page.PreviewTextAsync(null));
            page.NewQuery(); var two = queries.Active; Check(two.Number == 2 && context.Form.Sql == "" && context.Results.Current == null && one.Results.Current != null, "New query shared its content");
            context.Form.Sql = "SELECT Missing"; await Within(page.PreviewTextAsync(null));
            Check(two.Error != null && context.SqlWorkbench.Tab == "messages" && one.Error == null && one.Tab == "results", "A failure was shown in another query");

            // A result belongs to the query that asked for it.
            context.Form.Sql = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x<2000000) SELECT count(*) N FROM c"; var kept = one.Results.Current; var run = page.PreviewTextAsync(null);
            Check(ReferenceEquals(context.Preview.Running, two.Results), "Running query was not marked"); queries.Activate(one);
            page.NewQuery(); page.CloseQuery(two); Check(queries.Items.Count == 2, "Queries were opened or closed while one was running"); await Within(run);
            Check(ReferenceEquals(one.Results.Current, kept) && two.Results.Current?.RowCount == 1 && two.Error == null && two.Message == "1 row" && one.Message == "1 row" && context.Preview.Running == null, "Result went to the shown query");

            // Closing can be undone until another query is opened.
            page.CloseQuery(one); Check(queries.Items.Count == 1 && queries.Active == two && queries.Closed == one && context.State.ChineseStatus!.Contains("查询 1") && queries.ClosedStatusVersion == context.State.StatusVersion, "Query was not closed");
            page.CloseQuery(two); Check(queries.Items.Count == 1, "The last query was closed");
            queries.Restore(); Check(queries.Items[0] == one && queries.Active == one && ReferenceEquals(one.Results.Current, kept) && queries.Closed == null, "Undo lost the query, its place or its result");
            queries.Add(); page.CloseQuery(queries.Active); Check(queries.Closed == null && queries.Active == two, "An empty query was kept for undo");
            page.CloseQuery(one); page.NewQuery(); Check(queries.Closed == null && one.Results.Current == null && queries.Active.Number == 1, "Closed query kept its result or number");
            while (!queries.IsFull) page.NewQuery(); page.NewQuery(); Check(queries.Items.Count == SqlQueryTabs.Limit, "Limit was not applied");
            queries.Active.Sql = "SELECT 9"; Check(queries.Open("SELECT 9") == queries.Active, "The same SQL needed another query");
            try { queries.Open("SELECT 10"); throw new Exception("Limit was exceeded"); } catch (TooManyQueriesException ex) when (ex.ChineseMessage.Contains("10")) { }
            context.ClearResults(); Check(queries.Items.All(q => q.Results.Current == null), "Stale results were kept after a structure change");

            // Empty queries are not saved. The order, names and shown query are.
            queries.Activate(two); two.FileName = "报表.sql"; await Connect(app, third); Check(queries.Items.Count == 1 && queries.Active.IsBlank, "Queries of another database were shown");
            var next = new WorkspaceController(new TableStructureChecks.NoDesktop(), path); await Connect(next, first); var restored = next.Context.SqlWorkbench.Queries;
            Check(restored.Items.Count == 2 && restored.Items[0].FileName == "报表.sql" && restored.Active == restored.Items[0] && restored.Items[1].Sql == "SELECT 9" && restored.Items[1].Number == 10 && restored.Active.Results.Current == null, "Queries were not restored after a restart");
            // The single draft of the previous version is taken over once.
            Store("DELETE FROM SqlDraftTab; INSERT INTO SqlDraft VALUES(@key, 'SELECT ''old''')");
            var upgraded = new WorkspaceController(new TableStructureChecks.NoDesktop(), path); await Connect(upgraded, first); Check(upgraded.Context.Form.Sql == "SELECT 'old'" && upgraded.Context.SqlWorkbench.Queries.Items.Count == 1, "Earlier draft was lost");
            upgraded.Context.Form.Sql = ""; upgraded.Context.SqlDrafts.Flush();
            var cleared = new WorkspaceController(new TableStructureChecks.NoDesktop(), path); await Connect(cleared, first); Check(cleared.Context.Form.Sql == "", "Cleared draft came back");
        });

        await test("SQL files open in common encodings, keep other queries and save as UTF-8", async () =>
        {
            const string sql = "SELECT '中文'\nFROM T"; var gbk = Encoding.GetEncoding(936); string file = Path.Combine(root, "report.sql");
            foreach (var bytes in new[] { Encoding.UTF8.GetBytes(sql), [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(sql.Replace("\n", "\r\n"))], [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(sql)], gbk.GetBytes(sql) })
            {
                File.WriteAllBytes(file, bytes); Check(SqlFile.Read(file) == sql, "Encoding was not recognized");
            }
            void Refused(byte[] bytes) { File.WriteAllBytes(file, bytes); try { SqlFile.Read(file); } catch (SqlFileException ex) when (ex.ChineseMessage.Length > 0) { return; } throw new Exception("Unsuitable file was opened"); }
            Refused([1, 0, 2, 0]); Refused(new byte[6 * 1024 * 1024]);
            SqlFile.Write(file, sql); Check(File.ReadAllBytes(file).SequenceEqual([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(sql.Replace("\n", "\r\n"))]) && Directory.GetFiles(root, "*.tmp").Length == 0, "Saved file is wrong");
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                try { SqlFile.Write(file, "x"); throw new Exception("Locked file was replaced"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Check(SqlFile.Read(file) == sql && Directory.GetFiles(root, "*.tmp").Length == 0, "Failed save damaged the file");

            var desktop = new Desktop { Path = file }; var workspace = new WorkspaceController(desktop, store); var context = workspace.Context; var page = new QueryPage { Workspace = workspace };
            await Within(page.OpenFileAsync()); Check(context.Form.Sql == sql && context.Dialogs.Current == null, "File was not opened");
            Check(context.SqlWorkbench.Queries.Items.Count == 1 && context.SqlWorkbench.Queries.Active.FileName == "report.sql", "An empty query was not used, or it was not named after the file");
            context.Form.Sql = "SELECT 1"; await Within(page.OpenFileAsync()); var queries = context.SqlWorkbench.Queries;
            Check(context.Dialogs.Current == null && queries.Items.Count == 2 && queries.Items[0].Sql == "SELECT 1" && context.Form.Sql == sql, "Opening a file replaced other SQL");
            queries.Activate(queries.Items[0]); await Within(page.OpenFileAsync()); Check(queries.Items.Count == 2 && context.Form.Sql == sql, "Opening the same file again added a query");
            desktop.Path = null; await Within(page.OpenFileAsync()); await Within(page.SaveFileAsync()); Check(context.Form.Sql == sql && desktop.Suggested == "report", "Canceling changed the editor, or the file name was not offered");
            desktop.Path = Path.Combine(root, "copy.sql"); await Within(page.SaveFileAsync()); Check(SqlFile.Read(desktop.Path) == sql && context.State.Status.Contains("copy.sql"), "File was not saved");
        });
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private sealed class Desktop : IDesktopServices
    {
        public string? Path { get; set; }
        public string? Suggested { get; private set; }
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult(Path);
        public Task<string?> SaveAsync(string name, string extension) { Suggested = name; return Task.FromResult(Path); }
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(DataPieCore.TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
