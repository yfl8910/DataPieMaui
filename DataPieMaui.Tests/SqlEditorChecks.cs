using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;

internal static class SqlEditorChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "sql-editor"); Directory.CreateDirectory(root);
        string path = Path.Combine(root, "data.db"), store = Path.Combine(root, "store.db");
        string connection = new SQLiteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        object? Scalar(string sql, string? source = null)
        {
            using var db = new SQLiteConnection(source ?? connection); db.Open(); using var command = new SQLiteCommand(sql, db); return command.ExecuteScalar();
        }
        Scalar("CREATE TABLE Orders(Id INTEGER PRIMARY KEY, CustomerId INT, Amount REAL, \"Order\" INT); CREATE TABLE Customers(Id INTEGER PRIMARY KEY, Name TEXT, [Full Name] TEXT); CREATE VIEW Busy AS SELECT Id AS Number FROM Orders; INSERT INTO Orders VALUES(1,1,5,0),(2,1,6,0)");

        await test("SQL suggestions follow the clause, aliases and quoting", async () =>
        {
            SqlObjectName[] objects = [new("dbo", "Orders", "Table"), new("dbo", "OrderItems", "Table"), new("sales", "Customers", "Table"), new("dbo", "Order Details", "View")];
            int reads = 0;
            Task<IReadOnlyList<string>> Columns(SqlObjectName item)
            {
                reads++;
                return Task.FromResult<IReadOnlyList<string>>(item.Name == "Orders" ? ["Id", "CustomerId", "Order", "订单日期"] : item.Name == "Customers" ? ["Id", "Name"] : ["Line No"]);
            }
            // The caret is at |.
            async Task<string> Ask(string text, bool force = false, string type = "SQLSERVER")
            {
                int caret = text.IndexOf('|');
                var found = await SqlCompletion.SuggestAsync(text.Remove(caret, 1), caret, force, type, objects, Columns);
                return found == null ? "" : string.Join(",", found.Items.Select(i => i.Text));
            }
            async Task Same(string text, string expected, bool force = false, string type = "SQLSERVER")
            {
                string found = await Ask(text, force, type);
                if (found != expected) throw new Exception($"{text} suggested {found}, expected {expected}");
            }
            await Same("SELECT o.| FROM Orders o", "Id,CustomerId,[Order],订单日期");
            await Same("SELECT o.订| FROM dbo.Orders AS o", "订单日期");
            await Same("SELECT o.o| FROM Orders o", "[Order]");
            await Same("SELECT Orders.cu| FROM Orders", "CustomerId");
            await Same("SELECT c.| FROM Orders o JOIN sales.Customers c ON 1=1", "Id,Name");
            await Same("SELECT x.| FROM Orders o", "");
            await Same("SELECT * FROM o|", "Orders,OrderItems,[Order Details]");
            await Same("SELECT * FROM o|", "Orders,OrderItems,`Order Details`", type: "SQLITE");
            await Same("SELECT * FROM Orders o, cu|", "sales.Customers");
            await Same("SELECT * FROM sales.|", "Customers");
            await Same("SELECT * FROM [Order Details] d WHERE d.|", "[Line No]");
            // Another statement does not define this alias.
            await Same("SELECT * FROM Orders o; SELECT o.|", "");
            // A shared column names its table, others do not.
            await Same("SELECT * FROM Orders o JOIN sales.Customers c ON o.Id=c.Id WHERE cust|", "CustomerId,sales.Customers");
            Check((await Ask("SELECT | FROM Orders o JOIN sales.Customers c ON o.Id=c.Id", force: true)).StartsWith("o.Id,CustomerId,[Order],订单日期,c.Id,Name,SELECT"), "Shared columns were ambiguous");
            await Same("SELECT * FROM Orders wh|", "WHERE,WHEN");
            await Same("UPDATE Orders SET cu|", "CustomerId,sales.Customers");
            Check((await Ask("sel|")) == "SELECT", "Keyword was not suggested");
            Check((await Ask("li|", force: true, type: "SQLITE")).Contains("LIMIT") && !(await Ask("li|", force: true)).Contains("LIMIT"), "Keywords ignore the database type");
            // Enter must keep starting a new line after a complete word.
            foreach (string quiet in new[] { "SELECT * FROM Orders|", "SELECT|", "SELECT * FROM Orders o|", "SELECT * FROM |", "SELECT 1|", "SELECT 'fr|om'", "SELECT 'fr|", "-- fr|", "/* fr| */", "SELECT [Or|", "SELECT @cu|", "SELECT * FROM #o|", "SELECT Id AS na|", "SEL|ECT", "|" }) await Same(quiet, "");
            await Same("SELECT * FROM |", "Orders,OrderItems,sales.Customers,[Order Details]", force: true);
            reads = 0; await Ask("SELECT i| FROM Orders"); Check(reads == 0, "Columns were read before they were needed");
        });

        await test("Table columns are read once when a table is selected, and generated SQL keeps their types", async () =>
        {
            string value = new SQLiteConnectionStringBuilder { DataSource = Path.Combine(root, "columns.db"), Pooling = false }.ToString();
            Scalar("CREATE TABLE T(Id INTEGER PRIMARY KEY, Name varchar(20), Note varchar, Twice AS (Id*2)); CREATE VIRTUAL TABLE Search USING fts4(Body); CREATE TABLE Gone(Id INT)", value);
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), store); var context = workspace.Context; var database = context.Database;
            await database.ConnectAsync(new("SQLITE", value, "data")); context.State.DatabaseType = "SQLITE"; await context.RefreshSchemaAsync();
            DBUtil.TableStruct Table(string name) => database.Schema!.Tables.Single(t => t.Name == name);
            var table = Table("T"); await Task.WhenAll(database.EnsureColumnsAsync(table), database.PrepareColumnsAsync(table), database.EnsureColumnsAsync(table));
            var first = table.Columns; await database.EnsureColumnsAsync(table);
            Check(ReferenceEquals(first, table.Columns) && string.Join(",", first.Select(c => c.Name + ":" + c.DisplayType("SQLITE"))) == "Id:INTEGER,Name:varchar(20),Note:varchar,Twice:", "Columns or their types are wrong: " + string.Join(",", first.Select(c => c.Name + ":" + c.DisplayType("SQLITE"))));
            await database.EnsureColumnsAsync(Table("Search")); Check(Table("Search").Columns.Select(c => c.Name).SequenceEqual(["Body"]), "Hidden columns of a virtual table were listed");
            // A failed preparation stays silent and is repeated when the columns are needed.
            var gone = Table("Gone"); var prepare = database.PrepareColumnsAsync(gone); await database.ConnectAsync(database.Connection!); await prepare;
            var again = Table("Gone"); await database.EnsureColumnsAsync(again); Check(again.Columns.Count == 1, "Columns were not read after reconnecting");
        });

        await test("Selected SQL runs alone and query history is kept for each database", async () =>
        {
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), store); var context = workspace.Context;
            async Task ConnectAsync(WorkspaceContext target, string value) { await target.Database.ConnectAsync(new("SQLITE", value, "data")); target.State.DatabaseType = "SQLITE"; await target.RefreshSchemaAsync(); }
            async Task<WorkspaceDialog> Dialog(WorkspaceContext target)
            {
                for (int i = 0; i < 500 && target.Dialogs.Current == null; i++) await Task.Delay(10);
                return target.Dialogs.Current ?? throw new Exception("Dialog did not open");
            }
            await ConnectAsync(context, connection);
            var page = new QueryPage { Workspace = workspace };
            string saved = new SQLiteConnectionStringBuilder { DataSource = store, Pooling = false }.ToString();
            long Saved() => (long)Scalar("SELECT COUNT(*) FROM SqlHistory", saved)!;
            var checks = Microsoft.AspNetCore.Components.Dispatcher.CreateDefault().InvokeAsync(async () =>
            {
                context.Form.Sql = "DELETE FROM Orders;\nSELECT * FROM Orders";
                await page.PreviewTextAsync("SELECT * FROM Orders");
                Check(context.Dialogs.Current == null && context.Results.Current!.RowCount == 2 && context.Form.Sql.StartsWith("DELETE"), "Selection did not run alone");
                var run = page.PreviewTextAsync("DELETE FROM Orders;");
                Check((await Dialog(context)).Danger, "Risky selection did not warn"); context.Dialogs.Complete(false); await run;

                run = page.ExecuteTextAsync("UPDATE Orders SET Amount=9 WHERE Id=1");
                Check((await Dialog(context)) is { Sql: "UPDATE Orders SET Amount=9 WHERE Id=1", Danger: false }, "Confirmation did not show the selected SQL");
                context.Dialogs.Complete(true); await run;
                Check(Convert.ToInt64(Scalar("SELECT COUNT(*) FROM Orders")) == 2 && Convert.ToInt64(Scalar("SELECT Amount FROM Orders WHERE Id=1")) == 9, "Selection was not executed alone");
                await page.PreviewTextAsync("SELECT Missing FROM Orders");
                Check(context.SqlHistory.Items.Select(i => i.Outcome).SequenceEqual([SqlHistoryEntry.Failed, SqlHistoryEntry.Changed, SqlHistoryEntry.Read]) && Saved() == 3, "Outcomes were not recorded");

                async Task<string?> Suggest(string sql) => (await context.SqlCompletion.SuggestAsync(sql, sql.Length, false)) is { } found ? string.Join(",", found.Items.Select(i => i.Text)) : null;
                Check(await Suggest("SELECT * FROM Orders o WHERE o.") == "Id,CustomerId,Amount,`Order`" && await Suggest("SELECT * FROM Busy WHERE Busy.") == "Number"
                    && await Suggest("SELECT * FROM Customers c WHERE c.f") == "`Full Name`", "Names of the connected database were not suggested");
                // Quoted names must run as suggested.
                await page.PreviewTextAsync("SELECT o.`Order` FROM Orders o"); Check(context.SqlWorkbench.Error == null, "Suggested name does not run");
                var shown = new List<string>(); void Record() => shown.Add(context.State.Status + context.State.ChineseStatus);
                context.State.Changed += Record;
                run = page.PreviewTextAsync("UPDATE Missing SET Amount=1 WHERE Id=1"); await Dialog(context); context.Dialogs.Complete(true); await run;
                Check(shown.Contains("Running SQL…正在执行…") && context.State.Status == "SQL execution failed." && context.State.ChineseStatus!.StartsWith("执行失败"), "A change was reported as a query");
                shown.Clear(); await page.PreviewTextAsync("SELECT Missing FROM Orders");
                Check(!shown.Any(s => s.Contains("正在执行")) && context.State.Status == "Query failed.", "A query was reported as a change");
                context.State.Changed -= Record;

                for (int i = 0; i < 25; i++) await context.SqlHistory.AddAsync("SELECT " + i, i, i);
                Check(context.SqlHistory.Items.Count == 20 && Saved() == 20, "History grew beyond 20 entries");
                string other = new SQLiteConnectionStringBuilder { DataSource = Path.Combine(root, "other.db"), Pooling = false }.ToString(); Scalar("CREATE TABLE T(Id INT)", other);
                await ConnectAsync(context, other); await context.SqlHistory.LoadAsync();
                Check(context.SqlHistory.Items.Count == 0, "History of another database was shown");
                await context.SqlHistory.AddAsync("SELECT 'other'", 1, 1);
                Check(await Suggest("SELECT * FROM o") == null && await Suggest("SELECT T.") == "Id", "Suggestions kept the previous database");

                // A new session reads it back in the same order, with the newest first.
                var next = new WorkspaceController(new TableStructureChecks.NoDesktop(), store).Context;
                await ConnectAsync(next, connection); await next.SqlHistory.AddAsync("SELECT 10", 7, 1);
                Check(next.SqlHistory.Items.Count == 20 && next.SqlHistory.Items[0].Sql == "SELECT 10" && next.SqlHistory.Items[1].Sql == "SELECT 24" && next.SqlHistory.Items[^1].Sql == "SELECT 5", "Saved history was not restored");

                var clear = context.SqlHistory.ClearAsync(); await Dialog(context); context.Dialogs.Complete(true); await clear;
                Check(context.SqlHistory.Items.Count == 0 && Saved() == 20, "Clear changed another database");
                var stop = next.SqlHistory.SetSavedAsync(false); await Dialog(next); next.Dialogs.Complete(false); await stop;
                Check(next.SqlHistory.IsSaved && Saved() == 20, "Declining deleted the history");
                stop = next.SqlHistory.SetSavedAsync(false); await Dialog(next); next.Dialogs.Complete(true); await stop;
                await next.SqlHistory.AddAsync("SELECT 'private'", 1, 1);
                Check(!next.SqlHistory.IsSaved && Saved() == 0 && next.SqlHistory.Items.Count == 20, "History was still saved");
                // Another open window follows the setting, too.
                await context.SqlHistory.AddAsync("SELECT 'late'", 1, 1); Check(Saved() == 0, "Another session ignored the setting");
                var last = new WorkspaceController(new TableStructureChecks.NoDesktop(), store).Context;
                await ConnectAsync(last, connection); await last.SqlHistory.LoadAsync();
                Check(!last.SqlHistory.IsSaved && last.SqlHistory.Items.Count == 0, "Setting was not remembered");
                await next.SqlHistory.SetSavedAsync(true);
                Check(Saved() == 20 && (string)Scalar("SELECT Sql FROM SqlHistory ORDER BY Id DESC LIMIT 1", saved)! == "SELECT 'private'", "Turning saving on did not keep the current history");

                // A damaged store must not break queries.
                var broken = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, "missing", "store.db"));
                await ConnectAsync(broken.Context, connection);
                await new QueryPage { Workspace = broken }.PreviewTextAsync("SELECT * FROM Orders");
                Check(broken.Context.Results.Current!.RowCount == 2 && broken.Context.SqlWorkbench.Error == null && broken.Context.SqlHistory.Error != null && broken.Context.SqlHistory.Items.Count == 1, "History failure stopped a query");
                Check(DataPieCore.DatabaseMessages.Chinese(broken.Context.SqlHistory.Error!).Any(c => c > '\u4e00'), "The history error is not explained in Chinese");
            });
            // An unexpected dialog would wait for ever.
            try { await checks.WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (TimeoutException) { throw new Exception("Unexpected dialog: " + context.Dialogs.Current?.Message); }
        });
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
