using DataPie.SQLite.Procedures;
using DataPieCore;
using DBUtil;
using static TestDatabase;
using System.Data.SQLite;

internal static class ProcedureRoundTripChecks
{
    private record Example(string Name, string Server, string SQLite, object Args);
    private static readonly Example[] Examples =
    [
        new("Lookup",
            "@id int AS SELECT Label FROM Items WHERE Id=@id",
            "@id INTEGER AS SELECT Label FROM Items WHERE Id=@id;", new { id = 1 }),
        new("Threshold",
            "@min int=20 AS SELECT Id FROM Items WHERE Qty>=@min ORDER BY Id",
            "@min INTEGER=20 AS SELECT Id FROM Items WHERE Qty>=@min ORDER BY Id;", new { }),
        new("SummaryByCode",
            "AS SELECT Code,SUM(Qty),COUNT(*) FROM Items GROUP BY Code ORDER BY Code",
            "AS SELECT Code,SUM(Qty),COUNT(*) FROM Items GROUP BY Code ORDER BY Code;", new { }),
        new("Fallback",
            "AS SELECT COALESCE(Code,N'未知') FROM Items ORDER BY Id",
            "AS SELECT COALESCE(Code,'未知') FROM Items ORDER BY Id;", new { }),
        new("Prefix",
            "AS SELECT SUBSTRING(Label,1,2) FROM Items ORDER BY Id",
            "AS SELECT substr(Label,1,2) FROM Items ORDER BY Id;", new { }),
        new("AddRow",
            "@qty int AS INSERT INTO Items(Id,Qty,Label) VALUES(3,@qty,N'新品')",
            "@qty INTEGER AS INSERT INTO Items(Id,Qty,Label) VALUES(3,@qty,'新品');", new { qty = 6 }),
        new("StockOut",
            "@n int AS UPDATE Items SET Qty=Qty-@n WHERE Id=1 AND Qty>=@n",
            "@n INTEGER AS UPDATE Items SET Qty=Qty-@n WHERE Id=1 AND Qty>=@n;", new { n = 3 }),
        new("RemoveZero",
            "AS DELETE FROM Items WHERE Qty=0",
            "AS DELETE FROM Items WHERE Qty=0;", new { }),
        new("Dashboard",
            "AS SELECT COUNT(*) FROM Items; SELECT SUM(Qty) FROM Items",
            "AS SELECT COUNT(*) FROM Items; SELECT SUM(Qty) FROM Items;", new { }),
        new("Quote",
            "@n int,@total int OUTPUT AS SET @total=@n*125; RETURN 0",
            "@n INTEGER,@total INTEGER OUTPUT AS SET @total=@n*125; RETURN 0;", new { n = 3 }),
        new("Guard",
            "@n int AS IF @n<1 RETURN 7; SELECT @n; RETURN 0",
            "@n INTEGER AS IF @n<1; RETURN 7; END IF; SELECT @n; RETURN 0;", new { n = 0 }),
        new("FillCode",
            "AS UPDATE t SET Code=m.Val FROM Items AS t INNER JOIN Codes AS m ON t.Id=m.K WHERE t.Code IS NULL",
            "AS UPDATE Items AS t SET Code=m.Val FROM Codes AS m WHERE t.Id=m.K AND t.Code IS NULL;", new { }),
        new("Latest",
            "AS SELECT TOP (1) Label FROM Items ORDER BY Id DESC",
            "AS SELECT Label FROM Items ORDER BY Id DESC LIMIT 1;", new { }),
        new("AbortWrite",
            "AS BEGIN TRANSACTION; UPDATE Items SET Qty=99; ROLLBACK TRANSACTION; THROW 50001,'cancel',1",
            "AS UPDATE Items SET Qty=99; RAISE 'cancel';", new { }),
        new("YearOfSale",
            "AS SELECT YEAR('2026-03-05')",
            "AS SELECT CAST(strftime('%Y','2026-03-05') AS INTEGER);", new { }),
        new("AverageQty",
            "AS SELECT AVG(CAST(Qty AS FLOAT)) FROM Items",
            "AS SELECT AVG(CAST(Qty AS REAL)) FROM Items;", new { }),
        new("LengthCheck",
            "AS SELECT LEN(N'ABC  ')",
            "AS SELECT length(rtrim('ABC  '));", new { }),
        new("RoundAmount",
            "AS SELECT ROUND(CAST(12.345 AS decimal(10,3)),2)",
            "AS SELECT ROUND(12.345,2);", new { }),
        new("NullFilter",
            "@code nvarchar(10)=NULL AS SELECT COUNT(*) FROM Items WHERE @code IS NULL OR Code=@code",
            "@code TEXT=NULL AS SELECT COUNT(*) FROM Items WHERE @code IS NULL OR Code=@code;", new { }),
        new("SubqueryUpdate",
            "AS UPDATE Items SET Qty=(SELECT MAX(K) FROM Codes) WHERE Id=2",
            "AS UPDATE Items SET Qty=(SELECT MAX(K) FROM Codes) WHERE Id=2;", new { }),
        new("WriteThenThrow",
            "AS UPDATE Items SET Qty=99; THROW 50001,'cancel',1",
            "AS UPDATE Items SET Qty=99; RAISE 'cancel';", new { }),
        new("JoinText",
            "AS SELECT Label + N'-' + COALESCE(Code,N'NA') FROM Items ORDER BY Id",
            "AS SELECT Label || '-' || COALESCE(Code,'NA') FROM Items ORDER BY Id;", new { }),
        new("GuardPass",
            "@n int AS IF @n<1 RETURN 7; SELECT @n; RETURN 0",
            "@n INTEGER AS IF @n<1; RETURN 7; END IF; SELECT @n; RETURN 0;", new { n = 2 }),
        new("Overdraw",
            "@n int AS UPDATE Items SET Qty=Qty-@n WHERE Id=1 AND Qty>=@n",
            "@n INTEGER AS UPDATE Items SET Qty=Qty-@n WHERE Id=1 AND Qty>=@n;", new { n = 22 })
    ];

