// Not checked for null yet; the signatures are annotated.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Linq;
using DBUtil;

namespace DataPieCore;

/// <summary>What kind of value an SQL Server expression has.</summary>
/// <remarks>DateTime and Date are both stored as text with the time, for example 2026-01-02 00:00:00.</remarks>
internal enum ValueKind { Unknown, Null, Bit, Integer, Decimal, Money, Text, DateTime, Date, Other }

/// <summary>Finds the kind of the columns that a query uses, from the tables, views and subqueries that it names. Each subquery has its own instance.</summary>
internal sealed class SQLiteExpressionTypes
{
    private readonly Dictionary<string, Column> variables;
    // The tables by their name or alias. Null if the columns are not known.
    private readonly Dictionary<string, IReadOnlyList<Column>> sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<Column>> commonTables = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> dateColumns;
    private readonly HashSet<Column> tableColumns;
    private readonly DbSchema schema;
    private readonly SQLiteExpressionTypes? outer;

    /// <summary>The types of a whole statement.</summary>
    internal SQLiteExpressionTypes(List<string> statement, DbSchema schema, IEnumerable<Column> variables)
    {
        this.schema = schema ?? new DbSchema();
        this.variables = new(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in variables ?? []) this.variables[variable.Name] = variable;
        dateColumns = this.schema.Tables.SelectMany(table => table.Columns).Concat(this.schema.ViewDefinitions.SelectMany(view => view.Columns))
            .Where(column => KindOf(column.Type) is ValueKind.DateTime or ValueKind.Date).Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        tableColumns = this.schema.Tables.SelectMany(table => table.Columns).ToHashSet();
        ReadSources(statement, ReadCommonTables(statement));
    }

    /// <summary>The types of a SELECT. It can also use the tables of the query around it.</summary>
    internal SQLiteExpressionTypes(SQLiteExpressionTypes outer, List<string> branch)
    {
        this.outer = outer;
        (schema, variables, dateColumns, tableColumns) = (outer.schema, outer.variables, outer.dateColumns, outer.tableColumns);
        ReadSources(branch, 1);
    }

    /// <summary>The tokens of the SELECT that starts at this position, up to the next UNION, INTERSECT or EXCEPT.</summary>
    internal static List<string> Branch(List<string> tokens, int start)
    {
        int depth = 0, end = start;
        for (; end < tokens.Count; end++)
        {
            if (tokens[end] == "(") depth++;
            else if (tokens[end] == ")") depth--;
            else if (depth == 0 && IsSetOperator(tokens[end])) break;
        }
        return tokens.GetRange(start, end - start);
    }

    private static bool IsSetOperator(string token) => token.ToUpperInvariant() is "UNION" or "INTERSECT" or "EXCEPT";

    /// <summary>The table that an UPDATE or INSERT changes, or null.</summary>
    internal TableStruct? Target { get; private set; }

    internal Column? TargetColumn(string token) => Target == null ? null : Find(Target.Columns, SqlText.Name(token));

    internal Column? Variable(string name) => variables.GetValueOrDefault(name);

    /// <summary>Finds a column by its name, which can start with the name or alias of its table.</summary>
    internal Column? Column(IReadOnlyList<string> parts)
    {
        string name = parts[^1];
        if (parts.Count > 1) return sources.TryGetValue(parts[^2], out var table) ? table == null ? null : Find(table, name) : outer?.Column(parts);
        if (sources.Values.Contains(null)) return null;
        var found = sources.Values.Select(columns => Find(columns, name)).Where(column => column != null).ToList();
        // A name that is not found here belongs to the query around this one.
        if (found.Count == 0) return outer?.Column(parts);
        return found.All(column => KindOf(column.Type) == KindOf(found[0].Type) && column.Scale == found[0].Scale) ? found[0] : null;
    }

    /// <summary>The columns of one table, or of all if there is no name. Returns null if they are not known.</summary>
    internal IReadOnlyList<Column>? All(string name)
        => name != null ? sources.GetValueOrDefault(name) : sources.Count == 0 || sources.Values.Contains(null) ? null : sources.Values.SelectMany(columns => columns).ToList();

