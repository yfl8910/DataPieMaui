using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;

internal static class SavedSqlChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "saved-sql"); Directory.CreateDirectory(root);
        await test("SQL parameters are found and filled safely", () =>
        {
            static string Fill(string sql, params (string, string)[] values) => SqlTemplate.Text(SqlTemplate.Fill(sql, values.ToDictionary(v => v.Item1, v => v.Item2)));
            Check(SqlTemplate.Parameters("a {{截止日期}} {{ 状态 }} {{截止日期}} {{}} {{ }} {x} {{a\nb}} {{A}} {{a}}").SequenceEqual(["截止日期", "状态", "A", "a"]), "Parameters are wrong");
            Check(Fill("x='{{a}}' AND y={{a}}", ("a", "O'Neil")) == "x='O''Neil' AND y=O'Neil", "Quotes are wrong");
            Check(Fill("x='it''s {{a}}' AND n IN ({{b}})", ("a", "'; DROP TABLE T--"), ("b", "1,2,3")) == "x='it''s ''; DROP TABLE T--' AND n IN (1,2,3)", "A value could leave its text");
            Check(Fill("SELECT [{{a}}], \"{{a}}\", `{{a}}`", ("a", "a]b\"c`d")) == "SELECT [a]]b\"c`d], \"a]b\"\"c`d\", `a]b\"c``d`", "Names are wrong");
            Check(Fill("-- it's\nx='{{a}}' /* don't */ + '{{a}}' -- {{a}}", ("a", "'")) == "-- it's\nx='''' /* don't */ + '''' -- '", "Comments confuse quotes");
            Check(Fill("{{a}}{{b}}", ("a", "{{b}}"), ("b", "$1")) == "{{b}}$1", "A value was filled again");
            var parts = SqlTemplate.Fill("a={{a}} b={{b}} c={{c}}", new Dictionary<string, string> { ["a"] = "1", ["b"] = " " });
            Check(parts.Where(p => p.Missing).Select(p => p.Parameter).SequenceEqual(["b", "c"]) && SqlTemplate.Text(parts) == "a=1 b={{b}} c={{c}}", "Missing values are wrong");
            Check(Fill("SELECT 1") == "SELECT 1" && Fill("") == "" && SqlTemplate.Parameters("SELECT '{}'").Length == 0, "Plain SQL changed");
            return Task.CompletedTask;
        });

        await test("Saved SQL belongs to one database or to all of its type", () =>
        {
            var store = new SavedSqlStore(Path.Combine(root, "store.db")); const string a = "sqlserver|s|a", b = "sqlserver|s|b", lite = @"SQLITE|c:\a.db";
            int id = store.Save(a, null, "清理", "DELETE", false)!.Value, all = store.Save(a, null, "Daily", "SELECT 1", true)!.Value;
            Check(store.Load(a).Count == 2 && store.Load(b).Single() is { Name: "Daily", Shared: true } && store.Load(lite).Count == 0, "Scope is wrong");
            Check(store.Save(a, null, "daily", "x", false) == null && store.Save(a, null, "清理", "x", false) == null && store.Save(a, id, "DAILY", "x", false) == null, "A used name was accepted");
            Check(store.Save(b, null, "清理", "SELECT 2", false) != null && store.Save(a, id, "清理", "DELETE 2", false) == id, "The same name in another database, or no new name, was refused");
            store.SaveValues(id, new Dictionary<string, string> { ["日期"] = "O'x" });
            // Making it shared would hide the entry of the other database, but only within its own type.
            Check(store.Save(a, id, "清理订单", "DELETE 3", true) == id && store.Load(b).Single(i => i.Id == id) is { Sql: "DELETE 3", Shared: true } moved && moved.Values["日期"] == "O'x", "Changing the scope is wrong");
            store.Delete(all); Check(store.Load(a).Single().Id == id && store.Load(b).Count == 2, "Delete is wrong");
            using (var db = new SQLiteConnection("Data Source=" + Path.Combine(root, "store.db"))) { db.Open(); using var damage = new SQLiteCommand("UPDATE SavedSql SET ParameterValues='{x'", db); damage.ExecuteNonQuery(); }
            Check(store.Load(a).Single().Values.Count == 0, "Damaged values hid the statement");
            return Task.CompletedTask;
        });

        await test("Saved SQL is saved, filled in, run and put in the editor", async () =>
        {
            string file = Path.Combine(root, "page.db"), path = Path.Combine(root, "page.store");
            using (var db = new SQLiteConnection("Data Source=" + file)) { db.Open(); using var create = new SQLiteCommand("CREATE TABLE T(Id INTEGER, Name TEXT); INSERT INTO T VALUES(1,'a'),(2,'O''Neil'),(3,'c')", db); create.ExecuteNonQuery(); }
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), path); var context = workspace.Context; var page = new QueryPage { Workspace = workspace }; var queries = context.SqlWorkbench.Queries;
            await context.Database.ConnectAsync(new DatabaseConnectionInfo("SQLITE", "Data Source=" + file, "page"));
            var steps = new Queue<Func<WorkspaceDialog, bool>>();
            context.Dialogs.Changed += () => { if (context.Dialogs.Current is { } dialog) context.Dialogs.Complete(steps.Dequeue()(dialog)); };
            async Task Use(params Func<WorkspaceDialog, bool>[] next) { foreach (var step in next) steps.Enqueue(step); await page.UseSavedSqlAsync(null).WaitAsync(TimeSpan.FromSeconds(20)); Check(steps.Count == 0 && !context.State.Busy, $"{steps.Count} dialogs did not open"); }
            Func<WorkspaceDialog, bool> Pick(SavedSqlAction action, Action<SavedSqlForm>? change = null) => dialog => { var form = (SavedSqlForm)dialog.Form!; change?.Invoke(form); form.Action = action; return true; };
            Func<WorkspaceDialog, bool> Edit(string name, Action<SavedSqlEditForm>? change = null) => dialog => { var form = (SavedSqlEditForm)dialog.Form!; form.Name = name; change?.Invoke(form); return true; };
            static bool Close(WorkspaceDialog dialog) => false;

            context.Form.Sql = "SELECT * FROM T WHERE Name='{{name}}' OR Id IN ({{ids}})";
            await Use(Pick(SavedSqlAction.Add, f => Check(f.HasEditorSql && f.Items.Count == 0 && !f.Ready, "Empty list is wrong")), Edit("find"),
                dialog => { Check(dialog.Form is SavedSqlForm { Selected.Name: "find", Ready: false } f && f.Missing.SequenceEqual(["name", "ids"]), "Saved entry is not selected"); return false; });
            // Running shows the result and keeps the editor.
            string editor = context.Form.Sql;
            await Use(Pick(SavedSqlAction.Run, f => { f.Values["name"] = "O'Neil"; f.Values["ids"] = "3"; }));
            Check(context.Results.Current?.RowCount == 2 && context.Form.Sql == editor && queries.Items.Count == 1 && context.SqlHistory.Items[0].Sql == "SELECT * FROM T WHERE Name='O''Neil' OR Id IN (3)", "Run is wrong: " + queries.Active.Error);
            // Incomplete values do nothing. The values used last are offered again.
            await Use(Pick(SavedSqlAction.Run, f => { Check(f.Values["name"] == "O'Neil" && f.Ready, "Last values were not offered"); f.Values["ids"] = ""; }), Close);
            await Use(Pick(SavedSqlAction.Insert)); Check(queries.Items.Count == 2 && context.Form.Sql.EndsWith("OR Id IN (3)") && queries.Items[0].Sql == editor, "Insert replaced other SQL");

            // Changes ask first, as they do in the editor.
            context.Form.Sql = "DELETE FROM T WHERE Id={{id}}"; int asked = 0; long Rows() { using var db = new SQLiteConnection("Data Source=" + file); db.Open(); using var count = new SQLiteCommand("SELECT COUNT(*) FROM T", db); return (long)count.ExecuteScalar()!; }
            await Use(Pick(SavedSqlAction.Add), Edit("FIND"), dialog => { var form = (SavedSqlEditForm)dialog.Form!; Check(form.NameTaken, "Used name was not reported"); form.Name = "remove"; return !form.NameTaken; },
                Pick(SavedSqlAction.Run, f => f.Values["id"] = "1"), dialog => { asked++; Check(dialog.Sql == "DELETE FROM T WHERE Id=1", "Confirmation shows other SQL: " + dialog.Sql); return false; });
            Check(asked == 1 && Rows() == 3, "A declined change ran");
            await Use(Pick(SavedSqlAction.Run), _ => true); Check(Rows() == 2, "An accepted change did not run: " + queries.Active.Error);
            Check(queries.Active is { Tab: "messages", Message: "Completed: 1 rows affected." or "执行完成，影响 1 行。" } && context.SqlHistory.Items[0] is { Rows: 1, Outcome: SqlHistoryEntry.Changed }, "The changed rows are not shown: " + queries.Active.Message);
            async Task<QueryResultSession> Ran(string sql) { steps.Enqueue(_ => true); await page.PreviewTextAsync(sql); steps.Clear(); return context.Results; }
            Check(await Ran("UPDATE T SET Name=Name; DELETE FROM T WHERE Id=99") is { OnlyChanged: true, Affected: 2 } && queries.Active.Tab == "messages", "Several changes are counted wrongly: " + context.Results.Affected);
            Check(await Ran("UPDATE T SET Name=Name; SELECT * FROM T") is { OnlyChanged: false, Affected: 2, Current.RowCount: 2 } && queries.Active.Tab == "results", "A change with a result is wrong");
            Check(await Ran("SELECT * FROM T WHERE Id=99") is { OnlyChanged: false, Affected: null } && queries.Active.Tab == "results", "A query counts as a change");

            // Editing keeps the other values, and deleting asks.
            await Use(Pick(SavedSqlAction.Edit, f => { Check(f.Selected!.Name == "remove", "Last choice was not kept"); f.Select(f.Items.Single(i => i.Name == "find")); f.Values["name"] = "typed"; }), Edit("find 2", f => f.Sql += " AND {{more}}"),
                Pick(SavedSqlAction.Delete, f => Check(f.Selected!.Name == "find 2" && f.Values["name"] == "typed" && f.Missing.SequenceEqual(["more"]), "Editing lost values")), Close,
                Pick(SavedSqlAction.Delete), dialog => dialog.Danger, dialog => { Check(((SavedSqlForm)dialog.Form!).Items.Single().Name == "remove", "Delete is wrong"); return false; });

            var again = new WorkspaceController(new TableStructureChecks.NoDesktop(), path).Context; await again.Database.ConnectAsync(new DatabaseConnectionInfo("SQLITE", "Data Source=" + file, "page"));
            again.Dialogs.Changed += () => { if (again.Dialogs.Current?.Form is SavedSqlForm form) { Check(form.Selected is { Name: "remove" } && form.Values["id"] == "1", "A restart lost the statement"); again.Dialogs.Complete(false); } };
            Check(await again.SavedSql.ChooseAsync("", (english, _) => english) == null, "Closing chose a statement");
        });
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
