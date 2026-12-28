#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using DBUtil;

namespace DataPieCore;

public sealed class ExportException(string message, string chinese) : InvalidOperationException(message), ILocalizedError
{
    public string ChineseMessage { get; } = chinese;
}

/// <summary>Kind is Text, Number, Date, Time, Guid or Other. Time is a TIME column of SQLite, which holds text such as 08:30:00.</summary>
public sealed record ExportColumn(string Name, string Kind);
/// <summary>Relative dates such as LastMonth are resolved when the export runs.</summary>
public sealed record ExportFilter(string Column, string Operation, string Value = "", string EndValue = "");

/// <summary>Builds the query for one exported table or view.</summary>
public sealed class ExportQuery(string databaseType, string? schema, string name)
{
    private static readonly string[] Dates = ["ThisMonth", "LastMonth", "ThisYear", "LastYear", "Today", "Yesterday", "DateRange"];
    private bool SqlServer => databaseType == DatabaseTypes.SqlServer;
    private string Target => (SqlServer && !string.IsNullOrEmpty(schema) ? Quote(schema) + "." : "") + Quote(name);
    private string Quote(string identifier) => SqlQueryBuilder.QuoteIdentifier(identifier, databaseType);

    /// <summary>Operations for a column. The first one is the default.</summary>
    public static IReadOnlyList<string> Operations(string kind, string databaseType) => kind switch
    {
        "Number" => ["Equals", "GreaterOrEqual", "LessOrEqual", "IsNull", "IsNotNull"],
        "Date" => [.. Dates, "IsNull", "IsNotNull"],
        "Time" => ["Equals", "GreaterOrEqual", "LessOrEqual", "Contains", "IsNull", "IsNotNull"],
        // SQLite has no date type, so a text column often holds dates.
        "Text" => ["Equals", "Contains", .. databaseType == DatabaseTypes.SQLite ? Dates : [], "IsNull", "IsNotNull"],
        "Guid" => ["Equals", "IsNull", "IsNotNull"],
        _ => ["IsNull", "IsNotNull"]
    };

    public IReadOnlyList<ExportColumn> ReadColumns(IDbAccess access, CancellationToken cancellation = default)
    {
        using var reader = access.GetDataReader(SqlServer ? $"SELECT TOP (0) * FROM {Target}" : $"SELECT * FROM {Target} LIMIT 1", cancellation);
        // SQLite needs a row to report the type of a computed view column.
        if (!SqlServer) reader.Read();
        return Enumerable.Range(0, reader.FieldCount).Select(i => new ExportColumn(reader.GetName(i), Kind(reader, i))).ToArray();
    }

    private string Kind(IDataReader reader, int column)
    {
        if (SqlServer)
        {
            string type = reader.GetDataTypeName(column).ToLowerInvariant();
            return type switch
            {
                "char" or "varchar" or "nchar" or "nvarchar" => "Text",
                "bit" or "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or "smallmoney" or "float" or "real" => "Number",
                "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => "Date",
                "uniqueidentifier" => "Guid",
                _ => "Other"
            };
        }
        if (SQLiteDbAccess.DateColumn(reader.GetDataTypeName(column) ?? "") == true) return "Time";
        var value = reader.GetFieldType(column);
        return value == typeof(string) ? "Text" : value == typeof(DateTime) ? "Date"
            : value == typeof(bool) || value.IsPrimitive || value == typeof(decimal) ? "Number" : "Other";
    }

    public string Build(IReadOnlyList<ExportColumn> available, IReadOnlyList<string>? columns, ExportFilter? filter, int? rows, DateTime now)
    {
        var names = available.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var missing = (columns ?? []).Append(filter?.Column ?? "").Where(c => c.Length > 0 && !names.Contains(c)).Distinct().ToArray();
        if (missing.Length > 0)
            throw new ExportException($"{name}: these fields no longer exist: {string.Join(", ", missing)}. Review its export settings.", $"{name}：以下字段已不存在：{string.Join("、", missing)}。请检查该对象的导出设置。");
        if (columns is { Count: 0 }) throw new ExportException($"{name}: select at least one field.", $"{name}：请至少选择一个字段。");
        if (rows <= 0) throw new ArgumentOutOfRangeException(nameof(rows));
        string list = columns == null ? "*" : string.Join(", ", columns.Select(Quote));
        string where = filter is { Column.Length: > 0 } ? " WHERE " + Condition(filter, available.Single(c => c.Name == filter.Column).Kind, now) : "";
        return SqlServer ? $"SELECT {(rows == null ? "" : $"TOP ({rows}) ")}{list} FROM {Target}{where}"
            : $"SELECT {list} FROM {Target}{where}{(rows == null ? "" : " LIMIT " + rows)}";
    }

