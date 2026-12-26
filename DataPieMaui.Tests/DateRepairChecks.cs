using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Components.Shared;
using DataPieMaui.Services.Shared;
using DBUtil;
using static TestDatabase;

/// <summary>Finding and repairing dates that SQLite cannot read.</summary>
internal static class DateRepairChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "dates"); Directory.CreateDirectory(root);
        string New(string name, string sql, string password = "")
        {
            var text = new SQLiteConnectionStringBuilder { DataSource = Path.Combine(root, name), Pooling = false, FailIfMissing = false }; if (password.Length > 0) text.Password = password;
            using var access = DbAccessFactory.Create(text.ToString(), "SQLITE"); access.ExecuteSql(sql);
            return text.ToString();
        }
        static string Texts(string connection, string sql)
        {
            using var db = SQLiteConnections.Create(connection); db.Open(); using var command = SQLiteConnections.Command(sql, db); using var reader = command.ExecuteReader();
            var values = new List<string>(); while (reader.Read()) values.Add(reader.IsDBNull(0) ? "NULL" : reader.GetString(0)); return string.Join("|", values);
        }
        static bool Reads(string connection, string table)
        {
            try { using var access = DbAccessFactory.Create(connection, "SQLITE"); using var reader = access.GetDataReader("SELECT * FROM " + table); var row = new object[reader.FieldCount]; while (reader.Read()) reader.GetValues(row); return true; }
            catch (FormatException ex) { Check(DatabaseMessages.Chinese(ex).Contains("检查日期"), "The error does not name the repair: " + ex.Message); return false; }
        }
        DateFix[] All(DateCheck check, bool monthFirst = true) => check.Issues.Select(issue => new DateFix(issue, monthFirst)).ToArray();

        await test("Unreadable dates are found by kind and converted exactly", () =>
        {
            foreach (string password in new[] { "", "pw" })
            {
                string db = New($"kinds{password}.db", """
                    CREATE TABLE "O'd"(Id INTEGER PRIMARY KEY, "My Date" DATE, T TIME, Name TEXT);
                    INSERT INTO "O'd"("My Date",T,Name) VALUES('2026-01-31','13:45:00','1/31/2026'),('2026-01-31T08:30:00',NULL,'x'),('20260131',NULL,'x'),(NULL,NULL,'x'),
                    ('2026/1/31','1:30','x'),('2026年1月31日',NULL,'x'),('2026-1-5 8:30',NULL,'x'),('2026/1/31 8:30:05 PM',NULL,'x'),
                    (46053,NULL,'x'),(46053.354166666664,NULL,'x'),('46053',NULL,'x'),
                    ('3/4/2026',NULL,'x'),('1/31/2026 8:30:00 AM',NULL,'x'),('31.12.2026',NULL,'x'),
                    ('N/A','25:00','x'),('2026-02-30',NULL,'x'),('',NULL,'x'),(1769846400,NULL,'x'),(2026.5,NULL,'x'),('1/31-2026',NULL,'x');
                    """, password);
                var check = SQLiteDateRepair.Check(db, "O'd");
                Check(check is { DateColumns: 2, Rows: 20 }, $"Wrong columns or rows: {check.DateColumns}, {check.Rows}");
                string found = string.Join(" ", check.Issues.Select(i => i.Column + ":" + i.Problem + "=" + i.Count));
                Check(found == "My Date:Notation=4 My Date:ExcelNumber=3 My Date:YearLast=3 My Date:NotDate=6 T:Notation=1 T:NotDate=1", "Wrong kinds: " + found);
                Check(check.Issues[2] is { MonthFirst: null } last && last.Samples[0] == "3/4/2026", "A contradictory order was guessed, or the example does not show the order");
                Check(SQLiteDateRepair.Repair(db, "O'd", All(check, monthFirst: false)) == 18, "Wrong number of changes");
                string dates = Texts(db, "SELECT CAST(\"My Date\" AS TEXT) FROM \"O'd\" ORDER BY Id"), times = Texts(db, "SELECT CAST(T AS TEXT) FROM \"O'd\" WHERE Id IN (1,5,15) ORDER BY Id");
                Check(dates == "2026-01-31|2026-01-31T08:30:00|20260131|NULL|2026-01-31|2026-01-31|2026-01-05 08:30:00|2026-01-31 20:30:05|2026-01-31|2026-01-31 08:30:00|2026-01-31|2026-04-03|2026-01-31 08:30:00|2026-12-31|NULL|NULL|NULL|NULL|NULL|NULL", "Wrong dates: " + dates);
                Check(times == "13:45:00|01:30:00|NULL", "Wrong times: " + times);
                Check(Texts(db, "SELECT Name FROM \"O'd\" WHERE Id=1") == "1/31/2026" && Reads(db, "\"O'd\""), "A text column changed, or the table still cannot be read");
                Check(SQLiteDateRepair.Check(db, "O'd").Issues.Count == 0, "Repaired dates were reported again");
            }
            return Task.CompletedTask;
        });
        await test("The order of day and month is taken from the values only when they agree", () =>
        {
            bool? Order(params string[] values) => SQLiteDateRepair.FindOrder(values);
            Check(Order("3/4/2026", "1/31/2026") == true && Order("3/4/2026", "31/1/2026") == false && Order("3/4/2026") == null && Order("1/31/2026", "31/1/2026") == null, "Wrong order");
            string db = New("order.db", "CREATE TABLE T(D DATETIME); INSERT INTO T VALUES('3/4/2026'),('1/31/2026')");
            var form = new DateRepairForm("T", SQLiteDateRepair.Check(db, "T"), null);
            Check(form.Items.Single() is { Order: "mdy", Selected: true } item && form.Count == 2 && item.Convert("3/4/2026") == "2026-03-04", "The order shown by the values was not used");
            New("unknown.db", "CREATE TABLE T(D DATETIME NOT NULL); INSERT INTO T VALUES('3/4/2026'),('N/A')");
            form = new DateRepairForm("T", SQLiteDateRepair.Check(Connection(Path.Combine(root, "unknown.db")), "T"), null);
            var (last, wrong) = (form.Items[0], form.Items[1]);
            Check(form.Count == 0 && !last.CanSelect && !wrong.CanSelect, "Dates are repaired without a choice, or NULL is offered where it is not allowed");
            last.Order = "dmy"; wrong.Selected = true;
            Check(form.Count == 1 && form.Fixes.Single() is { MonthFirst: false }, "The chosen order was not used");
            return Task.CompletedTask;
        });
        await test("A failed or canceled date repair changes nothing", () =>
        {
            string db = New("fail.db", "CREATE TABLE T(D DATE UNIQUE, E DATE); INSERT INTO T VALUES('2026/1/31','2026/1/1'),('2026-01-31','2026/1/2'),('2026/2/1','2026/1/3')"), before = Texts(db, "SELECT CAST(D AS TEXT)||CAST(E AS TEXT) FROM T");
            var fixes = All(SQLiteDateRepair.Check(db, "T"));
            try { SQLiteDateRepair.Repair(db, "T", fixes.Reverse().ToArray()); throw new Exception("A duplicate was stored"); } catch (SQLiteException) { }
            try { SQLiteDateRepair.Repair(db, "T", fixes, new CancellationToken(true)); throw new Exception("Not canceled"); } catch (OperationCanceledException) { }
            try { SQLiteDateRepair.Check(db, "T", new CancellationToken(true)); throw new Exception("Not canceled"); } catch (OperationCanceledException) { }
            try { SQLiteDateRepair.Repair(new SQLiteConnectionStringBuilder(db) { ReadOnly = true }.ToString(), "T", fixes); throw new Exception("A read-only connection was changed"); } catch (ReadOnlyConnectionException) { }
            Check(Texts(db, "SELECT CAST(D AS TEXT)||CAST(E AS TEXT) FROM T") == before, "Part of the repair was kept");
            return Task.CompletedTask;
        });
        await test("Large tables, tables without rowid and generated columns can be repaired", () =>
        {
            string db = New("large.db", """
                CREATE TABLE Big(Id INTEGER PRIMARY KEY, D DATETIME);
                WITH RECURSIVE c(x) AS (SELECT 0 UNION ALL SELECT x+1 FROM c WHERE x<199999) INSERT INTO Big SELECT x, strftime('%Y/%m/%d %H:%M:%S','2020-01-01','+'||x||' minutes') FROM c;
                CREATE TABLE Keyed(D DATE PRIMARY KEY, G DATE GENERATED ALWAYS AS (D) VIRTUAL) WITHOUT ROWID; INSERT INTO Keyed(D) VALUES('2026/1/31');
                CREATE TABLE Plain(Id INTEGER); INSERT INTO Plain VALUES(1);
                """);
            var watch = System.Diagnostics.Stopwatch.StartNew(); var check = SQLiteDateRepair.Check(db, "Big");
            Check(SQLiteDateRepair.Repair(db, "Big", All(check)) == 200000 && Reads(db, "Big"), "Not every date was repaired");
            Check(watch.Elapsed.TotalSeconds < 30, $"Repairing 200,000 dates took {watch.Elapsed.TotalSeconds:F1} s");
            check = SQLiteDateRepair.Check(db, "Keyed"); Check(check.Issues.Single() is { Column: "D", Nullable: false } && SQLiteDateRepair.Repair(db, "Keyed", All(check)) == 1 && Reads(db, "Keyed"), "A key was not repaired");
            Check(SQLiteDateRepair.Check(db, "Plain") is { DateColumns: 0, Issues.Count: 0 }, "A table without dates was not recognized");
            return Task.CompletedTask;
        });
        await test("The object page offers the date repair and shows the data afterwards", async () =>
        {
            string db = New("page.db", "CREATE TABLE T(Id INTEGER PRIMARY KEY, D DATE); INSERT INTO T VALUES(1,'2026/1/31'),(2,'N/A'); CREATE TABLE Other(Id INTEGER)");
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, "page.store")); var context = workspace.Context;
            context.Form.SqlitePath = Path.Combine(root, "page.db"); await context.ConnectionActions.ConnectSqliteAsync(); workspace.Navigate("Schema");
            using var page = new ObjectBrowserSession(workspace); await page.BindAsync();
            async Task<WorkspaceDialog> Dialog(Task run) { for (int i = 0; i < 500 && context.Dialogs.Current == null && !run.IsCompleted; i++) await Task.Delay(20); return context.Dialogs.Current ?? throw new Exception("No dialog: " + context.State.Status); }
            var table = context.Database.Schema!.DefinitionObjects.Concat(new ObjectIndex().Find(context.Database.Schema, "SQLITE", "Table", "")).First(o => o.Name == "T");
            await page.SelectAsync(table); Check(page.UnreadableDate == "2026/1/31" && page.Preview == null, "The preview did not offer the repair");
            var run = page.RepairDatesAsync(); var form = (DateRepairForm)(await Dialog(run)).Form!; Check(form is { Total: 2, Count: 1, Backup.Enabled: false }, "Wrong defaults");
            context.Dialogs.Complete(false); await run; Check(context.State.Status == "No dates were changed." && page.Preview == null, "Declining changed something: " + context.State.Status);
            run = page.RepairDatesAsync(); form = (DateRepairForm)(await Dialog(run)).Form!; form.Items[1].Selected = true; form.Backup!.Enabled = true; context.Dialogs.Complete(true);
            for (int i = 0; i < 500 && context.Dialogs.Current is not { Form: null }; i++) await Task.Delay(20);
            Check(context.Dialogs.Current is { Title: "Dates repaired" } done && done.Message.Contains("Backup:"), "The result was not shown"); context.Dialogs.Complete(true); await run;
            Check(page.Preview is { RowCount: 2 } && page.UnreadableDate == null && context.State.Status == "2 dates were repaired.", "The repaired table was not shown: " + context.State.Status);
            run = page.RepairDatesAsync(); Check((await Dialog(run)).Message.StartsWith("All dates can be read"), "A clean table was not reported"); context.Dialogs.Complete(true); await run;
            Check(WorkspaceDialogView.Views.ContainsKey(typeof(DateRepairForm)), "The window has no content");
        });
    }
}
