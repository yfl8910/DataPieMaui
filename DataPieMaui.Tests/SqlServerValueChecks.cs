using System.Data;
using System.Data.SQLite;
using System.Globalization;
using DataPieCore;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DBUtil;
using Microsoft.Data.SqlClient;

internal static class SqlServerValueChecks
{
    private const string Wide = "1234567890123456789012345678.0123456789";

    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "values"); Directory.CreateDirectory(root);
        await test("Dates, binary values and mixed columns are readable in results and CSV files", () =>
        {
            using var table = new DataTable();
            table.Columns.Add("D", typeof(DateTime)); table.Columns.Add("O", typeof(DateTimeOffset)); table.Columns.Add("B", typeof(byte[])); table.Columns.Add("N", typeof(object));
            table.Rows.Add(new DateTime(2026, 1, 2), new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)), new byte[] { 1, 255 }, Wide);
            table.Rows.Add(new DateTime(2026, 1, 2, 3, 4, 5, 120), DBNull.Value, DBNull.Value, 2.5m);
            var result = QueryPreviewResult.Read(table.CreateDataReader(), 10);
            Check(result.FormatGridCell(0, 0) == "2026-01-02" && result.FormatCell(1, 0) == "2026-01-02 03:04:05.12" && result.FormatCell(0, 1) == "2026-01-02 03:04:05 +08:00", "Dates are hard to read");
            Check(result.Compare(0, 1, 3) > 0 && result.Compare(1, 0, 3) < 0 && result.Compare(0, 0, 2) == 0, "Text and numbers in one column could not be sorted");
            string file = Path.Combine(root, "values.csv");
            CsvExporter.SaveCsv(table.CreateDataReader(), file, "utf-8", ',');
            Check(File.ReadAllLines(file).Skip(1).SequenceEqual([$"2026-01-02,2026-01-02 03:04:05 +08:00,01FF,{Wide}", "2026-01-02 03:04:05.12,,,2.5"]), "CSV values are wrong: " + File.ReadAllText(file));
            return Task.CompletedTask;
        });
        await test("The table editor explains invalid values in both languages and accepts 1 and 0 for yes/no fields", () =>
        {
            string path = Path.Combine(root, "edit.db"); SQLiteConnection.CreateFile(path);
            string connection = new SQLiteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
            using (var access = DbAccessFactory.Create(connection, "SQLITE")) access.ExecuteSql("CREATE TABLE T(Id INTEGER PRIMARY KEY, Day datetime, Active bit); INSERT INTO T VALUES(1,'2026-01-02',1),(2,'2026-01-03',0)");
            using var session = TableEditorSession.Open(connection, "SQLITE", "main", "T");
            session.Search([new("Active", "1")]); Check(session.Data.Rows.Count == 1 && Equals(session.Parse("Active", "0", false), false), "1 and 0 were not accepted");
            foreach (var action in new Action[] { () => session.Parse("Day", "soon", false), () => session.Search([new("Active", "maybe")]) })
            {
                try { action(); throw new Exception("Invalid value was accepted"); }
                catch (Exception ex) when (ex is FormatException or ArgumentException) { Check(ex is ILocalizedError { ChineseMessage: var text } && (text.Contains("Day：“soon”") || text.Contains("Active 的搜索值无效")), "Error was not explained: " + ex.Message); }
            }
            return Task.CompletedTask;
        });
        await test("SQL Server scripts keep declared text lengths if every text fits", () =>
        {
            string path = Path.Combine(root, "lengths.db"); SQLiteConnection.CreateFile(path);
            string connection = new SQLiteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
            using (var access = DbAccessFactory.Create(connection, "SQLITE"))
                access.ExecuteSql("CREATE TABLE P(Code varchar(10) PRIMARY KEY); CREATE TABLE T(Id INTEGER PRIMARY KEY, Code char(20) REFERENCES P(Code), Fits varchar(3), Late varchar(3), Emoji varchar(3), Wide varchar(5000), Plain TEXT, Num decimal(10,2), Flag bit);"
                    + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1200) INSERT INTO T(Fits, Late, Emoji) SELECT '中文中', iif(i = 1200, 'long', 'x'), '😀😀' FROM n");
            var export = SQLiteSqlServerExporter.Generate(connection);
            foreach (string field in new[] { "[Code] NVARCHAR(10) NOT NULL", "[Code] NVARCHAR(20)", "[Fits] NVARCHAR(3)", "[Late] NVARCHAR(255)", "[Emoji] NVARCHAR(255)", "[Wide] NVARCHAR(255)", "[Plain] NVARCHAR(255)", "[Num] DECIMAL(38,10)", "FOREIGN KEY ([Code]) REFERENCES [dbo].[P]" })
                Check(export.Sql.Contains(field), field + " is missing: " + export.Sql);
            return Task.CompletedTask;
        });
        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } scripts) await test("A converted database turns back into the original SQL Server types", async () =>
        {
            string name = "DataPieTypes_" + Guid.NewGuid().ToString("N")[..8];
            var builder = new SqlConnectionStringBuilder(scripts) { Pooling = false };
            object? On(string database, string sql)
            {
                builder.InitialCatalog = database;
                using var db = new SqlConnection(builder.ToString()); db.Open(); using var command = new SqlCommand(sql, db); return command.ExecuteScalar();
            }
            On("master", $"CREATE DATABASE [{name}]"); On("master", $"CREATE DATABASE [{name}b]");
            try
            {
                On(name, """
                    CREATE TABLE P(Code char(6) PRIMARY KEY, G uniqueidentifier NOT NULL UNIQUE);
                    CREATE TABLE T(Id int IDENTITY PRIMARY KEY, Code char(6) REFERENCES P(Code), G uniqueidentifier REFERENCES P(G), V varchar(20), N nvarchar(30), Nc nchar(4), Vm varchar(max), Nm nvarchar(max), Tx text, Nt ntext, X xml,
                        D decimal(10,2), U numeric(18,0), M money, Sm smallmoney, B bit, Da date, Dt datetime, Sd smalldatetime, D2 datetime2, F float, R real, Bin varbinary(10), Vb varbinary(max), Sv sql_variant, Tm time);
                    INSERT P VALUES('A1', '11111111-2222-3333-4444-555555555555');
                    INSERT T(Code, G, V, N, Nc, D, M, B, Da, Dt) VALUES('A1', '11111111-2222-3333-4444-555555555555', 'v', N'中', N'甲', 1.25, 2.5, 1, '2026-01-02', '2026-01-02 03:04:05');
                    CREATE INDEX IX_D ON T(D) WHERE B = 1;
                    """);
                On(name, "CREATE VIEW W AS SELECT Id, V, B, Dt FROM T WHERE Code = 'A1' AND Da >= '2026-01-01'");
                var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, "types-store.db")); var context = workspace.Context;
                await context.Database.ConnectAsync(new("SQLSERVER", builder.ToString(), name)); context.State.DatabaseType = "SQLSERVER"; await context.RefreshSchemaAsync();
                string converted = Path.Combine(root, "types.db");
                var summary = context.Database.ConvertToSqlite(converted, CancellationToken.None, _ => { });
                var export = SQLiteSqlServerExporter.Generate(new SQLiteConnectionStringBuilder { DataSource = converted, Pooling = false }.ToString());
                foreach (string batch in export.Sql.ReplaceLineEndings("\n").Split("\nGO\n").Where(batch => batch.Trim().Length > 0)) On(name + "b", batch);
                const string types = """
                    SELECT STRING_AGG(CONVERT(nvarchar(max), TABLE_NAME + '.' + COLUMN_NAME + ' ' + DATA_TYPE + ISNULL('(' + CONVERT(varchar(10), CHARACTER_MAXIMUM_LENGTH) + ')', '')
                        + IIF(DATA_TYPE IN ('decimal','numeric'), '(' + CONVERT(varchar(3), NUMERIC_PRECISION) + ',' + CONVERT(varchar(3), NUMERIC_SCALE) + ')', '')), '|') WITHIN GROUP (ORDER BY TABLE_NAME, ORDINAL_POSITION) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME <> 'W'
                    """;
                string expected = (string)On(name, types)!, found = (string)On(name + "b", types)!;
                // SQLite does not tell these apart.
                foreach (var (from, to) in new[] { ("T.Id int", "T.Id bigint"), ("Tx text(2147483647)", "Tx varchar(-1)"), ("Nt ntext(1073741823)", "Nt nvarchar(-1)"), ("X xml(-1)", "X nvarchar(-1)"), ("U numeric(", "U decimal("), ("Tm time", "Tm nvarchar(255)") })
                    expected = expected.Replace(from, to);
                Check(found == expected, $"Types differ:\n{found}\n{expected}");
                Check((int)On(name + "b", "SELECT COUNT(*) FROM sys.foreign_keys")! == 2 && export is { Views: 1 }, "Keys or views are missing: " + string.Join("|", export.Issues) + string.Join("|", summary.Issues));
                On(name + "b", $"INSERT P SELECT * FROM [{name}].dbo.P; INSERT T(Code, G, V, N, Nc, D, M, B, Da, Dt) SELECT Code, G, V, N, Nc, D, M, B, Da, Dt FROM [{name}].dbo.T");
                Check((int)On(name + "b", "SELECT COUNT(*) FROM W WHERE V = 'v' AND B = 1")! == 1, "The view does not find the row");
            }
            finally { foreach (string database in new[] { name, name + "b" }) On("master", $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]"); }
        });
        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server) await test("Every SQL Server type can be shown, edited around, exported and converted to SQLite", () => SqlServer(server, root));
    }

    private static async Task SqlServer(string server, string root)
    {
        string name = "DataPieValues_" + Guid.NewGuid().ToString("N")[..8];
        var builder = new SqlConnectionStringBuilder(server) { Pooling = false };
        object? On(string database, string sql)
        {
            builder.InitialCatalog = database;
            using var db = new SqlConnection(builder.ToString()); db.Open(); using var command = new SqlCommand(sql, db); return command.ExecuteScalar();
        }
        On("master", $"CREATE DATABASE [{name}]");
        try
        {
            On(name, $"""
                CREATE TABLE T(Id int PRIMARY KEY, Name nvarchar(20), Num numeric(38,10), Tiny numeric(38,30), G geography, H hierarchyid, V sql_variant, X xml, M money, Sm smallmoney,
                    Sd smalldatetime, Tm time(3), Dof datetimeoffset(0), Bin binary(2), Img image, Rv rowversion, Dt datetime, Tx text, Nt ntext);
                INSERT T(Id,Name,Num,Tiny,G,H,V,X,M,Sm,Sd,Tm,Dof,Bin,Img,Dt,Tx,Nt) VALUES
                (1,N'甲',{Wide},1.5,geography::Point(31.2,121.5,4326),'/1/2/',CAST({Wide} AS numeric(38,10)),'<a/>',12.5,1.25,'2026-01-02 03:04','13:14:15.678','2026-01-02 03:04:05 +08:00',0x0102,0x03,'2026-01-02T03:04:05','ab',N'长文本'),
                (2,N'乙',2.5,NULL,NULL,NULL,1,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL);
                CREATE TABLE Plain(Id numeric(38,0) PRIMARY KEY, Name nvarchar(20)); INSERT Plain VALUES(1,N'x');
                """);
            On(name, "CREATE SCHEMA [人事 部]"); On(name, "CREATE TABLE [人事 部].[员工 ]]表](Id int PRIMARY KEY, [备注]]\"x] nvarchar(20)); INSERT [人事 部].[员工 ]]表] VALUES(1,N'好')");
            On(name, """
                CREATE TABLE Big(Id int IDENTITY PRIMARY KEY, Code nvarchar(20) NOT NULL CONSTRAINT UQ_Big UNIQUE, Kind int, Note nvarchar(50), Extra int, X xml);
                INSERT Big(Code,Kind,Note) SELECT TOP 300 CONVERT(nvarchar(20),ROW_NUMBER() OVER(ORDER BY object_id)),1,N'n' FROM sys.all_objects;
                CREATE INDEX IX_Kind ON Big(Kind DESC, Note) INCLUDE(Code); CREATE UNIQUE INDEX UX_Extra ON Big(Extra) WHERE Extra IS NOT NULL;
                CREATE INDEX IX_Disabled ON Big(Extra); ALTER INDEX IX_Disabled ON Big DISABLE; CREATE PRIMARY XML INDEX XI ON Big(X);
                CREATE TABLE Small(Id int PRIMARY KEY, Code nvarchar(20) REFERENCES Big(Code)); CREATE INDEX IX_Kind ON Small(Code);
                """);
            string connection = builder.ToString();
            string point = (string)On(name, "SELECT CONVERT(varchar(100),CONVERT(varbinary(100),G),2) FROM T WHERE Id=1")!;
            using (var db = DbAccessFactory.Create(connection, "SQLSERVER"))
            {
                var result = QueryPreview.Load(db, "SELECT * FROM T ORDER BY Id", 10);
                Check(result.RowCount == 2 && result.FormatCell(0, 4) == point && result.FormatCell(0, 5) == "5B40" && result.IsNull(1, 4) && result.FormatCell(0, 2) == Wide && Equals(result.GetValue(1, 2), 2.5m)
                    && Equals(result.GetValue(0, 3), 1.5m) && result.FormatCell(0, 6) == Wide && result.Compare(0, 1, 2) > 0, "Values are wrong: " + string.Join("|", Enumerable.Range(0, result.ColumnCount).Select(i => result.FormatCell(0, i))));
            }
            using (var session = TableEditorSession.Open(connection, "SQLSERVER", "dbo", "T"))
            {
                var row = session.Data.Rows[0];
                Check((string)row["Num"] == Wide && !session.IsEditable("Num") && !session.IsEditable("G") && !session.IsEditable("V") && session.IsEditable("Name"), "Unsupported fields can be edited");
                session.Save(row, new Dictionary<string, object> { ["Name"] = "丙" });
                Check((string)On(name, "SELECT Name FROM T WHERE Id=1")! == "丙" && (string)On(name, "SELECT CONVERT(varchar(60),Num) FROM T WHERE Id=1")! == Wide, "Editing another field failed or changed the number");
                session.LoadPage(0); session.Search([new("Name", "乙")]); Check(session.Data.Rows.Count == 1, "Search failed");
                session.Delete([session.Data.Rows[0]]); Check((int)On(name, "SELECT COUNT(*) FROM T")! == 1, "Record was not deleted");
                session.ExportExcel(Path.Combine(root, "editor.xlsx"));
            }
            using (var session = TableEditorSession.Open(connection, "SQLSERVER", "dbo", "Plain"))
                Check(session.Data.Columns["Id"]!.DataType == typeof(decimal), "Ordinary numbers in a wide column were turned into text");
            using (var access = DbAccessFactory.Create(connection, "SQLSERVER"))
            {
                string file = Path.Combine(root, "all.csv");
                using (var reader = access.GetDataReader("SELECT Num,G,Bin FROM T")) CsvExporter.SaveCsv(reader, file, "utf-8", ',');
                Check(File.ReadAllLines(file)[1] == $"{Wide},{point},0102", "CSV is wrong: " + File.ReadAllText(file));
            }
            var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, "store.db")); var context = workspace.Context;
            await context.Database.ConnectAsync(new("SQLSERVER", connection, name)); context.State.DatabaseType = "SQLSERVER"; await context.RefreshSchemaAsync();
            On(name, "CREATE VIEW FirstView AS SELECT Id, Name FROM T"); On(name, "CREATE VIEW SecondView AS SELECT Id, Name + Name AS Twice FROM FirstView");
            On(name, "CREATE TRIGGER Active ON Big AFTER DELETE AS SELECT 1"); On(name, "CREATE TRIGGER Off1 ON Big AFTER DELETE AS SELECT 1"); On(name, "DISABLE TRIGGER Off1 ON Big");
            string converted = Path.Combine(root, "converted.db");
            var steps = new List<string>();
            var summary = context.Database.ConvertToSqlite(converted, CancellationToken.None, step => { if (step.Index != null) steps.Add(step.Index); });
            using var sqlite = DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = converted, Pooling = false }.ToString(), "SQLITE");
            Check(summary.Indexes == 4 && string.Join("|", summary.Issues) == "dbo.Big.Active: not converted; triggers are written differently in SQLite; create it manually if it is still needed.|dbo.T.Num: different; values rounded because SQLite stores about 15 digits: 1.|dbo.Big.XI: not converted; XML indexes are not supported by SQLite." && steps.Count == 4, "Index summary is wrong: " + string.Join(" / ", summary.Issues));
            var indexes = QueryPreview.Load(sqlite, "SELECT sql FROM sqlite_master WHERE type='index' AND sql IS NOT NULL ORDER BY name", 20);
            string created = string.Join("\n", Enumerable.Range(0, indexes.RowCount).Select(i => indexes.FormatCell(i, 0)));
            Check(created == """
                CREATE INDEX `IX_Kind` ON `Big` (`Kind` DESC, `Note`)
                CREATE INDEX `Small_IX_Kind` ON `Small` (`Code`)
                CREATE UNIQUE INDEX `UQ_Big` ON `Big` (`Code`)
                CREATE UNIQUE INDEX `UX_Extra` ON `Big` (`Extra`) WHERE ( `Extra` IS NOT NULL )
                """.ReplaceLineEndings("\n"), "Indexes are wrong: " + created);
            Check(QueryPreview.Load(sqlite, "SELECT \"备注]\"\"x\" FROM \"员工 ]表\"", 10).FormatCell(0, 0) == "好", "Names with special characters were not converted");
            Check(QueryPreview.Load(sqlite, "SELECT Twice FROM SecondView WHERE Id = 1", 10).FormatCell(0, 0) == "丙丙", "The column types of a view were not used");
            var copy = QueryPreview.Load(sqlite, "SELECT * FROM T", 10);
            string Cell(string column) => copy.FormatCell(0, Enumerable.Range(0, copy.ColumnCount).Single(i => copy.GetColumnName(i) == column));
            // SQLite keeps about 15 digits in numeric columns.
            Check(Cell("G") == point && Cell("Bin") == "0102" && Cell("Img") == "03" && Cell("Rv").Length == 16 && Cell("Tm") == "13:14:15.6780000" && Cell("Dof") == "2026-01-02 03:04:05 +08:00" && Cell("Sd") == "2026-01-02 03:04:00"
                && decimal.Parse(Cell("M"), CultureInfo.CurrentCulture) == 12.5m && Cell("X") == "<a />" && Cell("V").StartsWith("1.23456789") && Cell("Nt") == "长文本", "Converted values are wrong: " + string.Join("|", Enumerable.Range(0, copy.ColumnCount).Select(i => copy.FormatCell(0, i))));
            CheckExportedScript(root, script => On(name, script), sql => (string)On(name, sql)!);
        }
        finally { On("master", $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
    }

    // Runs the script made from a SQLite database, and compares the views in both databases.
    private static void CheckExportedScript(string root, Action<string> run, Func<string, string> read)
    {
        string path = Path.Combine(root, "script.db"); SQLiteConnection.CreateFile(path);
        string connection = new SQLiteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var sqlite = new SQLiteConnection(connection); sqlite.Open();
        const string rows = "INSERT INTO SItem VALUES(1,'a',3,1.5,'2026-01-31 00:00:00',1),(2,'b',0,NULL,'2026-02-01 08:30:00',0),(3,NULL,NULL,2.25,NULL,NULL),(4,'b',4,-1.5,'2026-01-05 00:00:00',1)";
        using var create = new SQLiteCommand($"""
            CREATE TABLE SItem(Id INTEGER PRIMARY KEY, Name TEXT, Kind INTEGER, Amount REAL, Day DATETIME, Active BOOLEAN, UNIQUE(Kind)); CREATE INDEX SIndex ON SItem(Name) WHERE Active = 1; {rows};
            CREATE VIEW SDivide AS SELECT Id, 10 / Kind AS a, Kind / 2 AS b, Kind * 1.0 / 2 AS c, Active + 1 AS d FROM SItem;
            CREATE VIEW SMonth AS SELECT strftime('%Y-%m', Day) AS m, count(*) AS n, sum(Active) AS s, avg(Kind) AS v FROM SItem WHERE Day IS NOT NULL GROUP BY m;
            CREATE VIEW SText AS SELECT Id, Name || '-' || Kind AS t, substr(Name, 1, instr(Name, 'b') - 1) AS u, (Kind > 1) AS v FROM SItem WHERE Active OR Amount > 2;
            CREATE VIEW STop AS SELECT Id, (SELECT max(x.Kind) FROM SItem x WHERE x.Name = i.Name) AS k FROM SItem i ORDER BY Amount DESC LIMIT 2;
            """, sqlite);
        create.ExecuteNonQuery();
        string folder = Directory.CreateDirectory(Path.Combine(root, "StoredProcedures")).FullName;
        File.WriteAllText(Path.Combine(folder, "SAverage.txt"), "INSERT INTO SItem(Id, Amount) SELECT 5, avg(Kind) FROM SItem WHERE Kind > 0;");
        var export = SQLiteSqlServerExporter.Generate(connection);
        Check(export is { Tables: 1, Indexes: 2, Views: 4, Procedures: 1 }, "Objects are missing in the script: " + string.Join("|", export.Issues));
        foreach (string batch in export.Sql.ReplaceLineEndings("\n").Split("\nGO\n").Where(batch => batch.Trim().Length > 0)) run(batch);
        run(rows);
        foreach (var (view, columns) in new[] { ("SDivide", "Id,a,b,c,d"), ("SMonth", "m,n,s,v"), ("SText", "Id,t,u,v"), ("STop", "Id,k") })
        {
            string[] names = columns.Split(',');
            string value = read($"SELECT STRING_AGG({string.Join(" + '|' + ", names.Select(name => $"ISNULL(CONVERT(nvarchar(50), {name}), '')"))}, ';') WITHIN GROUP (ORDER BY {names[0]}) FROM {view}");
            using var command = new SQLiteCommand($"SELECT group_concat(r, ';') FROM (SELECT {string.Join(" || '|' || ", names.Select(name => $"ifnull(rtrim(rtrim(CAST({name} AS TEXT), CASE WHEN typeof({name}) = 'real' THEN '0' ELSE '' END), '.'), '')"))} AS r FROM {view} ORDER BY {names[0]})", sqlite);
            string expected = (string)command.ExecuteScalar();
            Check(value == expected, $"{view} returned {value} instead of {expected}");
        }
        run("EXEC SAverage");
        Check(read("SELECT CONVERT(nvarchar(50), Amount) FROM SItem WHERE Id = 5") == "3.5", "The average of integers lost its decimals in a procedure");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
