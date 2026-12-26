using System;
using System.Data.Common;
using System.Globalization;

namespace DBUtil;

/// <summary>
/// SQLite compares dates as texts, so 2026-01-02 does not equal 2026-01-02 00:00:00. New days are written like the others of their column.
/// </summary>
internal static class SQLiteDays
{
    private const string Day = "yyyy-MM-dd", DayWithTime = "yyyy-MM-dd HH:mm:ss";

    /// <summary>Whether the days of a column end with 00:00:00. Null if any form is fine.</summary>
    /// <param name="table">The quoted name of the table.</param>
    /// <param name="column">The quoted name of the column.</param>
    internal static bool? HaveTime(DbConnection connection, DbTransaction transaction, string table, string column, string declaredType)
    {
        // A conversion writes all days with a time, and converted views and procedures expect it.
        if (SQLiteTextColumns.IsConverted(connection, transaction)) return true;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT length({column}) FROM {table} WHERE {column} GLOB '????-??-??' OR {column} GLOB '????-??-?? 00:00:00' LIMIT 1";
        return command.ExecuteScalar() is { } length and not DBNull ? Convert.ToInt32(length, CultureInfo.InvariantCulture) > Day.Length
            : declaredType.Trim().Equals("DATE", StringComparison.OrdinalIgnoreCase) ? false : null;
    }

    /// <summary>The day in the form of its column. Other values, and times other than midnight, are returned as they are.</summary>
    internal static object Fit(object value, bool? withTime)
    {
        if (withTime == null || AsDay(value) is not { } day) return value;
        return day.ToString(withTime == true ? DayWithTime : Day, CultureInfo.InvariantCulture);
    }

    internal static DateTime? AsDay(object value) => value switch
    {
        DateTime { Kind: DateTimeKind.Unspecified } date when date.TimeOfDay == TimeSpan.Zero => date,
        string { Length: 10 or 19 } text when DateTime.TryParseExact(text, new[] { Day, DayWithTime }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date.TimeOfDay == TimeSpan.Zero => date,
        _ => null
    };
}