    /// <summary>Finds SQLite values that a date filter would silently skip, such as 2026/1/5 or a Unix time.</summary>
    public void CheckDates(IDbAccess access, ExportFilter? filter, CancellationToken cancellation = default)
    {
        if (SqlServer || filter == null || !Dates.Contains(filter.Operation)) return;
        string column = Quote(filter.Column);
        using var reader = access.GetDataReader($"SELECT CAST({column} AS TEXT) FROM {Target} WHERE {column} IS NOT NULL AND {column} <> '' AND {column} NOT GLOB '[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]*' LIMIT 1", cancellation);
        if (reader.Read())
            throw new ExportException($"{name}.{filter.Column} contains \"{reader.GetString(0)}\". Date filters need values such as 2026-01-31.",
                $"{name}.{filter.Column} 中有“{reader.GetString(0)}”这样的值。日期筛选只支持 2026-01-31 这种格式。");
    }

    private string Condition(ExportFilter filter, string kind, DateTime now)
    {
        if (!Operations(kind, databaseType).Contains(filter.Operation))
            throw new ExportException($"{name}.{filter.Column}: choose a filter condition that fits this field.", $"{name}.{filter.Column}：请选择适合该字段的筛选条件。");
        string column = Quote(filter.Column), value = filter.Value ?? "";
        if (filter.Operation == "IsNull") return column + " IS NULL";
        if (filter.Operation == "IsNotNull") return column + " IS NOT NULL";
        if (Dates.Contains(filter.Operation))
        {
            var (start, end) = Period(filter, now);
            // Compare the local time shown to the user, without its offset.
            if (SqlServer) column = $"CAST({column} AS datetime2)";
            string Day(DateTime day) => SqlServer ? "'" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "'" : "'" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "'";
            return $"{column} >= {Day(start)} AND {column} < {Day(end)}";
        }
        if (value.Length == 0) throw new ExportException($"{name}.{filter.Column}: enter a filter value.", $"{name}.{filter.Column}：请填写筛选值。");
        string Text(string text) => (SqlServer ? "N" : "") + SqlQueryBuilder.TextValue(text);
        if (value.Contains('\0')) throw Invalid(filter.Column);
        if (filter.Operation == "Contains") return $"{column} LIKE {Text(SearchConditions.ContainsValue(value, databaseType))} ESCAPE '!'";
        string operand;
        if (kind == "Number")
            operand = decimal.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number.ToString(CultureInfo.InvariantCulture) : throw Invalid(filter.Column);
        else if (kind == "Guid") operand = Guid.TryParse(value, out var id) ? $"'{id}'" : throw Invalid(filter.Column);
        else operand = Text(kind == "Time" ? TimeFilter.Stored(value) ?? throw Invalid(filter.Column) : value);
        return column + (filter.Operation switch { "GreaterOrEqual" => " >= ", "LessOrEqual" => " <= ", _ => " = " }) + operand;
    }

    private ExportException Invalid(string column) => new($"{name}.{column}: the filter value is not valid for this field.", $"{name}.{column}：筛选值不符合该字段的类型。");

    private (DateTime Start, DateTime End) Period(ExportFilter filter, DateTime now)
    {
        var today = now.Date; var month = new DateTime(today.Year, today.Month, 1); var year = new DateTime(today.Year, 1, 1);
        switch (filter.Operation)
        {
            case "Today": return (today, today.AddDays(1));
            case "Yesterday": return (today.AddDays(-1), today);
            case "ThisMonth": return (month, month.AddMonths(1));
            case "LastMonth": return (month.AddMonths(-1), month);
            case "ThisYear": return (year, year.AddYears(1));
            case "LastYear": return (year.AddYears(-1), year);
        }
        static bool Day(string? text, out DateTime day) => DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
        if (!Day(filter.Value, out var start) || !Day(filter.EndValue, out var end) || end < start || end.Year == 9999)
            throw new ExportException($"{name}.{filter.Column}: enter a valid start and end date.", $"{name}.{filter.Column}：请填写有效的开始和结束日期。");
        return (start, end.AddDays(1));
    }
}
