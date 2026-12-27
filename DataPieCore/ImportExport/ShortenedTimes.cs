using System;
using System.Collections.Generic;
using System.Threading;

namespace DataPieCore;

/// <summary>The columns of an Excel export whose times have more digits than the milliseconds that Excel keeps.</summary>
public sealed class ShortenedTimes
{
    private static readonly AsyncLocal<ShortenedTimes> current = new();
    private readonly List<string> columns = new();

    /// <summary>Collects the columns of the exports that the caller starts from here on.</summary>
    public static ShortenedTimes Collect() => current.Value = new ShortenedTimes();

    internal static void Check(DateTime value, string column)
    {
        if (value.Ticks % TimeSpan.TicksPerMillisecond == 0 || current.Value is not { } found) return;
        lock (found.columns) if (!found.columns.Contains(column)) found.columns.Add(column);
    }

    private string Names => string.Join(", ", columns.GetRange(0, Math.Min(3, columns.Count))) + (columns.Count > 3 ? "…" : "");
    /// <summary>A sentence for the user, or an empty text.</summary>
    public string English => columns.Count == 0 ? "" : $" · Note: Excel keeps only milliseconds; times in {Names} have more digits, which a CSV export keeps.";
    public string Chinese => columns.Count == 0 ? "" : $" 注意：Excel 只保留到毫秒，{Names} 列的时间更精确，需要完整时间时请导出为 CSV。";
}
