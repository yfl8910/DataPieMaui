using System.Data;
using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Services;
using DBUtil;

internal static class SQLiteImportChecks
{
    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        await test("SQLite Excel import maps only common columns without case sensitivity", () =>
        {
            var path = Path.Combine(root, "excel-column-mapping.db");
            using var target = DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = path }.ToString(), "SQLITE");
            target.ExecuteSql("CREATE TABLE Products(Id INTEGER PRIMARY KEY, ProductName TEXT NOT NULL, Quantity INTEGER, Note TEXT DEFAULT 'default note')");
            var excel = Path.Combine(root, "excel-column-mapping.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(excel, new[]
            {
                new Dictionary<string, object?> { ["PRODUCTNAME"] = "Apple", ["quantity"] = 5, ["Extra"] = "ignored", ["ID"] = 500 },
                new Dictionary<string, object?> { ["PRODUCTNAME"] = "Pear", ["quantity"] = "", ["Extra"] = "ignored", ["ID"] = 501 }
            }, sheetName: "Products");
            DatabaseOperations.Import(excel, "Products", target);
            ExcelIO.ExcelDataReaderImport(excel, "Products", target);
            using (var rows = target.GetDataReader("SELECT Id,ProductName,Quantity,Note FROM Products ORDER BY Id"))
            {
                for (int i = 0; i < 4; i++)
                {
                    Check(rows.Read() && Convert.ToInt64(rows[0]) == i + 1 && Convert.ToString(rows[1]) == (i % 2 == 0 ? "Apple" : "Pear") && Convert.ToString(rows[3]) == "default note", "Common columns, generated IDs or destination defaults were not preserved");
                    Check(i % 2 == 0 ? Convert.ToInt64(rows[2]) == 5 : rows.IsDBNull(2), "Numeric blanks were not normalized");
                }
                Check(!rows.Read(), "Unexpected import rows");
            }
            using var noMatch = new DataTable(); noMatch.Columns.Add("Unrelated"); noMatch.Rows.Add("value");
            using (var reader = noMatch.CreateDataReader())
            {
                try { target.BulkInsert("Products", reader); throw new Exception("Expected missing-column error"); }
                catch (InvalidOperationException ex) { Check(ex.Message.Contains("No matching columns"), "Missing-column error was not clear"); }
            }
            using var duplicate = new DataTable(); duplicate.Columns.Add("ProductName"); duplicate.Columns.Add("productname"); duplicate.Rows.Add("one", "two");
            using (var reader = duplicate.CreateDataReader())
            {
                try { target.BulkInsert("Products", reader); throw new Exception("Expected ambiguous-column error"); }
                catch (InvalidOperationException ex) { Check(ex.Message.Contains("Multiple source columns"), "Ambiguous source columns were not rejected"); }
            }
            using var count = target.GetDataReader("SELECT COUNT(*) FROM Products"); count.Read();
            Check(Convert.ToInt64(count[0]) == 4, "Rejected imports inserted rows");
            return Task.CompletedTask;
        });
        await test("SQLite import handles numeric blanks and preserves text and mixed values", () =>
        {
            var path = Path.Combine(root, "numeric-blanks.db");
            using var target = DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = path }.ToString(), "SQLITE");
            target.ExecuteSql("CREATE TABLE Mixed(Amount REAL, Count INTEGER, Created DATE, Label TEXT, Flexible TEXT, Payload BLOB)");
            using var data = new DataTable();
            foreach (var column in new[] { "Amount", "Count", "Created", "Label", "Flexible", "Payload" }) data.Columns.Add(column, typeof(object));
            data.Rows.Add(12.5, 1, new DateTime(2026,10,12), "", 4.5, new byte[] { 1,2 });
            data.Rows.Add("", "  ", "", "  ", "", new byte[] { 3 });
            data.Rows.Add(DBNull.Value, 3, new DateTime(2026,10,13,10,0,0), "after", "text", DBNull.Value);
            using (var reader = data.CreateDataReader()) target.BulkInsert("Mixed", reader);
            using (var reader = target.GetDataReader("SELECT Amount,Count,Created,Label,Flexible,Payload FROM Mixed ORDER BY rowid"))
            {
                Check(reader.Read() && Convert.ToDouble(reader[0]) == 12.5 && Convert.ToString(reader[3]) == "", "First row changed");
                Check(reader.Read() && reader.IsDBNull(0) && reader.IsDBNull(1) && reader.IsDBNull(2), "Numeric/date blanks were not NULL");
                Check(Convert.ToString(reader[3]) == "  " && Convert.ToString(reader[4]) == "" && ((byte[])reader[5]).SequenceEqual(new byte[] {3}), "Text or binary values changed");
                Check(reader.Read() && reader.IsDBNull(0) && Convert.ToInt32(reader[1]) == 3 && Convert.ToString(reader[4]) == "text", "Parameter types leaked across rows");
            }
            target.ExecuteSql("CREATE TABLE ExcelBlanks(Amount REAL, Label TEXT)");
            var excel = Path.Combine(root, "numeric-blanks.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(excel, new[]
            {
                new Dictionary<string,object?> { ["Amount"] = 1.5, ["Label"] = "first" },
                new Dictionary<string,object?> { ["Amount"] = "", ["Label"] = "" },
                new Dictionary<string,object?> { ["Amount"] = "  ", ["Label"] = "  " },
                new Dictionary<string,object?> { ["Amount"] = 2.5, ["Label"] = "last" }
            }, sheetName:"ExcelBlanks");
            DatabaseOperations.Import(excel, "ExcelBlanks", target);
            using var count = target.GetDataReader("SELECT COUNT(*), SUM(Amount IS NULL), SUM(Amount) FROM ExcelBlanks"); count.Read();
            Check(Convert.ToInt64(count[0]) == 4 && Convert.ToInt64(count[1]) == 2 && Convert.ToDouble(count[2]) == 4, "Excel import with numeric blanks failed");
            return Task.CompletedTask;
        });
        await test("Numbers imported into SQLite text columns are written without a decimal point or exponent", () =>
        {
            var excel = Path.Combine(root, "text-numbers.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(excel, new[] { new Dictionary<string, object?> { ["Code"] = 1001d, ["Phone"] = 13800138000d, ["Card"] = 622202123456789000d, ["Price"] = 1.5, ["Rate"] = 0.00001, ["Negative"] = -20d, ["Text"] = "007.0", ["Amount"] = 3d, ["Loose"] = 4d } }, sheetName: "T");
            foreach (string password in new[] { "", "pw" })
                foreach (bool mini in new[] { false, true })
                {
                    var text = new SQLiteConnectionStringBuilder { DataSource = Path.Combine(root, $"text-numbers{password}{mini}.db"), Pooling = false, FailIfMissing = false }; if (password.Length > 0) text.Password = password;
                    using var target = DbAccessFactory.Create(text.ToString(), "SQLITE");
                    target.ExecuteSql("CREATE TABLE T(Code TEXT, Phone VARCHAR(20), Card NVARCHAR(30), Price TEXT, Rate CLOB, Negative TEXT, Text TEXT, Amount REAL, Loose)");
                    DatabaseOperations.Import(excel, "T", target, options: new ImportReadOptions(false, mini));
                    using var reader = target.GetDataReader("SELECT Code||'|'||Phone||'|'||Card||'|'||Price||'|'||Rate||'|'||Negative||'|'||Text||'|'||typeof(Amount)||'|'||typeof(Loose) FROM T"); reader.Read();
                    Check(reader.GetString(0) == "1001|13800138000|622202123456789000|1.5|0.00001|-20|007.0|real|real", "Wrong text: " + reader.GetString(0));
                }
            return Task.CompletedTask;
        });
        await test("SQLite refuses imports without their parent rows and clearing tables that are referenced", () =>
        {
            foreach (string password in new[] { "", "pw" })
            {
                var text = new SQLiteConnectionStringBuilder { DataSource = Path.Combine(root, "references" + password + ".db"), Pooling = false, FailIfMissing = false }; if (password.Length > 0) text.Password = password;
                using var target = DbAccessFactory.Create(text.ToString(), "SQLITE");
                target.ExecuteSql("""
                    PRAGMA foreign_keys=OFF;
                    CREATE TABLE P(Id INTEGER PRIMARY KEY, Code TEXT COLLATE NOCASE UNIQUE);
                    CREATE TABLE C(Id INTEGER PRIMARY KEY, P INTEGER REFERENCES p ON DELETE CASCADE, Code TEXT REFERENCES P(Code), Boss INTEGER REFERENCES C(Id), Gone INTEGER REFERENCES Missing(Id));
                    CREATE TABLE W(K TEXT PRIMARY KEY, P INTEGER REFERENCES P(Id)) WITHOUT ROWID;
                    CREATE TABLE Two(A INTEGER, B INTEGER, PRIMARY KEY(A,B)); CREATE TABLE "It's"(rowid TEXT, A INTEGER, B INTEGER, FOREIGN KEY(A,B) REFERENCES Two);
                    INSERT INTO P VALUES(1,'a'),(2,'b'); INSERT INTO Two VALUES(1,2);
                    INSERT INTO C(Id,P) VALUES(1,77); INSERT INTO W VALUES('old',77);
                    """);
                long Count(string table) { using var reader = target.GetDataReader($"SELECT COUNT(*) FROM \"{table}\""); reader.Read(); return reader.GetInt64(0); }
                long Import(string table, params object?[][] rows)
                {
                    using var data = new DataTable(); foreach (var name in rows[0]) data.Columns.Add((string)name!, typeof(object));
                    foreach (var row in rows.Skip(1)) data.Rows.Add(row.Select(value => value ?? DBNull.Value).ToArray());
                    using var reader = data.CreateDataReader(); return target.BulkInsert(table, reader);
                }
                string Refused(Action action) { try { action(); } catch (RefusedOperationException ex) { return ex.Message + " / " + ex.ChineseMessage; } throw new Exception("Not refused"); }

                string missing = Refused(() => Import("C", ["P"], [1], [98], [99], [null]));
                Check(missing.Contains("Values of P that do not exist in p: 2, for example \"98\"") && missing.Contains("有 2 行的 P 在表 p 中找不到，例如“98”") && Count("C") == 1, missing);
                Check(Refused(() => Import("C", ["Code"], ["zz"])).Contains("“zz”") && Import("C", ["P", "Code"], ["1", "A"]) == 1, "The type or collation of the parent was not used");
                // Id 3 is the next row, and the reference to a table that does not exist cannot be checked.
                Check(Import("C", ["Boss", "Gone"], [4, 5], [null, null]) == 2, "A later row of the same file was not found");
                Check(Refused(() => Import("W", ["K", "P"], ["x", 1], ["y", 99])).Contains("not exist in P: 1.") && Import("W", ["K", "P"], ["x", 1]) == 1 && Count("W") == 2, "A table without row numbers was checked wrongly");
                Check(Refused(() => Import("It's", ["rowid", "A", "B"], ["r", 1, 3])).Contains("“1, 3”") && Import("It's", ["rowid", "A", "B"], ["r", 1, 2], ["s", 1, null]) == 2, "A key of two columns was checked wrongly");

                string clear = Refused(() => target.TruncateTable("P"));
                Check(clear.Contains("rows of C still reference it") && clear.Contains("表 C 中还有记录引用它") && Count("P") == 2 && Count("C") == 4, clear);
                // Rows of the table itself, empty references and rows whose parent was already missing do not count.
                target.TruncateTable("C"); Check(Count("C") == 0 && Refused(() => target.TruncateTable("P")).Contains("表 W "), "A table that references itself was not cleared");
                target.ExecuteSql("DELETE FROM W WHERE K='x'"); Check(target.TruncateTable("P") == 2 && Count("P") == 0 && Count("W") == 1, "An old missing reference kept the table from being cleared");
            }
            return Task.CompletedTask;
        });
        await test("Error cells of a workbook stop the import instead of becoming empty or text", () =>
        {
            string book = Path.Combine(root, "error-cells.xlsx"); ErrorBook(book);
            foreach (bool mini in new[] { false, true })
            {
                using var target = DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = Path.Combine(root, $"error-cells{mini}.db"), Pooling = false }.ToString(), "SQLITE");
                target.ExecuteSql("CREATE TABLE T(A TEXT, N REAL); CREATE TABLE OnlyA(A TEXT); CREATE TABLE OnlyN(N REAL)");
                string Refused(string table) { try { DatabaseOperations.Import(book, table, target, false, "T", new ImportReadOptions(false, mini)); return "imported"; } catch (RefusedOperationException ex) { return ex.Message + " / " + ex.ChineseMessage; } }
                string first = Refused("T"), number = Refused("OnlyN");
                Check(first.Contains("data row 2 (header not counted), column A: The cell shows the Excel error #N/A.") && first.Contains("第 2 行数据（不含表头），A 列。原因：单元格是 Excel 错误值 #N/A。"), first);
                Check(number.Contains("第 3 行数据（不含表头），N 列") && number.Contains("#DIV/0!"), number);
                using var reader = target.GetDataReader("SELECT (SELECT COUNT(*) FROM T)+(SELECT COUNT(*) FROM OnlyN)"); reader.Read(); Check(reader.GetInt64(0) == 0, "Rows were kept");
            }
            // An error in a column that is not imported does not matter.
            using var skipped = DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = Path.Combine(root, "error-cells-skipped.db"), Pooling = false }.ToString(), "SQLITE");
            skipped.ExecuteSql("CREATE TABLE T(Other TEXT)"); foreach (bool mini in new[] { false, true }) Check(DatabaseOperations.Import(book, "T", skipped, false, "T", new ImportReadOptions(false, mini)) == 3, "An unused error stopped the import");
            return Task.CompletedTask;
        });
        await test("SQLite import errors identify the data row and roll back the file", () =>
        {
            var path = Path.Combine(root,"blank-rollback.db");
            using var target = DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = path }.ToString(),"SQLITE");
            target.ExecuteSql("CREATE TABLE RequiredValues(Amount REAL NOT NULL)");
            using var data = new DataTable(); data.Columns.Add("Amount",typeof(object)); data.Rows.Add(1.5); data.Rows.Add("");
            using var reader = data.CreateDataReader();
            try { target.BulkInsert("RequiredValues",reader); throw new Exception("Expected NOT NULL failure"); }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("data row 2") && ex.InnerException != null,"Missing row context"); }
            using var count = target.GetDataReader("SELECT COUNT(*) FROM RequiredValues"); count.Read();
            Check(Convert.ToInt64(count[0]) == 0,"Failed file was partially committed");
            return Task.CompletedTask;
        });
    }
    /// <summary>A sheet with the columns A, N and Other, and errors in A of row 2 and N of row 3.</summary>
    internal static void ErrorBook(string path)
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main", office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships", package = "http://schemas.openxmlformats.org/package/2006/";
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        void Write(string name, string xml) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + xml); }
        string Relation(string type, string target) => $"<Relationships xmlns=\"{package}relationships\"><Relationship Id=\"rId1\" Type=\"{office}/{type}\" Target=\"{target}\"/></Relationships>";
        string Cell(string place, string text) => $"<c r=\"{place}\" t=\"inlineStr\"><is><t>{text}</t></is></c>";
        Write("[Content_Types].xml", $"<Types xmlns=\"{package}content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
        Write("_rels/.rels", Relation("officeDocument", "xl/workbook.xml")); Write("xl/_rels/workbook.xml.rels", Relation("worksheet", "worksheets/sheet1.xml"));
        Write("xl/workbook.xml", $"<workbook xmlns=\"{main}\" xmlns:r=\"{office}\"><sheets><sheet name=\"T\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
        Write("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{main}\"><sheetData><row r=\"1\">{Cell("A1", "A")}{Cell("B1", "N")}{Cell("C1", "Other")}</row><row r=\"2\">{Cell("A2", "#1")}<c r=\"B2\"><v>1</v></c>{Cell("C2", "x")}</row>"
            + $"<row r=\"3\"><c r=\"A3\" t=\"e\"><f>NA()</f><v>#N/A</v></c><c r=\"B3\"><v>2</v></c>{Cell("C3", "y")}</row><row r=\"4\">{Cell("A4", "ok")}<c r=\"B4\" t=\"e\"><v>#DIV/0!</v></c>{Cell("C4", "z")}</row></sheetData></worksheet>");
    }
    private static void Check(bool condition,string message) { if(!condition) throw new Exception(message); }
}