    /// <summary>Whether this is the column of a table, which has its own collation, and not that of a view or subquery.</summary>
    internal bool IsStored(Column column) => tableColumns.Contains(column);

    internal bool IsCaseSensitive => schema.IsCaseSensitive;

    internal void AddDateColumn(string name) => dateColumns.Add(name);

    /// <summary>Whether a column of this name, whose table is not known, could be a date.</summary>
    internal bool MayBeDate(string name) => dateColumns.Contains(name);

    private static Column? Find(IReadOnlyList<Column> columns, string name)
        => columns.FirstOrDefault(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    internal static ValueKind KindOf(string type) => type?.Split('(')[0].Trim().ToLowerInvariant() switch
    {
        "tinyint" or "smallint" or "int" or "bigint" or "integer" => ValueKind.Integer,
        "bit" => ValueKind.Bit,
        "decimal" or "numeric" or "float" or "real" => ValueKind.Decimal,
        "money" or "smallmoney" => ValueKind.Money,
        "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "sysname" => ValueKind.Text,
        "datetime" or "datetime2" or "smalldatetime" => ValueKind.DateTime,
        "date" => ValueKind.Date,
        null or "" => ValueKind.Unknown,
        _ => ValueKind.Other
    };

    // WITH name AS (query), name (columns) AS (query). Returns the position after them.
    private int ReadCommonTables(List<string> tokens)
    {
        if (tokens.Count == 0 || !tokens[0].Equals("WITH", StringComparison.OrdinalIgnoreCase)) return 0;
        int position = 1;
        do
        {
            if (position >= tokens.Count) break;
            string name = SqlText.Name(tokens[position++]);
            var names = position < tokens.Count && tokens[position] == "(" ? ReadGroup(tokens, ref position).Where(token => token != ",").Select(SqlText.Name).ToList() : null;
            if (position + 1 >= tokens.Count || tokens[position++].ToUpperInvariant() != "AS" || tokens[position] != "(") break;
            var query = ReadGroup(tokens, ref position);
            // A query that reads itself has the types of its first part.
            if (query.Where((token, index) => index > 0 && query[index - 1].ToUpperInvariant() is "FROM" or "JOIN" or "," && SqlTokens.IsName(token) && SqlText.Name(token).Equals(name, StringComparison.OrdinalIgnoreCase)).Any()) query = Branch(query, 0);
            commonTables[name] = null;
            var columns = SQLiteExpressionConversion.Describe(query, this);
            if (names != null) columns = columns?.Count == names.Count ? columns.Zip(names, (column, alias) => Rename(column, alias)).ToList() : null;
            commonTables[name] = columns;
        } while (position < tokens.Count && tokens[position++] == ",");
        return Math.Max(0, Math.Min(position, tokens.Count) - 1);
    }

    private static Column Rename(Column column, string name) => new() { Name = name, Type = column.Type, Scale = column.Scale, MaxLength = column.MaxLength, IsCaseSensitive = column.IsCaseSensitive };

    private static List<string> ReadGroup(List<string> tokens, ref int position)
    {
        int depth = 0, start = position;
        for (; position < tokens.Count; position++)
        {
            if (tokens[position] == "(") depth++;
            else if (tokens[position] == ")" && --depth == 0) return tokens.GetRange(start + 1, position++ - start - 1);
        }
        throw new NotSupportedException("Unbalanced function parentheses.");
    }

    private IReadOnlyList<Column>? ColumnsOf(List<string> parts)
    {
        if (parts.Count == 1)
            for (var query = this; query != null; query = query.outer)
                if (query.commonTables.TryGetValue(parts[0], out var columns)) return columns;
        if (TableOf(parts) is { } table) return table.Columns;
        var view = schema.ViewDefinitions.FirstOrDefault(item => Matches(item.SchemaName, item.ViewName, parts));
        return view?.Columns.Count > 0 ? view.Columns : null;
    }

    private TableStruct? TableOf(List<string> parts) => schema.Tables.FirstOrDefault(item => Matches(item.TableSchemaName, item.Name, parts));

    private static bool Matches(string schemaName, string name, List<string> parts)
        => name.Equals(parts[^1], StringComparison.OrdinalIgnoreCase) && (parts.Count == 1 || schemaName.Equals(parts[^2], StringComparison.OrdinalIgnoreCase));

    // Reads the tables of this query, but not those of the subqueries in it.
    private void ReadSources(List<string> tokens, int start)
    {
        bool At(int index, string word) => index < tokens.Count && tokens[index].Equals(word, StringComparison.OrdinalIgnoreCase);
        int depth = 0;
        for (int i = start; i < tokens.Count; i++)
        {
            if (tokens[i] == "(") depth++;
            else if (tokens[i] == ")") depth--;
            if (depth != 0) continue;
            if (At(i, "SELECT") || IsSetOperator(tokens[i])) break;
            bool list = At(i, "FROM");
            if (!list && !At(i, "JOIN") && !At(i, "INTO") && !At(i, "APPLY") && !(i == 0 && At(i, "UPDATE"))) continue;
            for (int position = i + 1; position < tokens.Count;)
            {
                IReadOnlyList<Column> columns;
                TableStruct? table = null;
                string name = "";
                if (tokens[position] == "(") columns = SQLiteExpressionConversion.Describe(ReadGroup(tokens, ref position), this);
                else if (SqlTokens.IsName(tokens[position]))
                {
                    var parts = new List<string> { SqlText.Name(tokens[position++]) };
                    while (At(position, ".") && position + 1 < tokens.Count) { parts.Add(SqlText.Name(tokens[position + 1])); position += 2; }
                    name = parts[^1];
                    bool function = At(position, "(") && !At(i, "INTO");
                    if (function) ReadGroup(tokens, ref position);
                    table = function ? null : TableOf(parts);
                    columns = function ? null : ColumnsOf(parts);
                }
                else { sources[""] = null; break; }
                if (At(position, "AS")) position++;
                if (position < tokens.Count && SqlTokens.IsName(tokens[position])) name = SqlText.Name(tokens[position++]);
                // UPDATE a ... FROM T AS a names the alias first.
                if (At(i, "INTO")) Target = table;
                else if (At(i, "UPDATE")) { if (table != null) { Target = table; sources[name] = columns; } }
                else
                {
                    if (Target == null && At(0, "UPDATE") && SqlText.Name(tokens[1]).Equals(name, StringComparison.OrdinalIgnoreCase)) Target = table;
                    sources[name] = sources.TryGetValue(name, out var known) && known != columns ? null : columns;
                }
                if (!list || !At(position, ",")) break;
                position++;
            }
        }
    }
}

internal static class SqlTokens
{
    // Words that are not names, so that a sign after them does not belong to a calculation.
    private static readonly HashSet<string> Keywords = new((
        "SELECT FROM WHERE AND OR NOT IN IS LIKE BETWEEN EXISTS CASE WHEN THEN ELSE END AS ON JOIN INNER LEFT RIGHT FULL OUTER CROSS APPLY ORDER GROUP BY HAVING " +
        "UNION ALL ANY SOME INTERSECT EXCEPT TOP LIMIT OFFSET FETCH NEXT ROWS ROW ONLY ASC DESC DISTINCT INTO VALUES SET UPDATE DELETE INSERT DEFAULT OVER PARTITION " +
        "RANGE UNBOUNDED PRECEDING FOLLOWING CURRENT WITH ESCAPE COLLATE PIVOT UNPIVOT FOR OPTION OUTPUT NULL PERCENT TIES USING RETURNING").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    internal static bool IsQuotedName(string token) => token.Length > 1 && token[0] is '[' or '"' or '`';
    internal static bool IsName(string token) => IsQuotedName(token) || (char.IsLetter(token[0]) || token[0] is '_' or '#') && !Keywords.Contains(token);
    internal static bool IsNumber(string token) => char.IsAsciiDigit(token[0]);
    internal static bool IsText(string token) => token[0] == '\'';
    internal static bool IsVariable(string token) => token[0] == '@';
}
