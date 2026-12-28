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

        await test("Saved SQL is exported and imported", async () =>
        {
            const string a = "sqlserver|s|a", b = "sqlserver|s|b"; string file = Path.Combine(root, "常用 SQL.json");
            var source = new SavedSqlStore(Path.Combine(root, "source.db")); var target = new SavedSqlStore(Path.Combine(root, "target.db"));
            const string sql = "DELETE FROM 订单\nWHERE 日期 < '{{日期}}' -- \"<&>\"";
            source.SaveValues(source.Save(a, null, "清理", sql, false)!.Value, new Dictionary<string, string> { ["日期"] = "O'x" });
            source.Save(a, null, "Daily", "SELECT 1", true); source.Save(a, null, "Same", "SELECT 2", false);
            SavedSqlFileItem[] Items(bool values) { SavedSqlFile.Write(file, "SQLSERVER", source.Load(a), values); return SavedSqlFile.Read(file).Items; }
            Check(Items(false).All(i => i.Values == null) && !File.ReadAllText(file).Contains("O'x") && File.ReadAllText(file).Contains("清理") && Items(true).Single(i => i.Name == "清理") is { Sql: sql, Shared: false } own && own.Values!["日期"] == "O'x", "The file is wrong");

            var items = Items(true);
            Check(target.Import(a, items, SavedSqlConflict.Skip) is { Added: 3, Replaced: 0 } && target.Load(b).Single().Name == "Daily" && target.Load(a).Single(i => i.Name == "清理").Values["日期"] == "O'x", "A new computer did not get everything");
            Check(target.Import(a, items, SavedSqlConflict.Replace) is { Added: 0, Replaced: 0, Select: null } && target.Import(a, items, SavedSqlConflict.KeepBoth).Added == 0, "The same statements were imported again");

            // Names differ in case only, and a name that the file still brings is not taken.
            items = [new("DAILY", "SELECT 9", false), new("清理", "x", true, new() { ["n"] = "1" }), new("清理 (2)", "y", false), new("Same", "SELECT 2", false)];
            Check(target.Import(a, items, SavedSqlConflict.Skip) is { Added: 1, Replaced: 0 } && target.Load(a).Single(i => i.Name == "Daily").Sql == "SELECT 1", "Skip changed a statement");
            Check(target.Import(a, items, SavedSqlConflict.KeepBoth) is { Added: 2 } && target.Load(a).Select(i => i.Name).Order(StringComparer.Ordinal).SequenceEqual(new[] { "Daily", "DAILY (2)", "Same", "清理", "清理 (2)", "清理 (3)" }.Order(StringComparer.Ordinal)), "Both were not kept");
            Check(target.Import(a, items, SavedSqlConflict.Replace) is { Added: 0, Replaced: 2 } && target.Load(b).Single(i => i.Name == "Daily") is { Sql: "SELECT 9", Shared: true }
                && target.Load(a).Single(i => i.Name == "清理") is { Sql: "x", Shared: false } changed && changed.Values["n"] == "1", "Replace is wrong");
            string longName = new('n', 80); target.Import(a, [new(longName, "1", false)], SavedSqlConflict.Skip);
            Check(target.Import(a, [new(longName, "2", false)], SavedSqlConflict.KeepBoth).Added == 1 && target.Load(a).Single(i => i.Sql == "2").Name is { Length: 80 } cut && cut.EndsWith(" (2)"), "A long name is wrong");
            // The same name can be shared and used by one database.
            target.Save(b, null, "Both", "own", false); target.Save(a, null, "Both", "shared", true);
            Check(target.Import(b, [new("both", "new", false)], SavedSqlConflict.Replace).Replaced == 1 && target.Load(a).Single(i => i.Name == "Both").Sql == "shared", "The wrong statement was replaced");
            int before = target.Load(a).Count;
            try { target.Import(a, [new("first", "1", false), new("second", null!, false)], SavedSqlConflict.Skip); Check(false, "A bad statement was accepted"); } catch (SQLiteException) { }
            Check(target.Load(a).Count == before, "Part of a file was imported");

            foreach (string bad in new[] { "", "{", "[]", "{}", "null", "SELECT 1", """{"Format":"DataPie saved SQL","Version":2,"DatabaseType":"SQLITE","Items":[{"Name":"a","Sql":"b"}]}""", """{"Format":"DataPie saved SQL","Version":1,"Items":[]}""",
                """{"Format":"DataPie saved SQL","Version":1,"Items":[null]}""", """{"Format":"DataPie saved SQL","Version":1,"Items":[{"Name":"a"}]}""", """{"Format":"DataPie saved SQL","Version":1,"Items":[{"Name":"a","Sql":"b"},{"Name":"A ","Sql":"c"}]}""" })
            {
                File.WriteAllText(file, bad);
                try { SavedSqlFile.Read(file); Check(false, "Accepted: " + bad); } catch (UserException) { }
            }

            // From the page: export, then import into another database.
            var desktop = new FileDesktop(); var context = new WorkspaceController(desktop, Path.Combine(root, "move.store")).Context;
            foreach (string name in new[] { "m1", "m2" }) SQLiteConnection.CreateFile(Path.Combine(root, name));
            Task Connect(string name) => context.Database.ConnectAsync(new DatabaseConnectionInfo("SQLITE", "Data Source=" + Path.Combine(root, name), name));
            var steps = new Queue<Func<WorkspaceDialog, bool>>();
            context.Dialogs.Changed += () => { if (context.Dialogs.Current is { } dialog) context.Dialogs.Complete(steps.Dequeue()(dialog)); };
            async Task Use(params Func<WorkspaceDialog, bool>[] next) { foreach (var step in next) steps.Enqueue(step); await context.SavedSql.ChooseAsync("SELECT 1", (english, _) => english); Check(steps.Count == 0, "Not every dialog was shown"); }
            Func<WorkspaceDialog, bool> List(SavedSqlAction action, Action<SavedSqlForm>? check = null) => dialog => { var form = (SavedSqlForm)dialog.Form!; check?.Invoke(form); form.Action = action; return action != SavedSqlAction.None; };
            await Connect("m1");
            await Use(List(SavedSqlAction.Add), dialog => { ((SavedSqlEditForm)dialog.Form!).Name = "one"; return true; }, List(SavedSqlAction.Add), dialog => { ((SavedSqlEditForm)dialog.Form!).Name = "two"; return true; },
                List(SavedSqlAction.Export), dialog => { var form = (SavedSqlExportForm)dialog.Form!; Check(form is { Chosen.Count: 2, HasValues: false }, "Not everything is chosen"); form.Choose(form.Items.Single(i => i.Name == "two").Id, false); return true; },
                // Without a file the choice is shown again.
                dialog => { Check(((SavedSqlExportForm)dialog.Form!).Chosen.Count == 1, "The choice was lost"); desktop.Path = file; return true; },
                List(SavedSqlAction.None, form => Check(form.Notice is { Error: false } done && done.English.Contains(file), "Export has no result")));
            await Connect("m2");
            await Use(List(SavedSqlAction.Import, form => Check(form.Items.Count == 0, "The other database has statements")),
                dialog => { Check(dialog.Form is SavedSqlImportForm { Count: 1, Conflicts: 0, OtherDatabase: false }, "Import preview is wrong"); return true; },
                List(SavedSqlAction.Import, form => { Check(form.Selected?.Name == "one" && form.Notice is { Error: false }, "Import has no result"); File.WriteAllText(file, "x"); }),
                List(SavedSqlAction.None, form => Check(form.Notice is { Error: true } && form.Items.Count == 1, "A bad file was not explained")));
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
            Check(queries.Active.Tab == "messages"
                && (queries.Active.Message.StartsWith("Completed: 1 row affected. Elapsed: ")
                    || queries.Active.Message.StartsWith("执行完成，影响 1 行。耗时 "))
                && context.SqlHistory.Items[0] is { Rows: 1, Outcome: SqlHistoryEntry.Changed }, "The changed rows or elapsed time are not shown: " + queries.Active.Message);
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

    private sealed class FileDesktop : IDesktopServices
    {
        public string? Path { get; set; }
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult(Path);
        public Task<string?> SaveAsync(string name, string extension) => Task.FromResult(Path);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
