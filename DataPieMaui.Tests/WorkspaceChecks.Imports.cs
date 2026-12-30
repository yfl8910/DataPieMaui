using System.Data.SQLite;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Choosing the target table and importing files.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckImportTargetsAsync()
    {
        await test("Import target search distinguishes SQL Server schemas and commits only a clicked result", async () =>
        {
            const string original = "[dbo].[订单]";
            const string target = "[sales].[订单]";
            string selected = original;
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var picker = new DataPieMaui.Components.Shared.ImportTargetPicker();
                int id = await renderer.Mount(picker, new()
                {
                    ["Tables"] = new DBUtil.TableStruct[]
                    {
                        new() { TableSchemaName = "dbo", Name = "订单" },
                        new() { TableSchemaName = "sales", Name = "订单" }
                    },
                    ["Provider"] = "SQLSERVER",
                    ["SelectedKey"] = original,
                    ["SelectedKeyChanged"] = EventCallback.Factory.Create<string>(new object(), key => selected = key)
                });
                await renderer.Fire(id, "aria-label", "Search tables", "oninput", new ChangeEventArgs { Value = " missing " });
                Check(selected == original, "Typing an unmatched search changed the target");
                await renderer.Fire(id, "aria-label", "Clear table search", "onclick", new MouseEventArgs());
                Check(selected == original, "Clearing the search changed the target");
                await renderer.Fire(id, "aria-label", "Search tables", "oninput", new ChangeEventArgs { Value = " SALES.订单 " });
                Check(selected == original, "Filtering to one match changed the target");
                await renderer.Fire(id, "data-import-target", target, "onclick", new MouseEventArgs());
                Check(selected == target, "Choosing the matching row did not commit its qualified table key");
            });
        });
    }

    private static async Task CheckImportsAsync()
    {
        await test("Field check compares every file with the table and shows why one cannot be read", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "review-import")).FullName;
            File.WriteAllText(Path.Combine(folder, "a.csv"), "Id, Name ,Extra\n1,x,y\n");
            File.WriteAllText(Path.Combine(folder, "b.xlsx"), "not a workbook");
            string other = Path.Combine(folder, "c.db"); SQLiteConnection.CreateFile(other);
            using (var db = new SQLiteConnection("Data Source=" + other + ";Pooling=False"))
            {
                db.Open(); using var create = new SQLiteCommand("CREATE TABLE Items(Id INTEGER, Other TEXT)", db); create.ExecuteNonQuery();
            }
            var table = new DBUtil.TableStruct { Name = "Items", Columns = [new() { Name = "Id" }, new() { Name = "Name" }] };
            string Review(string source, bool batch) => DataPieMaui.Services.Shared.ImportReview.Describe(source, batch, table, "SQLITE", default, (_, chinese) => chinese, default);
            string all = Review(folder, true);
            Check(all.StartsWith("目标：Items · 2 个文件") && all.Contains("a.csv\n匹配字段名：Id, Name\n未匹配的源字段：Extra") && all.Contains("b.xlsx · "), "Field check is wrong: " + all);
            Check(Review(other, false).EndsWith("c.db\n匹配字段名：Id\n未匹配的源字段：Other"), "The field check of a SQLite file is wrong: " + Review(other, false));
            Check(Review(Path.Combine(folder, "missing.db"), false).Contains("missing.db · 请选择已有的 SQLite 文件。"), "A missing file was not explained");
            return Task.CompletedTask;
        });
        await test("Workspace file and folder import use the selected target", async () =>
        {
            workspace.Context.Form.ImportPath = Path.Combine(root, "workspace-export.csv");
            await importPage.ImportFileAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 3, "Single-file import failed");
            workspace.Context.Form.ImportFolder = Path.Combine(root, "workspace-exports");
            await importPage.ImportDirectoryAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 6 && workspace.Context.State.Status.StartsWith("Batch import completed"), "Batch import or completion status failed");

            string retryFolder = Directory.CreateDirectory(Path.Combine(root, "retry-import")).FullName;
            File.WriteAllText(Path.Combine(retryFolder, "a.csv"), "Id,Name\n10,first\n");
            File.WriteAllText(Path.Combine(retryFolder, "b.csv"), "InvalidColumn\nbroken\n");
            File.WriteAllText(Path.Combine(retryFolder, "c.csv"), "Id,Name\n12,last\n");
            workspace.Context.Form.ImportFolder = retryFolder;
            workspace.Context.Form.ImportOptions.SampleCsv = true;
            var failed = importPage.ImportDirectoryAsync();
            for (int i = 0; i < 200 && workspace.Context.Dialogs.Current == null && !failed.IsCompleted; i++) await Task.Delay(10);
            var report = workspace.Context.Dialogs.Current?.Message;
            workspace.Context.Dialogs.Complete(false);
            await failed.WaitAsync(TimeSpan.FromSeconds(10));
            Check(report?.Contains("Imported: a.csv\nFailed: b.csv\nPending: c.csv") == true && Count(connection) == 7,
                "Batch failure did not report which files had committed");
            File.WriteAllText(Path.Combine(retryFolder, "b.csv"), "Id,Name,Extra\n11,fixed,skip\n");
            using var objects = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            await objects.SelectAsync(new DBUtil.DefinitionObject("Table", "main", "Items"));
            var resumed = objects.ImportSelectedTableAsync();
            var options = (DataPieMaui.Services.Shared.TableImportOptions)workspace.Context.Dialogs.Current!.Form!;
            options.Batch = true;
            options.Folder = retryFolder + Path.DirectorySeparatorChar;
            workspace.Context.Dialogs.Complete(true);
            for (int i = 0; i < 200 && workspace.Context.Dialogs.Current == null && !resumed.IsCompleted; i++) await Task.Delay(10);
            Check(workspace.Context.Dialogs.Current?.Title == "Columns not in the table" && Count(connection) == 7,
                "Object browser retry did not ask before skipping an unmatched column");
            workspace.Context.Dialogs.Complete(true);
            await resumed.WaitAsync(TimeSpan.FromSeconds(10));
            workspace.Context.Form.ImportOptions.SampleCsv = false;
            Check(Count(connection) == 9 && objects.Preview?.RowCount == 9 && workspace.Context.State.ChineseStatus!.Contains("本次耗时")
                && workspace.Context.State.ChineseStatus.Contains("累计耗时") && !workspace.Context.TableActions.HasPendingBatch(retryFolder, "Items"),
                "Object browser retry did not reuse the import page batch, refresh its preview or report both durations");
        });
        await test("Low-memory XLSX import preserves text IDs alongside CSV files in a batch", async () =>
        {
            var options = workspace.Context.Form.ImportOptions;
            Check(options.LowMemoryXlsx && !options.ReadOptions.UseMiniExcel, "Low-memory XLSX import must be enabled by default");
            string folder = Directory.CreateDirectory(Path.Combine(root, "mixed-import")).FullName;
            File.WriteAllText(Path.Combine(folder, "a.csv"), "Id,Name\n21,CSV\n");
            MiniExcelLibs.MiniExcel.SaveAs(Path.Combine(folder, "b.xlsx"), new[] { new { Id = 22, Name = "00123" } });
            workspace.Context.Form.ImportFolder = folder;
            await importPage.ImportDirectoryAsync().WaitAsync(TimeSpan.FromSeconds(10));
            using var db = new SQLiteConnection(connection);
            db.Open();
            using var check = new SQLiteCommand("SELECT COUNT(*) FROM Items WHERE (Id=21 AND Name='CSV') OR (Id=22 AND Name='00123')", db);
            Check(Convert.ToInt64(check.ExecuteScalar()) == 2, "Mixed import changed text or skipped a file");
        });
    }
}
