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
        long Drafts() { using var db = new SQLiteConnection("Data Source=" + store + ";Pooling=False"); db.Open(); using var command = new SQLiteCommand("SELECT COUNT(*) FROM SqlDraft", db); return (long)command.ExecuteScalar()!; }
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
                workspace.Context.Form.SqlitePath = file; await Within(new ConnectionsPage { Workspace = workspace }.ConnectSqliteAsync());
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
            context.Form.Sql = "SELECT 'typed'"; for (int i = 0; i < 400 && new SqlHistoryStore(store).LoadDraft(ExportPlanStore.DatabaseKey(context.Database.Connection!)) != "SELECT 'typed'"; i++) await Task.Delay(10);
            Check(new SqlHistoryStore(store).LoadDraft(ExportPlanStore.DatabaseKey(context.Database.Connection!)) == "SELECT 'typed'", "Typing was not saved after a pause");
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
        });

        await test("SQL files open in common encodings, ask before replacing and save as UTF-8", async () =>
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
            context.Form.Sql = "SELECT 1"; var open = page.OpenFileAsync(); Check((await Dialog(context)).ChineseMessage!.Contains("report.sql"), "Replacing did not ask");
            context.Dialogs.Complete(false); await Within(open); Check(context.Form.Sql == "SELECT 1", "Declining replaced the SQL");
            open = page.OpenFileAsync(); await Dialog(context); context.Dialogs.Complete(true); await Within(open); Check(context.Form.Sql == sql, "Accepting did not replace the SQL");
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
        public Task<string?> SelectNewFilePathAsync(string name, string extension) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(DataPieCore.TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
