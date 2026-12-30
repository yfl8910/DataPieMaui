using System;
using System.Data.SqlTypes;
using System.Globalization;
using System.Linq;
using DataPieCore;

namespace DBUtil;

/// <summary>
/// Reads the texts of a file as SQL Server values. SQL Server and .NET would use the language of the computer,
/// which turns 3/4/2026 into the third of April or the fourth of March, and 1,5 into 15.
/// </summary>
internal static class ImportText
{
    /// <summary>Converts text for a column of the type, or null if text is written to the column as it is.</summary>
    public static Func<string, object>? ConverterFor(string type) => type.ToLowerInvariant() switch
    {
        "tinyint" or "smallint" or "int" or "bigint" => text => Integer(text) ?? throw Invalid(text, type),
        "decimal" or "numeric" or "money" or "smallmoney" => text => Number(text) ?? throw Invalid(text, type),
        "bit" => text => text.Trim().ToLowerInvariant() switch { "1" or "true" => true, "0" or "false" => false, _ => throw Invalid(text, type) },
        "float" or "real" => text => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : throw Invalid(text, type),
        "date" or "datetime" or "datetime2" or "smalldatetime" => text => Date(text.Trim()) ?? throw Invalid(text, type, "2026-01-31"),
        "datetimeoffset" => text => DateWithOffset(text.Trim()) ?? throw Invalid(text, type, "2026-01-31 13:45:00 +08:00"),
        "time" => text => Time(text.Trim()) ?? throw Invalid(text, type, "13:45:00"),
        "uniqueidentifier" => text => Guid.TryParse(text, out var id) ? id : throw Invalid(text, type),
        "binary" or "varbinary" or "image" => text => Bytes(text) ?? throw Invalid(text, type, "0102FF"),
        // Types such as geography, which are exported as their bytes.
        _ when SqlServerValueReader.IsClrType(type) => text => Bytes(text) ?? throw Invalid(text, type.Split('.')[^1], "0102FF"),
        _ => null
    };

    /// <summary>The bytes that were exported as hexadecimal digits, or null for other texts.</summary>
    internal static byte[]? Bytes(string text)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        return text.Length % 2 == 0 && text.All(char.IsAsciiHexDigit) ? Convert.FromHexString(text) : null;
    }

    private static FieldValueException Invalid(string text, string type, string? example = null)
        => new($"\"{text}\" is not a valid {type} value." + (example == null ? "" : $" Write it like {example}."),
            $"“{text}”不是有效的 {type} 值" + (example == null ? "。" : $"，请使用 {example} 这样的写法。"), null);

    private static object? Integer(string text)
    {
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long whole)) return whole;
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number) && number == decimal.Truncate(number)
            && number is >= long.MinValue and <= long.MaxValue ? (long)number : null;
    }

    private static object? Number(string text)
    {
        // System.Decimal holds 28 digits and rounds the rest, SQL Server up to 38.
        if (text.Count(char.IsAsciiDigit) > 28 && text.All(c => char.IsAsciiDigit(c) || c is '.' or '-' or '+' or ' '))
            try { return SqlDecimal.Parse(text.Trim()); }
            catch (Exception ex) when (ex is FormatException or OverflowException) { return null; }
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number) ? number : null;
    }

    private static readonly string[] DateFormats = [.. SQLiteDbAccess.IsoDates, .. SQLiteDbAccess.OtherDates, "yyyyMMdd"];
    // Chinese also reads 上午 and 下午.
    private static readonly CultureInfo[] Languages = [CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("zh-CN")];

    // The year comes first, so that day and month cannot be confused. A time alone would read as a time of today.
    private static bool StartsWithYear(string text) => text.Length >= 8 && text.Take(4).All(char.IsAsciiDigit) && text[4] is '-' or '/' or '.' or '年';

    private static object? Date(string text)
    {
        if (DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return date;
        if (StartsWithYear(text))
            foreach (var language in Languages)
                if (DateTime.TryParse(text, language, DateTimeStyles.None, out date)) return date;
        return null;
    }

    private static object? DateWithOffset(string text)
    {
        if (DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return new DateTimeOffset(date);
        if (StartsWithYear(text))
            foreach (var language in Languages)
                if (DateTimeOffset.TryParse(text, language, DateTimeStyles.None, out var value)) return value;
        return null;
    }

    internal static TimeSpan? Time(string text)
        => TimeSpan.TryParseExact(text, [@"h\:m", @"h\:m\:s", @"h\:m\:s\.FFFFFFF"], CultureInfo.InvariantCulture, out var time) ? time : null;
}
