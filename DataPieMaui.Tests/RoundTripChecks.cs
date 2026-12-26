using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Services;
using DBUtil;
using Microsoft.Data.SqlClient;

/// <summary>Values that are exported and imported again are the same as before.</summary>
internal static class RoundTripChecks
{
    private static readonly string[] Ways = ["plain", "formatted", "mini", "csv"];

    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "roundtrip"); Directory.CreateDirectory(root);
        string NewFile(string name)
        {
            string path = Path.Combine(root, name + ".db"); SQLiteConnection.CreateFile(path);
            return new SQLiteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        }
        await test("SQLite decimals and times are shown, edited and rounded as they are stored", () =>
        {
            string connection = NewFile("values");
            using var access = DbAccessFactory.Create(connection, "SQLITE");
            access.ExecuteSql("CREATE TABLE T(Id INTEGER PRIMARY KEY, D decimal(18,4), N NUMERIC, Tm TIME); INSERT INTO T VALUES(1,19.99,1234567890123456789,'08:30:00'),(2,-0.1,2.675,NULL),(3,100,1e-7,'23:59:59.5')");
            var shown = QueryPreview.Load(access, "SELECT D,N,Tm FROM T ORDER BY Id", 10);
            string text = string.Join("|", Enumerable.Range(0, 3).SelectMany(row => Enumerable.Range(0, 3).Select(column => shown.FormatCell(row, column))));
            Check(text == "19.99|1234567890123456789|08:30:00|-0.1|2.675|NULL|100|0.0000001|23:59:59.5", "SQLite values are shown wrong: " + text);
            using (var reader = access.GetDataReader("SELECT D FROM T WHERE Id=1; SELECT Tm FROM T WHERE Id=1"))
                Check(reader.Read() && reader[0] is 19.99m && reader.NextResult() && reader.Read() && reader[0] is "08:30:00", "The second result was read like the first one");
            using var session = TableEditorSession.Open(connection, "SQLITE", "main", "T");
            session.Search([new("Tm", "08:30")]); Check(session.Data.Rows.Count == 1, "A time was not found");
            session.Save(session.Data.Rows[0], new Dictionary<string, object> { ["Tm"] = session.Parse("Tm", "9:15", false), ["D"] = session.Parse("D", "5.35", false) });
            Check(Texts(access, "SELECT quote(Tm)||quote(D) FROM T WHERE Id=1") == "'09:15:00'5.35", "An edited time or decimal is stored wrong");
            Check(SQLiteValueReader.ToDecimal(2.675) == 2.675m && Math.Round(SQLiteValueReader.ToDecimal(1.005), 2, MidpointRounding.AwayFromZero) == 1.01m, "Rounding differs from SQL Server");
            return Task.CompletedTask;
        });
        await test("SQLite values return from Excel and CSV files as they were", () =>
        {
            using var access = DbAccessFactory.Create(NewFile("lite"), "SQLITE");
            const string columns = "(Id INTEGER, D decimal(18,4), Tm TIME, B BLOB, Yes BOOLEAN, G uniqueidentifier, Gt uniqueidentifier, S TEXT, Day DATE)";
            access.ExecuteSql($"CREATE TABLE S{columns}; CREATE TABLE T{columns}");
            // T already holds a row in each form of GUID.
            access.ExecuteSql("INSERT INTO S VALUES(1,19.99,'08:30:00',x'0102FF',1,x'11111111222233334444555555555555','11111111-2222-3333-4444-555555555555','a','1900-01-15'),(2,12345678901234.5,'00:00:00',NULL,0,NULL,NULL,'b','2026-01-02')");
            access.ExecuteSql("INSERT INTO T SELECT * FROM S WHERE Id=1");
            const string values = "SELECT Id||quote(D)||quote(Tm)||quote(B)||quote(Yes)||quote(G)||quote(Gt)||quote(S)||quote(date(Day)) FROM ";
            string expected = Texts(access, values + "S ORDER BY Id");
            foreach (string way in Ways)
                foreach (bool mini in way == "csv" ? [false] : new[] { false, true })
                {
                    string file = Export(root, way, access, "SELECT * FROM S");
                    access.ExecuteSql("DELETE FROM T WHERE Id=2"); access.ExecuteSql("UPDATE T SET Id=0");
                    DatabaseOperations.Import(file, "T", access, sourceTableName: "S", options: new ImportReadOptions { UseMiniExcel = mini });
                    string found = Texts(access, values + "T WHERE Id>0 ORDER BY Id");
                    Check(found == expected, $"{way}, MiniExcel {mini}: {found} instead of {expected}");
                    access.ExecuteSql("DELETE FROM T WHERE Id=0");
                }
            return Task.CompletedTask;
        });
        await test("New SQLite dates are written like the others of their column", () =>
        {
            string excel = Path.Combine(root, "days.xlsx"), csv = Path.Combine(root, "days.csv"), connection = NewFile("days");
            using var access = DbAccessFactory.Create(connection, "SQLITE");
            // The columns hold no dates, days without a time, and days with a time.
            const string columns = "(Id INTEGER PRIMARY KEY, D DATE, T DATETIME, Ds DATE, Ts DATETIME, Dl DATE, Tl DATETIME, Moment DATETIME)";
            access.ExecuteSql("CREATE TABLE S(Id INTEGER, D DATE, T DATETIME, Ds DATE, Ts DATETIME, Dl DATE, Tl DATETIME, Moment DATETIME)");
            access.ExecuteSql("INSERT INTO S VALUES(2" + string.Concat(Enumerable.Repeat(",'2026-01-02'", 6)) + ",'2026-01-02 08:30:00')");
            using (var reader = access.GetDataReader("SELECT * FROM S")) ExcelExporter.Save(excel, reader, "S", new ExcelExportOptions { Formatted = false });
            using (var reader = access.GetDataReader("SELECT * FROM S")) CsvExporter.SaveCsv(reader, csv);
            foreach (bool converted in new[] { false, true })
                foreach (string file in new[] { excel, csv })
                {
                    access.ExecuteSql($"DROP TABLE IF EXISTS T; CREATE TABLE T{columns}");
                    access.ExecuteSql($"INSERT INTO T(Id,Ds,Ts,Dl,Tl) VALUES(1,'2026-01-01','2026-01-01','2026-01-01 00:00:00','2026-01-01 00:00:00'); PRAGMA application_id={(converted ? 0x44506932 : 0)}");
                    DatabaseOperations.Import(file, "T", access, sourceTableName: "S");
                    string form = Texts(access, "SELECT length(D)||'|'||length(T)||'|'||length(Ds)||'|'||length(Ts)||'|'||length(Dl)||'|'||length(Tl)||'|'||Moment FROM T WHERE Id=2");
                    string expected = converted ? "19|19|19|19|19|19|2026-01-02 08:30:00" : $"10|{(file == csv ? 10 : 19)}|10|10|19|19|2026-01-02 08:30:00";
                    Check(form == expected, $"Imported dates, converted {converted}, {Path.GetExtension(file)}: {form} instead of {expected}");
                    access.ExecuteSql("DELETE FROM T WHERE Id=2");
                    using var session = TableEditorSession.Open(connection, "SQLITE", "main", "T");
                    session.Save(session.Data.Rows[0], new[] { "D", "Ds", "Ts", "Dl", "Tl" }.ToDictionary(name => name, name => session.Parse(name, "2026-01-05", false)));
                    form = Texts(access, "SELECT length(D)||'|'||length(Ds)||'|'||length(Ts)||'|'||length(Dl)||'|'||length(Tl) FROM T");
                    // An edited value keeps its own form.
                    Check(form == (converted ? "19|10|10|19|19" : "10|10|10|19|19"), $"Edited dates, converted {converted}: {form}");
                    session.Insert(new[] { "D", "Dl", "Tl" }.ToDictionary(name => name, name => session.Parse(name, "2026-01-06", false, true)));
                    form = Texts(access, "SELECT length(D)||'|'||length(Dl)||'|'||length(Tl) FROM T WHERE D LIKE '2026-01-06%'");
                    Check(form == (converted ? "19|19|19" : "10|19|19"), $"Added dates, converted {converted}: {form}");
                }
            return Task.CompletedTask;
        });
        await test("CSV imports keep spaces in texts and ignore them in column names", () =>
        {
            using var access = DbAccessFactory.Create(NewFile("spaces"), "SQLITE"); string file = Path.Combine(root, "spaces.csv");
            access.ExecuteSql("CREATE TABLE T(Id INTEGER, Name TEXT, \" x \" TEXT)");
            File.WriteAllText(file, "Id, name , x \n 1 , a ,\" b \"\n"); DatabaseOperations.Import(file, "T", access, options: new ImportReadOptions { RefuseUnknownFields = true });
            Check(Texts(access, "SELECT quote(Id)||quote(Name)||quote(\" x \") FROM T") == "1' a '' b '", "Spaces were lost or numbers changed: " + Texts(access, "SELECT quote(Id)||quote(Name)||quote(\" x \") FROM T"));
            return Task.CompletedTask;
        });
        await test("MiniExcel refuses texts that are too long for Excel", () =>
        {
            using var access = DbAccessFactory.Create(NewFile("long"), "SQLITE"); access.ExecuteSql("CREATE TABLE T(V TEXT); INSERT INTO T VALUES('" + new string('x', 32768) + "')");
            try { Export(root, "mini", access, "SELECT V FROM T"); throw new Exception("A damaged workbook was written"); }
            catch (Exception ex) when ((ex as ILocalizedError ?? ex.InnerException as ILocalizedError) is { } known) { Check(known.ChineseMessage.Contains("32,767"), known.ChineseMessage); }
            return Task.CompletedTask;
        });
        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server) await test("SQL Server values return from Excel and CSV files as they were", () =>
        {
            string name = "DataPieRoundTrip_" + Guid.NewGuid().ToString("N")[..8];
            var builder = new SqlConnectionStringBuilder(server) { Pooling = false };
            void Master(string sql) { using var connection = new SqlConnection(builder.ToString()); connection.Open(); using var command = new SqlCommand(sql, connection); command.ExecuteNonQuery(); }
            Master($"CREATE DATABASE [{name}]");
            try
            {
                using var access = DbAccessFactory.Create(new SqlConnectionStringBuilder(builder.ToString()) { InitialCatalog = name }.ToString(), "SQLSERVER");
                const string columns = "(Id int, L bigint, D decimal(38,10), M money, G uniqueidentifier, B varbinary(50), P hierarchyid, O datetimeoffset, Tm time, Day date, S nvarchar(20), V rowversion)";
                access.ExecuteSql($"CREATE TABLE S{columns}; CREATE TABLE T{columns}");
                access.ExecuteSql("INSERT INTO S(Id,L,D,M,G,B,P,O,Tm,Day,S) VALUES(1,9223372036854775807,123456789012.3456789,922337203685477.5807,'11111111-2222-3333-4444-555555555555',0x0102FF,'/1/2/','2026-01-02 03:04:05.1234567 +08:00','23:59:59.9999999','1900-01-15',N'x'),(2,5,1.5,1,NULL,NULL,NULL,NULL,'08:30','2026-01-02',N'y')");
                const string values = "SELECT CONCAT_WS('|',Id,L,D,CONVERT(varchar(40),M,2),G,CONVERT(varchar(100),B,2),P.ToString(),O,Tm,Day,S) FROM ";
                string expected = Texts(access, values + "S ORDER BY Id");
                foreach (string way in Ways)
                    foreach (bool mini in way == "csv" ? [false] : new[] { false, true })
                    {
                        string file = Export(root, way, access, "SELECT * FROM S"); access.ExecuteSql("DELETE FROM T");
                        DatabaseOperations.Import(file, "T", access, sourceTableName: "S", options: new ImportReadOptions { UseMiniExcel = mini, RefuseUnknownFields = true });
                        string found = Texts(access, values + "T ORDER BY Id");
                        Check(found == expected, $"{way}, MiniExcel {mini}: {found} instead of {expected}");
                    }
                foreach (string way in new[] { "plain", "mini", "csv" })
                {
                    var times = ShortenedTimes.Collect(); Export(root, way, access, "SELECT CAST('2026-01-02 03:04:05.123' AS datetime2) A, CAST('2026-01-02 03:04:05.1234567' AS datetime2) Exact");
                    Check(way == "csv" ? times.Chinese == "" : times.Chinese.Contains("，Exact 列") && times.English.Contains("in Exact have"), $"{way}: {times.Chinese}");
                }
            }
            finally { Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
            return Task.CompletedTask;
        });
    }

    private static string Export(string root, string way, IDbAccess access, string sql)
    {
        string file = Path.Combine(root, "file." + (way == "csv" ? "csv" : "xlsx")); File.Delete(file);
        if (way == "mini") { ExcelIO.ExportSheetsWithMiniExcel([("S", sql)], file, access); return file; }
        using var reader = access.GetDataReader(sql);
        if (way == "csv") CsvExporter.SaveCsv(reader, file); else ExcelExporter.Save(file, reader, "S", new ExcelExportOptions { Formatted = way == "formatted" });
        return file;
    }

    private static string Texts(IDbAccess access, string sql)
    {
        using var reader = access.GetDataReader(sql); var rows = new List<string>();
        while (reader.Read()) rows.Add(Convert.ToString(reader.GetValue(0))!);
        return string.Join("\n", rows);
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