    private static SQLiteConnection Open()
    {
        var db = new SQLiteConnection("Data Source=:memory:"); db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE Items(Id INTEGER PRIMARY KEY, Qty INTEGER, Label TEXT, Code TEXT);
            CREATE TABLE Codes(K INTEGER PRIMARY KEY, Val TEXT);
            INSERT INTO Items VALUES(1,21,'苹果',NULL),(2,0,'Banana','B');
            INSERT INTO Codes VALUES(1,'A'),(2,'C');
            """;
        cmd.ExecuteNonQuery();
        return db;
    }

    private static List<MigrationIssue> Import(SQLiteConnection db, string name, string sql) =>
        SQLiteProcedureScripts.Export(db, new DbSchema {
            Tables = [
                new() { Name = "Items", TableSchemaName = "dbo", Columns = [
                    new() { Name = "Id", Type = "int", IsPrimaryKey = true }, new() { Name = "Qty", Type = "int" },
                    new() { Name = "Label", Type = "nvarchar", MaxLength = 80 }, new() { Name = "Code", Type = "nvarchar", MaxLength = 20, IsNullable = true }] },
                new() { Name = "Codes", TableSchemaName = "dbo", Columns = [
                    new() { Name = "K", Type = "int", IsPrimaryKey = true }, new() { Name = "Val", Type = "nvarchar", MaxLength = 20 }] }
            ],
            Procedures = [new() { Name = name, SchemaName = "dbo", CreateSql = sql }]
        });

    private static string Snapshot(SQLiteConnection db, Example item)
    {
        var parts = new List<string>();
        try
        {
            var result = SQLiteProcedures.Execute(db, item.Name, item.Args, reader =>
            {
                parts.Add("set");
                while (reader.Read()) parts.Add(string.Join(",", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "<null>" : reader.GetValue(i))));
            });
            if (result.HasReturnCode) parts.Add("return=" + result.ReturnCode);
            foreach (var pair in result.OutputParameters) parts.Add(pair.Key + "=" + pair.Value);
        }
        catch (Exception ex) when ((item.Name == "AbortWrite" || item.Name == "WriteThenThrow") && ex.Message.Contains("cancel")) { parts.Add("rollback"); }
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,Qty,Label,Code FROM Items ORDER BY Id";
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) parts.Add($"{rows[0]}:{rows[1]}:{rows[2]}:{(rows.IsDBNull(3) ? "<null>" : rows[3])}");
        return string.Join("|", parts);
    }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        foreach (var item in Examples)
        {
            await test("Procedure conversion: " + item.Name, () =>
            {
                using var native = Open();
                SQLiteProcedures.Create(native, item.Name, item.SQLite);
                string expected = Snapshot(native, item);
                if (item.Name is "AbortWrite" or "WriteThenThrow")
                    Check(expected.StartsWith("rollback|1:21:苹果:<null>|2:0:Banana:B"), "RAISE did not undo the write");

                void Compare(string sql, bool roundTrip)
                {
                    using var target = Open();
                    var issues = Import(target, item.Name, sql);
                    var rejected = issues.FirstOrDefault(i => i.Outcome != MigrationOutcome.Review);
                    if (!roundTrip && item.Name == "WriteThenThrow")
                    {
                        Check(rejected?.Outcome == MigrationOutcome.Partial && rejected.Reasons.Any(r =>
                            MigrationMessages.Chinese(r).Contains("已阻止执行")), "Missing warning for blocked writes");
                        try { SQLiteProcedures.Execute(target, item.Name); throw new Exception("Partial write was allowed"); }
                        catch (InvalidInputException ex) when (ex.Message.Contains("Writes blocked")) { }
                        using var check = target.CreateCommand();
                        check.CommandText = "SELECT COUNT(*) FROM Items WHERE (Id=1 AND Qty=21) OR (Id=2 AND Qty=0)";
                        Check(Convert.ToInt32(check.ExecuteScalar()) == 2, "Partial procedure changed inventory");
                        return;
                    }
                    if (rejected != null) throw new Exception($"{item.Name}: {rejected}");
                    var actual = Snapshot(target, item);
                    Check(actual == expected, $"{item.Name} (round trip={roundTrip}): {actual} vs {expected}");
                }

                Compare($"CREATE PROCEDURE dbo.{item.Name} {item.Server}", false);
                var warnings = new List<MigrationIssue>();
                var scripts = SQLiteProcedureScripts.SqlServerDefinitions(native, warnings);
                Check(scripts.Count == 1, $"{item.Name}: {string.Join(" / ", warnings)}");
                Compare(scripts.Single(), true);
                return Task.CompletedTask;
            });
        }
        await test("Procedure conversion preserves date nulls and leap years", () =>
        {
            using var db = Open();
            var issues = Import(db, "Dates", """
                CREATE PROC dbo.Dates AS SELECT DATEPART(DAY,TRY_CONVERT(DATETIME2,'2024-02-29')),
                DATEPART(YEAR,TRY_CONVERT(DATETIME2,'2025-02-29')), DATEPART(YEAR,TRY_CONVERT(DATETIME2,NULL))
                """);
            Check(!issues.Any(i => i.Outcome != MigrationOutcome.Review), string.Join(" / ", issues));
            bool read = false;
            SQLiteProcedures.Execute(db, "Dates", new { }, r => read = r.Read() && r.GetInt64(0) == 29 && r.IsDBNull(1) && r.IsDBNull(2));
            Check(read, "Invalid dates or NULL were not preserved");
            return Task.CompletedTask;
        });
        await test("Procedure conversion refuses ambiguous limits, numeric concatenation and conditional rollback", () =>
        {
            using var db = Open();
            SQLiteProcedures.Create(db, "NoOrder", "AS SELECT Label FROM Items LIMIT 1;");
            SQLiteProcedures.Create(db, "OffsetPage", "AS SELECT Label FROM Items ORDER BY Id LIMIT 1 OFFSET 1;");
            SQLiteProcedures.Create(db, "Compound", "AS SELECT Id FROM Items UNION SELECT K FROM Codes ORDER BY Id LIMIT 1;");
            SQLiteProcedures.Create(db, "NumericText", "AS SELECT Qty || ' units' FROM Items;");
            SQLiteProcedures.Create(db, "Branch", "AS UPDATE Items SET Qty=0; IF 1=1; RAISE 'cancel'; END IF;");
            var issues = new List<MigrationIssue>();
            Check(SQLiteProcedureScripts.SqlServerDefinitions(db, issues).Count == 0 &&
                issues.Count == 5 && issues.All(i => i.Outcome == MigrationOutcome.Skipped), "Unsafe translation accepted");
            return Task.CompletedTask;
        });
    }
}
