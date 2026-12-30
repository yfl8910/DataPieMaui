using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DBUtil;

namespace DataPieCore;

public sealed record AnalysisFilterRule(string Id, string Column, string Operation, IReadOnlyList<string> Values);
public sealed record AnalysisFilterGroup(IReadOnlyList<AnalysisFilterRule> Rules);
public sealed record AnalysisFilterConfig(IReadOnlyList<AnalysisFilterGroup> Groups);
public sealed record AnalysisFilterField(string Name, string Kind, string DisplayName = "");

public static class AnalysisFilters
{
    public static readonly string[] Operations = { "Equals", "NotEquals", "Contains", "Range", "In", "IsNull", "IsNotNull", "Greater", "GreaterOrEqual", "Less", "LessOrEqual" };
    public static AnalysisFilterConfig? Snapshot(AnalysisFilterConfig? config)
    {
        if (config == null) return null;
        if (config.Groups == null || config.Groups.Any(g => g?.Rules == null
            || g.Rules.Any(r => r == null || string.IsNullOrWhiteSpace(r.Id) || !Operations.Contains(r.Operation))))
            throw new ArgumentException("Invalid filter configuration.");
        var rules = config.Groups.SelectMany(g => g.Rules).ToArray();
        if (rules.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != rules.Length)
            throw new ArgumentException("Duplicate filter IDs.");
        return new(config.Groups.Select(g => new AnalysisFilterGroup(g.Rules.Select(r =>
            r with { Values = r.Values?.ToArray() ?? Array.Empty<string>() }).ToArray())).ToArray());
    }
    public static AnalysisFilterConfig Migrate(IReadOnlyList<SearchCondition>? conditions, IReadOnlyList<AnalysisFilterField> fields)
    {
        var rules = (conditions ?? Array.Empty<SearchCondition>()).Where(c => !string.IsNullOrEmpty(c.Text)).Select(c =>
        {
            string kind = fields.FirstOrDefault(f => f.Name == c.Column)?.Kind ?? "Text";
            bool day = kind == "Date" && DateTime.TryParseExact(c.Text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
            return new AnalysisFilterRule(Guid.NewGuid().ToString("N"), c.Column, day ? "Range" : kind is "Number" or "Date" or "Boolean" or "Guid" or "Time" ? "Equals" : "Contains", day ? new[] { c.Text, c.Text } : new[] { c.Text });
        }).ToArray();
        return new(rules.Length == 0 ? Array.Empty<AnalysisFilterGroup>() : new[] { new AnalysisFilterGroup(rules) });
    }
    public static Func<Func<string, object>, bool> CreatePreviewMatcher(AnalysisFilterConfig config, Func<string, SearchColumn> resolve,
        IReadOnlyList<SearchColumn> allText, out IReadOnlyCollection<string> matchColumns)
    {
        // Reuse the database compiler for validation and type checking before changing the active preview.
        Build(config, DatabaseTypes.SQLite, resolve, allText);
        var usedColumns = new HashSet<string>(StringComparer.Ordinal);
        Func<AnalysisFilterRule, Func<Func<string, object>, bool>?> compile = rule =>
        {
            var column = string.IsNullOrEmpty(rule.Column) ? null : resolve(rule.Column);
            var input = rule.Values ?? Array.Empty<string>();
            if (rule.Operation == "In") input = input.Where(v => !string.IsNullOrEmpty(v)).ToArray();
            if (rule.Operation is not ("IsNull" or "IsNotNull") && input.Count == 0) return null;
            if (column == null) usedColumns.UnionWith(allText.Select(c => c.Name));
            else usedColumns.Add(column.Name);
            object Parse(string value) => column == null || column.Type == typeof(string) ? value : column.Type == typeof(Guid) ? Guid.Parse(value) : column.Type == typeof(DateTime) ? DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : column.Type == typeof(DateTimeOffset) ? DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : column.Type == typeof(TimeSpan) ? TimeSpan.Parse(value, CultureInfo.InvariantCulture) : Convert.ChangeType(value, column.Type, CultureInfo.InvariantCulture);
            object[] operands = input.Select(Parse).ToArray();
            // SQLite results hold times as text. Read as times, 9:00 is earlier than 10:00.
            int Compare(object a, object b) => a is not string text ? ((IComparable)a).CompareTo(b)
                : ImportText.Time(text) is { } time && ImportText.Time(((string)b).Trim()) is { } other ? time.CompareTo(other)
                : string.Compare(text, (string)b, StringComparison.OrdinalIgnoreCase);
            bool[] days = input.Select((text, i) => column != null && DateFilter.IsDate(column.Type) && DateFilter.IsDay(text, operands[i])).ToArray();
            // Every time of a day equals the day.
            int CompareTo(object value, int i) => !days[i] || Compare(value, operands[i]) < 0 ? Compare(value, operands[i])
                : Compare(value, DateFilter.NextDay(operands[i])) < 0 ? 0 : 1;
            return get =>
            {
                if (column == null) return allText.Any(c => get(c.Name) is string text && text.Contains(input[0], StringComparison.OrdinalIgnoreCase));
                object value = get(column.Name);
                if (rule.Operation == "IsNull") return value is null or DBNull;
                if (rule.Operation == "IsNotNull") return value is not null and not DBNull;
                if (value is null or DBNull) return false;
                if (rule.Operation == "Contains") return value is string text && text.Contains(input[0], StringComparison.OrdinalIgnoreCase);
                if (rule.Operation == "In") return Enumerable.Range(0, operands.Length).Any(i => CompareTo(value, i) == 0);
                if (rule.Operation == "Range") return CompareTo(value, 0) >= 0 && CompareTo(value, 1) <= 0;
                int comparison = CompareTo(value, 0);
                return rule.Operation switch { "Equals" => comparison == 0, "NotEquals" => comparison != 0, "Greater" => comparison > 0, "GreaterOrEqual" => comparison >= 0, "Less" => comparison < 0, "LessOrEqual" => comparison <= 0, _ => false };
            };
        };
        var groups = config.Groups.Select(g => g.Rules.Select(compile).OfType<Func<Func<string, object>, bool>>().ToArray()).Where(g => g.Length > 0).ToArray();
        matchColumns = usedColumns;
        return get => groups.All(g => g.All(f => f(get)));
    }
    public static SearchPredicate Build(AnalysisFilterConfig config, string provider, Func<string, SearchColumn> resolve,
        IReadOnlyList<SearchColumn>? allText = null)
    {
        if (config?.Groups == null || config.Groups.Any(g => g?.Rules == null || g.Rules.Any(r => r == null)))
            throw new ArgumentException("Invalid filter configuration.");
        if (config.Groups.Sum(g => g.Rules.Count) > 100) throw new InvalidInputException("Use at most 100 conditions.", "最多可以使用 100 个条件。");
        var parameters = new List<SearchParameter>(); var groups = new List<string>();
        string Add(object value)
        {
            int limit = provider == DatabaseTypes.SQLite ? 900 : 1800;
            if (parameters.Count >= limit) throw new InvalidInputException("Too many filter values. Bound-value limit: " + limit, "筛选值太多，最多 " + limit + " 个。");
            string id = "@af" + parameters.Count; parameters.Add(new(id, value)); return id;
        }
        foreach (var group in config.Groups)
        {
            var clauses = new List<string>();
            foreach (var rule in group.Rules)
            {
                if (!Operations.Contains(rule.Operation)) throw new ArgumentException("Unsupported filter operator.");
                bool all = string.IsNullOrEmpty(rule.Column);
                var column = all ? new SearchColumn("All text fields", typeof(string), "") : resolve(rule.Column);
                if (all && (rule.Operation != "Contains" || allText == null || allText.Count == 0)) throw new InvalidInputException("All text fields supports Contains only.", "“所有文本字段”只支持“包含”，并且至少要有一个文本字段。");
                if (rule.Operation == "Contains" && column.Type != typeof(string)) throw new InvalidInputException("Contains requires a text field.", "“包含”只能用于文本字段。");
                IReadOnlyList<string> input = rule.Values ?? Array.Empty<string>();
                if (rule.Operation is "IsNull" or "IsNotNull") { clauses.Add(column.Expression + (rule.Operation == "IsNull" ? " IS NULL" : " IS NOT NULL")); continue; }
                if (rule.Operation == "In") input = input.Where(v => !string.IsNullOrEmpty(v)).ToArray();
                if (input.Count == 0) throw new InvalidInputException("Enter a value for " + column.Label, "请输入“" + column.Label + "”的值。");
                if (input.Any(v => v == null)) throw new ArgumentException("Filter values cannot be null; use IsNull.");
                object Parse(string value)
                {
                    try
                    {
                        if (column.TimeText) return ImportText.Time(value.Trim()) ?? throw new FormatException();
                        if (column.Type == typeof(string)) return value;
                        if (column.Type == typeof(DateTime)) return DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                        if (column.Type == typeof(DateTimeOffset)) return DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                        if (column.Type == typeof(Guid)) return Guid.Parse(value);
                        if (column.Type == typeof(TimeSpan)) return TimeSpan.Parse(value, CultureInfo.InvariantCulture);
                        return Convert.ChangeType(value, column.Type, CultureInfo.InvariantCulture);
                    }
                    catch (Exception ex) when (ex is FormatException or OverflowException) { throw new InvalidInputException("Invalid value for " + column.Label + ".", "“" + column.Label + "”的值无效，请输入与字段类型一致的值。", ex); }
                }
                string expression = column.Expression;
                bool date = DateFilter.IsDate(column.Type) || column.TimeText;
                string CompareDate(string operation, string value) => column.TimeText ? TimeFilter.Build(expression, operation, (TimeSpan)Parse(value), Add)
                    : DateFilter.Build(expression, operation, value, Parse(value), provider, Add);
                if (rule.Operation == "In")
                {
                    if (input.Count > 500) throw new InvalidInputException("A multi-value filter supports at most 500 values.", "多值条件最多支持 500 个值。");
                    if (date) { clauses.Add("(" + string.Join(" OR ", input.Distinct(StringComparer.Ordinal).Select(v => CompareDate("=", v))) + ")"); continue; }
                    clauses.Add(expression + " IN (" + string.Join(",", input.Distinct(StringComparer.Ordinal).Select(v => Add(Parse(v)))) + ")"); continue;
                }
                if (rule.Operation == "Range")
                {
                    if (input.Count != 2 || input.Any(string.IsNullOrWhiteSpace)) throw new InvalidInputException("Enter both range bounds for " + column.Label, "请输入“" + column.Label + "”范围的起始值和结束值。");
                    if (column.Type == typeof(string) && !column.TimeText || column.Type == typeof(bool) || column.Type == typeof(Guid)) throw new InvalidInputException("Ranges require a numeric or date field.", "“范围”只能用于数字或日期字段。");
                    var start = Parse(input[0]); var end = Parse(input[1]);
                    if (((IComparable)start).CompareTo(end) > 0) throw new InvalidInputException("Range start exceeds its end: " + column.Label, "“" + column.Label + "”范围的起始值大于结束值。");
                    clauses.Add(date ? "(" + CompareDate(">=", input[0]) + " AND " + CompareDate("<=", input[1]) + ")"
                        : "(" + expression + ">=" + Add(start) + " AND " + expression + "<=" + Add(end) + ")"); continue;
                }
                if (input.Count != 1) throw new InvalidInputException("Enter one value for " + column.Label, "请为“" + column.Label + "”输入一个值。");
                if (rule.Operation == "Contains")
                {
                    string parameter = Add(SearchConditions.ContainsValue(input[0], provider));
                    clauses.Add(all ? "(" + string.Join(" OR ", allText!.Select(c => c.Expression + " LIKE " + parameter + " ESCAPE '!'")) + ")" : expression + " LIKE " + parameter + " ESCAPE '!'"); continue;
                }
                string op = rule.Operation switch { "Equals" => "=", "NotEquals" => "<>", "Greater" => ">", "GreaterOrEqual" => ">=", "Less" => "<", "LessOrEqual" => "<=", _ => throw new ArgumentException("Invalid filter operator.") };
                clauses.Add(date ? CompareDate(op, input[0]) : expression + op + Add(Parse(input[0])));
            }
            if (clauses.Count > 0) groups.Add("(" + string.Join(" AND ", clauses) + ")");
        }
        return new(string.Join(" AND ", groups), parameters);
    }
}
