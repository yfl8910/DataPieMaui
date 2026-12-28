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

    public SqlDesignTable? Find(Guid table) => Tables.FirstOrDefault(t => t.Id == table);
    public HashSet<string> OutputFields(SqlDesignTable table) => Outputs.Where(o => o.Table == table.Id).Select(o => o.Field).ToHashSet(StringComparer.Ordinal);
    public HashSet<string> JoinedFields(SqlDesignTable table) => Tables.SelectMany(t => t.Joins).Where(j => j.LeftTable == table.Id).Select(j => j.LeftField)
        .Concat(table.Joins.Select(j => j.RightField)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Adds a table and suggests how to join it.</summary>
    public void Add(SqlDesignTable table)
    {
        Tables.Add(table);
        if (Tables.Count > 1) table.Joins.Add(SqlDesignRelationships.Suggest(this, table) ?? new() { LeftTable = Tables[0].Id });
    }

    /// <summary>Removes a table and everything that refers to it.</summary>
    public void Remove(SqlDesignTable table)
    {
        Tables.Remove(table);
        Outputs.RemoveAll(o => o.Table == table.Id);
        Conditions.RemoveAll(c => c.Table == table.Id);
        foreach (var other in Tables) other.Joins.RemoveAll(j => j.LeftTable == table.Id);
        if (Tables.Count > 0) Tables[0].Joins.Clear();
    }

    /// <summary>Adds the fields that are not selected yet. A name that is already used gets an alias.</summary>
    public void AddOutputs(SqlDesignTable table, IReadOnlyList<SqlDesignColumn> columns)
    {
        var selected = OutputFields(table);
        var used = Outputs.Select(o => o.OutputName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string prefix = "t" + (Tables.IndexOf(table) + 1) + "_";
        foreach (var column in columns)
        {
            if (!selected.Add(column.Name)) continue;
            string stem = used.Contains(column.Name) ? prefix + column.Name : column.Name;
            string alias = stem;
            for (int suffix = 2; !used.Add(alias); suffix++) alias = stem + "_" + suffix;
            Outputs.Add(new() { Table = table.Id, Field = column.Name, Alias = alias == column.Name ? "" : alias });
        }
    }

    public void MoveUp(SqlDesignOutput output)
    {
        int index = Outputs.IndexOf(output);
        if (index <= 0) return;
        Outputs.RemoveAt(index); Outputs.Insert(index - 1, output);
    }

    /// <summary>Joins two fields. The join belongs to the later table, whichever field comes first. Returns null when they cannot be joined.</summary>
    public (SqlDesignTable Table, SqlDesignJoin Join)? Connect((Guid Table, string Field) from, (Guid Table, string Field) to)
    {
        if (from.Table == to.Table || !Has(from) || !Has(to)) return null;
        var (earlier, later) = Tables.FindIndex(t => t.Id == from.Table) < Tables.FindIndex(t => t.Id == to.Table) ? (from, to) : (to, from);
        var table = Find(later.Table)!;
        table.Joins.RemoveAll(j => j.LeftField.Length == 0 && j.RightField.Length == 0);
        var join = table.FindJoin(earlier.Table, earlier.Field, later.Field);
        if (join == null) table.Joins.Add(join = new() { LeftTable = earlier.Table, LeftField = earlier.Field, RightField = later.Field });
        return (table, join);
    }
    private bool Has((Guid Table, string Field) place) => Find(place.Table)?.Columns.Any(c => c.Name == place.Field) == true;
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
    public SqlDesignJoin? FindJoin(Guid leftTable, string leftField, string rightField)
        => Joins.FirstOrDefault(j => j.LeftTable == leftTable && j.LeftField == leftField && j.RightField == rightField);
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
    public string OutputName => string.IsNullOrWhiteSpace(Alias) ? Field : Alias.Trim();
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
            throw new UserException("Enter a date such as 2026-01-31 or 2026-01-31 08:30.", "请输入日期，例如 2026-01-31 或 2026-01-31 08:30。");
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
            throw new UserException("Add a table and select output fields.", "请添加表并勾选输出字段。");
        var aliases = design.Tables.Select((t, i) => (t.Id, Alias: "t" + (i + 1))).ToDictionary(t => t.Id, t => t.Alias);
        string Quote(string name) => SqlQueryBuilder.QuoteIdentifier(name, provider);
        SqlDesignColumn Column(Guid table, string field) => design.Find(table)?.Columns.FirstOrDefault(c => c.Name == field)
            ?? throw new UserException("Select valid fields for each join and condition.", "请为每个关联和筛选条件选择有效字段。");
        string Field(Guid table, string field) { Column(table, field); return aliases[table] + "." + Quote(field); }
        string Table(SqlDesignTable table) => (provider == DatabaseTypes.SqlServer ? Quote(table.Schema) + "." : "") + Quote(table.Name) + " AS " + aliases[table.Id];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var output in design.Outputs)
            if (!names.Add(output.OutputName)) throw new UserException("Output names must be unique. Enter aliases for repeated fields.", "输出名称不能重复，请为重名字段填写别名。");
        var lines = new List<string> { "SELECT " + string.Join(",\n       ", design.Outputs.Select(o => Field(o.Table, o.Field) + " AS " + Quote(o.OutputName))),
            "FROM " + Table(design.Tables[0]) };
        var joined = new HashSet<Guid> { design.Tables[0].Id };
        foreach (var table in design.Tables.Skip(1))
        {
            if (table.Joins.Count == 0 || table.Joins.Any(j => !joined.Contains(j.LeftTable)))
                throw new UserException("Join each added table to an earlier table.", "请将新增的表与前面的表建立关联。");
            var pairs = table.Joins.Select(j => Field(j.LeftTable, j.LeftField) + " = " + Field(table.Id, j.RightField));
            lines.Add((table.KeepLeftRows ? "LEFT" : "INNER") + " JOIN " + Table(table) + " ON " + string.Join(" AND ", pairs));
            joined.Add(table.Id);
        }
        var conditions = new List<string>();
        foreach (var condition in design.Conditions)
        {
            if (!Operators.Contains(condition.Operator)) throw new UserException("Select a supported filter operator.", "请选择受支持的筛选运算符。");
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
                if (!NumberLiteral().IsMatch(value)) throw new UserException("Enter a numeric filter value using a decimal point.", "请输入数字筛选值，小数使用点号。");
            }
            else if (column.Type == typeof(bool))
            {
                value = value.Trim().ToLowerInvariant() switch { "true" or "1" => "1", "false" or "0" => "0", _ => throw new UserException("Enter true, false, 1 or 0 for a boolean filter.", "布尔筛选值请输入 true、false、1 或 0。") };
            }
            else if (column.Type == typeof(byte[])) throw new UserException("Binary fields cannot be used in filters.", "二进制字段不能用于筛选。");
            else value = (provider == DatabaseTypes.SqlServer ? "N" : "") + SqlQueryBuilder.TextValue((column.TimeText || column.Type == typeof(TimeSpan)) && condition.Operator != "LIKE"
                ? TimeFilter.Stored(value) ?? throw new UserException("Enter a time such as 08:30 or 08:30:00.", "请输入时间，例如 08:30 或 08:30:00。") : value);
            conditions.Add(left + " " + value);
        }
        if (conditions.Count > 0) lines.Add("WHERE " + string.Join("\n  AND ", conditions));
        var sorts = design.Outputs.Where(o => o.Sort.Length > 0).Select(o =>
        {
            if (o.Sort is not ("ASC" or "DESC")) throw new UserException("Select an ascending or descending sort.", "请选择升序或降序。");
            return Quote(o.OutputName) + " " + o.Sort;
        }).ToArray();
        if (sorts.Length > 0) lines.Add("ORDER BY " + string.Join(", ", sorts));
        return string.Join("\n", lines);
    }
}
