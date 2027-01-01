using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DBUtil;
using Microsoft.Data.SqlClient;

/// <summary>Creating views and procedures.</summary>
internal static class NewDefinitionChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static string Refused(Action action)
    {
        try { action(); } catch (Exception ex) { return ex.Message + "|" + ex.Chinese(); }
        throw new Exception("Accepted");
    }
    private static async Task Until(Func<bool> reached, string message)
    {
        for (int i = 0; i < 1000 && !reached(); i++) await Task.Delay(10);
        Check(reached(), message);
    }
    private static async Task<WorkspaceController> Open(DatabaseConnectionInfo connection, string folder)
    {
        var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(Directory.CreateDirectory(folder).FullName, "store.db"));
        await workspace.Context.Database.ConnectAsync(connection); workspace.Context.State.DatabaseType = connection.DatabaseType;
        return workspace;
    }

    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        await test("New definitions quote the name and refuse text that is not one definition", () =>
        {
            var view = new DefinitionObject("View", "a]b", "My view"); var procedure = new DefinitionObject("Procedure", "dbo", "Run");
            Check(NewDefinition.Prepare(view, "SQLSERVER", " SELECT 1 AS Id; ") == "CREATE VIEW [a]]b].[My view] AS\nSELECT 1 AS Id;", "SQL Server view");
            Check(NewDefinition.Prepare(view with { Schema = "main", Name = "a\"b" }, "SQLITE", "WITH x AS (SELECT 1 AS Id) SELECT * FROM x") == "CREATE VIEW \"a\"\"b\" AS\nWITH x AS (SELECT 1 AS Id) SELECT * FROM x", "SQLite view");
            Check(NewDefinition.Prepare(procedure, "SQLSERVER", "@Id int AS BEGIN SELECT @Id; END").StartsWith("CREATE PROCEDURE [dbo].[Run]\n@Id int AS"), "Procedure");
            string View(string body, string type = "SQLSERVER") => Refused(() => NewDefinition.Prepare(view, type, body));
            foreach (string type in new[] { "SQLSERVER", "SQLITE" })
            {
                Check(View("CREATE VIEW X AS SELECT 1", type).Contains("自动加上"), "A complete statement: " + type);
                Check(View("DELETE FROM Items", type).Contains("SELECT 或 WITH"), "Not a query: " + type); View("", type); View("SELECT 1; DELETE FROM Items", type); View("SELECT 'x", type);
            }
            Check(View("SELECT Id FROM T ORDER BY Id").Contains("ORDER BY"), "Sorting"); View("SELECT 1 AS Id\nGO\nSELECT 2 AS Id");
            NewDefinition.Prepare(view, "SQLSERVER", "SELECT TOP 5 Id FROM T ORDER BY Id"); NewDefinition.Prepare(view, "SQLSERVER", "SELECT ROW_NUMBER() OVER (ORDER BY Id) AS N FROM T"); NewDefinition.Prepare(view, "SQLITE", "SELECT Id FROM T ORDER BY Id");
            foreach (string name in new[] { "", "a\nb", new string('x', 129) }) Refused(() => NewDefinition.Prepare(view with { Name = name }, "SQLSERVER", "SELECT 1 AS Id"));
            Refused(() => NewDefinition.Prepare(procedure with { Name = "#t" }, "SQLSERVER", "AS SELECT 1")); Refused(() => NewDefinition.Prepare(procedure, "SQLSERVER", "BEGIN SELECT 1 END"));
            string Script(string body, string name = "Run") => Refused(() => NewDefinition.Prepare(procedure with { Schema = "", Name = name }, "SQLITE", body));
            NewDefinition.Prepare(procedure with { Schema = "" }, "SQLITE", "AS SELECT 1");
            Check(Script("SELECT 1").Contains("AS"), "Missing AS"); Check(Script("CREATE PROC X AS SELECT 1").Contains("自动加上"), "Complete statement"); Script("AS"); Script("AS DECLARE @a INTEGER = 1;");
            Check(Script("AS DECLARE @a INTEGER = 1 SELECT @a").Contains("分号"), "Missing semicolon"); Check(Script("AS SELECT 1; DECLARE @a INTEGER; SELECT @a").Contains("DECLARE"), "Late DECLARE"); Check(Script("AS BEGIN SELECT 1; END").Contains("BEGIN"), "Block");
            foreach (string query in new[] { "SELECT @a = COUNT(*), @b = MAX(Id) FROM Items", "WITH x AS (SELECT 1 AS Id) SELECT @a = Id, @b = 2 FROM x", "IF @a = 0; select distinct @a = 1, @b = 2; END IF" })
                Check(Script("@a INTEGER, @b INTEGER AS " + query).Contains("SET (@a, @b) = SELECT"), "Assignment: " + query);
            foreach (string query in new[] { "SELECT (@a = 1)", "SELECT 1 WHERE @a = 1", "SELECT Id, @a = 1 FROM Items", "SELECT @a", "SET (@a) = SELECT COUNT(*) FROM Items; SELECT @a" })
                NewDefinition.Prepare(procedure with { Schema = "" }, "SQLITE", "@a INTEGER AS " + query);
            NewDefinition.Prepare(procedure with { Schema = "" }, "SQLITE", "@a INTEGER OUTPUT AS SET @a = 1; RETURN @a;");
            Script("@a INTEGER OUTPUT OUTPUT AS SELECT 1");
            Check(Script("@a hierarchyid AS SELECT 1").Contains("hierarchyid"), "Type"); Script("@a INTEGER, @A TEXT AS SELECT 1"); Script("@a INTEGER = 'x' AS SELECT @a"); Script("AS DROP TABLE Items"); Script("AS IF 1 = 1; SELECT 1");
            // Procedures are no longer files.
            foreach (string name in new[] { "a/b", "a:b", "CON", "a.", ".." }) NewDefinition.Prepare(procedure with { Schema = "", Name = name }, "SQLITE", "AS SELECT 1");
            return Task.CompletedTask;
        });
        await test("A new SQLite view is checked, never replaces an object, and is shown after a failed attempt is corrected", async () =>
        {
            string folder = Path.Combine(root, "new-definitions"), file = Path.Combine(Directory.CreateDirectory(folder).FullName, "views.db"), connection = "Data Source=" + file;
            using (var access = DbAccessFactory.Create(connection + ";FailIfMissing=False", "SQLITE")) access.ExecuteSql("CREATE TABLE Items(Id INTEGER, Name TEXT); INSERT INTO Items VALUES(1,'a'),(2,'b')");
            string[] Views() { using var access = DbAccessFactory.Create(connection, "SQLITE"); return access.ShowDbSchema().DefinitionObjects.Select(o => o.Name).ToArray(); }
            void Create(string name, string body, string options = "") { using var access = DbAccessFactory.Create(connection + options, "SQLITE"); access.CreateDefinition(new("View", "main", name), body); }
            Check(Refused(() => Create("ITEMS", "SELECT 1 AS Id")).Contains("已存在"), "Name of a table"); Check(Refused(() => Create("V", "SELECT Missing FROM Items")).Contains("Missing"), "Missing column"); Refused(() => Create("V", "SELECT * FROM Nothing"));
            Check(Refused(() => Create("V", "SELECT a.Id, b.Id FROM Items a JOIN Items b")).Contains("两列都叫 Id"), "Equal columns"); Refused(() => Create("V", "SELECT 1 AS Id", ";Read Only=True"));
            Check(Views().Length == 0, "A refused view was kept: " + string.Join(",", Views()));

            var workspace = await Open(new("SQLITE", connection, "Data"), folder); var context = workspace.Context;
            using var browser = new ObjectBrowserSession(workspace); await browser.BindAsync(); context.ObjectBrowser.Search = "Items";
            var run = browser.CreateAsync("View"); await Until(() => context.Dialogs.Current != null, "No window");
            var form = (NewDefinitionForm)context.Dialogs.Current!.Form!;
            Check(form is { Schemas.Count: 0, CanClose: true, Header: "CREATE VIEW \"…\" AS" }, "The empty form: " + form.Header);
            form.Name = " Second "; form.Body = "SELECT Nme FROM Items"; form.Review(); Check(form.ReviewSql!.StartsWith("CREATE VIEW \"Second\""), "Review: " + form.ReviewSql);
            await form.CreateAsync(); Check(form is { Created: null, ReviewSql: null, Body: "SELECT Nme FROM Items" } && form.Error!.Chinese().Contains("Nme"), "The failure lost the draft: " + form.Error);
            Check(!form.CanClose && !form.RequestClose() && form.ConfirmDiscard, "The draft can be lost"); form.ConfirmDiscard = false;
            form.Body = "SELECT Name FROM Items WHERE Id = 2"; form.Review(); await form.CreateAsync(); context.Dialogs.Complete(true); await run.WaitAsync(TimeSpan.FromSeconds(10));
            Check(browser.Selected is { Kind: "View", Name: "Second" } && browser.Preview is { RowCount: 1 } shown && shown.FormatGridCell(0, 0) == "b", "The new view is not shown: " + context.State.Status);
            Check(context.ObjectBrowser.Search == "" && context.State.Status == "View Second created." && context.Exports.Any(o => o.Name == "Second"), "The lists were not updated: " + context.State.Status);

            var saving = context.Definitions.CreateAsync("View", "  SELECT Id FROM Items\n"); await Until(() => context.Dialogs.Current != null, "No window from a query"); form = (NewDefinitionForm)context.Dialogs.Current!.Form!;
            Check(form is { Body: "SELECT Id FROM Items", CanClose: true }, "The query was not taken over"); context.Dialogs.Complete(false);
            Check(await saving == null && Views().SequenceEqual(["Second"]), "Canceling created something");
        });
        await test("A copied definition keeps its comments, columns and options, and gets the new name", () =>
        {
            string Copy(string kind, string type, string sql, bool quoted = true)
            {
                var copied = NewDefinition.Copy(new(kind, type == "SQLITE" ? "main" : "dbo", "Old"), type, new(sql) { QuotedIdentifier = quoted });
                Check(copied.QuotedIdentifier == quoted, "Settings lost"); return NewDefinition.Prepare(new(kind, type == "SQLITE" ? "main" : "s", "New"), type, copied.Body, copied);
            }
            Check(Copy("View", "SQLSERVER", "-- Sales\r\nCREATE OR ALTER VIEW [dbo].[Old] (A, [AS]) WITH SCHEMABINDING AS SELECT 1 AS X, 2 AS Y") == "CREATE VIEW [s].[New] (A, [AS]) WITH SCHEMABINDING AS\n-- Sales\nSELECT 1 AS X, 2 AS Y", "View");
            Check(Copy("View", "SQLSERVER", "CREATE VIEW Old (A) -- note\nAS SELECT 1") == "CREATE VIEW [s].[New] (A) -- note\nAS\nSELECT 1", "A comment hides AS");
            Check(Copy("Procedure", "SQLSERVER", "/* Old */\nCREATE PROC Old\n    @Id int = 1 AS SELECT \"text\", @Id", false) == "CREATE PROCEDURE [s].[New]\n/* Old */\n    @Id int = 1 AS SELECT \"text\", @Id", "Procedure");
            Check(Copy("View", "SQLITE", "CREATE VIEW \"Old\"(\"AS\") AS SELECT 'a;b' AS X") == "CREATE VIEW \"New\" (\"AS\") AS\nSELECT 'a;b' AS X", "SQLite view");
            Check(NewDefinition.Mentions("AS EXEC dbo.[old] 1", "Old") && !NewDefinition.Mentions("AS PRINT 'Old' -- Old", "Old"), "The old name");
            return Task.CompletedTask;
        });
        await test("A SQLite view can be copied, and is deleted only as confirmed", async () =>
        {
            string folder = Path.Combine(root, "copy-definitions"), connection = "Data Source=" + Path.Combine(Directory.CreateDirectory(folder).FullName, "copy.db");
            void Sql(string sql) { using var access = DbAccessFactory.Create(connection + ";FailIfMissing=False", "SQLITE"); access.ExecuteSql(sql); }
            Sql("CREATE TABLE Items(Id INTEGER, Name TEXT); INSERT INTO Items VALUES(1,'a'); CREATE VIEW Base(Number) AS SELECT Id FROM Items; CREATE VIEW Child AS SELECT Number FROM Base; CREATE VIEW Other AS SELECT 'Base' AS Text FROM Items; CREATE TRIGGER BaseInsert INSTEAD OF INSERT ON Base BEGIN INSERT INTO Items VALUES(new.Number, 'x'); END;");
            var workspace = await Open(new("SQLITE", connection, "Data"), folder); var context = workspace.Context;
            DefinitionObject[] Views() => context.Database.Schema!.DefinitionObjects.ToArray();
            using var browser = new ObjectBrowserSession(workspace); await browser.BindAsync(); await browser.SelectAsync(Views().Single(v => v.Name == "Base"));

            var copy = browser.CopySelectedAsync(); await Until(() => context.Dialogs.Current != null, "No window: " + context.State.Status); var form = (NewDefinitionForm)context.Dialogs.Current!.Form!;
            Check(form is { Name: "Base_copy", Body: "SELECT Id FROM Items", CanClose: true, UsesOriginal: false, ChineseTitle: "复制视图" } && form.Header == "CREATE VIEW \"Base_copy\" (Number) AS", "The copy: " + form.Name + form.Header + form.Body);
            form.Review(); await form.CreateAsync(); Check(form.Error == null, "Not copied: " + form.Error); context.Dialogs.Complete(true); await copy;
            Check(browser.Selected?.Name == "Base_copy" && browser.Preview is { RowCount: 1 }, "The copy is not shown"); Check(Views().Length == 4, "Views: " + Views().Length);

            await browser.SelectAsync(Views().Single(v => v.Name == "Base"));
            var drop = browser.DropSelectedAsync(); await Until(() => context.Dialogs.Current != null, "No question"); var question = context.Dialogs.Current!;
            Check(question.Danger && question.Sql!.Contains("SELECT Id") && question.Backup != null && question.ChineseMessage!.Contains("• Child") && question.ChineseMessage.Contains("• BaseInsert") && !question.ChineseMessage.Contains("Other"), "The question: " + question.ChineseMessage);
            context.Dialogs.Complete(false); await drop; Check(Views().Any(v => v.Name == "Base") && browser.Selected?.Name == "Base", "Canceling deleted the view");

            drop = browser.DropSelectedAsync(); await Until(() => context.Dialogs.Current != null, "No second question"); Sql("DROP VIEW Base; CREATE VIEW Base AS SELECT Name FROM Items");
            context.Dialogs.Complete(true); await Until(() => context.Dialogs.Current != null || drop.IsCompleted, "Hangs"); if (context.Dialogs.Current != null) context.Dialogs.Complete(true); await drop;
            using (var access = DbAccessFactory.Create(connection, "SQLITE")) Check(access.ReadDefinition(new("View", "main", "Base")).Sql.Contains("Name"), "A changed view was deleted");

            await context.RefreshSchemaAsync(); await browser.BindAsync(); await browser.SelectAsync(Views().Single(v => v.Name == "Base"));
            drop = browser.DropSelectedAsync(); await Until(() => context.Dialogs.Current != null, "No third question"); context.Dialogs.Complete(true); await drop;
            Check(browser.Selected == null && Views().All(v => v.Name != "Base") && context.State.Status == "View Base deleted.", "Not deleted: " + context.State.Status);
            Refused(() => { using var access = DbAccessFactory.Create(connection + ";Read Only=True", "SQLITE"); access.DropDefinition(new("View", "main", "Child"), "CREATE VIEW Child AS SELECT Number FROM Base"); });
        });
        await test("A SQLite procedure can be written, run, changed with its parameters, copied and deleted", async () =>
        {
            string folder = Path.Combine(root, "script-definitions"), file = Path.Combine(Directory.CreateDirectory(folder).FullName, "scripts.db"), connection = "Data Source=" + file;
            using (var access = DbAccessFactory.Create(connection + ";FailIfMissing=False", "SQLITE")) access.ExecuteSql("CREATE TABLE Items(Id INTEGER, Name TEXT, Price NUMERIC)");
            string Rows(string sql) { using var access = DbAccessFactory.Create(connection, "SQLITE"); return string.Join(" ", access.Rows(sql).Rows.Cast<System.Data.DataRow>().Select(row => string.Join("|", row.ItemArray))); }
            var workspace = await Open(new("SQLITE", connection, "Data"), folder); var context = workspace.Context; using var browser = new ObjectBrowserSession(workspace); await browser.BindAsync();
            DefinitionObject[] Procedures() => context.Database.Schema!.DefinitionObjects.Where(o => o.Kind == "Procedure").ToArray();
            async Task<NewDefinitionForm> Show(Task run) { await Until(() => context.Dialogs.Current != null || run.IsCompleted, "No window"); return (NewDefinitionForm)context.Dialogs.Current!.Form!; }

            var run = browser.CreateAsync("Procedure"); var form = await Show(run); Check(form is { IsScript: true, Schemas.Count: 0, CanClose: true } && form.Body.Contains("AS"), "The empty form");
            form.Name = "Add item"; form.Body = "    -- What to add\n    @Id INTEGER,\n    @Name TEXT = 'it''s', @Price DECIMAL = 1.25\nAS -- body\nDECLARE @Next INTEGER = @Id + 1;\n\n-- Two rows\nINSERT INTO Items VALUES(@Id, @Nme, @Price);\nIF @Id > 5;\n    INSERT INTO Items VALUES(@Next, 'next', NULL);\nEND IF;\n";
            form.Review(); Check(form.Error == null && form.ReviewSql!.StartsWith("CREATE PROCEDURE \"Add item\"\n"), "Review: " + form.Error); await form.CreateAsync();
            Check(form.Error?.Chinese().Contains("@Nme") == true && Rows("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '_datapie%'") == "0" && form.Body.Contains("@Nme"), "An unknown parameter was accepted: " + form.Error);
            string text = form.Body = form.Body.Replace("@Nme", "@Name"); form.Review(); await form.CreateAsync(); Check(form.Error == null, "Not created: " + form.Error); context.Dialogs.Complete(true); await run;
            var item = browser.Selected!; Check(item is { Kind: "Procedure", Name: "Add item", HasParameters: true } && Rows("SELECT COUNT(*) FROM Items") == "0", "The procedure is not selected, or it ran: " + context.State.Status);

            using var database = (SQLiteDbAccess)DbAccessFactory.Create(connection, "SQLITE");
            void Run(string name, params (string Name, object Value)[] values) => database.ExecuteProcedure(new("Procedure", "", name), database.ReadProcedureParameters(new("Procedure", "", name)), values.Select(v => new System.Data.SQLite.SQLiteParameter(v.Name, v.Value)).ToArray());
            Run("Add item", ("@Id", 5L)); Run("Add item", ("@Id", 7L), ("@Name", "x"), ("@Price", 2.75m));
            Check(Rows("SELECT Id, Name, Price FROM Items") == "5|it's|1.25 7|x|2.75 8|next|", "Rows: " + Rows("SELECT Id, Name, Price FROM Items"));
            Refused(() => database.CreateDefinition(new("Procedure", "", "ADD ITEM"), "AS SELECT 1")); Refused(() => { using var access = DbAccessFactory.Create(connection + ";Read Only=True", "SQLITE"); access.CreateDefinition(new("Procedure", "", "Other"), "AS SELECT 1"); });

            // Editing keeps every character, and may change the parameters.
            var original = database.ReadDefinition(item); Check(original.Sql == text && original.CanEdit, "The text differs: " + original.Sql);
            var editor = new DefinitionEditorSession(item, original, "test", (before, draft) => Task.FromResult(database.SaveDefinition(item, before, draft)), draft => SQLiteDefinitionValidator.Prepare(item, draft));
            editor.BeginEdit(); editor.Draft = text.Replace("@Price DECIMAL = 1.25", "@Price DECIMAL = 9, @Unit TEXT = 'kg'").Replace("VALUES(@Id, @Name", "VALUES(@Id, @Name || @Unit"); string changed = editor.Draft; editor.Review(); await editor.ConfirmSaveAsync();
            Check(!editor.Editing && database.ReadDefinition(item).Sql == changed && database.ReadProcedureParameters(item).Count == 4, "Not saved: " + editor.Error); Run("Add item", ("@Id", 1L)); Check(Rows("SELECT Name, Price FROM Items WHERE Id = 1") == "it'skg|9", "The changed procedure: " + Rows("SELECT Name, Price FROM Items WHERE Id = 1"));
            editor.BeginEdit(); editor.FormatDraft(); SQLiteDefinitionValidator.Prepare(item, editor.Draft);

            await browser.SelectAsync(item); run = browser.CopySelectedAsync(); form = await Show(run); Check(form is { Name: "Add item_copy", UsesOriginal: false } && form.Body == changed, "The copy: " + form.Body); form.Review(); await form.CreateAsync(); Check(form.Error == null, "Not copied: " + form.Error); context.Dialogs.Complete(true); await run;
            Check(Procedures().Length == 2, "Procedures: " + Procedures().Length);
            // A procedure without IF can also become a SQL Server script.
            // The example of the user guide.
            var guide = new DefinitionObject("Procedure", "", "指南"); database.ExecuteSql("CREATE TABLE 产品(编号 INTEGER, 单价 NUMERIC, 更新时间 DATETIME); INSERT INTO 产品(编号) VALUES(1),(2)");
            database.CreateDefinition(guide, "    @编号 INTEGER,\n    @单价 DECIMAL = 1.5\nAS\nDECLARE @今天 DATETIME = GETDATE();\n\nIF @单价 > 0;\n    UPDATE 产品 SET 单价 = @单价, 更新时间 = @今天 WHERE 编号 = @编号;\nELSE;\n    DELETE FROM 产品 WHERE 编号 = @编号;\nEND IF;\nSELECT * FROM 产品;");
            Run("指南", ("@编号", 1L)); Run("指南", ("@编号", 2L), ("@单价", 0m)); Check(Rows("SELECT 编号, 单价, 更新时间 IS NULL FROM 产品") == "1|1.5|0", "The guide example: " + Rows("SELECT 编号, 单价, 更新时间 IS NULL FROM 产品"));
            database.DropDefinition(guide, database.ReadDefinition(guide).Sql);
            // What the message about SELECT @n = … recommends.
            var count = new DefinitionObject("Procedure", "", "Count"); database.CreateDefinition(count, "AS DECLARE @n INTEGER = 0; SET (@n) = SELECT COUNT(*) FROM Items; UPDATE 产品 SET 单价 = @n + 100;"); Run("Count");
            Check(Rows("SELECT 单价 FROM 产品") == (100 + int.Parse(Rows("SELECT COUNT(*) FROM Items"))).ToString(), "The variable was not set: " + Rows("SELECT 单价 FROM 产品")); database.DropDefinition(count, database.ReadDefinition(count).Sql);
            // Decimals are numbers with and without IF. Text would be greater than any number.
            foreach (string sql in new[] { "UPDATE 产品 SET 单价 = @p WHERE 20 / 2 > @p;", "IF 20 / 2 > @p; UPDATE 产品 SET 单价 = @p; END IF;" })
            {
                var number = new DefinitionObject("Procedure", "", "Number"); database.CreateDefinition(number, "@p DECIMAL AS " + sql); database.ExecuteSql("UPDATE 产品 SET 单价 = 0");
                Run("Number", ("@p", 10.5m)); Check(Rows("SELECT 单价 FROM 产品") == "0", "10 > 10.5: " + sql); Run("Number", ("@p", 2.5m)); Check(Rows("SELECT 单价 FROM 产品") == "2.5", "10 > 2.5: " + sql);
                Run("Number", ("@p", -123456789012345678m)); Check(Rows("SELECT CAST(单价 AS TEXT) FROM 产品") == "-123456789012345678", "A long number: " + Rows("SELECT CAST(单价 AS TEXT) FROM 产品"));
                database.DropDefinition(number, database.ReadDefinition(number).Sql);
            }
            var plain = new DefinitionObject("Procedure", "", "Plain"); database.CreateDefinition(plain, "@Unit TEXT = 'kg' AS DECLARE @n INTEGER = 2; UPDATE Items SET Name = @Unit WHERE Id = @n;");
            var issues = new List<MigrationIssue>(); using var plainDb = new System.Data.SQLite.SQLiteConnection(connection); plainDb.Open(); var server = SQLiteProcedureScripts.SqlServerDefinitions(plainDb, issues); Check(server.Count == 1 && server[0].Contains("@Unit NVARCHAR(MAX) = N'kg'") && server[0].Contains("DECLARE @n BIGINT = 2;"), "SQL Server script: " + string.Join(" / ", server.Concat(issues.Select(i => i.ToString()))));
            database.DropDefinition(plain, database.ReadDefinition(plain).Sql);
            var outputs = new DefinitionObject("Procedure", "", "WithOutput");
            database.CreateDefinition(outputs, "@a INTEGER OUTPUT AS SET @a = 42; RETURN 7;");
            var fields = database.ReadProcedureParameters(outputs);
            var result = database.ExecuteProcedure(outputs, fields, []);
            Check(fields.Single().Direction == System.Data.ParameterDirection.InputOutput && result.ReturnValue == 7 &&
                Equals(result.Outputs["@a"], 42L), "SQLite return code or output parameter was lost");
            database.DropDefinition(outputs, database.ReadDefinition(outputs).Sql);

            await browser.SelectAsync(Procedures().Single(p => p.Name == "Add item")); run = browser.DropSelectedAsync(); await Until(() => context.Dialogs.Current != null, "No question"); var question = context.Dialogs.Current!;
            Check(question.Backup != null && question.Sql == changed && question.ChineseMessage!.Contains("中删除存储过程") && question.ChineseMessage.Contains("找回"), "The question: " + question.ChineseMessage); context.Dialogs.Complete(true); await run;
            Check(Procedures().Single().Name == "Add item_copy" && browser.Selected == null && Rows("SELECT definition LIKE '%@Unit%' FROM _datapie_procedure_history ORDER BY id DESC LIMIT 1") == "1" && !Directory.Exists(Path.Combine(folder, "StoredProcedures")) && context.Database.Schema!.Tables.All(t => !t.Name.StartsWith("_datapie")), "Not deleted, or no copy was kept: " + context.State.Status);
        });
        await test("Copies of converted SQLite procedures calculate the same values", () =>
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "copy-converted")).FullName, "converted.db"), connection = "Data Source=" + path; System.Data.SQLite.SQLiteConnection.CreateFile(path);
            Proc Procedure(string name, string sql) => new() { Name = name, SchemaName = "dbo", CreateSql = $"CREATE PROC dbo.{name} {sql}" };
            var procedures = new List<Proc>
            {
                Procedure("Month", "AS BEGIN DECLARE @y int = YEAR(GETDATE()) DECLARE @m int = MONTH(GETDATE()) - 1 IF @m = 0 SET @y = @y - 1 IF @m = 0 SET @m = 12 SELECT @y * 100 + @m END"),
                Procedure("Later", "AS DECLARE @y int, @m int; SET @y = YEAR(GETDATE()); SET @m = MONTH(GETDATE()) - 1; IF @m = 0 SET @y = @y - 1; DECLARE @old int = @y; IF @m = 0 SET @m = 12; SET @y = @y + 1; SELECT @old, @m, @y"),
                Procedure("Values", "@id int = 3, @name nvarchar(4) = N'a''bcdef', @d datetime = '2026-01-05' AS DECLARE @next int = @id + 2, @rate decimal(9, 2) = -1.5, @none varchar(5), @now datetime = GETDATE(); SELECT @next, @name, @rate, @d, @none, @now"),
                Procedure("Part", "AS SELECT 1; EXEC dbo.Other")
            };
            using var db = new System.Data.SQLite.SQLiteConnection(connection); db.Open(); SQLiteProcedureScripts.Export(db, new DbSchema { Tables = new(), Procedures = procedures });
            string Run(string name, DateTime now)
            {
                var script = SQLiteProcedureScripts.Load(db, name); var rows = new List<string>(); using var transaction = db.BeginTransaction();
                SQLiteProcedureScripts.RunAt(db, transaction, script.Definition, [], now, reader => { while (reader.Read()) rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader[i], System.Globalization.CultureInfo.InvariantCulture)))); });
                return string.Join(" ", rows);
            }
            foreach (var name in procedures.Select(p => p.Name))
            {
                SQLiteProcedureScripts.Create(db, name + "2", SQLiteProcedureScripts.ReadDefinition(db, name).Sql);
                foreach (var now in new[] { new DateTime(2026, 1, 31, 8, 5, 6), new DateTime(2026, 7, 1), new DateTime(2026, 12, 15) }) Check(Run(name, now) == Run(name + "2", now), $"{name} differs: {Run(name, now)} / {Run(name + "2", now)}\n" + SQLiteProcedureScripts.ReadDefinition(db, name).Sql);
            }
            Check(Run("Month2", new(2026, 1, 5)) == "202512" && SQLiteProcedureScripts.List(db).Count == 8, "The copies: " + Run("Month2", new(2026, 1, 5)));
            Check(SQLiteProcedureScripts.List(db).Single(p => p.Name == "Part2").ScriptWarning!.Length > 0, "A partial copy looks complete");
            // Their parameters can be changed like those of other procedures.
            var month = SQLiteProcedureScripts.ReadDefinition(db, "Month"); var saved = SQLiteProcedureScripts.SaveDefinition(db, "Month", month, "@more INTEGER = 5 " + month.Sql); Check(SQLiteProcedureScripts.Load(db, "Month").Parameters.Single().Name == "@more" && Run("Month", new(2026, 1, 5)) == "202512", "New parameters: " + saved.Sql);
            return Task.CompletedTask;
        });
        if (TestServer.Connection() is { Length: > 0 } server) await test("New SQL Server views and procedures use the chosen schema and never replace an object", async () =>
        {
            string name = "DataPieNew_" + Guid.NewGuid().ToString("N")[..8], cs = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
            using var master = new SqlConnection(server); master.Open();
            void Master(string sql) { using var command = new SqlCommand(sql, master); command.ExecuteNonQuery(); }
            Master($"CREATE DATABASE [{name}]");
            try
            {
                using (var access = DbAccessFactory.Create(cs, "SQLSERVER")) access.ExecuteSql("CREATE TABLE Items(Id int, Name nvarchar(20))\nGO\nCREATE SCHEMA sales\nGO\nCREATE PROC Taken AS SELECT 1 AS Old");
                void Create(string kind, string schema, string item, string body) { using var access = DbAccessFactory.Create(cs, "SQLSERVER"); access.CreateDefinition(new(kind, schema, item), body); }
                Check(Refused(() => Create("View", "dbo", "taken", "SELECT 1 AS Id")).Contains("已存在"), "Existing name"); Check(Refused(() => Create("View", "none", "V", "SELECT 1 AS Id")).Contains("架构"), "Missing schema");
                Check(Refused(() => Create("View", "dbo", "V", "SELECT COUNT(*) FROM Items")).Contains("没有名称"), "Column without a name"); Check(Refused(() => Create("View", "dbo", "V", "SELECT a.Id, b.Id FROM Items a CROSS JOIN Items b")).Contains("两列都叫 Id"), "Equal columns");
                Check(Refused(() => Create("View", "dbo", "V", "SELECT Missing FROM Items")).Contains("找不到列 Missing"), "Missing column"); Check(Refused(() => Create("Procedure", "dbo", "P", "AS SELECT FROM")).Contains("语法错误"), "Syntax");

                var workspace = await Open(new("SQLSERVER", cs, "Server"), Path.Combine(root, "new-server")); var context = workspace.Context;
                using var browser = new ObjectBrowserSession(workspace); await browser.BindAsync();
                var run = browser.CreateAsync("Procedure"); await Until(() => context.Dialogs.Current != null, "No window: " + context.State.Status); var form = (NewDefinitionForm)context.Dialogs.Current!.Form!;
                Check(form.Schemas.SequenceEqual(["dbo", "sales"]) && form.Schema == "dbo", "Schemas: " + string.Join(",", form.Schemas));
                form.Schema = "sales"; form.Name = "Taken"; form.Review(); Check(form.Error == null, "The template is invalid: " + form.Error);
                form.Body = "    @Id int = 1\nAS\nBEGIN\n    SET NOCOUNT ON;\n    INSERT Items VALUES(@Id, 'x');\nEND"; form.Review(); await form.CreateAsync(); Check(form.Error == null, "Not created: " + form.Error);
                context.Dialogs.Complete(true); await run;
                Check(browser.Selected is { Schema: "sales", Name: "Taken", HasParameters: true }, "The new procedure is not selected: " + context.State.Status);
                using var check = DbAccessFactory.Create(cs, "SQLSERVER"); Check(Convert.ToInt32(check.Rows("SELECT COUNT(*) FROM Items").Rows[0][0]) == 0, "Creating ran the procedure");
                Create("View", "sales", "Top items", "SELECT TOP 5 Id FROM dbo.Items ORDER BY Id;"); Check(check.Rows("SELECT * FROM sales.[Top items]").Rows.Count == 0, "The view cannot be read");

                // Copies keep settings, and deleting names what uses the object.
                check.ExecuteSql("SET QUOTED_IDENTIFIER OFF\nGO\nCREATE PROC dbo.Loop @n int AS IF @n > 0 EXEC Loop 0; SELECT \"text\" AS T\nGO\nSET QUOTED_IDENTIFIER ON\nGO\nCREATE PROC dbo.Caller AS EXEC Loop 1\nGO\nCREATE VIEW dbo.Bound WITH SCHEMABINDING AS SELECT Id FROM dbo.Items\nGO\nCREATE VIEW dbo.Upper WITH SCHEMABINDING AS SELECT Id FROM dbo.Bound\nGO\nCREATE PROC dbo.Secret WITH ENCRYPTION AS SELECT 1 AS One");
                await context.RefreshSchemaAsync(); await browser.BindAsync(); DefinitionObject Find(string item) => context.Database.Schema!.DefinitionObjects.Single(o => o.Name == item && o.Schema == "dbo");
                await browser.SelectAsync(Find("Loop")); run = browser.CopySelectedAsync(); await Until(() => context.Dialogs.Current != null, "No copy window"); form = (NewDefinitionForm)context.Dialogs.Current!.Form!;
                Check(form is { Name: "Loop_copy", Schema: "dbo", UsesOriginal: true }, "The copied procedure: " + form.Name); form.Review(); await form.CreateAsync(); Check(form.Error == null, "Not copied: " + form.Error); context.Dialogs.Complete(true); await run;
                Check(!check.ReadDefinition(Find("Loop_copy")).QuotedIdentifier && check.ReadDefinition(Find("Loop_copy")).AnsiNulls && check.Rows("EXEC dbo.Loop_copy 0").Rows[0][0] is "text", "The settings of the copy differ");
                Check(check.ReadUses(Find("Loop")).Users.SequenceEqual(["dbo.Caller", "dbo.Loop_copy"]), "Users: " + string.Join(",", check.ReadUses(Find("Loop")).Users));
                async Task Drop(string item)
                {
                    await browser.SelectAsync(Find(item)); var drop = browser.DropSelectedAsync(); await Until(() => context.Dialogs.Current != null, "No question"); var question = context.Dialogs.Current!;
                    Check(question.Backup == null && (item == "Secret" ? question.Sql == null && question.ChineseMessage!.Contains("加密") : question.Sql != null), "The question: " + question.ChineseMessage);
                    context.Dialogs.Complete(true); await drop; Check(context.Database.Schema!.DefinitionObjects.All(o => o.Name != item), item + " is still there: " + context.State.Status);
                }
                await Drop("Loop"); await Drop("Secret");
                string bound = Refused(() => check.DropDefinition(Find("Bound"), check.ReadDefinition(Find("Bound")).Sql)); Check(bound.Contains("绑定") && bound.Contains("Upper"), "Bound view: " + bound);
                await Drop("Upper"); await Drop("Bound");
            }
            finally { SqlConnection.ClearAllPools(); Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
        });
    }
}
