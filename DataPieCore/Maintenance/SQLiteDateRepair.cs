#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.SQLite;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using DBUtil;
using static DataPieCore.SqlQueryBuilder;

namespace DataPieCore;

/// <summary>Why SQLite cannot read a date.</summary>
public enum DateProblem
{
    /// <summary>The year comes first, as in 2026/1/31, or a time lacks a zero.</summary>
    Notation,
    /// <summary>The number that Excel keeps for a date.</summary>
    ExcelNumber,
    /// <summary>The year comes last, as in 1/31/2026. Day and month may be in either order.</summary>
    YearLast,
    /// <summary>No date can be read from it.</summary>
    NotDate
}

/// <summary>The unreadable dates of one kind in a column.</summary>
public sealed class DateIssue(string column, DateProblem problem, bool time, bool nullable, IReadOnlyDictionary<string, long> values)
{
    public string Column { get; } = column;
    public DateProblem Problem { get; } = problem;
    public bool Nullable { get; } = nullable;
    public long Count { get; } = values.Values.Sum();
    internal IEnumerable<string> Values => values.Keys;

    /// <summary>The order of day and month, if the values show it. Null if they do not, or if they contradict each other.</summary>
    public bool? MonthFirst { get; } = problem == DateProblem.YearLast ? SQLiteDateRepair.FindOrder(values.Keys) : null;

    /// <summary>Some of the values. Those that depend on the order of day and month come first.</summary>
    public IReadOnlyList<string> Samples { get; } = (problem == DateProblem.YearLast ? values.Keys.OrderByDescending(SQLiteDateRepair.IsAmbiguous) : values.Keys.AsEnumerable()).Take(2).ToArray();

    /// <summary>The date to store, or null if there is none.</summary>
    public string? Convert(string text, bool monthFirst) => SQLiteDateRepair.Convert(text, Problem, time, monthFirst);
}

/// <summary>What to do with one kind of dates. Values that are not dates become NULL.</summary>
public sealed record DateFix(DateIssue Issue, bool MonthFirst = false);

public sealed record DateCheck(string Table, int DateColumns, long Rows, IReadOnlyList<DateIssue> Issues);

