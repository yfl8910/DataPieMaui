using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;

namespace DataPieCore;

public sealed record SearchCondition(string Column, string Text);
public sealed record SearchField(string Key, string Name, string Hint = "Contains text");
/// <summary>TimeText: a TIME column of SQLite, which holds text such as 08:30:00.</summary>
public sealed record SearchColumn(string Name, Type Type, string Expression, string DisplayName = null, bool TimeText = false)
{
    public string Label => DisplayName ?? Name;
}
public sealed record SearchParameter(string Name, object Value);
public sealed record SearchPredicate(string Sql, IReadOnlyList<SearchParameter> Parameters);

public static class SearchConditions
{
    public static SearchPredicate BuildAnd(IEnumerable<SearchCondition> conditions, string provider,
        Func<string, SearchColumn> resolve, IReadOnlyList<SearchColumn> allTextColumns = null)
    {
        var clauses = new List<string>();
        var parameters = new List<SearchParameter>();
        foreach (var condition in conditions.Where(c => !string.IsNullOrEmpty(c.Text)).Distinct())
        {
            string name = "@filter" + clauses.Count;
            if (string.IsNullOrEmpty(condition.Column) && allTextColumns != null)
            {
                if (allTextColumns.Count == 0) throw new InvalidInputException("No text fields are available for searching.", "没有可以搜索的文本字段。");
                clauses.Add("(" + string.Join(" OR ", allTextColumns.Select(c => c.Expression + " LIKE " + name + " ESCAPE '!'")) + ")");
                parameters.Add(new(name, ContainsValue(condition.Text, provider)));
                continue;
            }
            var column = resolve(condition.Column);
            if (column.Type == typeof(string))
            {
                clauses.Add(column.Expression + " LIKE " + name + " ESCAPE '!'");
                parameters.Add(new(name, ContainsValue(condition.Text, provider)));
            }
            else
            {
                try
                {
                    object value = ParseValue(condition.Text, column.Type);
                    if (DateFilter.IsDate(column.Type))
                    {
                        int part = 0;
                        clauses.Add(DateFilter.Build(column.Expression, "=", condition.Text, value, provider, bound =>
                        {
                            string id = name + "_" + part++;
                            parameters.Add(new(id, bound));
                            return id;
                        }));
                        continue;
                    }
                    clauses.Add(column.Expression + " = " + name); parameters.Add(new(name, value));
                }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                { throw new InvalidInputException($"Invalid search value for {column.Name} ({column.Type.Name}).", $"{column.Name} 的搜索值无效，请输入与字段类型一致的值。", ex); }
            }
        }
        return new(string.Join(" AND ", clauses), parameters);
    }
    public static string ContainsValue(string text, string provider)
    {
        string literal = text.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
        if (provider == DatabaseTypes.SqlServer) literal = literal.Replace("[", "![");
        return "%" + literal + "%";
    }
    public static void Bind(IDbCommand command, IEnumerable<SearchParameter> parameters)
    {
        foreach (var value in parameters)
        {
            var parameter = command.CreateParameter(); parameter.ParameterName = value.Name; parameter.Value = value.Value;
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>Reads a typed value. SQL Server shows bit fields as 1 and 0, so both forms are accepted.</summary>
    internal static object ParseValue(string text, Type type) => type == typeof(Guid) ? Guid.Parse(text)
        : type == typeof(DateTime) ? DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        : type == typeof(DateTimeOffset) ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture)
        : type == typeof(TimeSpan) ? TimeSpan.Parse(text, CultureInfo.InvariantCulture)
        : type == typeof(bool) && text.Trim() is ("0" or "1") ? text.Trim() == "1"
        : Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
}
