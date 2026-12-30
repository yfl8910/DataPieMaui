using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>
/// Dates. SQLite has no type for them: they are stored as text in the form 2026-01-02 03:04:05, with decimals of the second only if there are any.
/// </summary>
internal sealed partial class SQLiteExpressionConversion
{
    private static readonly string[] ConstantFormats = new[] { "yyyy-M-d", "yyyy/M/d", "yyyyMMdd", "yyyy.M.d" }
        .SelectMany(day => new[] { "", " H:m", " H:m:s", " H:m:s.FFFFFFF", "'T'H:m:s", "'T'H:m:s.FFFFFFF" }.Select(time => day + time)).ToArray();

    private static Value Now(bool utc) => new(utc ? "datetime('now')" : "datetime('now', 'localtime')", ValueKind.DateTime) { WholeSeconds = true };

    // SQLite can round decimals of a second up to the next day.
    private static string Seconds(Value date) => date.WholeSeconds ? date.Sql : $"substr({date.Sql}, 1, 19)";

    private static string DateConstant(DateTime date) => "'" + date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + "'";
    private static Value Constant(DateTime date) => new(DateConstant(date), ValueKind.DateTime) { WholeSeconds = date.Ticks % TimeSpan.TicksPerSecond == 0 };

    /// <summary>The value as a date. Text that is not a date fails when it is read, as in SQL Server.</summary>
    private static Value ToDate(Value value)
    {
        if (value.IsDate || value.Kind == ValueKind.Null) return value;
        // 0 stands for 1900-01-01, for example in DATEADD(month, DATEDIFF(month, 0, GETDATE()), 0).
        if (value.Number is { } days) return Constant(new DateTime(1900, 1, 1).AddDays(days));
        if (value.Constant is { } constant)
        {
            if (constant.Trim().Length == 0) return Constant(new DateTime(1900, 1, 1));
            if (!DateTime.TryParseExact(constant.Trim(), ConstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new NotSupportedException("Not a date in a supported form: " + value.Sql);
            return Constant(date);
        }
        if (value.Kind != ValueKind.Text) throw new NotSupportedException("A date is required instead of " + value.Sql);
        string text = value.Sql;
        string ordered = $"CASE WHEN length({text}) = 8 THEN substr({text}, 1, 4) || '-' || substr({text}, 5, 2) || '-' || substr({text}, 7, 2) ELSE replace({text}, '/', '-') END";
        return new($"(CASE WHEN {text} IS NULL THEN NULL ELSE IFNULL(datetime(substr({ordered}, 1, 19)), {Failure}) || substr({text}, 20) END)", ValueKind.DateTime);
    }

    private static string Unit(List<string> name) => name.Count != 1 ? "" : name[0].ToLowerInvariant() switch
    {
        "year" or "yy" or "yyyy" => "year",
        "quarter" or "qq" or "q" => "quarter",
        "month" or "mm" or "m" => "month",
        "dayofyear" or "dy" or "y" => "dayofyear",
        "day" or "dd" or "d" => "day",
        "week" or "wk" or "ww" => "week",
        "weekday" or "dw" or "w" => "weekday",
        "hour" or "hh" => "hour",
        "minute" or "mi" or "n" => "minute",
        "second" or "ss" or "s" => "second",
        _ => throw new NotSupportedException("Unsupported part of a date: " + name[0])
    };

    private static Value AddDate(List<string> unit, Value count, Value date)
    {
        date = ToDate(date);
        if (count.Kind is not (ValueKind.Integer or ValueKind.Bit)) throw new NotSupportedException("An integer is required instead of " + count.Sql);
        return Unit(unit) switch
        {
            "year" => AddTime(date, count, "months", 12),
            "quarter" => AddTime(date, count, "months", 3),
            "month" => AddTime(date, count, "months", 1),
            "week" => AddTime(date, count, "days", 7),
            "day" or "dayofyear" or "weekday" => AddTime(date, count, "days", 1),
            _ when date.Kind == ValueKind.Date => throw new NotSupportedException("Unsupported part of a date: " + unit[0]),
            var time => AddTime(date, count, time + "s", 1)
        };
    }

    /// <summary>DATEADD(month, DATEDIFF(month, 0, date), 0) is the usual way to find the start of a month.</summary>
    private Value? StartOfUnit(List<List<string>> raw)
    {
        var count = raw[1];
        if (raw[2] is not ["0"] || count.Count < 8 || !count[0].Equals("DATEDIFF", StringComparison.OrdinalIgnoreCase) || count[1] != "(" ||
            Unit([count[2]]) != Unit(raw[0]) || Unit(raw[0]) is not ("year" or "month" or "day") || count[3] != "," || count[4] != "0" || count[5] != ",") return null;
        // The parenthesis of DATEDIFF must be the last one, and the date its last argument.
        int depth = 0;
        for (int i = 1; i < count.Count - 1; i++)
        {
            if (count[i] == "(") depth++;
            else if (count[i] == ")") depth--;
            if (depth == 0) return null;
        }
        return new($"datetime({Seconds(ToDate(ReadAll(count.GetRange(6, count.Count - 7))))}, 'start of {Unit(raw[0])}')", ValueKind.DateTime) { WholeSeconds = true };
    }

    private static string Amount(Value count, string unit, int factor)
        => count.Number is { } number ? $"'{(long)number * factor:+0;-0;+0} {unit}'" : $"(({count.Sql}){(factor == 1 ? "" : " * " + factor)}) || ' {unit}'";

    /// <summary>Adds days, months, hours, minutes or seconds. Smaller parts of the date are kept as they are.</summary>
    private static Value AddTime(Value date, Value count, string unit, int factor)
    {
        string amount = Amount(count, unit, factor), sql = date.Sql, day = $"substr({sql}, 1, 10)";
        // SQLite continues in the next month if the day does not exist; SQL Server takes the last day.
        if (unit == "months")
        {
            string OrLastDay(string function, string value) => $"min({function}({value}, {amount}), {function}({value}, 'start of month', {amount}, '+1 month', '-1 day'))";
            return date with { Tokens = [date.Kind == ValueKind.Date ? OrLastDay("datetime", sql) : $"({OrLastDay("date", day)} || substr({sql}, 11))"] };
        }
        if (date.WholeSeconds) return date with { Tokens = [$"datetime({sql}, {amount})"] };
        return date with { Tokens = [unit == "days" ? $"(date({day}, {amount}) || substr({sql}, 11))" : $"(datetime({Seconds(date)}, {amount}) || substr({sql}, 20))"] };
    }

    private static string Part(string format, Value date) => $"CAST(strftime('{format}', {Seconds(date)}) AS INTEGER)";

    private static Value DatePart(List<string> unit, Value value)
    {
        var date = ToDate(value);
        return new("(" + Unit(unit) switch
        {
            "year" => Part("%Y", date),
            "quarter" => $"({Part("%m", date)} + 2) / 3",
            "month" => Part("%m", date),
            "dayofyear" => Part("%j", date),
            "day" => Part("%d", date),
            // The week starts on Sunday, as in SQL Server with English or Chinese settings.
            "week" => $"({Part("%j", date)} + 6 + CAST(strftime('%w', {Seconds(date)}, 'start of year') AS INTEGER)) / 7",
            "weekday" => Part("%w", date) + " + 1",
            "hour" => Part("%H", date),
            "minute" => Part("%M", date),
            _ => Part("%S", date)
        } + ")", ValueKind.Integer);
    }

    /// <summary>Counts how often a new unit begins between two dates.</summary>
    private static Value DateDifference(List<string> unit, Value from, Value to)
    {
        string name = Unit(unit);
        // Numbers that grow by one with each unit, and are never negative.
        string Index(Value date)
        {
            string seconds = $"(CAST(strftime('%s', {Seconds(date)}) AS INTEGER) + 62135596800)";
            return name switch
            {
                "year" => Part("%Y", date),
                "quarter" => $"({Part("%Y", date)} * 4 + ({Part("%m", date)} + 2) / 3)",
                "month" => $"({Part("%Y", date)} * 12 + {Part("%m", date)})",
                "week" => $"(CAST(julianday(substr({date.Sql}, 1, 10)) + 1.5 AS INTEGER) / 7)",
                "hour" => $"({seconds} / 3600)",
                "minute" => $"({seconds} / 60)",
                "second" => seconds,
                _ => $"CAST(julianday(substr({date.Sql}, 1, 10)) + 0.5 AS INTEGER)"
            };
        }
        return new($"({Index(ToDate(to))} - {Index(ToDate(from))})", ValueKind.Integer);
    }

    private static Value EndOfMonth(Value date, Value? months)
    {
        if (months != null && months.Kind != ValueKind.Integer) throw new NotSupportedException("An integer is required instead of " + months.Sql);
        string moved = months == null ? "" : ", " + Amount(months, "months", 1);
        return new($"datetime({Seconds(date)}, 'start of month'{moved}, '+1 month', '-1 day')", ValueKind.Date) { WholeSeconds = true };
    }

    private static string FormatTime(string format, Value date) => $"strftime('{format}', {Seconds(date)})";

    // The styles of CONVERT that do not depend on the language or on the precision of the type.
    private static string FormatStyle(Value date, int? style)
    {
        string format = style switch
        {
            20 or 120 => date.Kind == ValueKind.Date ? "%Y-%m-%d" : "%Y-%m-%d %H:%M:%S",
            23 => "%Y-%m-%d",
            101 => "%m/%d/%Y",
            102 => "%Y.%m.%d",
            103 => "%d/%m/%Y",
            104 => "%d.%m.%Y",
            105 => "%d-%m-%Y",
            108 when date.Kind == ValueKind.DateTime => "%H:%M:%S",
            110 => "%m-%d-%Y",
            111 => "%Y/%m/%d",
            112 => "%Y%m%d",
            null => throw new NotSupportedException("Converting a date to text requires a style, such as 120: " + date.Sql),
            _ => throw new NotSupportedException("Unsupported date style: " + style)
        };
        return FormatTime(format, date);
    }

    private static Value FormatDate(Value date, string? format)
    {
        if (!date.IsDate || format == null || !Regex.IsMatch(format, @"^(?:yyyy|MM|dd|HH|mm|ss|[-/:. 年月日时分秒])+$") || format.Length == 1)
            throw new NotSupportedException("FORMAT is only supported for dates, with yyyy, MM, dd, HH, mm and ss.");
        string converted = Regex.Replace(format, "yyyy|MM|dd|HH|mm|ss", part => part.Value switch { "yyyy" => "%Y", "MM" => "%m", "dd" => "%d", "HH" => "%H", "mm" => "%M", _ => "%S" });
        return new(FormatTime(converted, date), ValueKind.Text);
    }
}
