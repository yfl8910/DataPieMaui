using DataPieCore;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DataPieMaui.Services.Shared;

/// <summary>TimeText: a TIME column of SQLite, which holds text such as 08:30:00.</summary>
public sealed record SqlDesignColumn(string Name, Type Type, bool TimeText = false);
public sealed class SqlQueryDesign
{
    public List<SqlDesignTable> Tables { get; } = [];
    public List<SqlDesignOutput> Outputs { get; } = [];
    public List<SqlDesignCondition> Conditions { get; } = [];
}
public sealed class SqlDesignTable
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Label { get; init; } = "";
    public string Name { get; init; } = "";
    public string Schema { get; init; } = "";
    public IReadOnlyList<SqlDesignColumn> Columns { get; init; } = [];
    public bool KeepLeftRows { get; set; }
    public double? X { get; set; }
    public double? Y { get; set; }
    public List<SqlDesignJoin> Joins { get; } = [];
}
public sealed class SqlDesignJoin
{
    public bool Suggested { get; set; }
    public Guid LeftTable { get; set; }
    public string LeftField { get; set; } = "";
    public string RightField { get; set; } = "";
}
public static class SqlDesignRelationships
{
    private static readonly string[] KeySuffixes = ["id", "key", "code", "no", "num", "number", "sku"];
    public static SqlDesignJoin? Suggest(SqlQueryDesign design, SqlDesignTable added)
    {
        var candidates = new List<(SqlDesignJoin Join, int Priority)>();
        var addedColumns = added.Columns.ToLookup(c => c.Name, StringComparer.OrdinalIgnoreCase);
        void Add(SqlDesignTable earlier, SqlDesignColumn? left, SqlDesignColumn? right, int priority)
        {
            if (left == null || right == null || !Compatible(left.Type, right.Type)) return;
            candidates.Add((new() { LeftTable = earlier.Id, LeftField = left.Name, RightField = right.Name, Suggested = true }, priority));
        }
        foreach (var earlier in design.Tables.TakeWhile(t => t.Id != added.Id))
        {
            var earlierColumns = earlier.Columns.ToLookup(c => c.Name, StringComparer.OrdinalIgnoreCase);
            // A key shared by two copies of one table would match every row with many others.
            bool sameTable = earlier.Name == added.Name && earlier.Schema == added.Schema;
            foreach (var left in earlier.Columns.Where(c => !sameTable && !c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase)
                && KeySuffixes.Any(s => c.Name.EndsWith(s, StringComparison.OrdinalIgnoreCase))))
                Add(earlier, Unique(earlierColumns, left.Name), Unique(addedColumns, left.Name), 1);
            var earlierId = Unique(earlierColumns, "Id");
            foreach (var reference in ReferenceNames(earlier.Name))
                Add(earlier, earlierId, Unique(addedColumns, reference), 0);
            var addedId = Unique(addedColumns, "Id");
            foreach (var reference in ReferenceNames(added.Name))
                Add(earlier, Unique(earlierColumns, reference), addedId, 0);
        }
        if (candidates.Count == 0) return null;
        int priority = candidates.Min(c => c.Priority);
        var best = candidates.Where(c => c.Priority == priority).ToArray();
        return best.Length == 1 ? best[0].Join : null;
    }
    private static SqlDesignColumn? Unique(ILookup<string, SqlDesignColumn> columns, string name)
    {
        var matches = columns[name].Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    private static IEnumerable<string> ReferenceNames(string table)
    {
        string singular = table.EndsWith("ies", StringComparison.OrdinalIgnoreCase) ? table[..^3] + "y" : table.TrimEnd('s', 'S');
        return new[] { table + "Id", singular + "Id" }.Distinct(StringComparer.OrdinalIgnoreCase);
    }
    private static bool Compatible(Type left, Type right) => left == right || Numeric(left) && Numeric(right);
    private static bool Numeric(Type type) => Type.GetTypeCode(type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or TypeCode.Decimal;
}
public sealed class SqlDesignOutput
{
    public Guid Table { get; init; }
    public string Field { get; init; } = "";
    public string Alias { get; set; } = "";
    public string Sort { get; set; } = "";
}
public sealed class SqlDesignCondition
{
    public Guid Table { get; set; }
    public string Field { get; set; } = "";
    public string Operator { get; set; } = "=";
    public string Value { get; set; } = "";
}
public static partial class SqlDesignBuilder
{
    public static IReadOnlyList<string> Operators { get; } = Array.AsReadOnly(new[] { "=", "<>", ">", ">=", "<", "<=", "LIKE", "IS NULL", "IS NOT NULL" });
    [GeneratedRegex(@"\A[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberLiteral();

    // A value without a time means the whole day, because the column may hold times as well.
    private static string DateCondition(string field, string operation, string text, bool sqlServer)
    {
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var value) || value.Year < 1753 || value.Date == DateTime.MaxValue.Date)
            throw new InvalidOperationException("Enter a date such as 2026-01-31 or 2026-01-31 08:30.");
        string Day(DateTime day) => "'" + day.ToString(sqlServer ? "yyyyMMdd" : "yyyy-MM-dd", CultureInfo.InvariantCulture) + "'";
        if (!text.Contains(':'))
        {
            string start = Day(value), end = Day(value.AddDays(1));
            return operation switch
            {
                "=" => $"{field} >= {start} AND {field} < {end}",
                "<>" => $"({field} < {start} OR {field} >= {end})",
                ">" => $"{field} >= {end}",
                "<=" => $"{field} < {end}",
                _ => $"{field} {operation} {start}"
            };
        }
        if (sqlServer) return $"{field} {operation} '{value.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)}'";
        // SQLite keeps dates as text in several forms. The function brings them into one.
        return $"strftime('%Y-%m-%d %H:%M:%f', {field}) {operation} '{value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}'";
    }

    public static string Build(SqlQueryDesign design, string provider)
    {
        if (design.Tables.Count == 0 || design.Outputs.Count == 0)
            throw new InvalidOperationException("Add a table and select output fields.");
        var aliases = design.Tables.Select((t, i) => (t.Id, Alias: "t" + (i + 1))).ToDictionary(t => t.Id, t => t.Alias);
        string Quote(string name) => SqlQueryBuilder.QuoteIdentifier(name, provider);
        SqlDesignColumn Column(Guid table, string field) => design.Tables.FirstOrDefault(t => t.Id == table)?.Columns.FirstOrDefault(c => c.Name == field)
            ?? throw new InvalidOperationException("Select valid fields for each join and condition.");
        string Field(Guid table, string field) { Column(table, field); return aliases[table] + "." + Quote(field); }
        string Table(SqlDesignTable table) => (provider == DatabaseTypes.SqlServer ? Quote(table.Schema) + "." : "") + Quote(table.Name) + " AS " + aliases[table.Id];
        string OutputName(SqlDesignOutput output) => string.IsNullOrWhiteSpace(output.Alias) ? output.Field : output.Alias.Trim();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var output in design.Outputs)
            if (!names.Add(OutputName(output))) throw new InvalidOperationException("Output names must be unique. Enter aliases for repeated fields.");
        var lines = new List<string> { "SELECT " + string.Join(",\n       ", design.Outputs.Select(o => Field(o.Table, o.Field) + " AS " + Quote(OutputName(o)))),
            "FROM " + Table(design.Tables[0]) };
        var joined = new HashSet<Guid> { design.Tables[0].Id };
        foreach (var table in design.Tables.Skip(1))
        {
            if (table.Joins.Count == 0 || table.Joins.Any(j => !joined.Contains(j.LeftTable)))
                throw new InvalidOperationException("Join each added table to an earlier table.");
            var pairs = table.Joins.Select(j => Field(j.LeftTable, j.LeftField) + " = " + Field(table.Id, j.RightField));
            lines.Add((table.KeepLeftRows ? "LEFT" : "INNER") + " JOIN " + Table(table) + " ON " + string.Join(" AND ", pairs));
            joined.Add(table.Id);
        }
        var conditions = new List<string>();
        foreach (var condition in design.Conditions)
        {
            if (!Operators.Contains(condition.Operator)) throw new InvalidOperationException("Select a supported filter operator.");
            var column = Column(condition.Table, condition.Field);
            string left = Field(condition.Table, condition.Field) + " " + condition.Operator;
            if (condition.Operator is "IS NULL" or "IS NOT NULL") { conditions.Add(left); continue; }
            string value = condition.Value;
            if (condition.Operator != "LIKE" && (column.Type == typeof(DateTime) || column.Type == typeof(DateTimeOffset)))
            {
                conditions.Add(DateCondition(Field(condition.Table, condition.Field), condition.Operator, value, provider == DatabaseTypes.SqlServer));
                continue;
            }
            if (Type.GetTypeCode(column.Type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or TypeCode.Decimal)
            {
                value = value.Trim();
                if (!NumberLiteral().IsMatch(value)) throw new InvalidOperationException("Enter a numeric filter value using a decimal point.");
            }
            else if (column.Type == typeof(bool))
            {
                value = value.Trim().ToLowerInvariant() switch { "true" or "1" => "1", "false" or "0" => "0", _ => throw new InvalidOperationException("Enter true, false, 1 or 0 for a boolean filter.") };
            }
            else if (column.Type == typeof(byte[])) throw new InvalidOperationException("Binary fields cannot be used in filters.");
            else value = (provider == DatabaseTypes.SqlServer ? "N" : "") + SqlQueryBuilder.TextValue((column.TimeText || column.Type == typeof(TimeSpan)) && condition.Operator != "LIKE"
                ? TimeFilter.Stored(value) ?? throw new InvalidOperationException("Enter a time such as 08:30 or 08:30:00.") : value);
            conditions.Add(left + " " + value);
        }
        if (conditions.Count > 0) lines.Add("WHERE " + string.Join("\n  AND ", conditions));
        var sorts = design.Outputs.Where(o => o.Sort.Length > 0).Select(o =>
        {
            if (o.Sort is not ("ASC" or "DESC")) throw new InvalidOperationException("Select an ascending or descending sort.");
            return Quote(OutputName(o)) + " " + o.Sort;
        }).ToArray();
        if (sorts.Length > 0) lines.Add("ORDER BY " + string.Join(", ", sorts));
        return string.Join("\n", lines);
    }
}