/// <summary>Finds dates that SQLite cannot read, and stores them again as 2026-01-31. One such value makes every query of the table fail.</summary>
public static partial class SQLiteDateRepair
{
    // Dates of Excel from 1950 to 2100. Smaller numbers may be years or other values.
    private const double FirstNumber = 18264, LastNumber = 73415;
    private static readonly string[] Clocks = ["", " H:mm", " H:mm:ss", " H:mm:ss.FFFFFFF", " h:mm tt", " h:mm:ss tt"];
    private static readonly string[] YearFirst = SQLiteDbAccess.OtherDates.Concat(Clocks.SelectMany(clock => new[] { "yyyy-M-d", "yyyy/M/d", "yyyy.M.d", "yyyy年M月d日" }.Select(day => day + clock))).Distinct().ToArray();
    private static readonly string[] MonthFirst = Clocks.Select(clock => "M/d/yyyy" + clock).ToArray();
    private static readonly string[] DayFirst = Clocks.Select(clock => "d/M/yyyy" + clock).ToArray();
    private static readonly string[] TimesOnly = ["H:mm", "H:mm:ss", "H:mm:ss.FFFFFFF", "h:mm tt", "h:mm:ss tt"];
    [GeneratedRegex(@"\A(\d{1,2})([/.-])(\d{1,2})\2(\d{4})(?=\s|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex YearLastPattern();
    [GeneratedRegex(@"\A\d+(\.\d+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    private static bool Parse(string text, string[] formats, out DateTime value)
        => DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault, out value);

    private static bool ParseYearLast(string text, bool monthFirst, out DateTime value)
        => Parse(YearLastPattern().Replace(text.Trim(), "$1/$3/$4"), monthFirst ? MonthFirst : DayFirst, out value);

    internal static bool IsAmbiguous(string text) => ParseYearLast(text, true, out var first) && ParseYearLast(text, false, out var second) && first != second;

    internal static bool? FindOrder(IEnumerable<string> values)
    {
        bool monthFirst = false, dayFirst = false;
        foreach (string text in values)
        {
            bool month = ParseYearLast(text, true, out _), day = ParseYearLast(text, false, out _);
            monthFirst |= month && !day; dayFirst |= day && !month;
        }
        return monthFirst == dayFirst ? null : monthFirst;
    }

    internal static bool IsReadable(string text)
    {
        // Most values are like this, and the driver tries many forms.
        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return true;
        try { SQLiteConvert.ToDateTime(text, SQLiteDateFormats.ISO8601, DateTimeKind.Unspecified, null); return true; }
        catch (FormatException) { return false; }
    }

    private static DateProblem Classify(string text, bool time)
        => Convert(text, DateProblem.Notation, time, false) != null ? DateProblem.Notation
            : !time && Convert(text, DateProblem.ExcelNumber, time, false) != null ? DateProblem.ExcelNumber
            : !time && Convert(text, DateProblem.YearLast, time, false) != null ? DateProblem.YearLast : DateProblem.NotDate;

    internal static string? Convert(string text, DateProblem problem, bool time, bool monthFirst)
    {
        text = text.Trim();
        DateTime value;
        switch (problem)
        {
            case DateProblem.Notation:
                if (time && Parse(text, TimesOnly, out value)) return value.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
                return Parse(text, YearFirst, out value) ? Store(value, text.Contains(':')) : null;
            case DateProblem.ExcelNumber:
                if (!NumberPattern().IsMatch(text) || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || number is < FirstNumber or >= LastNumber) return null;
                // Fractions of a day are not exact, and Excel shows whole seconds.
                value = DateTime.FromOADate(Math.Truncate(number)).AddSeconds(Math.Round((number - Math.Truncate(number)) * 86400));
                return Store(value, number != Math.Truncate(number));
            case DateProblem.YearLast:
                // A day above 12 fits one order only.
                return YearLastPattern().IsMatch(text) && (ParseYearLast(text, monthFirst, out value) || ParseYearLast(text, !monthFirst, out value)) ? Store(value, text.Contains(':')) : null;
            default: return null;
        }
    }

    private static string Store(DateTime value, bool withTime) => value.ToString(withTime ? "yyyy-MM-dd HH:mm:ss.FFFFFFF" : "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static List<(string Name, bool Time, bool Nullable)> DateColumns(DbConnection connection, string table)
    {
        var columns = new List<(string, bool, bool)>();
        using var command = SQLiteConnections.Command("PRAGMA table_xinfo(" + SQLiteName(table) + ")", connection);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            // Generated columns follow the columns they are calculated from.
            if (System.Convert.ToInt32(reader[6]) != 0) continue;
            if (SQLiteDbAccess.DateColumn(System.Convert.ToString(reader[2]) ?? "") is { } time)
                columns.Add((System.Convert.ToString(reader[1])!, time, System.Convert.ToInt32(reader[3]) == 0 && System.Convert.ToInt32(reader[5]) == 0));
        }
        return columns;
    }

    // Read as text, because the driver would refuse the values. Binary values are left alone.
    internal static string AsText(string column) => $"CASE WHEN typeof({SQLiteName(column)})<>'blob' THEN CAST({SQLiteName(column)} AS TEXT) END";

    public static DateCheck Check(string connectionString, string table, CancellationToken cancellation = default)
    {
        using var connection = SQLiteConnections.Create(connectionString); connection.Open();
        var columns = DateColumns(connection, table);
        if (columns.Count == 0) return new(table, 0, 0, []);
        var found = columns.Select(_ => new Dictionary<DateProblem, Dictionary<string, long>>()).ToArray();
        long rows = 0;
        using (var command = SQLiteConnections.Command("SELECT " + string.Join(",", columns.Select(c => AsText(c.Name))) + " FROM " + SQLiteName(table), connection))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                rows++;
                for (int i = 0; i < columns.Count; i++)
                {
                    if (reader.IsDBNull(i)) continue;
                    string text = reader.GetString(i);
                    if (IsReadable(text)) continue;
                    var problem = Classify(text, columns[i].Time);
                    if (!found[i].TryGetValue(problem, out var values)) found[i][problem] = values = new(StringComparer.Ordinal);
                    values[text] = values.GetValueOrDefault(text) + 1;
                }
            }
        return new(table, columns.Count, rows, columns.SelectMany((column, i) => found[i].OrderBy(item => item.Key)
            .Select(item => new DateIssue(column.Name, item.Key, column.Time, column.Nullable, item.Value))).ToArray());
    }

    /// <summary>Stores the chosen dates again and returns how many changed. Nothing changes if it fails or is canceled.</summary>
    public static long Repair(string connectionString, string table, IReadOnlyList<DateFix> fixes, CancellationToken cancellation = default)
    {
        ConnectionAccess.EnsureWritable(connectionString, DatabaseTypes.SQLite);
        using var connection = SQLiteConnections.Create(connectionString); connection.Open();
        using var transaction = connection.BeginTransaction();
        int Run(string sql)
        {
            using var command = SQLiteConnections.Command(sql, connection); command.Transaction = transaction;
            return DbCommandCancellation.ExecuteNonQuery(command, cancellation);
        }
        long changed = 0;
        Run("CREATE TEMP TABLE DataPieDates(Old TEXT PRIMARY KEY, New TEXT) WITHOUT ROWID");
        foreach (var column in fixes.GroupBy(fix => fix.Issue.Column))
        {
            using (var insert = SQLiteConnections.Command("INSERT INTO temp.DataPieDates VALUES(@old,@new)", connection))
            {
                insert.Transaction = transaction;
                var old = insert.CreateParameter(); old.ParameterName = "@old"; insert.Parameters.Add(old);
                var date = insert.CreateParameter(); date.ParameterName = "@new"; insert.Parameters.Add(date);
                foreach (var fix in column)
                    foreach (string text in fix.Issue.Values)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        string? stored = fix.Issue.Convert(text, fix.MonthFirst);
                        if (stored == null && fix.Issue.Problem != DateProblem.NotDate) throw new InvalidOperationException("The date cannot be converted: " + text);
                        old.Value = text; date.Value = (object?)stored ?? DBNull.Value;
                        insert.ExecuteNonQuery();
                    }
            }
            string name = SQLiteName(column.Key), value = AsText(column.Key);
            changed += Run($"UPDATE {SQLiteName(table)} SET {name}=(SELECT New FROM temp.DataPieDates WHERE Old={value}) WHERE {value} IN (SELECT Old FROM temp.DataPieDates)");
            Run("DELETE FROM temp.DataPieDates");
        }
        Run("DROP TABLE temp.DataPieDates");
        cancellation.ThrowIfCancellationRequested();
        transaction.Commit();
        return changed;
    }
}
