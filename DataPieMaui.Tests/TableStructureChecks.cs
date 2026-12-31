using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DBUtil;
using Microsoft.Data.SqlClient;

internal static class TableStructureChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Rejects(Action action, string message, string? contains = null)
    {
        try { action(); }
        catch (Exception ex) { Check(contains == null || ex.Message.Contains(contains, StringComparison.OrdinalIgnoreCase), message + ": " + ex.Message); return; }
        throw new Exception(message);
    }

    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        root = Path.Combine(root, "structure"); Directory.CreateDirectory(root);
        string path = Path.Combine(root, "shop.db");
        string connection = new DBConfig { ProviderName = "SQLITE", DataBase = path }.GetConstring();
        SQLiteConnection.CreateFile(path);
        object? Query(string sql, string? target = null)
        {
            using var db = new SQLiteConnection(target ?? connection); db.Open();
            using var command = new SQLiteCommand(sql, db); return command.ExecuteScalar();
        }
        Column Read(string table, string column) { using var access = (SQLiteDbAccess)DbAccessFactory.Create(connection, "SQLITE"); return access.ReadSchemaColumns(table).Single(c => c.Name == column); }
        ColumnSpec Spec(Column c, string? name = null, string? type = null, bool? nullable = null, string? value = null)
            => new(name ?? c.Name, type ?? c.Type, nullable ?? c.IsNullable, value ?? c.Default!);
        Query("""
            CREATE TABLE Customers(Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT);
            CREATE TABLE Orders (
              Id INTEGER PRIMARY KEY AUTOINCREMENT, -- key, not a (column)
              CustomerId INTEGER CONSTRAINT fk REFERENCES Customers(Id) ON DELETE SET NULL,
              "Unit, Price" DECIMAL(10, 2) CONSTRAINT nn NOT NULL ON CONFLICT ABORT DEFAULT (1 + (2)) CHECK ("Unit, Price" >= 0),
              Code TEXT DEFAULT 'a,b' COLLATE NOCASE,
              Double INTEGER GENERATED ALWAYS AS (Id * 2) VIRTUAL,
              UNIQUE (Code, CustomerId)
            );
            CREATE TABLE Lines(OrderId INTEGER REFERENCES Orders(Id) ON DELETE CASCADE);
            CREATE TABLE Log(Text TEXT);
            CREATE INDEX IX_Code ON Orders(Code DESC) WHERE Code IS NOT NULL;
            CREATE TRIGGER OrderAdded AFTER INSERT ON Orders BEGIN INSERT INTO Log VALUES(new.Code); END;
            CREATE VIEW OrderCodes AS SELECT Id, Code FROM Orders;
            INSERT INTO Customers(Name) VALUES('A');
            INSERT INTO Orders(CustomerId,"Unit, Price",Code) VALUES(1,5,'12'),(1,6,'13'),(NULL,7,'14');
            INSERT INTO Lines VALUES(1),(2);
            DELETE FROM Orders WHERE Id=3;
            """);
        var orders = new TableStructure(connection, "SQLITE", null, "Orders");

        await test("SQLite backup is a verified copy, never overwrites and leaves no partial file", () =>
        {
            Query("PRAGMA journal_mode=WAL");
            using var writer = new SQLiteConnection(connection); writer.Open();
            using (var insert = new SQLiteCommand("INSERT INTO Log VALUES('in wal')", writer)) insert.ExecuteNonQuery();
            var now = new DateTime(2026, 1, 2, 3, 4, 5);
            string first = SQLiteBackup.Create(connection, now), second = SQLiteBackup.Create(connection, now);
            Check(Path.GetFileName(first) == "shop.backup-20260102-030405.db" && Path.GetFileName(second) == "shop.backup-20260102-030405-2.db", "Unexpected backup name");
            string copy = new DBConfig { ProviderName = "SQLITE", DataBase = first }.GetConstring();
            Check(Convert.ToInt64(Query("SELECT COUNT(*) FROM Log WHERE Text='in wal'", copy)) == 1 && Convert.ToInt64(Query("SELECT COUNT(*) FROM Orders", copy)) == 2, "Backup missed committed rows");
            Check(!Directory.GetFiles(root).Any(f => f.Contains(".partial")), "Partial backup left behind");
            Rejects(() => SQLiteBackup.Create("Data Source=" + Path.Combine(root, "none.db"), now), "Missing database was backed up");
            Check(!File.Exists(Path.Combine(root, "none.db")), "Backup created the missing source");
            return Task.CompletedTask;
        });
        await test("SQLCipher backup stays encrypted with the same password", () =>
        {
            string cipher = Path.Combine(root, "cipher.db"), password = "p;'w";
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = cipher, Password = password, Pooling = false }.ToString()))
            { db.Open(); using var create = db.CreateCommand(); create.CommandText = "CREATE TABLE T(A INTEGER, B TEXT); INSERT INTO T VALUES(1,'x')"; create.ExecuteNonQuery(); }
            string secret = new DBConfig { ProviderName = "SQLITE", DataBase = cipher, UserPwd = password }.GetConstring();
            string backup = SQLiteBackup.Create(secret, DateTime.Now);
            Check(!System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(backup), 0, 16).StartsWith("SQLite format"), "Backup was not encrypted");
            using (var access = DbAccessFactory.Create(new DBConfig { ProviderName = "SQLITE", DataBase = backup, UserPwd = password }.GetConstring(), "SQLITE"))
            using (var data = access.Rows("SELECT A FROM T")) Check(data.Rows.Count == 1, "Encrypted backup could not be read");
            // Column changes use the same connection rules.
            var structure = new TableStructure(secret, "SQLITE", null, "T");
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(secret, "SQLITE"))
            {
                structure.Execute(structure.EditColumn(access.ReadSchemaColumns("T")[1], new("B", "VARCHAR(20)", false, "'y'")));
                structure.Execute(structure.CreateIndex("IX_T", [new("B")], true));
                var column = access.ReadSchemaColumns("T")[1];
                Check(column.Type == "VARCHAR(20)" && !column.IsNullable && column.Default == "'y'" && structure.ReadIndexes().Single().Unique, "Encrypted table was not changed");
            }
            return Task.CompletedTask;
        });
        await test("SQLite column edits rebuild the table without losing rows, relations, indexes, triggers or automatic IDs", () =>
        {
            var plan = orders.EditColumn(Read("Orders", "Unit, Price"), new("Price", "REAL", true, ""));
            Check(plan.Destructive && plan.Sql.Contains("-- key, not a (column)") && plan.Sql.Contains("RENAME COLUMN"), "Plan does not show the rebuilt definition");
            orders.Execute(plan);
            var price = Read("Orders", "Price");
            Check(price.Type == "REAL" && price.IsNullable && price.Default == "", "Column was not redefined");
            Check(Convert.ToDouble(Query("SELECT SUM(Price) FROM Orders")) == 11 && Convert.ToInt64(Query("SELECT COUNT(*) FROM Lines")) == 2, "Rows or child rows were lost");
            Check(((string)Query("SELECT sql FROM sqlite_schema WHERE name='Lines'")!).Contains("REFERENCES Orders(Id)") && Convert.ToInt64(Query("SELECT COUNT(*) FROM pragma_foreign_key_check")) == 0, "Foreign key was changed");
            Rejects(() => Query("INSERT INTO Orders(Price) VALUES(-1)"), "CHECK constraint was lost", "CHECK");
            long log = Convert.ToInt64(Query("SELECT COUNT(*) FROM Log"));
            Query("INSERT INTO Orders(CustomerId,Price,Code) VALUES(1,1,'n')");
            Check(Convert.ToInt64(Query("SELECT MAX(Id) FROM Orders")) == 4 && Convert.ToInt64(Query("SELECT COUNT(*) FROM Log")) == log + 1, "Automatic ID was reused or the trigger was lost");
            Check(orders.ReadIndexes().Any(i => i is { Name: "IX_Code", Details: "WHERE" } && i.Columns.Single() == new IndexColumn("Code", true)), "Filtered index was lost");
            Check(Convert.ToInt64(Query("SELECT COUNT(*) FROM OrderCodes")) == 3 && Convert.ToInt64(Query("SELECT Double FROM Orders WHERE Id=2")) == 4, "View or generated column was lost");
            Check(Convert.ToInt64(Query("SELECT COUNT(*) FROM sqlite_schema WHERE name LIKE 'datapie_new_%'")) == 0, "Temporary table remained");
            return Task.CompletedTask;
        });
        await test("SQLite column edits reject lossy conversions and roll back completely", () =>
        {
            string before = (string)Query("SELECT group_concat(sql) FROM sqlite_schema")!;
            Query("UPDATE Orders SET Code='00123' WHERE Id=1");
            var code = Read("Orders", "Code");
            Rejects(() => orders.Execute(orders.EditColumn(code, Spec(code, type: "INTEGER"))), "Leading zeros were removed", "leading zeros");
            Query("UPDATE Orders SET Code='110101199001011234' WHERE Id=1");
            Rejects(() => orders.Execute(orders.EditColumn(code, Spec(code, type: "NUMERIC"))), "Long number was converted", "leading zeros");
            Query("UPDATE Orders SET Code='abc' WHERE Id=1");
            Rejects(() => orders.Execute(orders.EditColumn(code, Spec(code, type: "INTEGER"))), "Text was mixed into numbers", "not numbers");
            foreach (string date in new[] { "2026/1/31", "", "N/A" })
            {
                Query($"UPDATE Orders SET Code='{date}' WHERE Id=1"); Query("UPDATE Orders SET Code='2026-01-31 08:30:0' || Id WHERE Id<>1");
                foreach (string type in new[] { "DATE", "DATETIME", "TIME" })
                    Rejects(() => orders.Execute(orders.EditColumn(code, Spec(code, type: type))), "An unreadable date was accepted", date.Length == 0 ? "1 value is not a date that SQLite can read, such as empty text" : $"1 value is not a date that SQLite can read, for example \"{date}\"");
            }
            Query("UPDATE Orders SET Code='x' || Id WHERE Id<>1");
            Query("UPDATE Orders SET Code=NULL WHERE Id=1");
            Rejects(() => orders.Execute(orders.EditColumn(code, Spec(code, nullable: false))), "NULL rows were accepted", "no value");
            Check((string)Query("SELECT group_concat(sql) FROM sqlite_schema")! == before && Query("SELECT Code FROM Orders WHERE Id=1") is DBNull, "Failed edit changed the database");
            Query("UPDATE Orders SET Code='9' WHERE Id=1"); Query("UPDATE Orders SET Code=Id+11 WHERE Id<>1");
            string numbers = (string)Query("SELECT group_concat(Code) FROM Orders")!;
            Query("CREATE TABLE Days(Id INTEGER PRIMARY KEY, D TEXT)"); Query("INSERT INTO Days VALUES(1,'2026-01-31'),(2,'2026-01-31 08:30:00'),(3,'20260131'),(4,NULL)");
            var days = new TableStructure(connection, "SQLITE", null, "Days"); var day = Read("Days", "D");
            days.Execute(days.EditColumn(day, Spec(day, type: "DATETIME")));
            Check(Convert.ToInt32(Query("SELECT COUNT(D) FROM Days")) == 3 && Query("SELECT D FROM Days WHERE Id=2") is DateTime { Hour: 8 }, "Readable dates were refused or changed"); Query("DROP TABLE Days");
            Check((string)Query("SELECT group_concat(Code) FROM Orders")! == numbers, "Another table changed");
            orders.Execute(orders.EditColumn(code, Spec(code, type: "INTEGER", nullable: false, value: "0")));
            Check((string)Query("SELECT typeof(Code) FROM Orders WHERE Id=1")! == "integer" && Read("Orders", "Code") is { IsNullable: false, Default: "0" }, "Safe conversion failed");
            var id = Read("Orders", "Id");
            Rejects(() => orders.EditColumn(id, Spec(id, type: "TEXT")), "Primary key type was editable", "only be renamed");
            Rejects(() => orders.EditColumn(code, Spec(code)), "Empty edit was accepted", "Nothing");
            var stale = orders.EditColumn(Read("Orders", "Code"), new("Code", "TEXT", false, "0"));
            Query("ALTER TABLE Orders ADD COLUMN Later TEXT");
            Rejects(() => orders.Execute(stale), "A stale plan dropped a new column", "changed");
            return Task.CompletedTask;
        });
        await test("SQLite columns and indexes can be added, renamed and removed", () =>
        {
            orders.Execute(orders.AddColumn(new("Status", "TEXT", false, "'New'")));
            Check((string)Query("SELECT Status FROM Orders WHERE Id=1")! == "New", "Existing rows did not receive the default");
            Rejects(() => orders.AddColumn(new("X", "TEXT", false, "")), "Required column without a default was accepted", "default");
            Rejects(() => orders.AddColumn(new("X", "TEXT, Y INTEGER", true, "")), "Type injection was accepted", "data type");
            Rejects(() => orders.AddColumn(new("X", "TEXT NOT NULL", true, "")), "Constraint in type was accepted", "data type");
            foreach (string bad in new[] { "'open", "1) --", "1; DROP TABLE Orders", "(1", "1 -- x" }) Rejects(() => orders.AddColumn(new("X", "TEXT", true, bad)), "Invalid default accepted: " + bad, "default");
            Check(TableStructure.CheckedDefault("-1") == "-1" && TableStructure.CheckedDefault("datetime('now')") == "(datetime('now'))" && TableStructure.CheckedDefault("(1)+(2)") == "((1)+(2))" && TableStructure.CheckedDefault("N'x'") == "N'x'", "Default expression was not normalized");
            orders.Execute(orders.CreateIndex("IX_Status", [new("Status"), new("Price", true)], false));
            Check(orders.ReadIndexes().Single(i => i.Name == "IX_Status").Columns.SequenceEqual([new("Status"), new("Price", true)]), "Index columns are wrong");
            Rejects(() => orders.Execute(orders.DropColumn("Status")), "Indexed column was removed");
            var status = Read("Orders", "Status");
            orders.Execute(orders.EditColumn(status, Spec(status, name: "State")));
            Check(orders.ReadIndexes().Single(i => i.Name == "IX_Status").Columns[0].Name == "State", "Index did not follow the renamed column");
            orders.Execute(orders.DropIndex(orders.ReadIndexes().Single(i => i.Name == "IX_Status")));
            orders.Execute(orders.DropColumn("State"));
            Rejects(() => Read("Orders", "State"), "Column was not removed");
            var unique = orders.ReadIndexes().Single(i => i.Constraint == "UNIQUE");
            Rejects(() => orders.DropIndex(unique), "Constraint index was removable", "constraint");
            Rejects(() => orders.Execute(orders.DropColumn("Code")), "Column used by a constraint or view was removed");
            Rejects(() => orders.CreateIndex("I", [new("Code"), new("code")], false), "Duplicate index columns accepted", "once");
            // Column definitions without a type, and tables without rowid.
            Query("CREATE TABLE Bare(K TEXT PRIMARY KEY, V, `W` DEFAULT 5) WITHOUT ROWID; INSERT INTO Bare VALUES('k','1','2')");
            var bare = new TableStructure(connection, "SQLITE", null, "Bare");
            bare.Execute(bare.EditColumn(Read("Bare", "V"), new("V", "INTEGER", false, "7")));
            bare.Execute(bare.EditColumn(Read("Bare", "W"), new("W", "TEXT", true, "5")));
            Check(Read("Bare", "V") is { Type: "INTEGER", IsNullable: false, Default: "7" } && Read("Bare", "W") is { Type: "TEXT", Default: "5" }, "Untyped columns were not redefined");
            Check(((string)Query("SELECT sql FROM sqlite_schema WHERE name='Bare'")!).EndsWith("WITHOUT ROWID") && (string)Query("SELECT typeof(V) FROM Bare")! == "integer", "Table options or rows were lost");
            return Task.CompletedTask;
        });
        await test("Structure page confirms the SQL, backs up first, keeps rejected input and stays on the table", async () =>
        {
            Query("CREATE TABLE Ui(Id INTEGER PRIMARY KEY, Code TEXT); INSERT INTO Ui VALUES(1,'x')");
            var workspace = new WorkspaceController(new NoDesktop(), Path.Combine(root, "store.db"));
            var context = workspace.Context;
            await context.Database.ConnectAsync(new("SQLITE", connection, "shop"));
            await context.RefreshSchemaAsync();
            int Backups() => Directory.GetFiles(root, "shop.backup-*").Length;
            async Task<WorkspaceDialog> Dialog()
            {
                for (int i = 0; i < 500 && context.Dialogs.Current == null; i++) await Task.Delay(10);
                return context.Dialogs.Current ?? throw new Exception("Dialog did not open");
            }
            using var page = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace);
            var item = new DefinitionObject("Table", "main", "Ui");
            await Microsoft.AspNetCore.Components.Dispatcher.CreateDefault().InvokeAsync(async () =>
            {
                await page.SelectAsync(item);
                await page.ToggleStructureAsync();
                int before = Backups();
                var edit = page.EditColumnAsync(Read("Ui", "Code"));
                var form = (StructureForm)(await Dialog()).Form!;
                form.Type = "INTEGER"; context.Dialogs.Complete(true);
                var confirm = await Dialog();
                Check(confirm.Sql!.Contains("CREATE TABLE") && confirm.Backup is { Enabled: false }, "SQL or an unselected backup was not offered");
                confirm.Backup!.Enabled = true;
                context.Dialogs.Complete(true);
                var again = await Dialog();
                Check(ReferenceEquals(again.Form, form) && form.Error!.Contains("not a number") && form.ChineseError!.Contains("不是数字") && Backups() == before + 1, "Rejected input was lost or the backup was skipped");
                form.Type = "VARCHAR(9)"; context.Dialogs.Complete(true);
                Check((await Dialog()).Backup == null, "A retry offered a second backup");
                context.Dialogs.Complete(true);
                await edit.WaitAsync(TimeSpan.FromSeconds(10));
                Check(Read("Ui", "Code").Type == "VARCHAR(9)" && context.ObjectBrowser.Selected == item && context.State.Status.Contains("completed. Backup:"), "Edit, selection or status is wrong: " + context.State.Status);

                var add = page.AddIndexAsync();
                form = (StructureForm)(await Dialog()).Form!;
                form.IndexColumns[0].Name = "Code"; context.Dialogs.Complete(true);
                Check((await Dialog()) is { Backup: null, Sql: var sql } && sql!.Contains("\"IX_Ui_Code\""), "Index name was not suggested");
                context.Dialogs.Complete(false);
                Check((await Dialog()).Form == form, "Going back did not return to the form");
                context.Dialogs.Complete(false); await add.WaitAsync(TimeSpan.FromSeconds(10));
                Check(context.State.Status.EndsWith("canceled."), "Cancellation was not reported");

                var clear = context.TableActions.ClearAsync(context.Database.Schema!.Tables.Single(t => t.Name == "Ui"));
                Check((await Dialog()).Backup is { Enabled: false }, "Backup was selected by default"); int count = Backups();
                context.Dialogs.Complete(true); await clear.WaitAsync(TimeSpan.FromSeconds(10));
                Check(Backups() == count && Convert.ToInt64(Query("SELECT COUNT(*) FROM Ui")) == 0, "Declined backup was created or the table was not cleared");
                await context.Structure.BackupDatabaseAsync();
                Check(Backups() == count + 1 && context.State.Status.Contains("shop.backup-"), "One-click backup failed");
            });
        });
        await test("Objects that may use a SQLite table or column are named before the change, and broken procedures are found", async () =>
        {
            string file = Path.Combine(root, "uses.db"); SQLiteConnection.CreateFile(file); string db = new DBConfig { ProviderName = "SQLITE", DataBase = file }.GetConstring();
            Query("""
                CREATE TABLE Items(Id INTEGER PRIMARY KEY, Name TEXT, Stock INTEGER); CREATE TABLE Other(Stock INTEGER);
                CREATE VIEW Low AS SELECT Id, stock FROM items; CREATE VIEW Everything AS SELECT * FROM Items; CREATE VIEW Elsewhere AS SELECT Stock FROM Other;
                CREATE TRIGGER Own AFTER INSERT ON Items BEGIN UPDATE Items SET Stock = 0 WHERE Id = new.Id AND Stock IS NULL; END;
                """, db);
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(db, "SQLITE"))
            {
                void Create(string name, string text) => access.CreateDefinition(new("Procedure", "", name), text);
                Create("Refill", "@id INTEGER AS UPDATE Items SET Stock = 100 WHERE Id = @id;"); Create("Names", "@Stock INTEGER AS SELECT Name, COUNT(*) FROM Items WHERE Id = @Stock;"); Create("Insert", "AS INSERT INTO Items VALUES(1, 'a', 2);"); Create("OtherStock", "AS SELECT Stock FROM Other;");
                var items = new TableStruct { Name = "Items" }; string Uses(ColumnChange? change) => string.Join(",", access.ReadUses(items, change).Users) + "|" + string.Join(",", access.ReadUses(items, change).Triggers);
                Check(Uses(null) == "Everything,Low,Insert,Names,Refill|Own", "Table: " + Uses(null));
                Check(Uses(new("Stock", Dropped: true)) == "Everything,Low,Own,Insert,Refill|", "Dropped: " + Uses(new("Stock", Dropped: true)));
                Check(Uses(new("Stock")) == "Low,Own,Refill|", "Changed: " + Uses(new("Stock"))); Check(Uses(new("Stock", RenameOnly: true)) == "Refill|", "Renamed: " + Uses(new("Stock", RenameOnly: true)));
                Check(access.CheckProcedures() is { Count: 4, Problems.Count: 0 }, "Problems without a change");
            }
            var workspace = new WorkspaceController(new NoDesktop(), Path.Combine(root, "uses-app.db")); var context = workspace.Context; await context.Database.ConnectAsync(new("SQLITE", db, "Uses")); context.State.DatabaseType = "SQLITE";
            var structure = context.Structure.Open(context.Database.Schema!.Tables.Single(t => t.Name == "Items")); string question = ""; bool accept = true;
            void Answer() { if (context.Dialogs.Current is not { } dialog) return; if (dialog.Form is StructureForm form) { if (question.Length > 0) { context.Dialogs.Complete(false); return; } form.Name = "Count"; context.Dialogs.Complete(true); return; } question = dialog.ChineseMessage!; context.Dialogs.Complete(accept); }
            context.Dialogs.Changed += Answer; Column stock; using (var access = (SQLiteDbAccess)DbAccessFactory.Create(db, "SQLITE")) stock = access.ReadSchemaColumns("Items").Single(c => c.Name == "Stock");
            TableStruct Items() => context.Database.Schema!.Tables.Single(t => t.Name == "Items");
            await context.ProcedureActions.CheckAsync().WaitAsync(TimeSpan.FromSeconds(20)); Check(question == "" && context.State.ChineseStatus == "已检查 4 个存储过程，没有发现问题。", "Checked: " + question + context.State.ChineseStatus);
            Check(await context.Structure.EditAsync(Items(), StructureForm.ForColumn("Items", "SQLITE", stock)), "Not renamed: " + context.State.Status);
            Check(question.EndsWith("以下对象可能使用此字段，修改后请检查：\n• Refill") && !question.Contains("转换"), "Rename: " + question);
            await context.ProcedureActions.CheckAsync().WaitAsync(TimeSpan.FromSeconds(20)); Check(question.Contains("4 个存储过程中有 1 个") && question.EndsWith("• Refill: 第 1 行（UPDATE Items SET Stock = 100 WHERE Id = @id）：找不到列 Stock。"), "Broken: " + question);
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(db + ";Read Only=True", "SQLITE")) Check(access.CheckProcedures().Problems.Single().Name == "Refill", "A read-only connection cannot check");
            accept = false; await context.TableActions.DropAsync(Items()).WaitAsync(TimeSpan.FromSeconds(20)); context.Dialogs.Changed -= Answer;
            Check(question.Contains("• Everything\n• Low\n• Insert") && question.EndsWith("它的触发器会一起删除：\n• Own") && Items() != null, "Drop: " + question);
        });
        // Runs only when a disposable server is supplied, for example a private LocalDB instance.
        if (TestServer.Connection() is { Length: > 0 } server) await test("SQL Server columns and indexes change in one transaction and keep defaults and collation", () => SqlServer(server));
    }

    private static Task SqlServer(string server)
    {
        string name = "DataPieStructure_" + Guid.NewGuid().ToString("N")[..8];
        var builder = new SqlConnectionStringBuilder(server) { Pooling = false };
        object? On(string database, string sql)
        {
            builder.InitialCatalog = database;
            using var db = new SqlConnection(builder.ToString()); db.Open();
            using var command = new SqlCommand(sql, db); return command.ExecuteScalar();
        }
        On("master", $"CREATE DATABASE [{name}]");
        try
        {
            On(name, "CREATE SCHEMA [s'x]"); On(name, "CREATE TYPE dbo.Phone FROM nvarchar(20) NULL");
            On(name, """
                CREATE TABLE [s'x].[T]](1)](Id int IDENTITY PRIMARY KEY, Code nvarchar(20) COLLATE Latin1_General_BIN2 NULL CONSTRAINT DF_Code DEFAULT N'a', Amount decimal(10,2) NULL, Tel dbo.Phone NULL, Calc AS (Id*2), U int CONSTRAINT UQ_U UNIQUE);
                INSERT INTO [s'x].[T]](1)](Code,Amount,U) VALUES(N'one',1.25,1),(N'two',NULL,2)
                """);
            string connection = builder.ToString();
            var table = new TableStructure(connection, "SQLSERVER", "s'x", "T](1)");
            Column Read(string column) { using var access = (SqlServerDbAccess)DbAccessFactory.Create(connection, "SQLSERVER"); return access.ReadTable("s'x", "T](1)").Columns.Single(c => c.Name == column); }
            var code = Read("Code");
            table.Execute(table.EditColumn(code, new("Co'de]", "nvarchar(50)", false, code.Default!)));
            code = Read("Co'de]");
            Check(code.DisplayType("SQLSERVER") == "nvarchar(50)" && !code.IsNullable && code.Default == "(N'a')", "Column was not altered");
            Check((string)On(name, "SELECT c.collation_name+'|'+d.name FROM sys.columns c JOIN sys.default_constraints d ON d.parent_object_id=c.object_id AND d.parent_column_id=c.column_id WHERE c.name='Co''de]'")! == "Latin1_General_BIN2|DF_Code", "Collation or default name was lost");
            var amount = Read("Amount");
            Rejects(() => table.Execute(table.EditColumn(amount, new("Amount", "decimal(10,2)", false, ""))), "NULL rows were accepted", "no value");
            table.Execute(table.EditColumn(amount, new("Amount", "decimal(10,2)", true, "0")));
            Check(Read("Amount").Default == "((0))", "Default was not added");
            table.Execute(table.EditColumn(Read("Amount"), new("Amount", "decimal(10,2)", true, "")));
            Check(Read("Amount").Default == "", "Default was not removed");
            var tel = Read("Tel");
            table.Execute(table.EditColumn(tel, new("Tel", tel.DisplayType("SQLSERVER"), true, "N'0'")));
            On(name, "UPDATE [s'x].[T]](1)] SET Tel=N'1'");
            table.Execute(table.EditColumn(Read("Tel"), new("Tel", tel.DisplayType("SQLSERVER"), false, "N'0'")));
            Check((string)On(name, "SELECT ty.name FROM sys.columns c JOIN sys.types ty ON ty.user_type_id=c.user_type_id WHERE c.name='Tel'")! == "Phone", "Alias type was replaced");
            // The first statement drops the default; the failing one must bring it back.
            Rejects(() => table.Execute(table.EditColumn(code, new("Co'de]", "int", false, code.Default!))), "Invalid conversion succeeded");
            Check(Read("Co'de]").Default == "(N'a')", "Failed change was not rolled back");
            table.Execute(table.AddColumn(new("Added", "int", true, "5")));
            Check(Convert.ToInt32(On(name, "SELECT SUM(Added) FROM [s'x].[T]](1)]")) == 10, "Existing rows did not receive the default");
            table.Execute(table.CreateIndex("IX]1", [new("Added", true), new("U")], false));
            On(name, "CREATE INDEX IX_F ON [s'x].[T]](1)](U) INCLUDE (Amount) WHERE U>1");
            var indexes = table.ReadIndexes();
            Check(indexes.Count == 4 && indexes.Single(i => i.Name == "IX]1").Columns.SequenceEqual([new("Added", true), new("U")]), "Indexes were not read");
            Check(indexes.Count(i => i.Constraint.Length > 0) == 2 && indexes.Single(i => i.Name == "IX_F").Details == "WHERE INCLUDE (Amount)", "Constraint or index details are wrong");
            Rejects(() => table.Execute(table.DropColumn("Added")), "Indexed column was removed");
            Check(Read("Added").Default == "((5))", "Failed removal lost the default");
            table.Execute(table.DropIndex(indexes.Single(i => i.Name == "IX]1")));
            table.Execute(table.DropColumn("Added"));
            Rejects(() => Read("Added"), "Column was not removed");
            // What may use the table or a column.
            const string target = "[s'x].[T]](1)]";
            foreach (string sql in new[] { $"CREATE VIEW dbo.Amounts AS SELECT [amount] FROM {target}", $"CREATE VIEW dbo.AllOfIt AS SELECT * FROM {target}", $"CREATE PROC dbo.Tel AS UPDATE {target} SET Tel = NULL", $"CREATE PROC dbo.Counted @Amount int AS SELECT COUNT(*) FROM {target}",
                $"CREATE PROC dbo.Hidden WITH ENCRYPTION AS SELECT U FROM {target}", "CREATE PROC dbo.Unrelated AS SELECT 1 AS Amount", $"CREATE TRIGGER [s'x].Own ON {target} AFTER UPDATE AS IF UPDATE(Amount) PRINT 1" }) On(name, sql);
            builder.InitialCatalog = name; using var access = DbAccessFactory.Create(builder.ToString(), "SQLSERVER"); var used = new TableStruct { TableSchemaName = "s'x", Name = "T](1)" };
            string Uses(ColumnChange? change) => string.Join(",", access.ReadUses(used, change).Users) + "|" + string.Join(",", access.ReadUses(used, change).Triggers);
            Check(Uses(null) == "dbo.AllOfIt,dbo.Amounts,dbo.Counted,dbo.Hidden,dbo.Tel|Own", "Table: " + Uses(null));
            Check(Uses(new("Amount")) == "dbo.Amounts,dbo.Hidden,s'x.Own|", "Changed: " + Uses(new("Amount"))); Check(Uses(new("Amount", Dropped: true)) == "dbo.AllOfIt,dbo.Amounts,dbo.Hidden,s'x.Own|", "Dropped: " + Uses(new("Amount", Dropped: true)));
            Check(table.EditColumn(Read("Amount"), new("Sum", Read("Amount").DisplayType("SQLSERVER"), true, Read("Amount").Default ?? "")).Change is { RenameOnly: true }, "Rename");
        }
        finally { On("master", $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
        return Task.CompletedTask;
    }

    internal sealed class NoDesktop : IDesktopServices
    {
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveAsync(string name, string extension) => Task.FromResult<string?>(null);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
