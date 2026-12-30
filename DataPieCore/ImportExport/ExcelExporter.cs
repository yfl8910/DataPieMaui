// Not checked for null yet; the signatures are annotated.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace DataPieCore;

/// <summary>Compact: reading on screen. Report: printing and sending. Grid: checking and filling in cell by cell.</summary>
public enum ExcelStyle { Compact, Report, Grid }

public sealed class ExcelExportOptions
{
    // Formatted mode changes only how values are shown. Plain mode keeps only the date format needed to display typed dates.
    public bool Formatted { get; init; } = true;
    public ExcelStyle Style { get; init; }
    /// <summary>Without a style, the workbook is plain.</summary>
    public static ExcelExportOptions For(ExcelStyle? style) => new() { Formatted = style != null, Style = style ?? default };
}

// Readers belong to the caller. Complete publishes the file; otherwise Dispose removes it.
public sealed class ExcelExporter : IDisposable
{
    private const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    // Indexes into cellXfs below, which AddStyles repeats for each further style. General and PlainDate belong to plain mode, the rest to formatted mode.
    private const string General = "0", Header = "1", PlainDate = "2", HeaderRight = "3", Text = "4", Whole = "5", Fraction = "6", DateOnly = "7", DateAndTime = "8", TextRight = "9";
    // Excel has no dates before 1900 and counts a February 29, 1900, so dates before March 1900 would be shown wrong.
    private static readonly DateTime FirstExcelDate = new(1900, 3, 1);
    private enum ColumnKind { Text, Whole, Fraction, Date, DateTime }
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly string path, temporary;
    private readonly ZipArchive zip;
    private readonly List<string> sheets = new();
    // Rows and columns repeated on each printed page, by sheet.
    private readonly List<(int Sheet, string Range)> printTitles = new();
    private readonly XDocument styles;
    private bool disposed, faulted;
    public ExcelExporter(string path)
    {
        this.path = Path.GetFullPath(path);
        temporary = this.path + "." + Guid.NewGuid().ToString("N") + ".xlsx";
        zip = ZipFile.Open(temporary, ZipArchiveMode.Create);
        try
        {
            styles = XDocument.Parse("""
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                <numFmts count="2"><numFmt numFmtId="165" formatCode="yyyy-mm-dd hh:mm:ss"/><numFmt numFmtId="166" formatCode="yyyy-mm-dd"/></numFmts>
                <fonts count="3"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="10"/><color rgb="FF1F4F43"/><name val="Microsoft YaHei"/></font><font><sz val="10"/><color rgb="FF262D38"/><name val="Microsoft YaHei"/></font></fonts>
                <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFE6F0EB"/><bgColor indexed="64"/></patternFill></fill></fills>
                <borders count="3"><border><left/><right/><top/><bottom/><diagonal/></border><border><left/><right/><top/><bottom style="thin"><color rgb="FF8FB8A9"/></bottom><diagonal/></border><border><left/><right/><top/><bottom style="thin"><color rgb="FFE3E7EC"/></bottom><diagonal/></border></borders>
                <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                <cellXfs count="10">
                <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
                <xf numFmtId="0" fontId="1" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center" wrapText="1" indent="1"/></xf>
                <xf numFmtId="165" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf numFmtId="0" fontId="1" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="right" vertical="center" wrapText="1" indent="2"/></xf>
                <xf numFmtId="0" fontId="2" fillId="0" borderId="2" xfId="0" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center" indent="1"/></xf>
                <xf numFmtId="1" fontId="2" fillId="0" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="right" vertical="center" indent="1"/></xf>
                <xf numFmtId="4" fontId="2" fillId="0" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="right" vertical="center" indent="1"/></xf>
                <xf numFmtId="166" fontId="2" fillId="0" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center" indent="1"/></xf>
                <xf numFmtId="165" fontId="2" fillId="0" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center" indent="1"/></xf>
                <xf numFmtId="0" fontId="2" fillId="0" borderId="2" xfId="0" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="right" vertical="center" indent="1"/></xf>
                </cellXfs>
                <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                <dxfs count="1"><dxf><fill><patternFill patternType="solid"><bgColor rgb="FFF0F5F3"/></patternFill></fill></dxf></dxfs>
                </styleSheet>
                """);
            AddStyles();
        }
        catch { zip.Dispose(); File.Delete(temporary); throw; }
    }
    /// <summary>Adds the looks of the Report and Grid styles, in the order of ExcelStyle.</summary>
    private void AddStyles()
    {
        XElement? List(string name) => styles.Root.Element(XName.Get(name, Ns));
        int Add(string list, string xml)
        {
            var parent = List(list); parent.Add(XElement.Parse($"<x xmlns=\"{Ns}\">{xml}</x>").Elements());
            int count = parent.Elements().Count(); parent.SetAttributeValue("count", count); return count - 1;
        }
        int Font(string color) => Add("fonts", $"<font><b/><sz val=\"10\"/><color rgb=\"{color}\"/><name val=\"Microsoft YaHei\"/></font>");
        int Fill(string color) => Add("fills", $"<fill><patternFill patternType=\"solid\"><fgColor rgb=\"{color}\"/><bgColor indexed=\"64\"/></patternFill></fill>");
        string line = " style=\"thin\"><color rgb=\"FFBCC3CB\"/></";
        int box = Add("borders", $"<border><left{line}left><right{line}right><top{line}top><bottom{line}bottom><diagonal/></border>");
        var formats = List("cellXfs"); var compact = formats.Elements().ToArray();
        foreach (var (font, fill, border, wrap) in new[] { (Font("FFFFFFFF"), Fill("FF1F4F43"), 0, true), (Font("FF262D38"), Fill("FFECEFF2"), box, false) })
            foreach (var (source, index) in compact.Select((format, i) => (format, i.ToString(Invariant))))
            {
                var format = new XElement(source); formats.Add(format);
                if (index is General or PlainDate) continue;
                format.SetAttributeValue("borderId", border);
                if (index is Header or HeaderRight) { format.SetAttributeValue("fontId", font); format.SetAttributeValue("fillId", fill); }
                if (index == Text && wrap) format.Element(XName.Get("alignment", Ns)).SetAttributeValue("wrapText", 1);
            }
        formats.SetAttributeValue("count", formats.Elements().Count());
    }
    private void Part(string name, string text)
    {
        using var stream = zip.CreateEntry(name).Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)); writer.Write(text);
    }
    public static void Save(string path, IDataReader reader, string sheetName = "Sheet1", ExcelExportOptions? options = null)
    {
        using var workbook = new ExcelExporter(path);
        workbook.WriteSheet(sheetName, reader, options); workbook.Complete();
    }
    public void WriteSheet(string name, IDataReader reader, ExcelExportOptions? options = null)
    {
        if (disposed || faulted) throw new InvalidOperationException("Workbook is closed or a previous write failed.");
        try { WriteSheetCore(name, reader, options ?? new ExcelExportOptions()); }
        catch { faulted = true; throw; }
    }
    private void WriteSheetCore(string name, IDataReader reader, ExcelExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(reader);
        int count = reader.FieldCount;
        if (count is < 1 or > 16384) throw new RefusedOperationException("Excel supports 1 to 16,384 columns.", "Excel 工作表最多支持 16,384 列，请减少导出的列或导出为 CSV。");
        sheets.Add(SafeSheetName(name, sheets));
        var names = Enumerable.Range(0, count).Select(reader.GetName).ToArray();
        var columnNames = Enumerable.Range(0, count).Select(Column).ToArray();
        // Asked before the sample, because a reader may not describe its columns after the last row.
        var types = options.Formatted ? Enumerable.Range(0, count).Select(reader.GetDataTypeName).ToArray() : null;
        var sample = new List<object[]>();
        // Values too long for a cell stop the export later, so no more of them are collected.
        while (options.Formatted && sample.Count < SampleRows && !(sample.Count > 0 && sample[^1].Any(value => value is string { Length: > MostCharacters } or byte[] { Length: > MostCharacters / 2 })) && reader.Read()) { var values = new object[count]; reader.GetValues(values); sample.Add(values); }
        bool report = options.Formatted && options.Style == ExcelStyle.Report;
        int styleOffset = options.Formatted && options.Style is ExcelStyle.Report or ExcelStyle.Grid ? (int)options.Style * 10 : 0;
        var styleNumbers = Enumerable.Range(styleOffset, 10).Select(i => i.ToString(Invariant)).ToArray();
        using var sheet = zip.CreateEntry($"xl/worksheets/sheet{sheets.Count}.xml").Open();
        using var xml = XmlWriter.Create(sheet, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
        void Start(string name) => xml.WriteStartElement(name, Ns);
        void Attr(string name, object value) => xml.WriteAttributeString(name, Convert.ToString(value, Invariant));
        void Empty(string name, params (string Key, object Value)[] attributes)
        { Start(name); foreach (var a in attributes) Attr(a.Key, a.Value); xml.WriteEndElement(); }
        void StartCell(int column, string row, string style)
        {
            Start("c");
            xml.WriteStartAttribute("r");
            xml.WriteString(columnNames[column]);
            xml.WriteString(row);
            xml.WriteEndAttribute();
            Attr("s", styleNumbers[style[0] - '0']);
        }
        void TextCell(int column, string row, string value, string style)
        {
            StartCell(column, row, style); Attr("t", "inlineStr"); Start("is"); Start("t");
            xml.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
            if (value.Length > MostCharacters) throw TooLong(names[column]);
            xml.WriteString(ExcelText(value)); xml.WriteEndElement(); xml.WriteEndElement(); xml.WriteEndElement();
        }
        var kinds = new ColumnKind[count];
        var widths = new int[count];
        bool twoLines = false, manyPages = false;
        Start("worksheet");
        if (options.Formatted)
        {
            for (int c = 0; c < count; c++)
            {
                kinds[c] = KindOf(types[c] ?? "", sample.Select(row => row[c]));
                // The filter button covers the end of the last line. Headers of numbers are indented past it on both lines.
                var (first, last) = kinds[c] is ColumnKind.Whole or ColumnKind.Fraction ? (9, 9) : (4, 5);
                int header = DisplayWidth(names[c]) + last, width = HeaderWidth(names[c], first, last);
                int longest = sample.Select(row => DisplayWidth(DisplayText(row[c], kinds[c]))).DefaultIfEmpty().Max();
                // Long text needs a little more on scaled pages.
                width = Math.Max(width, longest + (longest > 20 ? 4 : 3)) + (report ? 2 : 0);
                // Rows after the sample may hold larger numbers, which Excel would show as ####.
                widths[c] = width = Math.Clamp(width, kinds[c] switch { ColumnKind.Fraction => 13, ColumnKind.Whole => 10, _ => 8 }, WidestColumn);
                twoLines |= header > width;
            }
            // Wider tables would be too small to read on one page, so their columns continue on further pages.
            manyPages = widths.Sum() > WidestPage;
            string sheetName = "'" + sheets[^1].Replace("'", "''") + "'!";
            printTitles.Add((sheets.Count - 1, (manyPages ? sheetName + "$A:$A," : "") + sheetName + "$1:$1"));
            if (!manyPages) { Start("sheetPr"); Empty("pageSetUpPr", ("fitToPage", 1)); xml.WriteEndElement(); }
            Start("sheetViews"); Start("sheetView"); Attr("showGridLines", 0); Attr("workbookViewId", 0);
            Empty("pane", ("ySplit", 1), ("topLeftCell", "A2"), ("activePane", "bottomLeft"), ("state", "frozen"));
            xml.WriteEndElement(); xml.WriteEndElement();
            Start("cols");
            for (int c = 0; c < count; c++) Empty("col", ("min", c + 1), ("max", c + 1), ("width", widths[c]), ("customWidth", 1));
            xml.WriteEndElement();
        }
        Start("sheetData"); Start("row"); Attr("r", 1);
        if (options.Formatted) { Attr("ht", (twoLines ? 34 : 24) + (report ? 4 : 0)); Attr("customHeight", 1); }
        for (int c = 0; c < count; c++)
            TextCell(c, "1", names[c], !options.Formatted ? General : kinds[c] is ColumnKind.Whole or ColumnKind.Fraction ? HeaderRight : Header);
        xml.WriteEndElement(); int rowNumber = 1;
        // Excel does not fit the height of rows by itself when it opens a file.
        int Lines(object[] values)
        {
            int most = 1;
            for (int c = 0; c < count; c++)
                if (kinds[c] == ColumnKind.Text && values[c] is not (null or DBNull)) most = Math.Max(most, LineCount(CellText(values[c]), widths[c] - 1));
            return most;
        }
        void Row(object[] values)
        {
            if (++rowNumber > 1048576) throw new RefusedOperationException("The data does not fit into one Excel worksheet, which holds 1,048,576 rows including the header. Export to CSV, or filter the data.", "数据超过 Excel 工作表的行数上限（含标题共 1,048,576 行）。请导出为 CSV，或先筛选数据。");
            string rowReference = rowNumber.ToString(Invariant);
            Start("row"); Attr("r", rowReference);
            if (options.Formatted) { Attr("ht", report ? Math.Min(409, 5 + 17 * Lines(values)) : 17); Attr("customHeight", 1); }
            for (int c = 0; c < count; c++)
            {
                object value = values[c];
                if (value is null or DBNull)
                {
                    // An empty cell keeps the row line unbroken.
                    if (options.Formatted) { StartCell(c, rowReference, Text); xml.WriteEndElement(); }
                    continue;
                }
                if (value is double d && !double.IsFinite(d) || value is float f && !float.IsFinite(f))
                    throw new RefusedOperationException($"Column {names[c]} contains NaN or infinity, which Excel cannot store. Export to CSV instead.", $"{names[c]} 列中有 NaN 或无穷大，Excel 无法保存，请导出为 CSV。");
                string text = value switch
                {
                    DateTime date => date.ToOADate().ToString("R", Invariant),
                    bool flag => flag ? "1" : "0",
                    _ => CellText(value)
                };
                if (options.Formatted && value is decimal && text.Contains('.')) text = text.TrimEnd('0').TrimEnd('.');
                if (value is DateTime time) ShortenedTimes.Check(time, names[c]);
                bool oldDate = value is DateTime early && early < FirstExcelDate;
                if (oldDate) text = DateText((DateTime)value);
                if (value is DateTime && !oldDate || value is bool || Numeric(value) && !NeedsText(value, text))
                {
                    StartCell(c, rowReference, options.Formatted ? StyleOf(value, kinds[c]) : value is DateTime ? PlainDate : General);
                    if (value is bool) Attr("t", "b");
                    Start("v"); xml.WriteString(text);
                    xml.WriteEndElement(); xml.WriteEndElement();
                }
                else TextCell(c, rowReference, text, !options.Formatted ? General : Numeric(value) ? TextRight : Text);
            }
            xml.WriteEndElement();
        }
        foreach (var values in sample) Row(values);
        var current = new object[count];
        while (reader.Read()) { reader.GetValues(current); Row(current); }
        xml.WriteEndElement();
        if (options.Formatted)
        {
            Empty("autoFilter", ("ref", "A1:" + columnNames[^1] + rowNumber.ToString(Invariant)));
            if (report && rowNumber > 1)
            {
                // A rule keeps the shading of every other row right after sorting.
                Start("conditionalFormatting"); Attr("sqref", "A2:" + columnNames[^1] + rowNumber.ToString(Invariant));
                Start("cfRule"); Attr("type", "expression"); Attr("dxfId", 0); Attr("priority", 1);
                Start("formula"); xml.WriteString("MOD(ROW(),2)=1"); xml.WriteEndElement(); xml.WriteEndElement(); xml.WriteEndElement();
            }
            // Prints on A4: narrow tables upright, others landscape.
            double edge = report ? 0.75 : 0.5;
            Empty("pageMargins", ("left", 0.4), ("right", 0.4), ("top", edge), ("bottom", edge), ("header", 0.3), ("footer", 0.3));
            string orientation = widths.Sum() <= WidestUprightPage ? "portrait" : "landscape";
            if (manyPages) Empty("pageSetup", ("paperSize", 9), ("scale", 60), ("orientation", orientation));
            else Empty("pageSetup", ("paperSize", 9), ("fitToHeight", 0), ("orientation", orientation));
            if (report)
            {
                // Sheet name; date and page numbers.
                Start("headerFooter"); Start("oddHeader"); xml.WriteString("&L&A"); xml.WriteEndElement();
                Start("oddFooter"); xml.WriteString("&L&D&R&P / &N"); xml.WriteEndElement(); xml.WriteEndElement();
            }
        }
        xml.WriteEndElement();
    }
    public void Complete()
    {
        if (disposed || faulted) throw new InvalidOperationException("Workbook is closed or a previous write failed.");
        if (sheets.Count == 0) throw new InvalidOperationException("Add at least one worksheet.");
        faulted = true;
        Part("xl/styles.xml", styles.ToString());
        XNamespace content = "http://schemas.openxmlformats.org/package/2006/content-types";
        XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace main = Ns;
        const string docRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XElement Relationship(string id, string type, string target) => new(rel + "Relationship", new XAttribute("Id", id), new XAttribute("Type", docRel + "/" + type), new XAttribute("Target", target));
        XElement Override(string part, string type) => new(content + "Override", new XAttribute("PartName", part), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml." + type + "+xml"));
        Part("[Content_Types].xml", new XElement(content + "Types",
            new XElement(content + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(content + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            Override("/xl/workbook.xml", "sheet.main"), Override("/xl/styles.xml", "styles"),
            sheets.Select((_, i) => Override($"/xl/worksheets/sheet{i + 1}.xml", "worksheet"))).ToString());
        Part("_rels/.rels", new XElement(rel + "Relationships", Relationship("rId1", "officeDocument", "xl/workbook.xml")).ToString());
        Part("xl/workbook.xml", new XElement(main + "workbook", new XAttribute(XNamespace.Xmlns + "r", docRel),
            new XElement(main + "sheets", sheets.Select((name, i) => new XElement(main + "sheet", new XAttribute("name", name), new XAttribute("sheetId", i + 1), new XAttribute(XName.Get("id", docRel), "rId" + (i + 1))))),
            // Repeats the header row on each printed page.
            printTitles.Count == 0 ? null : new XElement(main + "definedNames", printTitles.Select(title => new XElement(main + "definedName",
                new XAttribute("name", "_xlnm.Print_Titles"), new XAttribute("localSheetId", title.Sheet), title.Range)))).ToString());
        Part("xl/_rels/workbook.xml.rels", new XElement(rel + "Relationships",
            sheets.Select((_, i) => Relationship("rId" + (i + 1), "worksheet", $"worksheets/sheet{i + 1}.xml")),
            Relationship("rId" + (sheets.Count + 1), "styles", "styles.xml")).ToString());
        zip.Dispose();
        File.Move(temporary, path, true);
        disposed = true;
    }
    internal static string SafeSheetName(string name, IEnumerable<string> existingNames)
    {
        name = new string((name ?? "").Select(c => ":\\/?*[]".Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim('\'');
        if (string.IsNullOrWhiteSpace(name)) name = "Sheet";
        if (name.Length > 31) name = name.Substring(0, char.IsHighSurrogate(name[30]) ? 30 : 31);
        name = name.Trim('\'');
        string candidate = name;
        int suffix = 1;
        while (candidate.Equals("History", StringComparison.OrdinalIgnoreCase) || existingNames.Contains(candidate, StringComparer.OrdinalIgnoreCase))
        {
            string tail = " (" + (++suffix).ToString(Invariant) + ")";
            int length = Math.Min(name.Length, 31 - tail.Length);
            if (length > 0 && char.IsHighSurrogate(name[length - 1])) length--;
            candidate = name.Substring(0, length).TrimEnd('\'') + tail;
        }
        return candidate;
    }
    public void Dispose()
    {
        if (disposed) return;
        try { zip.Dispose(); }
        finally { disposed = true; if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static bool HasFraction(object value) => value is double or float || value is decimal number && number.Scale > 0;
    // Databases may return whole numbers for some rows of a decimal column, so the column decides how its numbers look.
    private static ColumnKind KindOf(string type, IEnumerable<object> sample)
    {
        var values = sample.Where(value => value is not (null or DBNull)).ToList();
        bool numbers = values.All(Numeric);
        if (numbers && (values.Any(HasFraction) || System.Text.RegularExpressions.Regex.IsMatch(type,
            @"real|floa|doub|money|(decimal|numeric)\s*\(\s*\d+\s*,\s*0*[1-9]", System.Text.RegularExpressions.RegexOptions.IgnoreCase))) return ColumnKind.Fraction;
        if (values.Count == 0) return ColumnKind.Text;
        if (numbers) return ColumnKind.Whole;
        if (!values.All(value => value is DateTime)) return ColumnKind.Text;
        return values.Cast<DateTime>().All(date => date.TimeOfDay == TimeSpan.Zero) ? ColumnKind.Date : ColumnKind.DateTime;
    }
    private static string StyleOf(object value, ColumnKind kind) => value switch
    {
        DateTime date => kind == ColumnKind.DateTime || date.TimeOfDay != TimeSpan.Zero ? DateAndTime : DateOnly,
        bool => Text,
        _ => kind == ColumnKind.Fraction || HasFraction(value) ? Fraction : Whole
    };
    internal static string DateText(DateTime date) => date.ToString(date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", Invariant);
    private static string DisplayText(object value, ColumnKind kind) => value switch
    {
        null or DBNull => "",
        DateTime date => date.ToString(StyleOf(value, kind) == DateAndTime ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd", Invariant),
        IFormattable number when Numeric(value) && StyleOf(value, kind) == Fraction => number.ToString("N2", Invariant),
        _ => CellText(value)
    };
    // In tenths of Excel's width unit. Digits take a little more than one unit, because scaled pages show #### for dates and numbers that barely fit.
    private static int DisplayWidth(string text) => (text.Sum(c => c >= '\u1100' ? 20 : c is >= 'A' and <= 'Z' ? 12 : c is >= 'a' and <= 'z' or ' ' ? 9 : c is ',' or '.' ? 5 : 11) + 9) / 10;
    /// <summary>The width a header needs on at most two lines, broken only at a space. First and last: extra room for each line.</summary>
    private static int HeaderWidth(string name, int first, int last)
    {
        int width = DisplayWidth(name) + last;
        for (int i = name.IndexOf(' '); i >= 0; i = name.IndexOf(' ', i + 1))
            width = Math.Min(width, Math.Max(DisplayWidth(name[..i]) + first, DisplayWidth(name[(i + 1)..]) + last));
        return width;
    }
    /// <summary>The lines that wrapped text takes in a column, with some more for long text, because words do not fill each line.</summary>
    private static int LineCount(string text, int width)
    {
        if (text.Length * 2 <= width && !text.Contains('\n')) return 1;
        int lines = 0;
        foreach (string line in text.TrimEnd().Split('\n'))
        {
            int length = DisplayWidth(line);
            lines += length <= width ? 1 : (length + width - 1) / width + length / (width * 8);
        }
        return lines;
    }
    private const int SampleRows = 1000, WidestColumn = 40, WidestUprightPage = 120, WidestPage = 330;
    internal const int MostCharacters = 32767;
    internal static RefusedOperationException TooLong(string column) => new($"A value in column {column} exceeds Excel's 32,767 character limit for a cell. Export to CSV instead.",
        $"{column} 列中有内容超过 Excel 单元格的 32,767 个字符上限，请导出为 CSV。");
    // Keep numbers exceeding Excel's 15-digit precision as text, ignoring sign and decimal point.
    internal static bool NeedsText(object value, string text)
    {
        if (text.Length <= 15 || value is not (long or ulong or decimal)) return false;
        int digits = text.Length - (text[0] == '-' ? 1 : 0);
        if (value is decimal && text.Contains('.')) digits--;
        return digits > 15;
    }
    internal static string CellText(object value) => value switch
    {
        byte[] bytes => Convert.ToHexString(bytes),
        DateTimeOffset date => date.ToString("O", Invariant),
        _ => Convert.ToString(value, Invariant) ?? ""
    };
    private static bool Numeric(object value) => value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;
    private static string ExcelText(string value)
    {
        if (value.Contains("_x", StringComparison.Ordinal))
            value = System.Text.RegularExpressions.Regex.Replace(value, "_x[0-9a-fA-F]{4}_", m => "_x005F_" + m.Value.Substring(1));
        foreach (char character in value)
            if (character is <= '\u0008' or '\u000B' or '\u000C' or (>= '\u000E' and <= '\u001F') or '\uFFFE' or '\uFFFF')
                return System.Text.RegularExpressions.Regex.Replace(value, "[\u0000-\u0008\u000B\u000C\u000E-\u001F\uFFFE\uFFFF]", m => "_x" + ((int)m.Value[0]).ToString("X4", Invariant) + "_");
        return value;
    }
    private static string Column(int index)
    {
        string name = ""; for (int n = index + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }
}
