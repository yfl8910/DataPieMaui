using System.Data.SQLite;
using DataPieMaui.Components.Pages;

/// <summary>SQL that creates tables from Excel worksheets.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckExcelTablesAsync()
    {
        await test("Excel worksheet SQL supports sheet names, types and reviewed table creation", async () =>
        {
            var excel = Path.Combine(root, "structure.xlsx");
            var rows = new[] { new Dictionary<string, object> { ["Code"] = "00123", ["Quantity"] = 4, ["Rate"] = 1.5, ["Odd]Name"] = "value" } };
            MiniExcelLibs.MiniExcel.SaveAs(excel, rows, sheetName: "Orders");
            Check(DataPieCore.ExcelTableSql.Sheets(excel).SequenceEqual(new[] { "Orders" }), "Worksheet names missing");
            var sqlServer = DataPieCore.ExcelTableSql.Generate(excel, "Orders", "SQLSERVER");
            Check(sqlServer.Contains("CREATE TABLE [Orders]") && sqlServer.Contains("[Code] NVARCHAR(255)") && sqlServer.Contains("[Quantity] INT") && sqlServer.Contains("[Rate] FLOAT") && sqlServer.Contains("[Odd]]Name]"), "Incorrect types or quoting");
            workspace.Context.Form.CreateTablePath = excel;
            workspace.Context.Form.CreateTableSheet = "Orders";
            var page = new TableDesignPage { Workspace = workspace };
            await page.GenerateAsync();
            Check(workspace.Context.Form.CreateTableSql.Contains("CREATE TABLE \"Orders\""), "Sheet name not used as table name");
            workspace.Context.Form.CreateTableSql = workspace.Context.Form.CreateTableSql.Replace("\"Orders\"", "\"ReviewedOrders\"");
            string draft = workspace.Context.Form.CreateTableSql;
            workspace.Context.Form.CreateTableSheet = "AnotherSheet";
            var stale = page.CreateAsync();
            Check(workspace.Context.Dialogs.Current is { Title: "Use previous SQL draft" } staleDialog && staleDialog.Sql == draft,
                "Changing the worksheet did not identify the old SQL draft");
            workspace.Context.Dialogs.Complete(false);
            await stale;
            Check(workspace.Context.Form.CreateTableSql == draft && !workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "ReviewedOrders"),
                "Canceling the stale draft action lost the edit or executed it");
            workspace.Context.Form.CreateTableSheet = "Orders";
            var pending = page.CreateAsync();
            Check(workspace.Context.Dialogs.Current?.Title == "Create table" && !workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "ReviewedOrders"), "Creation did not await confirmation");
            workspace.Context.Dialogs.Complete(false); await pending;
            Check(!workspace.Context.Database.Schema!.Tables.Any(t => t.Name == "ReviewedOrders"), "Cancellation created table");
            pending = page.CreateAsync(); workspace.Context.Dialogs.Complete(true); await pending.WaitAsync(TimeSpan.FromSeconds(10));
            var context = workspace.Context;
            var created = context.Database.Schema!.Tables.Single(t => t.Name == "ReviewedOrders");
            var batchItem = context.Exports.Single(x => x.Name == created.Name);
            await context.Exporting.LoadColumnsAsync(batchItem);
            Check(batchItem.Export.Available?.Any(field => field.Name == "Odd]Name") == true, "Batch export could not read the fields of the new table");
            string previousSql = context.Form.Sql;
            var query = context.SqlObjects.All.Single(item => item.Name == created.Name);
            await context.SqlObjects.GenerateAsync(query.Key, "SELECT");
            Check(context.Form.Sql.Contains("Odd]Name"), "SQL query could not generate a template for the new table");
            using var browser = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            await browser.SelectAsync(new DBUtil.DefinitionObject("Table", "main", created.Name));
            await browser.ToggleStructureAsync();
            Check(browser.Columns.Any(column => column.Name == "Odd]Name"), "Database Objects could not read the structure of the new table");
            context.Form.ImportTable = created.Name;
            pending = browser.DropSelectedTableAsync(); await UntilAskedAsync(context, pending);
            Check(context.Dialogs.Current?.Title == "Drop table", "Drop did not ask for confirmation");
            context.Dialogs.Complete(true);
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(context.Database.Schema!.Tables.All(t => t.Name != created.Name) && browser.Selected == null
                && context.Exports.All(x => x.Name != created.Name) && context.SqlObjects.All.All(x => x.Name != created.Name)
                && context.Form.ImportTable == "" && context.Form.QueryTable == "" && context.SqlWorkbench.SelectedObject == "",
                "The dropped table remained in one of the object lists or selections");
            context.Form.Sql = previousSql;
            await queryPage.PreviewTextAsync(null);
        });
        await test("A table created from a worksheet offers the data of that worksheet, even under another name", async () =>
        {
            var excel = Path.Combine(root, "created-import.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(excel, new Dictionary<string, object>
            {
                ["First"] = new[] { new { Other = "wrong sheet" } }, ["Second"] = new[] { new { Code = "001" }, new { Code = "002" } }
            });
            var (form, page) = (workspace.Context.Form, new TableDesignPage { Workspace = workspace });
            (form.CreateTablePath, form.CreateTableSheet, form.CreateTableSql) = (excel, "Second", "");
            await page.GenerateAsync();
            form.CreateTableSql = form.CreateTableSql.Replace("\"Second\"", "\"Renamed\"");
            var pending = page.CreateAsync(); workspace.Context.Dialogs.Complete(true); await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(form.CreatedTable is { Sheet: "Second", Key: "Renamed", Imported: false }, "The created table was not found: " + form.CreatedTable?.Key);
            form.ImportOptions.Batch = true;
            page.ImportCreated(form.CreatedTable!);
            Check(workspace.Context.Section == "Import" && form.ImportTable == "Renamed" && form.ImportPath == excel && form.ImportWorksheet == "Second", "The import page was not prepared");
            using var db = new SQLiteConnection(connection); db.Open();
            long Rows() { using var count = new SQLiteCommand("SELECT COUNT(*) FROM Renamed", db); return Convert.ToInt64(count.ExecuteScalar()); }
            Check(Rows() == 0, "Data was imported without being asked");
            await new ImportPage { Workspace = workspace }.ImportFileAsync();
            Check(Rows() == 2 && form.CreatedTable!.Imported, "The worksheet was not imported: " + workspace.Context.State.Status);
            form.ImportTable = "Items";
            Check(form.ImportWorksheet == null, "Another table still reads the worksheet of the created one");
            using (var drop = new SQLiteCommand("DROP TABLE Renamed", db)) drop.ExecuteNonQuery();
            await workspace.Context.RefreshSchemaAsync();
            (form.ImportTable, form.ImportPath, form.CreateTableSql, form.CreatedTable) = ("", "", "", null);
            workspace.Navigate("TableDesign");
        });
        await test("Hidden side panels are reported once, so that they can be remembered", () =>
        {
            var (panels, saved) = (new DataPieMaui.Services.Shared.PanelLayout(), new List<int>());
            panels.Changed += value => saved.Add((int)value);
            panels.Toggle(DataPieMaui.Services.Shared.SidePanels.Navigation);
            panels.Toggle(DataPieMaui.Services.Shared.SidePanels.SqlTables);
            panels.Hidden = panels.Hidden;
            panels.Toggle(DataPieMaui.Services.Shared.SidePanels.Navigation);
            Check(saved.SequenceEqual([1, 5, 4]) && !panels.IsHidden(DataPieMaui.Services.Shared.SidePanels.Navigation) && panels.IsHidden(DataPieMaui.Services.Shared.SidePanels.SqlTables), string.Join(",", saved));
            return Task.CompletedTask;
        });
        await test("Excel SQL types respect INT ranges and UTF-16 length boundaries across all rows", () =>
        {
            var excel = Path.Combine(root, "type-boundaries.xlsx");
            var rows = new[]
            {
                new Dictionary<string, object?> { ["IntMax"] = int.MaxValue, ["IntMin"] = int.MinValue, ["Above"] = 1, ["Below"] = 1, ["Len255"] = new string('x',255), ["Len256"] = "short", ["Emoji255"] = string.Concat(Enumerable.Repeat("😀",127)) + "x", ["Emoji256"] = string.Concat(Enumerable.Repeat("😀",128)), ["Mixed"] = 42, ["Empty"] = null },
                new Dictionary<string, object?> { ["IntMax"] = 0, ["IntMin"] = 0, ["Above"] = (long)int.MaxValue + 1, ["Below"] = (long)int.MinValue - 1, ["Len255"] = "short", ["Len256"] = new string('x',256), ["Emoji255"] = "short", ["Emoji256"] = "short", ["Mixed"] = new string('x',256), ["Empty"] = null }
            };
            MiniExcelLibs.MiniExcel.SaveAs(excel, rows, sheetName: "Types");
            var sql = DataPieCore.ExcelTableSql.Generate(excel, "Types", "SQLSERVER");
            foreach (var name in new[] { "IntMax", "IntMin" }) Check(sql.Contains("["+name+"] INT NULL"), "INT boundary failed: "+name);
            foreach (var name in new[] { "Above", "Below" }) Check(sql.Contains("["+name+"] BIGINT NULL"), "BIGINT overflow detection failed: "+name);
            foreach (var name in new[] { "Len255", "Emoji255", "Empty" }) Check(sql.Contains("["+name+"] NVARCHAR(255) NULL"), "255-unit boundary failed: "+name);
            foreach (var name in new[] { "Len256", "Emoji256", "Mixed" }) Check(sql.Contains("["+name+"] NVARCHAR(MAX) NULL"), "Long or mixed text failed: "+name);
            var sqlite = DataPieCore.ExcelTableSql.Generate(excel, "Types", "SQLITE");
            Check(sqlite.Contains("\"Above\" INTEGER NULL") && sqlite.Contains("\"Len255\" TEXT NULL"), "SQLite types changed");
            return Task.CompletedTask;
        });
        await test("Excel inference ignores blank strings and stops after 1000 data rows", () =>
        {
            var excel = Path.Combine(root, "inference-sample.xlsx");
            var rows = Enumerable.Range(1, 1001).Select(i => new Dictionary<string, object?>
            {
                ["Numeric"] = i == 1001 ? "not numeric" : i <= 3 ? new[] { "", "   ", "\t\r\n" }[i-1] : i,
                ["Range"] = i == 1001 ? (long)int.MaxValue + 1 : 1,
                ["Text"] = i == 1001 ? new string('x',256) : "short",
                ["LastSample"] = i == 1000 ? "text at boundary" : i
            }).ToArray();
            MiniExcelLibs.MiniExcel.SaveAs(excel, rows, sheetName: "Sample");
            var sql = DataPieCore.ExcelTableSql.Generate(excel, "Sample", "SQLSERVER");
            Check(sql.Contains("[Numeric] INT NULL"), "Blank strings changed numeric inference");
            Check(sql.Contains("[Range] INT NULL") && sql.Contains("[Text] NVARCHAR(255) NULL"), "Inference read row 1001");
            Check(sql.Contains("[LastSample] NVARCHAR(255) NULL"), "Inference excluded data row 1000");
            var shorter = Path.Combine(root, "inference-short.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(shorter, rows.Take(4).ToArray(), sheetName: "Sample");
            Check(DataPieCore.ExcelTableSql.Generate(shorter, "Sample", "SQLSERVER").Contains("[Numeric] INT NULL"), "Short worksheet ignored numeric values after blanks");
            return Task.CompletedTask;
        });
        await test("Excel inference recognizes native dates and unambiguous date text", () =>
        {
            var excel = Path.Combine(root, "date-types.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(excel, new[]
            {
                new Dictionary<string, object?> { ["NativeDate"] = new DateTime(2026,10,12), ["TextDate"] = "2026-10-12", ["Combined"] = new DateTime(2026,10,12), ["ChineseDate"] = "2026年10月12日", ["Timestamp"] = "2026-10-12T09:30:15.1234567", ["Midnight"] = "2026-10-12 00:00:00", ["NativeTime"] = new DateTime(2026,10,12), ["Invalid"] = "2026-02-30", ["NumberCode"] = "20261012", ["Mixed"] = "2026-10-12", ["Ambiguous"] = "10/12/2026" },
                new Dictionary<string, object?> { ["NativeDate"] = null, ["TextDate"] = "  ", ["Combined"] = "2026/10/13", ["ChineseDate"] = "2026年1月2日", ["Timestamp"] = "2026-10-13 08:15:00", ["Midnight"] = "2026-10-13", ["NativeTime"] = new DateTime(2026,10,13,9,30,0), ["Invalid"] = "bad", ["NumberCode"] = "00123", ["Mixed"] = "not a date", ["Ambiguous"] = "11/12/2026" }
            }, sheetName: "Dates");
            var sql = DataPieCore.ExcelTableSql.Generate(excel, "Dates", "SQLSERVER");
            foreach (var name in new[] { "NativeDate", "TextDate", "Combined", "ChineseDate" })
                Check(sql.Contains("["+name+"] DATE NULL"), "Date inference failed for " + name + ": " + sql);
            foreach (var name in new[] { "Timestamp", "Midnight", "NativeTime" })
                Check(sql.Contains("["+name+"] DATETIME2 NULL"), "Time information lost for " + name);
            foreach (var name in new[] { "Invalid", "NumberCode", "Mixed", "Ambiguous" })
                Check(sql.Contains("["+name+"] NVARCHAR(255) NULL"), "Non-date text was converted: " + name);
            var sqlite = DataPieCore.ExcelTableSql.Generate(excel, "Dates", "SQLITE");
            Check(sqlite.Contains("\"TextDate\" TEXT NULL"), "SQLite date should remain TEXT");
            return Task.CompletedTask;
        });
        await test("Excel Id columns generate identity primary keys and SQLite assigns IDs", async () =>
        {
            foreach (var header in new[] { "Id", "ID", "id" })
            {
                var excel = Path.Combine(root, "identity-" + Guid.NewGuid().ToString("N") + ".xlsx");
                MiniExcelLibs.MiniExcel.SaveAs(excel, new[] { new Dictionary<string, object> { [header] = "source-id", ["Name"] = "example" } }, sheetName: "IdentityRows");
                var sqlServer = DataPieCore.ExcelTableSql.Generate(excel, "IdentityRows", "SQLSERVER");
                Check(sqlServer.Contains("[" + header + "] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY"), "SQL Server Id was inferred from Excel values instead of using identity");
                var sqlite = DataPieCore.ExcelTableSql.Generate(excel, "IdentityRows", "SQLITE");
                Check(sqlite.Contains("\"" + header + "\" INTEGER PRIMARY KEY AUTOINCREMENT"), "SQLite identity missing");
                using var db = new SQLiteConnection("Data Source=:memory:"); db.Open();
                using var create = new SQLiteCommand(sqlite, db); create.ExecuteNonQuery();
                using var insert = new SQLiteCommand("INSERT INTO IdentityRows(Name) VALUES('first'),('second'); DELETE FROM IdentityRows WHERE " + header + "=2; INSERT INTO IdentityRows(Name) VALUES('third');", db); insert.ExecuteNonQuery();
                using var checkId = new SQLiteCommand("SELECT MAX(" + header + ") FROM IdentityRows", db);
                Check(Convert.ToInt64(checkId.ExecuteScalar()) == 3, "SQLite did not generate monotonically increasing IDs");
            }
        });
    }
}
