using System.Data;
using System.IO.Compression;
using System.Xml.Linq;
using DataPieCore;

internal static class ExcelExporterChecks
{
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static XDocument Read(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        return XDocument.Load(stream);
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        await test("Standard Excel exports retain values in formatted and plain modes", () =>
        {
            using var table = new DataTable();
            table.Columns.Add("Text", typeof(string)); table.Columns.Add("Ratio %", typeof(decimal));
            table.Columns.Add("Date", typeof(DateTime)); table.Columns.Add("Flag", typeof(bool)); table.Columns.Add("Id", typeof(long));
            table.Rows.Add("=1+1", 0.125m, new DateTime(2026, 10, 27, 12, 30, 0), true, 1234567890123456789L);
            table.Rows.Add(" spaced \n text ", DBNull.Value, DBNull.Value, false, 2L);
            foreach (bool formatted in new[] { true, false })
            {
                string path = Path.Combine(root, $"standard-{formatted}.xlsx");
                using var reader = table.CreateDataReader();
                ExcelExporter.Save(path, reader, "Data", new ExcelExportOptions { Formatted = formatted });
                Check(!reader.IsClosed, "Exporter disposed caller's reader");
                using var zip = ZipFile.OpenRead(path);
                var xml = Read(zip, "xl/worksheets/sheet1.xml");
                XElement Cell(string reference) => xml.Descendants(Ns + "c").Single(c => (string?)c.Attribute("r") == reference);
                Check(!xml.Descendants(Ns + "f").Any() && Cell("A2").Descendants(Ns + "t").Single().Value == "=1+1", "Text became a formula");
                Check(Cell("E2").Descendants(Ns + "t").Single().Value == "1234567890123456789", "Long ID precision was lost");
                Check(Cell("B2").Element(Ns + "v")!.Value == "0.125" && (string?)Cell("D2").Attribute("t") == "b", "Typed values changed");
                Check((string?)Cell("C2").Attribute("s") == (formatted ? "8" : "2"), "Date lost its readable date format");
                Check(xml.Descendants(Ns + "row").Count() == 3, "Worksheet row count changed");
                Check(xml.Descendants(Ns + "pane").Any() == formatted && xml.Descendants(Ns + "cols").Any() == formatted && xml.Descendants(Ns + "autoFilter").Any() == formatted, "Formatting mode did not control layout");
                Check((string?)Cell("B2").Attribute("s") == (formatted ? "6" : "0") && (string?)Cell("A1").Attribute("s") == (formatted ? "1" : "0"), "Plain export retained decorative formats");
                using var loaded = MiniExcelLibs.MiniExcel.QueryAsDataTable(path, useHeaderRow: true);
                Check(loaded.Rows.Count == 2 && Convert.ToString(loaded.Rows[0]["Id"]) == "1234567890123456789", "Workbook could not be read back");
            }
            return Task.CompletedTask;
        });
        await test("Standard Excel preserves the 15-digit boundary for signed, unsigned and decimal values", () =>
        {
            using var table = new DataTable();
            table.Columns.Add("Signed", typeof(long));
            table.Columns.Add("Unsigned", typeof(ulong));
            table.Columns.Add("Decimal", typeof(decimal));
            table.Rows.Add(-999999999999999L, 999999999999999UL, -1234567890123.45m);
            table.Rows.Add(-1000000000000000L, 1000000000000000UL, -1234567890123.450m);
            using var reader = table.CreateDataReader();
            string path = Path.Combine(root, "precision.xlsx");
            ExcelExporter.Save(path, reader, options: new ExcelExportOptions { Formatted = false });
            using var zip = ZipFile.OpenRead(path);
            var rows = Read(zip, "xl/worksheets/sheet1.xml").Descendants(Ns + "row").ToArray();
            Check(rows[1].Descendants(Ns + "v").Select(v => v.Value).SequenceEqual(["-999999999999999", "999999999999999", "-1234567890123.45"]), "15-digit values must remain numeric");
            Check(rows[2].Descendants(Ns + "t").Select(t => t.Value).SequenceEqual(["-1000000000000000", "1000000000000000", "-1234567890123.450"]), "16-digit values must retain exact text");
            return Task.CompletedTask;
        });
        await test("Formatted Excel shows two decimals and short dates without changing values", () =>
        {
            using var table = new DataTable();
            foreach (var (name, type) in new[] { ("Id", typeof(int)), ("Amount", typeof(object)), ("Money", typeof(decimal)), ("Day", typeof(DateTime)), ("Moment", typeof(DateTime)), ("Whole", typeof(decimal)), ("客户名称", typeof(string)) })
                table.Columns.Add(name, type);
            var day = new DateTime(2026, 1, 5);
            table.Rows.Add(10248, 5L, 1234567890123.4500m, day, day, 12m, new string('中', 10));
            table.Rows.Add(10249, 1280.125, 19201.8750m, new DateTime(1753, 1, 1), day.AddHours(9), 13m, "x");
            table.Rows.Add(10250, DBNull.Value, 12345678901234.567m, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
            for (int i = 0; i < 1000; i++) table.Rows.Add(i, 7L, 1m, day, day, 1m, "y");
            table.Rows.Add(1, 8L, 0.0035m, day.AddMinutes(1), day, 1.5m, "last");
            string path = Path.Combine(root, "formatted.xlsx");
            using var reader = table.CreateDataReader();
            ExcelExporter.Save(path, reader, "Orders");
            using var zip = ZipFile.OpenRead(path);
            var xml = Read(zip, "xl/worksheets/sheet1.xml");
            var formats = Read(zip, "xl/styles.xml").Descendants(Ns + "cellXfs").Single().Elements(Ns + "xf").Select(x => (int)x.Attribute("numFmtId")!).ToArray();
            var cells = xml.Descendants(Ns + "c").ToDictionary(c => (string)c.Attribute("r")!);
            int Format(string cell) => formats[(int)cells[cell].Attribute("s")!];
            string Value(string cell) => cells[cell].Element(Ns + "v")!.Value;
            Check(formats.Length == 30 && Format("A2") == 1 && Format("F2") == 1, "Whole numbers must not get separators or decimals");
            Check(new[] { "B2", "B3", "B1005", "C2", "C3", "C1005", "F1005" }.All(cell => Format(cell) == 4), "A decimal column did not use 1,234.50 throughout");
            Check(Value("B3") == "1280.125" && Value("C2") == "1234567890123.45" && Value("C1005") == "0.0035", "Formatting changed a stored value");
            Check(cells["C4"].Descendants(Ns + "t").Single().Value == "12345678901234.567", "A 17-digit number lost precision");
            Check(Format("D2") == 166 && Format("D1005") == 165 && Format("E2") == 165, "Dates did not show the right amount of detail");
            Check(cells["D3"].Descendants(Ns + "t").Single().Value == "1753-01-01", "A date Excel cannot store was damaged");
            Check(cells.Count == 1005 * 7 && cells["G4"].IsEmpty, "Empty cells broke the row lines");
            var widths = xml.Descendants(Ns + "col").Select(c => (int)c.Attribute("width")!).ToArray();
            Check(widths[6] == 23 && widths[2] == 25 && widths.All(w => w is >= 8 and <= 40), "Column widths do not fit the text: " + string.Join(",", widths));
            return Task.CompletedTask;
        });
        await test("Formatted Excel is compact and prints all columns on one page", () =>
        {
            string path = Path.Combine(root, "compact.xlsx");
            using (var workbook = new ExcelExporter(path))
            {
                using var table = new DataTable();
                foreach (var (name, type) in new[] { ("Country Code", typeof(string)), ("Cost Center Code", typeof(string)), ("Amount Debit", typeof(decimal)), ("Note", typeof(string)) }) table.Columns.Add(name, type);
                table.Rows.Add("CN", "1000AB0001", 12.5m, new string('x', 90));
                using var plain = new DataTable(); plain.Columns.Add("Country Code"); plain.Rows.Add("CN");
                using var one = new DataTable(); one.Columns.Add("Id", typeof(int)); one.Rows.Add(1);
                using (var reader = plain.CreateDataReader()) workbook.WriteSheet("Plain", reader, new() { Formatted = false });
                using (var reader = table.CreateDataReader()) workbook.WriteSheet("It's", reader);
                using (var reader = one.CreateDataReader()) workbook.WriteSheet("One", reader);
                workbook.Complete();
            }
            using var zip = ZipFile.OpenRead(path);
            var sheet = Read(zip, "xl/worksheets/sheet2.xml");
            string Widths(XContainer xml) => string.Join(",", xml.Descendants(Ns + "col").Select(c => (string)c.Attribute("width")!));
            string Heights(XContainer xml) => string.Join(",", xml.Descendants(Ns + "row").Select(r => (string?)r.Attribute("ht")));
            Check(Widths(sheet) == "11,15,15,40" && Heights(sheet) == "34,17", "Two-line header: " + Widths(sheet) + " / " + Heights(sheet));
            var single = Read(zip, "xl/worksheets/sheet3.xml");
            Check(Widths(single) == "12" && Heights(single) == "24,17", "One-line header: " + Widths(single) + " / " + Heights(single));
            Check(sheet.Root!.Elements().Select(e => e.Name.LocalName).SequenceEqual(["sheetPr", "sheetViews", "cols", "sheetData", "autoFilter", "pageMargins", "pageSetup"]), "Excel requires this order of parts");
            Check(!Read(zip, "xl/worksheets/sheet1.xml").Descendants(Ns + "pageSetup").Any(), "Plain mode got print settings");
            Check(Read(zip, "xl/workbook.xml").Descendants(Ns + "definedName").Select(n => (string)n.Attribute("localSheetId")! + n.Value).SequenceEqual(["1'It''s'!$1:$1", "2'One'!$1:$1"]), "Header rows are not repeated when printing");
            return Task.CompletedTask;
        });
        await test("Formatted Excel styles suit narrow, wide, long and empty tables without changing values", () =>
        {
            DataTable Table(int columns, params object[] first)
            {
                var table = new DataTable();
                for (int i = 0; i < columns; i++) table.Columns.Add("Column " + i, first.Length > i ? first[i].GetType() : typeof(string));
                if (first.Length > 0) for (int i = 0; i < 3; i++) table.Rows.Add(first);
                return table;
            }
            var day = new DateTime(2026, 1, 5); string note = string.Join(" ", Enumerable.Repeat("word", 40));
            DataTable[] tables = [Table(4, 7L, note, day, -12.5m), Table(60, 7L, "text"), Table(3)];
            string[]? plain = null;
            foreach (var style in Enum.GetValues<ExcelStyle>())
            {
                string path = Path.Combine(root, "style-" + style + ".xlsx");
                using (var workbook = new ExcelExporter(path))
                {
                    for (int i = 0; i < tables.Length; i++) { using var reader = tables[i].CreateDataReader(); workbook.WriteSheet("T" + i, reader, ExcelExportOptions.For(style)); }
                    workbook.Complete();
                }
                using var zip = ZipFile.OpenRead(path);
                var sheets = Enumerable.Range(1, 3).Select(i => Read(zip, $"xl/worksheets/sheet{i}.xml")).ToArray();
                var values = sheets.SelectMany(x => x.Descendants(Ns + "c")).Select(c => (string?)c.Attribute("r") + "=" + c.Value).ToArray();
                Check((plain ??= values).SequenceEqual(values), style + " changed values");
                var formats = Read(zip, "xl/styles.xml").Descendants(Ns + "cellXfs").Single().Elements().ToArray();
                XElement Look(string cell) => formats[(int)sheets[0].Descendants(Ns + "c").Single(c => (string?)c.Attribute("r") == cell).Attribute("s")!];
                Check(formats.Length == 30 && (int)Look("C2").Attribute("numFmtId")! == 166 && (int)Look("D2").Attribute("numFmtId")! == 4, style + " lost number formats");
                Check(new[] { "A1", "B2" }.Select(c => (int)Look(c).Attribute("borderId")!).SequenceEqual(style switch { ExcelStyle.Compact => [1, 2], ExcelStyle.Report => [0, 0], _ => [3, 3] }), style + " has the wrong lines");
                bool report = style == ExcelStyle.Report;
                Check((Look("B2").Element(Ns + "alignment")!.Attribute("wrapText") != null) == report && ((double)sheets[0].Descendants(Ns + "row").ElementAt(1).Attribute("ht")! > 80) == report, style + " shows long text wrongly");
                Check(sheets.Select(x => x.Descendants(Ns + "conditionalFormatting").Any()).SequenceEqual([report, report, false]) && sheets[0].Descendants(Ns + "headerFooter").Any() == report, style + " has the wrong shading or footer");
                Check(sheets.Select(x => (string)x.Descendants(Ns + "pageSetup").Single().Attribute("orientation")!).SequenceEqual(["portrait", "landscape", "portrait"]), style + " prints the wrong way");
                Check(sheets.Select(x => x.Descendants(Ns + "pageSetUpPr").Any()).SequenceEqual([true, false, true]), "A very wide table was squeezed onto one page");
                Check(Read(zip, "xl/workbook.xml").Descendants(Ns + "definedName").Select(n => n.Value).SequenceEqual(["'T0'!$1:$1", "'T1'!$A:$A,'T1'!$1:$1", "'T2'!$1:$1"]), "Wrong rows or columns repeated in print");
                using var loaded = MiniExcelLibs.MiniExcel.QueryAsDataTable(path, useHeaderRow: true);
                Check(loaded.Rows.Count == 3 && Convert.ToString(loaded.Rows[0][1]) == note, style + " could not be read back");
            }
            return Task.CompletedTask;
        });
        await test("Every Excel writer keeps dates that Excel cannot store as text", () =>
        {
            using var table = new DataTable(); table.Columns.Add("Day", typeof(DateTime));
            table.Rows.Add(new DateTime(1753, 1, 1)); table.Rows.Add(new DateTime(1899, 12, 30, 8, 5, 0)); table.Rows.Add(new DateTime(1900, 1, 1)); table.Rows.Add(new DateTime(2026, 1, 5));
            foreach (string mode in new[] { "standard", "formatted", "mini" })
            {
                string path = Path.Combine(root, "early-" + mode + ".xlsx");
                using (var reader = table.CreateDataReader())
                    if (mode == "standard") ExcelExporter.Save(path, reader, "Data", new ExcelExportOptions { Formatted = false });
                    else ExcelIO.Save(path, reader, "Data", mode == "formatted" ? ExcelStyle.Compact : null);
                using var loaded = MiniExcelLibs.MiniExcel.QueryAsDataTable(path, useHeaderRow: true);
                var values = loaded.Rows.Cast<DataRow>().Select(row => row[0]).ToArray();
                Check(values[0] is "1753-01-01" && values[1] is "1899-12-30 08:05:00", mode + " damaged a date before 1900: " + string.Join(" | ", values));
                Check(mode == "mini" ? values[2] is DateTime : values[2] is "1900-01-01", mode + " changed 1900-01-01: " + values[2]);
                Check(values[3] is DateTime { Year: 2026, Month: 1, Day: 5 }, mode + " lost a normal date");
            }
            return Task.CompletedTask;
        });
        await test("Standard Excel supports sequential sheets, safe unique names and empty sheets", () =>
        {
            string path = Path.Combine(root, "standard-sheets.xlsx");
            using (var workbook = new ExcelExporter(path))
            {
                foreach (string name in new[] { "a/b", "a?b", new string('x', 40), new string('x', 40), "'", "History" })
                {
                    using var table = new DataTable(); table.Columns.Add("Raw %", typeof(decimal)); table.Columns.Add("Blob", typeof(byte[]));
                    if (name != "'") for (int i = 0; i < 205; i++) table.Rows.Add(0.5m, new byte[] { 0, 255 });
                    using var reader = table.CreateDataReader();
                    workbook.WriteSheet(name, reader, new ExcelExportOptions { Formatted = false });
                }
                workbook.Complete();
            }
            using var zip = ZipFile.OpenRead(path);
            var names = Read(zip, "xl/workbook.xml").Descendants(Ns + "sheet").Select(e => (string)e.Attribute("name")!).ToArray();
            Check(names.Length == 6 && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 6 && names.All(n => n.Length <= 31 && n.IndexOfAny(":\\/?*[]".ToCharArray()) < 0), "Sheet names are invalid or duplicate");
            var sheet = Read(zip, "xl/worksheets/sheet1.xml");
            Check(sheet.Descendants(Ns + "row").Count() == 206 && sheet.Descendants(Ns + "t").Any(t => t.Value == "00FF"), "Rows beyond sample or binary values were lost");
            Check(sheet.Descendants(Ns + "c").All(c => (string?)c.Attribute("s") == "0"), "Percent column name changed raw batch export formatting");
            Check(Read(zip, "xl/worksheets/sheet5.xml").Descendants(Ns + "row").Count() == 1, "Empty sheet lost headers");
            return Task.CompletedTask;
        });
        await test("Standard Excel failures preserve existing output and remove temporary files", () =>
        {
            string path = Path.Combine(root, "standard-preserved.xlsx"); File.WriteAllText(path, "previous");
            using var table = new DataTable(); table.Columns.Add("Text"); table.Rows.Add(new string('x', 32768));
            try
            {
                using var reader = table.CreateDataReader();
                ExcelExporter.Save(path, reader);
                throw new Exception("Expected oversized cell failure");
            }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("32,767"), "Unexpected cell validation failure"); }
            using (var workbook = new ExcelExporter(path))
            {
                using var small = new DataTable(); small.Columns.Add("Name"); small.Rows.Add("valid");
                using var first = small.CreateDataReader(); workbook.WriteSheet("Valid", first);
                using var invalid = table.CreateDataReader();
                try { workbook.WriteSheet("Invalid", invalid); throw new Exception("Expected second-sheet failure"); }
                catch (InvalidOperationException) { }
                try { workbook.Complete(); throw new Exception("Failed workbook was published"); }
                catch (InvalidOperationException) { }
            }
            Check(File.ReadAllText(path) == "previous" && Directory.GetFiles(root, "standard-preserved.xlsx.*.xlsx").Length == 0, "Failure damaged output or left temporary files");
            return Task.CompletedTask;
        });
    }
}
