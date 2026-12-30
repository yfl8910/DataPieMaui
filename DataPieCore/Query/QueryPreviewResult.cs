using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;

namespace DataPieCore;

// Owns all row containers and binary buffers. No mutable backing storage escapes.
public sealed class QueryPreviewResult
{
    internal const int PreviewColumns = 64;
    internal const int PreviewCells = 4096;
    internal const int PreviewBytes = 128;
    private const int PreviewCharacters = 512;
    private readonly string[] columns;
    private readonly Type[] types;
    private readonly object[][] rows;
    private readonly bool[]? times;
    public int RowCount => rows.Length;
    public int ColumnCount => columns.Length;
    public bool Truncated { get; }
    public int TotalColumns { get; }
    public bool ValuesShortened { get; }
    public bool IsLimited => Truncated || TotalColumns > ColumnCount || ValuesShortened;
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

    public static string? ShortGridText(object value) => value switch
    {
        byte[] bytes when bytes.Length > 128 => Convert.ToHexString(bytes.AsSpan(0, 128)) + "…",
        string text when text.Length > 512 => text[..(char.IsHighSurrogate(text[511]) ? 511 : 512)] + "…",
        _ => null
    };
    public string FormatCell(int row, int column) => rows[row][column] switch
    {
        null or DBNull => "NULL",
        byte[] bytes => Convert.ToHexString(bytes),
        BinaryPrefix binary => Convert.ToHexString(binary.Bytes) + "…",
        var value => DateDisplay.Format(value) ?? Convert.ToString(value, System.Globalization.CultureInfo.CurrentCulture) ?? ""
    };
    public int Compare(int left, int right, int column)
    {
        var a = rows[left][column]; var b = rows[right][column];
        if (a is null or DBNull) return b is null or DBNull ? 0 : -1;
        if (b is null or DBNull) return 1;
        if (a is BinaryPrefix || b is BinaryPrefix)
            return string.CompareOrdinal(FormatCell(left, column), FormatCell(right, column));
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
    private QueryPreviewResult(string[] columns, Type[] types, object[][] rows, bool truncated, bool[]? times, int totalColumns, bool valuesShortened)
    {
        this.times = times; this.columns = columns; this.types = types; this.rows = rows; Truncated = truncated;
        TotalColumns = totalColumns; ValuesShortened = valuesShortened;
    }
    internal static QueryPreviewResult FromRows(string[] columns, Type[] types, IEnumerable<object[]> rows, bool truncated, bool[]? times = null,
        int? totalColumns = null, bool valuesShortened = false)
        => new(columns, types, rows.ToArray(), truncated, times, totalColumns ?? columns.Length, valuesShortened);

    internal static int BoundedRows(int limit, int columnCount) => Math.Min(limit, PreviewCells / Math.Max(1, columnCount));
    internal static QueryPreviewResult FromBoundedRows(string[] columns, Type[] types, bool[]? times, IEnumerable<object[]> rows,
        bool truncated, bool valuesShortened)
    {
        int visible = Math.Min(PreviewColumns, columns.Length);
        return FromRows(columns[..visible], types[..visible], rows, truncated, times?[..visible], columns.Length, valuesShortened);
    }

    private sealed record BinaryPrefix(byte[] Bytes);

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
    internal static object? BoundValue(object? value, ref bool shortened)
    {
        if (value is string text && text.Length > PreviewCharacters)
        {
            shortened = true;
            return ShortGridText(text)!;
        }
        if (value is byte[] bytes && bytes.Length > PreviewBytes)
        {
            shortened = true;
            return new BinaryPrefix(bytes[..PreviewBytes]);
        }
        return value;
    }

    internal static object BoundBinary(byte[] bytes, bool truncated, ref bool shortened)
    {
        if (!truncated) return bytes;
        shortened = true;
        return new BinaryPrefix(bytes);
    }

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
    public static QueryPreviewResult Read(IDataReader reader, int limit) => Read(reader, limit, bounded: false);

    internal static QueryPreviewResult Read(IDataReader reader, int limit, bool bounded, bool sequentialSqlServer = false)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        var (columns, types, times) = ReadSchema(reader);
        int visible = bounded ? Math.Min(PreviewColumns, columns.Length) : columns.Length;
        if (bounded) limit = BoundedRows(limit, visible);
        bool shortened = false;
        var streamText = sequentialSqlServer ? Enumerable.Range(0, visible).Select(i => types[i] == typeof(string)
            && reader.GetDataTypeName(i) is "varchar" or "nvarchar" or "char" or "nchar" or "text" or "ntext").ToArray() : null;
        byte[]? binaryBuffer = null;
        char[]? textBuffer = null;
        var rows = new List<object[]>(Math.Min(limit, 1000));
        while (rows.Count < limit && reader.Read())
        {
            var values = new object[visible];
            for (int i = 0; i < values.Length; i++)
            {
                if (streamText?[i] == true)
                {
                    if (reader.IsDBNull(i)) { values[i] = DBNull.Value; continue; }
                    textBuffer ??= new char[PreviewCharacters + 1];
                    int count = 0;
                    while (count < textBuffer.Length)
                    {
                        int read = checked((int)reader.GetChars(i, count, textBuffer, count, textBuffer.Length - count));
                        if (read == 0) break;
                        count += read;
                    }
                    values[i] = BoundValue(new string(textBuffer, 0, count), ref shortened);
                    continue;
                }
                if (types[i] != typeof(byte[]))
                {
                    var value = reader.GetValue(i) ?? DBNull.Value;
                    if (bounded) value = BoundValue(value, ref shortened);
                    // Some providers report object metadata for dynamically typed blobs.
                    values[i] = value is byte[] binary ? binary.Clone() : value!;
                    continue;
                }
                if (reader.IsDBNull(i)) { values[i] = DBNull.Value; continue; }
                if (bounded)
                {
                    var prefix = binaryBuffer ??= new byte[PreviewBytes + 1];
                    int count = 0;
                    while (count < prefix.Length)
                    {
                        int read = checked((int)reader.GetBytes(i, count, prefix, count, prefix.Length - count));
                        if (read == 0) break;
                        count += read;
                    }
                    values[i] = BoundBinary(prefix[..Math.Min(count, PreviewBytes)], count > PreviewBytes, ref shortened);
                    continue;
                }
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
        return bounded ? FromBoundedRows(columns, types, times, rows, truncated, shortened)
            : FromRows(columns, types, rows, truncated, times);
    }
}
