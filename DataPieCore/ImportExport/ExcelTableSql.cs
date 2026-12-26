using static DataPieCore.SqlQueryBuilder;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ExcelDataReader;
namespace DataPieCore;
public static class ExcelTableSql
{
    public const int InferenceRowLimit = 1000;
    private static readonly string[] DateTextFormats =
    {
        "yyyy-M-d", "yyyy/M/d", "yyyy年M月d日",
        "yyyy-M-d H:mm", "yyyy/M/d H:mm",
        "yyyy-M-d H:mm:ss", "yyyy/M/d H:mm:ss",
        "yyyy-M-d H:mm:ss.FFFFFFF", "yyyy/M/d H:mm:ss.FFFFFFF",
        "yyyy-M-d'T'H:mm", "yyyy-M-d'T'H:mm:ss", "yyyy-M-d'T'H:mm:ss.FFFFFFF"
    };
    private static IExcelDataReader Open(string path, CancellationToken cancellation, out Stream stream)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // The workbook may still be open in Excel.
        stream = ExcelIO.OpenReadStream(path, cancellation, FileShare.ReadWrite);
        try { return ExcelIO.OpenExcel(stream); }
        catch { stream.Dispose(); throw; }
    }
    public static string[] Sheets(string path, CancellationToken cancellation = default)
    {
        using var reader = Open(path, cancellation, out var stream);
        using (stream)
        {
            var names = new List<string>();
            do { names.Add(reader.Name); } while (reader.NextResult());
            return names.ToArray();
        }
    }
    public static string Generate(string path, string sheet, string databaseType, CancellationToken cancellation = default)
    {
        if (databaseType != DatabaseTypes.SqlServer && databaseType != DatabaseTypes.SQLite) throw new NotSupportedException("Unsupported database type.");
        using var reader = Open(path, cancellation, out var stream);
        using (stream)
        {
            while (reader.Name != sheet)
                if (!reader.NextResult()) throw new RefusedOperationException("The selected worksheet no longer exists.", "所选工作表已不存在，请重新选择文件。");
            if (!reader.Read() || reader.FieldCount == 0) throw new RefusedOperationException("The worksheet has no header row.", "工作表没有标题行，请在第一行填写列名。");
            var names = Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)?.Trim() ?? "").ToArray();
            if (names.Any(string.IsNullOrWhiteSpace)) throw new RefusedOperationException("The first row contains empty column names. Update the Excel header row first.", "第一行有空的列名，请先在 Excel 中补全标题行。");
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length) throw new RefusedOperationException("The first row contains duplicate column names. Update the Excel header row first.", "第一行有重复的列名，请先在 Excel 中修改标题行。");
            var kinds = new string[names.Length];
            var maxLengths = new int[names.Length];
            var needsBigInt = new bool[names.Length];
            var hasTime = new bool[names.Length];
            int sampledRows = 0;
            while (sampledRows < InferenceRowLimit && reader.Read())
            {
                sampledRows++;
                for (int i = 0; i < names.Length; i++)
                {
                    var value = reader.GetValue(i);
                    if (value == null || value == DBNull.Value || value is string text && string.IsNullOrWhiteSpace(text)) continue;
                    // string.Length counts UTF-16 code units, including surrogate pairs.
                    maxLengths[i] = Math.Max(maxLengths[i], (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "").Length);
                    string kind = value switch
                    {
                        bool => "bool", DateTime => "date",
                        string dateText when DateTime.TryParseExact(dateText.Trim(), DateTextFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) => "date",
                        double d when double.IsFinite(d) && d == Math.Truncate(d) && d >= -9007199254740991d && d <= 9007199254740991d => "integer",
                        byte or short or int or long => "integer",
                        double or float or decimal => "number", _ => "text"
                    };
                    if (kind == "date")
                        hasTime[i] |= value is DateTime date ? date.TimeOfDay != TimeSpan.Zero
                            : ((string)value).Contains(':');
                    if (kind == "integer")
                    {
                        var integer = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                        needsBigInt[i] |= integer < int.MinValue || integer > int.MaxValue;
                    }
                    if (kinds[i] == null) kinds[i] = kind;
                    else if (kinds[i] != kind)
                        kinds[i] = (kinds[i] is "integer" or "number") && (kind is "integer" or "number") ? "number" : "text";
                }
            }
            bool sqlite = databaseType == DatabaseTypes.SQLite;
            string Quote(string name) => sqlite ? SQLiteName(name) : SqlServerName(name);
            string Type(int column) => sqlite ? kinds[column] switch { "integer" or "bool" => "INTEGER", "number" => "REAL", _ => "TEXT" }
                : kinds[column] switch { "integer" => needsBigInt[column] ? "BIGINT" : "INT", "number" => "FLOAT", "bool" => "BIT", "date" => hasTime[column] ? "DATETIME2" : "DATE", _ => maxLengths[column] <= 255 ? "NVARCHAR(255)" : "NVARCHAR(MAX)" };
            return "CREATE TABLE " + Quote(sheet) + " (" + Environment.NewLine
                + string.Join("," + Environment.NewLine, names.Select((name, i) => "    " + Quote(name) + " " + (string.Equals(name, "Id", StringComparison.OrdinalIgnoreCase) ? (sqlite ? "INTEGER PRIMARY KEY AUTOINCREMENT" : "BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY") : Type(i) + " NULL"))) + Environment.NewLine + ");";
        }
    }
}
