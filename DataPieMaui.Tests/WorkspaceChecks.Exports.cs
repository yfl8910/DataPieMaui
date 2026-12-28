using DataPieMaui.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Batch export and confirmations.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckExportsAsync()
    {
        await test("Import opens table editor and export previews preserve page inputs and selection", async () =>
        {
            string sql = workspace.Context.Form.Sql;
            workspace.Navigate("Import");
            workspace.Context.Form.ImportTable = "Items";
            var previousResult = workspace.Context.Results.Current;
            await importPage.EditImportTableAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(desktop.TableEditor?.TableName == "Items" && desktop.TableEditor.Data.Rows.Count == 2, "Wrong import target editor");
            Check(ReferenceEquals(workspace.Context.Results.Current, previousResult), "Import edit replaced query preview");
            desktop.TableEditor!.Data.Dispose();
            Check(workspace.Context.Section == "Import" && workspace.Context.Form.Sql == sql, "Edit changed navigation or SQL editor");
            var captureWorkbench = workspace.Context.Results.LoadFullAsync();
            workspace.Context.Dialogs.Complete(true);
            await captureWorkbench.WaitAsync(TimeSpan.FromSeconds(10));
            var workbenchArchive = workspace.Context.Results.Current!;
            Check(workbenchArchive.HasArchive, "Workbench did not save its full result");
            workspace.Navigate("Export");
            var view = workspace.Context.Exports.Single(x => x.Name == "ItemNames"); view.Selected = true;
            await exportPage.PreviewItemAsync(view).WaitAsync(TimeSpan.FromSeconds(10));
            Check(workspace.Context.ObjectResults.Current?.Source == "View · ItemNames" && workspace.Context.ObjectResults.Current.ColumnCount == 1 && workspace.Context.ObjectResults.Current.GetColumnName(0) == "Name", "Wrong view preview");
            Check(view.Selected && workspace.Context.Form.Sql == sql && workspace.Context.Form.ImportTable == "Items" && workspace.Context.Section == "Export", "Preview changed user choices");
            view.Selected = false;
            await exportPage.PreviewItemAsync(workspace.Context.Exports.Single(x => x.Name == "ManyRows")).WaitAsync(TimeSpan.FromSeconds(10));
            var limited = workspace.Context.ObjectResults.Current!;
            Check(limited is { Truncated: true, RowCount: 100, HasArchive: false, LoadFullResult: not null },
                "Object preview should defer capturing the complete result");
            var load = limited.LoadFullResult!(limited);
            Check(workspace.Context.Dialogs.Current?.Sql == "SELECT * FROM `ManyRows`", "Full result did not use the active object's SQL");
            workspace.Context.Dialogs.Complete(true);
            await load.WaitAsync(TimeSpan.FromSeconds(10));
            var complete = workspace.Context.ObjectResults.Current!;
            Check(complete is { HasArchive: true, TotalRows: 1001, LoadFullResult: null }, "Complete object result was not captured");
            Check(complete.Timing is { } timing && timing.Total >= timing.FirstPreview
                && timing.Total >= timing.ReadAndSave && timing.ReadAndSave > TimeSpan.Zero, "Complete result lost its stage timings");
            var match = complete.SearchFull(get => Convert.ToInt64(get("0")) == 1001);
            Check(match.RowCount == 1 && Convert.ToInt64(match.GetValue(0, 0)) == 1001, "Complete result search missed a row outside the preview");
            string fullCsv = Path.Combine(root, "full-object-preview.csv");
            complete.Export(fullCsv, csv: true);
            Check(File.ReadLines(fullCsv).Count() == 1002, "Complete result export lost rows");
            Check(ReferenceEquals(workbenchArchive, workspace.Context.Results.Current), "Object preview replaced the workbench result");
            workbenchArchive.Export(Path.Combine(root, "independent-workbench-preview.csv"), csv: true);
            queryPage.ClearSql();
            Check(workspace.Context.Results.Current == null && ReferenceEquals(complete, workspace.Context.ObjectResults.Current),
                "Clearing the workbench affected the object result");
            workspace.Context.Form.Sql = sql;
            await queryPage.PreviewTextAsync(null);
            await limited.LoadFullResult(limited).WaitAsync(TimeSpan.FromSeconds(10));
            Check(ReferenceEquals(complete, workspace.Context.ObjectResults.Current), "A stale preview replaced the current result");
            var pending = exportPage.PreviewItemAsync(new("not in schema", "Table"));
            Check(workspace.Context.Dialogs.Current?.Title == "Query data failed", "Unknown object was not rejected");
            workspace.Context.Dialogs.Complete(true); await pending;
            workspace.Navigate("Query");
        });
        await test("Export tabs retain selections and select only the active category", () =>
        {
            exportPage.ChangeTab("Table"); exportPage.SelectAll(true);
            Check(workspace.Context.Exports.Where(x => x.Kind == "Table").All(x => x.Selected), "Tables not selected");
            Check(workspace.Context.Exports.Where(x => x.Kind == "View").All(x => !x.Selected), "Hidden views selected");
            exportPage.ChangeTab("View"); exportPage.SelectAll(true); exportPage.SelectAll(false);
            Check(workspace.Context.Exports.Where(x => x.Kind == "Table").All(x => x.Selected), "View clear changed table selection");
            workspace.Navigate("Query"); workspace.Navigate("Export");
            Check(workspace.Context.Form.ExportTab == "View", "Export tab lost during navigation");
            exportPage.ChangeTab("Table"); exportPage.SelectAll(false); workspace.Navigate("Query");
            return Task.CompletedTask;
        });
        await test("Batch export includes hidden selections in both Excel formats and CSV", async () =>
        {
            string output = Path.Combine(root, "batch-standard.xlsx");
            var selected = workspace.Context.Exports.Where(x => x.Kind == "Table" && x.Name == "Items" || x.Kind == "View" && x.Name == "ItemNames").ToArray();
            Check(selected.Length == 2, "Test table and view not found");
            foreach (var item in workspace.Context.Exports) item.Selected = selected.Contains(item);
            desktop.Save = () => Task.FromResult<string?>(output);
            try
            {
                exportPage.ChangeTab("View");
                workspace.Context.Form.ExportSearch = "no matching objects";
                await exportPage.ExportBatchAsync("standard");
                Check(File.Exists(output) && workspace.Context.State.Status.Contains(output), "Standard export did not complete");
                using var zip = System.IO.Compression.ZipFile.OpenRead(output);
                using var book = zip.GetEntry("xl/workbook.xml")!.Open();
                System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                var names = System.Xml.Linq.XDocument.Load(book).Descendants(ns + "sheet").Select(s => (string)s.Attribute("name")!).ToArray();
                Check(names.OrderBy(n => n).SequenceEqual(new[] { "ItemNames", "Items" }), "Standard export lost selected table or view");
                foreach (string name in new[] { "sheet1", "sheet2" })
                {
                    using var stream = zip.GetEntry("xl/worksheets/" + name + ".xml")!.Open();
                    var xml = System.Xml.Linq.XDocument.Load(stream);
                    Check(xml.Descendants(ns + "row").Count() == 3 && !xml.Descendants(ns + "autoFilter").Any(), "Batch data or plain mode incorrect");
                }

                string formattedOutput = Path.Combine(root, "batch-formatted.xlsx");
                desktop.Save = () => Task.FromResult<string?>(formattedOutput);
                await exportPage.ExportBatchAsync("formatted");
                using (var formattedZip = System.IO.Compression.ZipFile.OpenRead(formattedOutput))
                foreach (string name in new[] { "sheet1", "sheet2" })
                {
                    using var stream = formattedZip.GetEntry("xl/worksheets/" + name + ".xml")!.Open();
                    var xml = System.Xml.Linq.XDocument.Load(stream);
                    Check(xml.Descendants(ns + "row").Count() == 3 && xml.Descendants(ns + "autoFilter").Any(), "Formatted batch export lost rows or formatting");
                }

                string miniOutput = Path.Combine(root, "batch-mini.xlsx");
                desktop.Save = () => Task.FromResult<string?>(miniOutput);
                await exportPage.ExportBatchAsync("mini");
                Check(DataPieCore.ExcelTableSql.Sheets(miniOutput).OrderBy(n => n).SequenceEqual(new[] { "ItemNames", "Items" }),
                    "MiniExcel export lost a selection outside the search results");

                string csvFolder = Path.Combine(root, "batch-search-csv");
                Directory.CreateDirectory(csvFolder);
                desktop.Folder = csvFolder;
                await exportPage.ExportBatchAsync("csv");
                Check(Directory.GetFiles(csvFolder).Select(Path.GetFileName).OrderBy(n => n).SequenceEqual(new[] { "ItemNames.csv", "Items.csv" }),
                    "CSV export lost a selection outside the search results");
            }
            finally
            {
                workspace.Context.Form.ExportSearch = "";
                exportPage.ChangeTab("Table");
                desktop.Save = () => Task.FromResult<string?>(null);
                desktop.Folder = null;
                foreach (var item in workspace.Context.Exports) item.Selected = false;
            }
        });
        await test("Batch export search preserves selections outside the matches", async () =>
        {
            var form = workspace.Context.Form;
            var items = workspace.Context.Exports.Single(x => x.Name == "Items");
            var names = workspace.Context.Exports.Single(x => x.Name == "ItemNames");
            var many = workspace.Context.Exports.Single(x => x.Name == "ManyRows");
            await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new ComponentEventRenderer(services, services.GetRequiredService<ILoggerFactory>());
            try
            {
                await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var page = new ExportPage { Workspace = workspace };
                    int id = await renderer.Mount(page, []);
                    await renderer.Fire(id, "aria-label", "Search tables", "oninput", new ChangeEventArgs { Value = " iTeM " });
                    Check(form.ExportSearch == " iTeM ", "Typing did not update the keyword");
                    page.SelectAll(true);
                    Check(items.Selected && !names.Selected, "Selecting table matches crossed categories");
                    many.Selected = true;
                    page.ChangeTab("View");
                    Check(form.ExportSearch == " iTeM ", "Changing tabs cleared the keyword");
                    page.SelectAll(true);
                    Check(names.Selected, "The keyword was not applied in the views tab");
                    page.SelectAll(false);
                    Check(items.Selected && many.Selected && !names.Selected, "Clearing matches removed a hidden selection");
                });
            }
            finally
            {
                form.ExportSearch = "";
                exportPage.ChangeTab("Table");
                foreach (var item in workspace.Context.Exports) item.Selected = false;
            }
        });
        await test("Confirmation prevents execution and concurrent operations; cancel is safe", async () =>
        {
            workspace.Context.Form.Sql = "INSERT INTO Items VALUES(3, 'third')";
            var running = queryPage.ExecuteTextAsync(null);
            Check(workspace.Context.Dialogs.Current?.CanCancel == true && workspace.Context.State.Busy, "Missing confirmation or busy guard");
            Check(Count(connection) == 2, "SQL ran before confirmation");
            int calls = desktop.ResultWindows;
            await queryPage.PreviewTextAsync(null);
            await importPage.ImportFileAsync();
            await exportPage.ExportBatchAsync("csv");
            Check(workspace.Context.Dialogs.Current?.Title == "Run SQL", "Page actions do not share the confirmation/operation guard");
            workspace.Navigate("Export");
            Check(desktop.ResultWindows == calls && workspace.Context.Section == "Query", "Concurrent action bypassed guard");
            workspace.Context.Dialogs.Complete(false);
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 2 && !workspace.Context.State.Busy && workspace.Context.State.Status == "Run SQL canceled.", "Cancel reported completion or changed data");
            running = queryPage.ExecuteTextAsync(null);
            workspace.Context.Dialogs.Complete(true);
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Count(connection) == 3 && workspace.Context.State.Status.Contains("1 row affected"), "Confirmed SQL did not run");
        });
        await test("Save picker cancellation, CSV overwrite confirmation and export", async () =>
        {
            workspace.Context.Form.Sql = "SELECT * FROM Items";
            await queryPage.PreviewTextAsync(null);
            var full = workspace.Context.Results.LoadFullAsync(); workspace.Context.Dialogs.Complete(true); await full;
            Task Export() => workspace.Context.Preview.ExportAsync(workspace.Context.Results, workspace.Context.Results.Current!, csv: true);
            desktop.Save = () => Task.FromResult<string?>(null);
            await Export();
            Check(workspace.Context.State.Status == "Export preview canceled.", "Picker cancellation reported success");
            var export = Path.Combine(root, "workspace-export.csv");
            desktop.Save = () => Task.FromResult<string?>(export);
            await Export().WaitAsync(TimeSpan.FromSeconds(10));
            Check(File.ReadAllText(export).Contains("third"), "Query export incomplete");
            Check(workspace.Context.State.Status.StartsWith("Export data completed in ")
                && workspace.Context.State.ChineseStatus!.Contains("耗时")
                && workspace.Context.State.StatusFiles.SequenceEqual([Path.GetFullPath(export)]), "Query export status missing elapsed time or file path");
            var folder = Path.Combine(root, "workspace-exports"); Directory.CreateDirectory(folder);
            var existing = Path.Combine(folder, "Items.csv"); File.WriteAllText(existing, "keep me");
            desktop.Folder = folder; exportPage.SelectAll(false);
            workspace.Context.Exports.Single(x => x.Name == "Items").Selected = true;
            var running = exportPage.ExportBatchAsync("csv");
            for (int i = 0; i < 200 && workspace.Context.Dialogs.Current == null && !running.IsCompleted; i++) await Task.Delay(10);
            Check(workspace.Context.Dialogs.Current?.Title == "Replace CSV files", "Missing overwrite confirmation");
            workspace.Context.Dialogs.Complete(false); await running;
            Check(File.ReadAllText(existing) == "keep me", "Cancel overwrote the file");
            running = exportPage.ExportBatchAsync("csv");
            for (int i = 0; i < 200 && workspace.Context.Dialogs.Current == null && !running.IsCompleted; i++) await Task.Delay(10);
            Check(workspace.Context.Dialogs.Current?.Title == "Replace CSV files" && !workspace.Context.Operations.CanCancel, "Confirmation still had an active export phase");
            workspace.Context.Dialogs.Complete(true); await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(File.ReadAllText(existing).Contains("third"), "Batch CSV export failed");
            Check(workspace.Context.State.Status.Contains("Batch export completed in")
                && workspace.Context.State.ChineseStatus!.Contains("准备耗时") && workspace.Context.State.ChineseStatus.Contains("写入耗时")
                && workspace.Context.State.Status.Contains(Path.GetFullPath(existing)), "Batch export status missing completion or file path");
        });
    }
}
