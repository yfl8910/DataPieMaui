using System.Data.SQLite;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;

internal static class MessageChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "messages"); Directory.CreateDirectory(root);
        string file = Path.Combine(root, "data.db"), store = Path.Combine(root, "store.db"), logs = Path.Combine(root, "logs"), log = Path.Combine(logs, "errors.log");
        SQLiteConnection.CreateFile(file);
        static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(20));
        static async Task<WorkspaceDialog> Dialog(WorkspaceContext context)
        {
            for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
            return context.Dialogs.Current ?? throw new Exception("Dialog did not open");
        }
        static bool Chinese(string? text) => text != null && Regex.IsMatch(text, @"\p{IsCJKUnifiedIdeographs}");

        await test("Query messages, blocked closing, and correctable errors are explained in Chinese", async () =>
        {
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), store); var context = workspace.Context;
            var connections = new ConnectionsPage { Workspace = workspace, Language = "zh-CN" };
            context.Form.SqlitePath = Path.Combine(root, "missing.db");
            var failed = connections.ConnectSqliteAsync(); var dialog = await Dialog(context);
            Check(dialog.Message == "Select an existing SQLite database." && Chinese(dialog.ChineseMessage), "Missing file was not explained in both languages");
            workspace.NotifyCloseBlocked(); Check(context.State.Status.Contains("Please wait") && Chinese(context.State.ChineseStatus), "Blocked closing was not explained in both languages");
            context.Dialogs.Complete(true); await Within(failed);

            var read = context.Operations.RunReadAsync("Read", _ => throw new UserException("English", "中文")); dialog = await Dialog(context);
            Check(dialog.Message == "English" && dialog.ChineseMessage == "中文", "A failed read lost its Chinese explanation"); context.Dialogs.Complete(true); await Within(read);
            read = context.Operations.RunReadAsync("Read", _ => throw new IOException("From the system")); dialog = await Dialog(context);
            Check(dialog.ChineseMessage == "From the system", "A system message was lost"); context.Dialogs.Complete(true); await Within(read);

            context.Form.SqlitePath = file; await Within(connections.ConnectSqliteAsync());
            Check(context.State.IsConnected, "Connection failed");
            foreach (var (language, few, many) in new[] { ("zh-CN", "3 行", "已显示前 100 行，完整结果尚未读取。"), ("en", "3 rows", "Showing the first 100 rows. Full result has not been loaded.") })
            {
                var page = new QueryPage { Workspace = workspace, Language = language };
                string Rows(int count) => $"WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<{count}) SELECT x FROM n";
                context.Form.Sql = Rows(3); await Within(page.PreviewTextAsync(null)); Check(context.SqlWorkbench.Message == few, "Row count: " + context.SqlWorkbench.Message);
                context.Form.Sql = Rows(150); await Within(page.PreviewTextAsync(null)); Check(context.SqlWorkbench.Message == many, "First rows: " + context.SqlWorkbench.Message);
            }
        });

        await test("The error log records where an error happened without its text, and stays small", async () =>
        {
            try
            {
                ErrorLog.Start(logs); Check(!Directory.Exists(logs), "A log was created before any error");
                var desktop = new Desktop(); var workspace = new WorkspaceController(desktop, store); var context = workspace.Context;
                static void Fail() => throw new IOException("Password=secret1; value secret2", new SQLiteException(SQLiteErrorCode.Busy, "INSERT secret3"));
                var running = context.Operations.RunAsync("Import data", _ => { Fail(); return Task.CompletedTask; });
                await Dialog(context); context.Dialogs.Complete(true); await Within(running);
                string text = File.ReadAllText(log);
                Check(text.Contains("] Import data failed") && text.Contains("System.IO.IOException") && text.Contains("(SQLite Busy)") && text.Contains(nameof(Fail)) && text.StartsWith("===== DataPieMaui"), "Error was not located: " + text);
                Check(!text.Contains("secret"), "The log holds the error text");

                Trace.TraceError("secret text"); Trace.TraceInformation("{0}", new Exception("secret"));
                Check(File.ReadAllText(log) == text, "Text without an error was recorded");
                var error = new AggregateException(new InvalidOperationException("secret"), new FormatException("secret"));
                ErrorLog.Write("Unhandled error", error); ErrorLog.Write("Unhandled window error", error); text = File.ReadAllText(log);
                Check(text.Contains("InvalidOperationException") && text.Contains("FormatException") && !text.Contains("window") && !text.Contains("secret") && Regex.Count(text, "=====") == 2, "Error was repeated, or a cause is missing");

                File.AppendAllText(log, new string('x', ErrorLog.MaxSize)); ErrorLog.Write("Next", new Exception());
                Check(new FileInfo(log).Length < 10_000 && Directory.GetFiles(logs).Length == 2, "The log was not limited");
                using (new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.None)) ErrorLog.Write("Locked", new Exception());

                var page = new AboutPage { Workspace = workspace, Language = "zh-CN" };
                await Within(page.OpenLogFolderAsync()); Check(desktop.Opened == (logs, false) && Chinese(context.State.ChineseStatus), "Log folder was not opened");
            }
            finally { ErrorLog.Stop(); }
        });
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private sealed class Desktop : IDesktopServices
    {
        public (string, bool) Opened { get; private set; }
        public Task OpenFileAsync(string path, bool inFolder) { Opened = (path, inFolder); return Task.CompletedTask; }
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveAsync(string name, string extension) => Task.FromResult<string?>(null);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(DataPieCore.TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
