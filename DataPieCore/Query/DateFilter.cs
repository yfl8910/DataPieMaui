#nullable enable
using System;
using System.Globalization;

namespace DataPieCore;

/// <summary>
/// Compares a date column with a value the user typed. A value without a time means the whole day.
/// SQLite stores dates as text, with or without a time and with a space or a T between them, so it cannot compare them for equality directly.
/// </summary>
internal static class DateFilter
{
    // Offsets are left out, because the date and time are compared as they were written.
    private static string Normalized(string column) => $"strftime('%Y-%m-%d %H:%M:%f',CASE WHEN {column} GLOB '*[+-][0-9][0-9]:[0-9][0-9]' THEN substr({column},1,length({column})-6) ELSE {column} END)";

    public static bool IsDate(Type type) => type == typeof(DateTime) || type == typeof(DateTimeOffset);

    public static bool IsDay(string text, object value) => !text.Contains(':') && (value switch
    {
        DateTime date => date.TimeOfDay,
        DateTimeOffset date => date.TimeOfDay,
        _ => TimeSpan.MaxValue
    }) == TimeSpan.Zero;

    /// <summary>The start of the following day. The last day has none, so its end is the last moment.</summary>
    public static object NextDay(object day)
    {
        if (day is DateTimeOffset offset) return offset.Date == DateTime.MaxValue.Date ? DateTimeOffset.MaxValue : offset.AddDays(1);
        var date = (DateTime)day;
        return date.Date == DateTime.MaxValue.Date ? DateTime.MaxValue : date.AddDays(1);
    }

    /// <summary>Builds "column operation value". <paramref name="add"/> binds a value and returns its name.</summary>
    public static string Build(string column, string operation, string text, object value, string provider, Func<object, string> add)
    {
        bool sqlite = provider == DatabaseTypes.SQLite;
        if (IsDay(text, value))
        {
            // Text that begins with the day sorts after the day itself and before the next one, whatever follows.
            string Day(object day) => add(sqlite && day is DateTime date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : day);
            string From(string comparison) => column + " " + comparison + " " + Day(value);
            string Until(string comparison) => column + " " + comparison + " " + Day(NextDay(value));
            return operation switch
            {
                "=" => "(" + From(">=") + " AND " + Until("<") + ")",
                "<>" => "(" + From("<") + " OR " + Until(">=") + ")",
                ">=" or "<" => From(operation),
                ">" => Until(">="),
                "<=" => Until("<"),
                _ => throw new ArgumentException("Unsupported comparison.", nameof(operation))
            };
        }
        if (!sqlite || value is not DateTime moment) return column + " " + operation + " " + add(value);
        string stored = Normalized(column) + " " + operation + " " + add(moment.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        // The function keeps milliseconds only.
        return operation switch
        {
            "=" => "(" + column + " = " + add(value) + " OR " + stored + ")",
            "<>" => "(" + column + " <> " + add(value) + " AND " + stored + ")",
            _ => stored
        };
    }
}
