using System;
using System.Globalization;

namespace DataPieCore;

/// <summary>One readable form for dates in results, copied cells and CSV files: 2026-01-02 or 2026-01-02 08:30:15.123.</summary>
public static class DateDisplay
{
    public static string? Format(object value) => value switch
    {
        // A UTC or local time keeps its marker, so that it can be read back unchanged.
        DateTime { Kind: not DateTimeKind.Unspecified } date => date.ToString("O", CultureInfo.InvariantCulture),
        DateTime date => date.ToString(date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
        _ => null
    };
}
