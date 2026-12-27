using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;

namespace DataPieCore;

// Owns all row containers and binary buffers. No mutable backing storage escapes.
public sealed class QueryPreviewResult
{
    private readonly string[] columns;
    private readonly Type[] types;
    private readonly object[][] rows;
    private readonly bool[] times;
    public int RowCount => rows.Length;
    public int ColumnCount => columns.Length;
    public bool Truncated { get; }
    public string GetColumnName(int column) => columns[column];
    public Type GetColumnType(int column) => types[column];
    /// <summary>Whether the column is a TIME column of SQLite, which holds text such as 08:30:00.</summary>
    public bool IsTimeText(int column) => times != null && times[column];
    public bool IsNull(int row, int column) => rows[row][column] is null or DBNull;
    // Binary values are copied only when explicitly requested by an external caller.
    public object GetValue(int row, int column) => rows[row][column] is byte[] bytes ? bytes.Clone() : rows[row][column];
    public string FormatDisplayCell(int row, int column) => NumericDisplay.Format(rows[row][column], System.Globalization.CultureInfo.CurrentCulture) ?? FormatCell(row, column);
    public string FormatGridCell(int row, int column)
        => ShortGridText(rows[row][column]) ?? FormatDisplayCell(row, column);

    public static string ShortGridText(object value) => value switch
    {
        byte[] bytes when bytes.Length > 128 => Convert.ToHexString(bytes.AsSpan(0, 128)) + "…",
        string text when text.Length > 512 => text[..(char.IsHighSurrogate(text[511]) ? 511 : 512)] + "…",
        _ => null
    };
    public string FormatCell(int row, int column) => rows[row][column] switch
    {
        null or DBNull => "NULL",
        byte[] bytes => Convert.ToHexString(bytes),
        var value => DateDisplay.Format(value) ?? Convert.ToString(value, System.Globalization.CultureInfo.CurrentCulture) ?? ""
    };
    public int Compare(int left, int right, int column)
    {
        var a = rows[left][column]; var b = rows[right][column];
        if (a is null or DBNull) return b is null or DBNull ? 0 : -1;
        if (b is null or DBNull) return 1;
        // A decimal beyond System.Decimal is text in a numeric column, and SQLite can mix types in any column.
        if (a.GetType() != b.GetType())
        {
            if (Number(a) is { } x && Number(b) is { } y) return x.CompareTo(y);
            return string.Compare(FormatCell(left, column), FormatCell(right, column), StringComparison.CurrentCulture);
        }
        return a is byte[] first ? first.AsSpan().SequenceCompareTo((byte[])b) : System.Collections.Comparer.Default.Compare(a, b);
    }
    private static double? Number(object value) => value is string text
        ? double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null
        : value is IConvertible and not (DateTime or bool) ? Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture) : null;
    private QueryPreviewResult(string[] columns, Type[] types, object[][] rows, bool truncated, bool[] times)
    {
        this.times = times; this.columns = columns; this.types = types; this.rows = rows; Truncated = truncated;
    }
    internal static QueryPreviewResult FromRows(string[] columns, Type[] types, IEnumerable<object[]> rows, bool truncated, bool[] times = null)
        => new(columns, types, rows.ToArray(), truncated, times);

    internal static (string[] Columns, Type[] Types, bool[] Times) ReadSchema(IDataReader reader)
    {
        var columns = new string[reader.FieldCount];
        var types = new Type[reader.FieldCount];
        var times = new bool[reader.FieldCount];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columns.Length; i++)
        {
            string original = reader.GetName(i);
            if (string.IsNullOrEmpty(original)) original = "Column" + (i + 1);
            string name = original;
            for (int suffix = 1; !names.Add(name); suffix++) name = original + "_" + suffix;
            columns[i] = name; types[i] = reader.GetFieldType(i);
            times[i] = types[i] == typeof(string) && DBUtil.SQLiteDbAccess.DateColumn(reader.GetDataTypeName(i) ?? "") == true;
        }
        return (columns, types, times);
    }

    // Borrows the reader; the caller disposes it. Reads one extra row to detect truncation.
    public static QueryPreviewResult Read(IDataReader reader, int limit)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        var (columns, types, times) = ReadSchema(reader);
        var rows = new List<object[]>(Math.Min(limit, 1000));
        while (rows.Count < limit && reader.Read())
        {
            var values = new object[columns.Length];
            for (int i = 0; i < values.Length; i++)
            {
                if (types[i] != typeof(byte[]))
                {
                    var value = reader.GetValue(i) ?? DBNull.Value;
                    // Some providers report object metadata for dynamically typed blobs.
                    values[i] = value is byte[] binary ? binary.Clone() : value;
                    continue;
                }
                if (reader.IsDBNull(i)) { values[i] = DBNull.Value; continue; }
                // Fill the final owned buffer directly; never retain a provider's reusable buffer.
                var bytes = new byte[checked((int)reader.GetBytes(i, 0, null, 0, 0))];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = checked((int)reader.GetBytes(i, offset, bytes, offset, bytes.Length - offset));
                    if (read <= 0) throw new EndOfStreamException("Incomplete binary query result.");
                    offset += read;
                }
                values[i] = bytes;
            }
            rows.Add(values);
        }
        bool truncated = rows.Count == limit && reader.Read();
        // Copies row references only. Row containers and binary buffers are transferred unchanged.
        return new QueryPreviewResult(columns, types, rows.ToArray(), truncated, times);
    }
}
