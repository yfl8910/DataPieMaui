using DataPieMaui.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

/// <summary>The HTML of every page.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckPagesAsync()
    {
        await test("Blazor pages render, encode input and show accessible confirmations", async () =>
        {
            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<IJSRuntime, NoopJs>();
            services.AddSingleton<IErrorBoundaryLogger, BoundaryLogger>();
            await using var provider = services.BuildServiceProvider();
            workspace.Context.Form.Sql = "SELECT '<script>alert(1)</script>'";
            var pages = new[]
            {
                ("Connections", "Connect to SQL Server", "Windows 身份验证"), ("Connections", "connection-row", "新建连接"), ("Query", "SQL editor", "SQL 编辑器"),
                ("TableDesign", "Excel worksheet", "忽略空单元格"),
                ("DatabaseSchema", "Database objects", "按名称或架构搜索对象"), ("Import", "Source folder", "源文件夹"),
                ("Export", "Search views", "搜索视图"), ("Procedures", "Run selected procedures", "运行选中的存储过程"),
                ("Migration", "Choose destination and convert", "转换可以随时取消"),
                ("Migration", "Choose destination and generate script", "转换以当前 SQLite .txt 文件内容为准"),
                ("About", "Blazor Hybrid", "在同一个桌面工作台中")
            };
            // Render the conversion page without connecting to an external SQL Server.
            workspace.Context.State.DatabaseType = "SQLSERVER";
            foreach (var (section, expected, expectedChinese) in pages)
            {
                workspace.Navigate(section);
                if (section == "Export") exportPage.ChangeTab("View");
                if (section == "Import") workspace.Context.Form.ImportOptions.Batch = true;
                if (section == "Migration") workspace.Context.State.DatabaseType = expected == "Choose destination and generate script" ? "SQLITE" : "SQLSERVER";
                if (section == "Connections") workspace.Context.Form.ConnectionTab = expected == "connection-row" ? "Saved" : "SqlServer";
                await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
                string html = await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await renderer.RenderComponentAsync<Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Controller"] = workspace }));
                    return component.ToHtmlString();
                });
                Check(html.Contains(expected), "Missing content for " + section);
                if (section == "Migration")
                {
                    string otherAction = expected == "Choose destination and generate script" ? "Choose destination and convert" : "Choose destination and generate script";
                    Check(!html.Contains(otherAction) && !html.Contains("Database migration direction"), "Migration shows an irrelevant direction or direction tabs");
                    Check(html.Contains("<h2>SQL Server object script</h2>") == (expected == "Choose destination and convert"), "SQL Server object script action shown for wrong provider");
                }
                if (section == "Import") Check(!html.Contains("Drop table"), "Deletion remains on import page" );
                if (section == "TableDesign") Check(html.Contains("Generate SQL") && !html.Contains("Drop table"), "Create page is missing its form or still offers deletion");
                if (section == "Import") Check(html.Contains(">Query&amp;Edit</button>") && !html.Contains("Query data"), "Import edit button missing or old preview button retained");
                if (section == "Query")
                {
                    Check(!html.Contains(">Query&amp;Edit</button>") && !html.Contains("Run and export"), "SQL workbench retained removed menu actions");
                    Check(html.Contains("Clear editor") && html.Contains("Execute SQL"), "SQL workbench menu lost its core actions");
                    Check(!html.Contains("Show fields") && !html.Contains("Insert name") && !html.Contains("sql-object-fields"),
                        "SQL object list retained field expansion or insertion controls");
                }
                if (section == "Export") Check(html.Contains("Query data"), "Object query button missing in " + section);
                if (section == "DatabaseSchema") Check(html.IndexOf("More database actions") is > 0 and var menu && html.IndexOf("data-backup-database") > menu && html.IndexOf("data-restore-backup") > html.IndexOf("data-backup-database"), "Backup is not in the database menu");
                if (section == "Procedures") Check(!html.Contains("object-preview"), "Procedures incorrectly offer table preview");
                if (section == "Export") Check(html.Contains("View definition") && !html.Contains("SQL definition"), "Definition action missing or SQL eagerly shown");
                Check(!html.Contains("<script>alert(1)</script>"), "SQL rendered as markup");
                Check(!html.Contains("workspace-body\" inert"), "Idle workspace is inert");
                string chinese = await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await renderer.RenderComponentAsync<Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        ["Controller"] = workspace, ["InitialLanguage"] = "zh-CN"
                    }));
                    return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
                });
                Check(chinese.Contains("lang=\"zh-CN\"") && chinese.Contains("界面语言")
                    && chinese.Contains(expectedChinese), "Missing Chinese content for " + section);
                Check(workspace.Context.Form.Sql == "SELECT '<script>alert(1)</script>'", "Localization changed the SQL draft");
                if (renderUi) SaveHtml(section, html);
            }
            await using (var definitionRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string definitionHtml = await definitionRenderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await definitionRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.SqlDefinitionView>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Sql"] = "SELECT '<script>alert(1)</script>'" }));
                    return component.ToHtmlString();
                });
                Check(!definitionHtml.Contains("<script>") && definitionHtml.Contains("&lt;script&gt;") && definitionHtml.Contains("Copy SQL"), "Definition is not encoded or copy action missing");
            }
            var editSession = new DataPieMaui.Services.Shared.DefinitionEditorSession(
                new DBUtil.DefinitionObject("View", "dbo", "Example", 1),
                new DBUtil.ObjectDefinition("CREATE VIEW dbo.Example AS SELECT 1 AS Id") { CanEdit = true },
                "Test server / database", (_, _) => throw new Exception("Rendering must not save"));
            editSession.BeginEdit(); editSession.Draft = "CREATE VIEW dbo.Example AS SELECT '<script>bad</script>' AS Id";
            var editDialog = workspace.Context.Dialogs.ShowDefinitionAsync("dbo.Example", editSession.Original.Sql, "", editSession);
            Check(!workspace.CanClose, "Native window close ignored dirty draft");
            workspace.NotifyCloseBlocked(); Check(editSession.DiscardAction == "close", "Window close did not prompt");
            editSession.KeepEditing(); editSession.Review();
            await using (var editorRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string editorHtml = await editorRenderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await editorRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.WorkspaceDialogView>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Dialogs"] = workspace.Context.Dialogs }));
                    return component.ToHtmlString();
                });
                Check(editorHtml.Contains("Confirm save") && editorHtml.Contains("Test server / database") && editorHtml.Contains("definition-diff"), "Save review missing target or diff");
                Check(!editorHtml.Contains("<script>bad</script>"), "Draft SQL rendered as markup");
                if (renderUi) SaveHtml("DefinitionEdit", editorHtml);
            }
            workspace.Context.Dialogs.Complete(false); await editDialog;
            var newProcedure = new DataPieMaui.Services.Shared.NewDefinitionForm("Procedure", "SQLSERVER", "Test server / database", ["dbo", "sales"], "dbo", "AS\nBEGIN\n    SELECT 1;\nEND", (_, _) => throw new Exception("Rendering must not create"));
            var newDialog = workspace.Context.Dialogs.ShowAsync(newProcedure);
            Check(workspace.CanClose, "An empty form blocked closing"); newProcedure.Name = "<b>Run"; Check(!workspace.CanClose, "Closing would lose a new procedure");
            workspace.NotifyCloseBlocked(); Check(newProcedure.ConfirmDiscard, "Window close did not prompt"); newProcedure.ConfirmDiscard = false;
            await using (var newRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string html = await newRenderer.Dispatcher.InvokeAsync(async () => (await newRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.WorkspaceDialogView>(
                    ParameterView.FromDictionary(new Dictionary<string, object?> { ["Dialogs"] = workspace.Context.Dialogs }))).ToHtmlString());
                Check(html.Contains("CREATE PROCEDURE [dbo].[&lt;b&gt;Run]") && html.Contains("data-new-schema") && html.Contains("data-review"), "The form is incomplete: " + html);
                if (renderUi) SaveHtml("NewDefinition", html);
            }
            workspace.Context.Dialogs.Complete(false); await newDialog;
            var scriptDialog = workspace.Context.Dialogs.ShowAsync(new DataPieMaui.Services.Shared.NewDefinitionForm("Procedure", "SQLITE", "shop.db", [], "", "    @Id INTEGER,\n    @Price DECIMAL = 1.5\nAS\nDECLARE @Now DATETIME = GETDATE();\n\nUPDATE Products SET Price = @Price, Changed = @Now\nWHERE Id = @Id;", (_, _) => throw new Exception("Rendering must not create"), name: "Set price"));
            await using (var scriptRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string html = await scriptRenderer.Dispatcher.InvokeAsync(async () => (await scriptRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.WorkspaceDialogView>(
                    ParameterView.FromDictionary(new Dictionary<string, object?> { ["Dialogs"] = workspace.Context.Dialogs }))).ToHtmlString());
                Check(html.Contains("data-script-help") && !html.Contains("data-new-schema"), "The form of a SQLite procedure is incomplete: " + html);
                if (renderUi) SaveHtml("NewScript", html);
            }
            workspace.Context.Dialogs.Complete(false); await scriptDialog;
            var copyDialog = workspace.Context.Dialogs.ShowAsync(new DataPieMaui.Services.Shared.NewDefinitionForm("Procedure", "SQLSERVER", "Test server / database", ["dbo", "sales"], "dbo", "AS EXEC dbo.Run", (_, _) => throw new Exception("Rendering must not create"), new("Procedure", "dbo", "Run"), "Run_copy", new("AS EXEC dbo.Run")));
            Check(workspace.CanClose, "An unchanged copy blocked closing");
            await using (var copyRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string html = await copyRenderer.Dispatcher.InvokeAsync(async () => (await copyRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.WorkspaceDialogView>(
                    ParameterView.FromDictionary(new Dictionary<string, object?> { ["Dialogs"] = workspace.Context.Dialogs }))).ToHtmlString());
                Check(html.Contains("Copied from:") && html.Contains("data-uses-original") && html.Contains("Run_copy"), "The copy form is incomplete: " + html);
                if (renderUi) SaveHtml("CopyDefinition", html);
            }
            workspace.Context.Dialogs.Complete(false); await copyDialog;
            var procedureCompletion = new TaskCompletionSource<DBUtil.ProcedureExecutionResult>();
            var procedureSession = new DataPieMaui.Services.Shared.ProcedureExecutionSession("server / db", new("Procedure", "dbo", "Run"),
                [new("@Text", System.Data.SqlDbType.NVarChar, 100, 0, 0, System.Data.ParameterDirection.Input)], (_, _) => procedureCompletion.Task);
            procedureSession.Inputs[0].Text = "<script>bad</script>";
            procedureSession.Review();
            var procedureDialog = workspace.Context.Dialogs.ShowAsync(procedureSession);
            await using (var procedureRenderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string html = await procedureRenderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await procedureRenderer.RenderComponentAsync<DataPieMaui.Components.Shared.WorkspaceDialogView>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Dialogs"] = workspace.Context.Dialogs }));
                    return component.ToHtmlString();
                });
                Check(html.Contains("Confirm run") && html.Contains("server / db") && !html.Contains("<script>bad</script>"), "Procedure confirmation target or encoding failed");
            }
            var runningProcedure = procedureSession.ConfirmAsync();
            Check(!workspace.CanClose, "Native window allowed closing during procedure execution");
            procedureCompletion.SetResult(new(-1, 0, new Dictionary<string, object>())); await runningProcedure;
            Check(workspace.CanClose, "Native close remained blocked after execution");
            workspace.Context.Dialogs.Complete(true); await procedureDialog;
            workspace.Context.State.DatabaseType = "SQLITE";
            workspace.Navigate("Query");
            // Initialization has already completed, so a static render can display a pending dialog.
            var dialogTask = workspace.Context.Dialogs.ConfirmAsync("Confirm test", "<script>not markup</script>", "Run");
            await using (var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>()))
            {
                string html = await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var component = await renderer.RenderComponentAsync<Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Controller"] = workspace }));
                    return component.ToHtmlString();
                });
                Check(html.Contains("<dialog") && html.Contains("aria-labelledby=\"dialog-title\"") && html.Contains(" inert"), "Modal accessibility contract missing");
                Check(!html.Contains("<script>not markup</script>"), "Dialog message rendered as markup");
                if (renderUi) SaveHtml("Dialog", html);
            }
            workspace.Context.Dialogs.Complete(false); Check(!await dialogTask, "Dialog cancellation failed");
        });
        await test("The window returns to its last place and stays inside the screen", () =>
        {
            var place = new DataPieMaui.Services.Shared.WindowPlacement(-1500, 80, 1200, 800, true);
            Check(DataPieMaui.Services.Shared.WindowPlacement.Parse(place.ToString()) == place, "The place was not read back");
            foreach (var damaged in new[] { null, "", "1,2,3", "1,2,0,5,0", "a,b,c,d,e", "1,2,3,4,99999999999" })
                Check(DataPieMaui.Services.Shared.WindowPlacement.Parse(damaged) == null, "A damaged place was used: " + damaged);
            Check(place.Fit(-1920, 0, 1920, 1040) == place, "A place that fits was changed");
            // The second screen is gone, or the screen became smaller.
            Check(place.Fit(0, 40, 1000, 700) == new DataPieMaui.Services.Shared.WindowPlacement(0, 40, 1000, 700, true), "The window left the screen");
            Check(new DataPieMaui.Services.Shared.WindowPlacement(1800, 900, 300, 200).Fit(0, 0, 1920, 1040, 960, 650) == new DataPieMaui.Services.Shared.WindowPlacement(960, 390, 960, 650), "The window became too small or left the screen");
            return Task.CompletedTask;
        });
    }
}
