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
    private static void Check(bool condition,string message) { if(!condition) throw new Exception(message); }
}
