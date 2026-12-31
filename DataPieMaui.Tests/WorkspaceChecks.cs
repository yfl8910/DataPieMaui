using System.Data.SQLite;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

/// <summary>Checks of the workspace. They share one database and one workspace, and most of them continue from the state the earlier ones left.</summary>
internal static partial class WorkspaceChecks
{
    private static string root = "", path = "", connection = "";
    private static Func<string, Func<Task>, Task> test = null!;
    private static bool renderUi;
    private static FakeDesktop desktop = null!;
    private static WorkspaceController workspace = null!;
    private static ConnectionsPage connectionsPage = null!;
    private static QueryPage queryPage = null!;
    private static ImportPage importPage = null!;
    private static ExportPage exportPage = null!;
    private static ProceduresPage proceduresPage = null!;

    public static async Task Run(string root, Func<string, Func<Task>, Task> test, bool renderUi)
    {
        (WorkspaceChecks.root, WorkspaceChecks.test, WorkspaceChecks.renderUi) = (root, test, renderUi);
        path = Path.Combine(root, "workspace.db");
        SQLiteConnection.CreateFile(path);
        connection = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();
        using (var access = new SQLiteConnection(connection))
        {
            access.Open();
            using var command = new SQLiteCommand("CREATE TABLE Items(Id INTEGER, Name TEXT); INSERT INTO Items VALUES(1, 'first'), (2, 'second'); CREATE VIEW ItemNames AS SELECT Name FROM Items; CREATE VIEW ManyRows AS WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<1001) SELECT n FROM numbers;", access);
            command.ExecuteNonQuery();
        }
        desktop = new FakeDesktop();
        workspace = new WorkspaceController(desktop, Path.Combine(root, "workspace-connections.db"));
        connectionsPage = new ConnectionsPage { Workspace = workspace };
        queryPage = new QueryPage { Workspace = workspace };
        importPage = new ImportPage { Workspace = workspace };
        exportPage = new ExportPage { Workspace = workspace };
        proceduresPage = new ProceduresPage { Workspace = workspace };

        await CheckStatusAsync();
        await CheckConnectionsAsync();
        await CheckImportTargetsAsync();
        await CheckDesignerAsync();
        await CheckQueriesAsync();
        await CheckExcelTablesAsync();
        await CheckConnectionPageAsync();
        await CheckExportsAsync();
        await CheckFailedConnectionsAsync();
        await CheckDefinitionsAsync();
        await CheckObjectBrowserAsync();
        await CheckPagesAsync();
        await CheckObjectActionsAsync();
        await CheckImportsAsync();
        await CheckProcedureExecutionAsync();
    }

    private static async Task CheckStatusAsync()
    {
        await test("Workspace suppresses redundant refreshes but preserves explicit operation status", async () =>
        {
            var context = new DataPieMaui.Services.Shared.WorkspaceContext(new FakeDesktop(), Path.Combine(root, "state-check.db"));
            int changes = 0;
            context.Changed += () => changes++;
            context.State.DatabaseType = "SQLITE";
            context.State.DatabaseType = "SQLITE";
            context.State.Converting = false;
            Check(context.State.IsConnected && changes == 1, "Duplicate workspace refresh");
            await context.Operations.RunAsync("Review", _ =>
            {
                context.State.SetStatus(context.State.Status, "检查完成");
                return Task.CompletedTask;
            });
            Check(!context.State.Busy && context.State.ChineseStatus == "检查完成", "Explicit status was overwritten");
        });
    }

    private static void SaveHtml(string name, string html)
    {
        string directory = Path.Combine(Environment.CurrentDirectory, "tmp", "ui-review"); Directory.CreateDirectory(directory);
        string css = File.ReadAllText(Path.Combine(Environment.CurrentDirectory, "DataPieMaui", "wwwroot", "workspace.css"));
        File.WriteAllText(Path.Combine(directory, name + ".html"), "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><style>" + css + "</style><body>" + html + "</body></html>");
    }
    private static long Count(string connection)
    {
        using var access = new SQLiteConnection(connection); access.Open();
        using var command = new SQLiteCommand("SELECT COUNT(*) FROM Items", access); return (long)command.ExecuteScalar();
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    /// <summary>What uses a table is read before the question is asked.</summary>
    private static async Task UntilAskedAsync(DataPieMaui.Services.Shared.WorkspaceContext context, Task running)
    {
        for (int i = 0; i < 1000 && context.Dialogs.Current == null && !running.IsCompleted; i++) await Task.Delay(10);
    }
    public sealed class SchemaHarness : DatabaseSchemaView
    {
        [Parameter] public WorkspaceController HostWorkspace { get; set; } = default!;
        [Parameter] public Action<SchemaHarness>? Capture { get; set; }
        protected override void OnInitialized() { Workspace = HostWorkspace; Capture?.Invoke(this); }
        public void Render() => StateHasChanged();
    }
    public sealed class DesignerHarness : DataPieMaui.Components.Shared.SqlDesigner
    {
        [Parameter] public Action<DesignerHarness>? Capture { get; set; }
        protected override void OnInitialized() => Capture?.Invoke(this);
        public void Render() => StateHasChanged();
    }
    private sealed class FakeDesktop : IDesktopServices
    {
        public int ResultWindows { get; private set; }
        public DataPieCore.TableEditorSession? TableEditor { get; private set; }
        public Task ShowTableEditorAsync(DataPieCore.TableEditorSession session, string connectionLabel) { TableEditor = session; return Task.CompletedTask; }
        public Func<Task<string?>> Save { get; set; } = () => Task.FromResult<string?>(null);
        public Func<Task<string?>> NewSave { get; set; } = () => Task.FromResult<string?>(null);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => NewSave();
        public string? Folder { get; set; }
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveAsync(string name, string extension) => Save();
        public Task<string?> FolderAsync() => Task.FromResult(Folder);
        public Task ShowTablePreviewAsync(QueryResultSession session) { ResultWindows++; return Task.CompletedTask; }
    }
    private sealed class NoopJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken token, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }
    private sealed class BoundaryLogger : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.FromException(exception);
    }
}
