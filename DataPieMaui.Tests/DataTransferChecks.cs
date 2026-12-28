using System.Data;
using System.Data.SQLite;
using System.Text;
using DataPieCore;
using DataPieMaui.Services;
using DBUtil;
using static TestDatabase;

/// <summary>Reading, importing and exporting with one SQLite database. Later checks use the data of earlier ones.</summary>
internal static class DataTransferChecks
{
    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        await test("SQL Server import normalizes numeric/date blanks without changing text", () =>
        {
            using var data = new DataTable();
            foreach (var name in new[] { "Additional Expense", "Created", "Label", "Mixed", "Optional" }) data.Columns.Add(name, typeof(object));
            data.Rows.Add(12.5, new DateTime(2026,10,12), "", 1, DBNull.Value);
            data.Rows.Add("", "  ", "  ", "text", DBNull.Value);
            data.Rows.Add(" \t", "", "", "", DBNull.Value);
            data.Rows.Add(2, new DateTime(2026,10,13), "end", 3, DBNull.Value);
            foreach (bool validate in new[] { false, true })
            {
                using var source = data.CreateDataReader();
                using var reader = new ImportValueReader(source, new Dictionary<string, ImportRule> { ["Additional Expense"] = new(BlankAsNull: true), ["Created"] = new(BlankAsNull: true), ["Label"] = new(MaxLength: validate ? 255 : 0) }, "test.xlsx");
                Check(reader.Read() && Convert.ToDouble(reader.GetValue(0)) == 12.5 && reader.GetValue(1) is DateTime, "Nonblank typed values changed");
                Check(reader.Read() && reader.IsDBNull(0) && reader.IsDBNull(1) && reader[0] == DBNull.Value && reader["Created"] == DBNull.Value, "Blank numeric/date values were not NULL");
                var values = new object[5]; Check(reader.GetValues(values) == 5 && values[0] == DBNull.Value && values[1] == DBNull.Value, "GetValues bypassed normalization");
                Check((string)values[2] == "  " && (string)values[3] == "text" && reader.IsDBNull(4), "Text or null content changed");
                Check(reader.Read() && reader.IsDBNull(0) && reader.IsDBNull(1) && (string)reader.GetValue(2) == "", "Whitespace handling failed");
                Check(reader.Read() && Convert.ToInt32(reader[0]) == 2 && reader[1] is DateTime && !reader.IsDBNull(0), "Null leaked into next row");
            }
            foreach (var type in new[] { "int", "decimal", "float", "date", "datetime2", "bit", "time", "uniqueidentifier", "varbinary" }) Check(SqlServerDbAccess.BlankImportValuesBecomeNull(type), "Missing target type " + type);
            foreach (var type in new[] { "nvarchar", "varchar", "text", "xml", "sql_variant" }) Check(!SqlServerDbAccess.BlankImportValuesBecomeNull(type), "Unexpected blank conversion for " + type);
            return Task.CompletedTask;
        });
        await test("Import length validation reports file, data row, column and lengths", () =>
        {
            using var data = new DataTable();
            data.Columns.Add("Name"); data.Columns.Add("Unmapped"); data.Columns.Add("Notes");
            data.Rows.Add(DBNull.Value, "ignored long value", new string('x', 100));
            data.Rows.Add("中文", "", "");
            data.Rows.Add("😀", "", "");
            data.Rows.Add("中文😀", "", "");
            using var source = data.CreateDataReader();
            using var reader = new ImportValueReader(source, new Dictionary<string, ImportRule> { ["Name"] = new(MaxLength: 2) }, "source.xlsx");
            Check(reader.Read() && reader.IsDBNull(0), "NULL or unmapped/MAX column rejected");
            Check(reader.Read() && reader.GetString(0) == "中文", "Exact boundary rejected");
            Check(reader.Read(), "Emoji UTF-16 boundary rejected");
            try { reader.Read(); throw new Exception("Expected length failure"); }
            catch (InvalidOperationException ex)
            {
                string chinese = (ex as ILocalizedError)?.ChineseMessage ?? "";
                Check(chinese.Contains("source.xlsx") && chinese.Contains("数据行号：4")
                    && chinese.Contains("列名：Name") && chinese.Contains("实际长度：4")
                    && chinese.Contains("允许长度：2"), "Missing error context");
                Check(ex.Message.Contains("source.xlsx") && ex.Message.Contains("data row: 4") && ex.Message.Contains("column: Name")
                    && ex.Message.Contains("length: 4") && ex.Message.Contains("allowed: 2"), "Missing English error context");
            }
            return Task.CompletedTask;
        });
        await test("Errors that the user can correct are explained in English and Chinese", () =>
        {
            void Expect(string english, string chinese, Action action)
            {
                try { action(); }
                catch (Exception ex)
                {
                    string translated = (ex as ILocalizedError)?.ChineseMessage ?? "";
                    Check(ex.Message.Contains(english) && !ex.Message.Any(c => c is >= '一' and <= '鿿'), "Wrong English message: " + ex.Message);
                    Check(translated.Contains(chinese), "Wrong Chinese message: " + translated);
                    return;
                }
                throw new Exception("Expected an error: " + english);
            }
            var file = Path.Combine(root, "messages.db"); SQLiteConnection.CreateFile(file);
            Sql(file, "CREATE TABLE Words (Id INTEGER PRIMARY KEY, Word TEXT UNIQUE)");
            using var data = new DataTable(); data.Columns.Add("Word"); data.Rows.Add("a"); data.Rows.Add("b"); data.Rows.Add("a");
            Expect("failed at data row 3", "第 3 行数据（不含表头）", () =>
            {
                using var access = DbAccessFactory.Create(Connection(file), "SQLITE"); using var reader = data.CreateDataReader();
                access.BulkInsert("Words", reader);
            });
            var book = Path.Combine(root, "messages.xlsx");
            void Header(params string[] names) { File.Delete(book); MiniExcelLibs.MiniExcel.SaveAs(book, new[] { names.Select((name, i) => (name, i)).ToDictionary(x => "c" + x.i, x => (object)x.name) }, printHeader: false, sheetName: "S"); }
            Header("A", ""); Expect("empty column names", "空的列名", () => ExcelTableSql.Generate(book, "S", "SQLITE"));
            Header("A", "a"); Expect("duplicate column names", "重复的列名", () => ExcelTableSql.Generate(book, "S", "SQLITE"));
            Expect("no longer exists", "已不存在", () => ExcelTableSql.Generate(book, "Other", "SQLITE"));
            File.WriteAllText(book, "<table><tr><td>not Excel</td></tr></table>");
            Expect("cannot be read as an Excel file", "无法按 Excel 格式读取", () => ExcelTableSql.Sheets(book));
            foreach (bool mini in new[] { true, false })
                Expect("cannot be read as an Excel file", "无法按 Excel 格式读取", () => ExcelIO.ReadImportHeaders(book, "S", new() { UseMiniExcel = mini }));
            using (var wide = new DataTable())
            {
                wide.Columns.Add("Notes"); wide.Rows.Add(new string('x', 32768));
                using var reader = wide.CreateDataReader(); using var exporter = new ExcelExporter(Path.Combine(root, "messages-out.xlsx"));
                Expect("column Notes", "Notes 列中有内容超过", () => exporter.WriteSheet("S", reader));
            }
            // A result column is identified by its position, but the message must name it.
            Expect("Invalid value for Amount", "“Amount”的值无效", () => AnalysisFilters.Build(
                new([new([new("r", "0", "Equals", ["x"])])]), "SQLITE", _ => new SearchColumn("0", typeof(int), "0", "Amount")));
            var number = new ProcedureParameter("@count", SqlDbType.Int, 0, 0, 0, ParameterDirection.Input);
            Expect("@count: \"x\" is not a valid Int value.", "@count：“x”不是有效的 Int 值。", () => number.Bind("Value", "x"));
            var session = new DataPieMaui.Services.Shared.ProcedureExecutionSession("db", new("Procedure", "dbo", "Run"), [number], (_, _) => throw new Exception("Must not run"));
            session.Inputs[0].Mode = "Value"; session.Inputs[0].Text = "x"; session.Review();
            Check(session.Error.StartsWith("@count: \"x\"") && session.ChineseError.StartsWith("@count：“x”"), "Parameter name is repeated or not translated: " + session.ChineseError);
            Expect("Remove GO", "删除 GO", () => DefinitionSqlValidator.PrepareAlter(new("View", "dbo", "V"), "ALTER VIEW dbo.V AS SELECT 1 AS A\nGO"));
            return Task.CompletedTask;
        });
        var path = Path.Combine(root, "source.db"); SQLiteConnection.CreateFile(path);
        Sql(path, "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT); INSERT INTO Items VALUES (1, '中文,quote'); INSERT INTO Items VALUES (2, 'second'); CREATE VIEW ItemNames AS SELECT Name FROM Items;");
        var operations = new DatabaseOperations();
        var info = new DatabaseConnectionInfo("SQLITE", Connection(path), "Fixture");
        await test("SQLite native driver, connection and schema", async () =>
        {
            await operations.ConnectAsync(info);
            Check(operations.Schema!.Tables.Any(t => t.Name == "Items"), "Missing table");
            Check(operations.Schema.DefinitionObjects.Contains(new("View", "main", "ItemNames")), "Missing view");
        });
        await test("Failed connection preserves current session", async () =>
        {
            try { await operations.ConnectAsync(new("SQLITE", Connection(Path.Combine(root, "missing.db")), "Missing")); throw new Exception("Expected failure"); }
            catch (SQLiteException) { }
            Check(operations.Connection == info, "Failed switch replaced active session");
        });
        await test("Bounded query preview and dynamic column names", () =>
        {
            using var access = operations.OpenAccess();
            var data = QueryPreview.Load(access, "SELECT Id AS duplicate, Name AS duplicate FROM Items ORDER BY Id", 1);
            Check(data.Truncated && data.RowCount == 1 && data.GetColumnName(0) != data.GetColumnName(1), "Preview contract failed");
            return Task.CompletedTask;
        });
        await test("Direct preview preserves blobs after disposal and handles row boundaries", () =>
        {
            Sql(path, "CREATE TABLE Blobs (Id INTEGER, Payload BLOB); INSERT INTO Blobs VALUES (1, X'0102'), (2, X''), (3, NULL), (4, X'FF');");
            QueryPreviewResult result;
            using (var access = operations.OpenAccess())
            {
                result = QueryPreview.Load(access, "SELECT * FROM Blobs ORDER BY Id", 4);
                Check(!result.Truncated && result.RowCount == 4, "Exact limit marked truncated");
                var empty = QueryPreview.Load(access, "SELECT * FROM Blobs WHERE 1=0", 1);
                Check(empty.RowCount == 0 && empty.ColumnCount == 2 && !empty.Truncated, "Empty schema lost");
                var limited = QueryPreview.Load(access, "SELECT * FROM Blobs ORDER BY Id", 3);
                Check(limited.Truncated && limited.RowCount == 3, "Limit-plus-one failed");
            }
            Check(result.FormatCell(0, 1) == "0102" && result.FormatCell(3, 1) == "FF", "Binary changed after reader disposal");
            Check(result.FormatCell(1, 1) == "" && result.IsNull(2, 1), "Empty binary confused with NULL");
            var external = (byte[])result.GetValue(0, 1);
            external[0] = 99;
            Check(result.FormatCell(0, 1) == "0102", "Mutable binary backing storage escaped");
            return Task.CompletedTask;
        });
        await test("Query capture preserves scalar NULL, empty and multi-block binary values", () =>
        {
            using var access = operations.OpenAccess();
            using var reader = access.GetDataReader("SELECT Missing, Payload FROM (SELECT Id, NULL AS Missing, Payload FROM Blobs UNION ALL SELECT 5, 7, zeroblob(131073)) ORDER BY Id");
            QueryPreviewResult? preview = null;
            using var archive = QueryResultArchive.Capture(reader, 3, result => preview = result, default, out _);
            Check(preview != null && preview.IsNull(0, 0) && preview.IsNull(2, 1) && preview.FormatCell(1, 1) == "", "Preview lost NULL or empty values");
            var rows = archive.Search(null);
            Check(rows.RowCount == 5 && rows.IsNull(0, 0) && rows.IsNull(2, 1) && rows.FormatCell(1, 1) == "", "Archive lost NULL or empty values");
            Check(Convert.ToInt32(rows.GetValue(4, 0)) == 7 && ((byte[])rows.GetValue(4, 1)).Length == 131073, "Archive truncated a multi-block value");
            return Task.CompletedTask;
        });
        await test("Wide previews cap rows, columns and large values without changing the full archive", () =>
        {
            string projection = "zeroblob(131073) AS Payload, printf('%0600d', n) AS LongText, "
                + string.Join(", ", Enumerable.Range(2, 68).Select(i => $"n AS C{i}"));
            string sql = "WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<70) SELECT "
                + projection + " FROM numbers";
            var limited = QueryPreview.Load(Connection(path), "SQLITE", sql, 100, bounded: true);
            Check(limited is { ColumnCount: 64, TotalColumns: 70, RowCount: 64, Truncated: true, ValuesShortened: true }
                && limited.FormatGridCell(0, 0).Length == 257 && limited.FormatGridCell(0, 1).Length == 513, "Preview budgets were not enforced");
            Check(!new DataPieMaui.Services.QueryResultSnapshot(limited, "test").CanExport, "Partial preview could be exported as a full result");
            var timing = new QueryCaptureTiming();
            QueryPreviewResult? first = null;
            var (preview, archive) = QueryPreview.LoadFull(Connection(path), "SQLITE", sql, 100, page => first = page, default, timing: timing);
            using (archive)
            {
                Check(first == preview && preview.ColumnCount == 64 && archive is { RowCount: 70, ColumnCount: 70 }
                    && timing.ReadAndSave > TimeSpan.Zero, "Capture lost full data, limited first page or timing");
                var match = archive.SearchPreview(get => Convert.ToInt32(get("69")) == 70, 100, [69], default);
                Check(match is { RowCount: 1, ColumnCount: 64, ValuesShortened: true }, "Search could not match an undisplayed column");
                var full = archive.Search(get => Convert.ToInt32(get("69")) == 70, matchColumns: [69]);
                Check(((byte[])full.GetValue(0, 0)).Length == 131073 && ((string)full.GetValue(0, 1)).Length == 600,
                    "The complete archive contains preview values");
            }
            return Task.CompletedTask;
        });
        var csv = Path.Combine(root, "items.csv"); var excel = Path.Combine(root, "items.xlsx");
        await test("File import keeps source worksheet and table names independent of destination names", () =>
        {
            string workbook = Path.Combine(root, "source-mapping.xlsx");
            using (var source = operations.OpenAccess()) ExcelIO.ExportSheetsWithMiniExcel([("Items", "SELECT * FROM Items"), ("Blobs", "SELECT * FROM Blobs")], workbook, source);
            string destination = Path.Combine(root, "mapped-import.db"); SQLiteConnection.CreateFile(destination);
            Sql(destination, "CREATE TABLE Destination(Id INTEGER, Name TEXT)");
            using var target = DbAccessFactory.Create(Connection(destination), "SQLITE");
            DatabaseOperations.Import(workbook, "Destination", target, sourceTableName: "Items");
            Check(Count(destination, "Destination") == 2, "ExcelDataReader used destination name as source worksheet");
            var options = new ImportReadOptions(SampleCsv: false, UseMiniExcel: true);
            Check(ExcelIO.ReadImportHeaders(workbook, "Items", default).SequenceEqual(new[] { "Id", "Name" }), "Low-memory review selected the wrong worksheet");
            DatabaseOperations.Import(workbook, "Destination", target, sourceTableName: "Items", options: options);
            Check(Count(destination, "Destination") == 4, "MiniExcel used destination name as source worksheet");
            DatabaseOperations.Import(path, "Destination", target, sourceTableName: "Items");
            Check(Count(destination, "Destination") == 6, "SQLite source table mapping failed");
            // MiniExcel refuses more than 100,000 empty cells unless the limit is lifted.
            string gap = Path.Combine(root, "gap.xlsx"); MiniExcelLibs.MiniExcel.SaveAs(gap, new[] { new { Id = 1, Name = "first" } }, sheetName: "Items");
            using (var book = System.IO.Compression.ZipFile.Open(gap, System.IO.Compression.ZipArchiveMode.Update))
            {
                var sheet = book.Entries.Single(e => e.Name == "sheet1.xml"); string xml, name = sheet.FullName;
                using (var reader = new StreamReader(sheet.Open())) xml = reader.ReadToEnd();
                string prefix = xml.Contains("</x:sheetData>") ? "x:" : "", end = $"</{prefix}sheetData>"; Check(xml.Contains(end), "The sheet has no rows");
                sheet.Delete();
                using var writer = new StreamWriter(book.CreateEntry(name).Open());
                writer.Write(xml.Replace(end, $"<{prefix}row r=\"60000\"><{prefix}c r=\"A60000\"><{prefix}v>60000</{prefix}v></{prefix}c></{prefix}row>" + end));
            }
            int rows = 0, last = 0;
            using (var file = DbAccessFactory.Create(Connection(destination), "SQLITE"))
            {
                file.ExecuteSql("CREATE TABLE Gap(Id INTEGER, Name TEXT)");
                DatabaseOperations.Import(gap, "Gap", file, sourceTableName: "Items", options: options);
                var result = file.Rows("SELECT COUNT(Id), MAX(Id) FROM Gap").Rows[0]; rows = Convert.ToInt32(result[0]); last = Convert.ToInt32(result[1]);
            }
            Check(rows == 2 && last == 60000, $"Rows after a large gap were lost: {rows}, {last}");
            return Task.CompletedTask;
        });
        await test("Full CSV export is independent of preview limit", () =>
        {
            using var access = operations.OpenAccess(); using var reader = access.GetDataReader("SELECT * FROM Items ORDER BY Id");
            CsvExporter.SaveCsv(reader, csv);
            var text = File.ReadAllText(csv);
            Check(text.Contains("中文,quote") && text.Contains("second") && text.Contains("\"中文,quote\""), "CSV export lost data");
            // Excel recognizes UTF-8 by the byte order mark. Rare characters come back when the file is imported.
            const string rare = "𠮷é😀"; string words = Path.Combine(root, "rare.csv"), rareDb = Path.Combine(root, "rare.db"); SQLiteConnection.CreateFile(rareDb);
            Sql(rareDb, $"CREATE TABLE W(Word TEXT); INSERT INTO W VALUES('{rare}')");
            using (var source = DbAccessFactory.Create(Connection(rareDb), "SQLITE"))
            {
                using (var row = source.GetDataReader("SELECT Word FROM W")) CsvExporter.SaveCsv(row, words);
                Check(File.ReadAllBytes(words).AsSpan().StartsWith(Encoding.UTF8.Preamble), "Excel cannot recognize the encoding");
                DatabaseOperations.Import(words, "W", source);
                Check(source.Rows("SELECT Word FROM W WHERE Word = '" + rare + "'").Rows.Count == 2, "Rare characters were lost in a CSV file");
            }
            return Task.CompletedTask;
        });
        await test("Excel export and CSV/XLSX imports", () =>
        {
            using (var access = operations.OpenAccess())
            using (var reader = access.GetDataReader("SELECT * FROM Items")) ExcelIO.SaveMiniExcel(excel, reader, "Items");
            var destination = Path.Combine(root, "destination.db"); SQLiteConnection.CreateFile(destination);
            Sql(destination, "CREATE TABLE Items (Id INTEGER, Name TEXT)");
            using var target = DbAccessFactory.Create(Connection(destination), "SQLITE");
            DatabaseOperations.Import(csv, "Items", target);
            DatabaseOperations.Import(excel, "Items", target);
            Check(Count(destination, "Items") == 4, "Import row count mismatch");
            DatabaseOperations.Import(path, "Items", target);
            Check(Count(destination, "Items") == 6, "SQLite file import failed");
            return Task.CompletedTask;
        });
        await test("Failed exports keep the previous file and leave nothing behind", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "failed 导出")).FullName;
            string FailingRows() => "SELECT Id, CASE WHEN Id = (SELECT MAX(Id) FROM Items) THEN abs(-9223372036854775808) ELSE 1 END AS V FROM Items ORDER BY Id";
            foreach (string extension in new[] { ".xlsx", ".csv", ".sheets.xlsx" })
            {
                string output = Path.Combine(folder, "旧文件" + extension);
                File.WriteAllText(output, "previous");
                bool failed = false;
                try
                {
                    using var access = operations.OpenAccess();
                    if (extension == ".sheets.xlsx") ExcelIO.ExportSheetsWithMiniExcel([("Items", FailingRows())], output, access);
                    else
                    {
                        using var reader = access.GetDataReader(FailingRows());
                        if (extension == ".csv") CsvExporter.SaveCsv(reader, output); else ExcelIO.SaveMiniExcel(output, reader, "Items");
                    }
                }
                catch (Exception ex) when (ex.ToString().Contains("overflow")) { failed = true; }
                Check(failed && File.ReadAllText(output) == "previous", "A failed export changed the previous file: " + extension);
            }
            Check(Directory.GetFiles(folder).Length == 3, "A failed export left a temporary file");
            return Task.CompletedTask;
        });
        await test("Errors of files and SQLite databases are explained in Chinese", () =>
        {
            string folder = Path.Combine(root, "file-errors"); Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, "订单.xlsx"), missing = Path.Combine(folder, "没有", "a.xlsx"); File.WriteAllText(file, "x");
            void Expect(Action action, params string[] expected)
            {
                try { action(); }
                catch (Exception ex)
                {
                    string text = DatabaseMessages.Chinese(ex);
                    Check(expected.All(text.Contains) && !System.Text.RegularExpressions.Regex.IsMatch(text.Replace(root, ""), "[0-9a-f]{32}"), text + " / " + ex.GetType().Name + " " + ex.HResult.ToString("X") + " " + ex.Message);
                    return;
                }
                throw new Exception("No error: " + expected[0]);
            }
            Expect(() => File.ReadAllText(Path.Combine(folder, "b.csv")), "找不到文件", "b.csv");
            Expect(() => OutputFile.Write(missing, path => File.WriteAllText(path, "x")), "找不到文件夹", "a.xlsx");
            Expect(() => OutputFile.WriteAll([missing], paths => File.WriteAllText(paths[0], "x")), "找不到文件夹", "没有");
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) Expect(() => File.ReadAllText(file), "订单.xlsx”正在被其他程序使用");
            File.SetAttributes(file, FileAttributes.ReadOnly);
            Expect(() => OutputFile.Write(file, path => File.WriteAllText(path, "y")), "没有权限"); File.SetAttributes(file, FileAttributes.Normal);
            Expect(() => File.WriteAllText(folder, "x"), "没有权限", "file-errors");
            Expect(() => File.WriteAllText(Path.Combine(folder, "a<b.txt"), "x"), "写法不正确");
            Expect(() => throw new IOException("There is not enough space on the disk. : 'D:\\x.xlsx.0123456789abcdef0123456789abcdef.xlsx'", unchecked((int)0x80070070)), "磁盘空间不足", @"“D:\x.xlsx”");
            Expect(() => throw new System.ComponentModel.Win32Exception(1155), "没有可以打开此类文件的程序");
            Expect(() => throw new IOException("Script changed."), "Script changed.");

            string bad = Path.Combine(folder, "bad.db"), locked = Path.Combine(folder, "locked.db"); File.WriteAllText(bad, new string('x', 5000));
            void Sql(string path, string sql, string options = "") { using var connection = new SQLiteConnection($"Data Source={path};Pooling=False;Default Timeout=1;{options}"); connection.Open(); using var command = new SQLiteCommand(sql, connection); command.ExecuteNonQuery(); }
            Expect(() => Sql(bad, "CREATE TABLE T(A)"), "不是可以打开的 SQLite 数据库");
            Expect(() => Sql(Path.Combine(folder, "none.db"), "SELECT 1", "FailIfMissing=True"), "无法打开数据库文件");
            Sql(locked, "CREATE TABLE T(A)");
            Expect(() => Sql(locked, "INSERT INTO T VALUES(1)", "Read Only=True"), "只读");
            using (var holder = new SQLiteConnection($"Data Source={locked};Pooling=False"))
            {
                holder.Open(); using var command = new SQLiteCommand("BEGIN EXCLUSIVE", holder); command.ExecuteNonQuery();
                Expect(() => Sql(locked, "INSERT INTO T VALUES(1)"), "正在被其他程序或操作使用");
            }
            return Task.CompletedTask;
        });
        await test("Multi-sheet MiniExcel export", () =>
        {
            using var access = operations.OpenAccess();
            var output = Path.Combine(root, "multi.xlsx");
            ExcelIO.ExportSheetsWithMiniExcel([("Items", "SELECT * FROM Items"), ("ItemNames", "SELECT * FROM ItemNames")], output, access);
            var sheets = MiniExcelLibs.MiniExcel.GetSheetNames(output);
            Check(sheets.SequenceEqual(new[] { "Items", "ItemNames" }), "Missing worksheet");
            return Task.CompletedTask;
        });
        await test("Folder import includes only supported batch formats", () =>
        {
            File.WriteAllText(Path.Combine(root, "ignored.txt"), "ignore");
            File.WriteAllText(Path.Combine(root, "~$open.xlsx"), "lock file of Excel");
            var files = ImportFiles.GetFiles(root);
            Check(files.All(f => f.Name != "~$open.xlsx"), "The lock file of an open workbook would be imported");
            Check(files.Any(f => f.Name == "items.csv") && files.All(f => f.Extension is ".csv" or ".xlsx"), "Batch filter changed");
            return Task.CompletedTask;
        });
    }
}
