using System;
using System.Collections.Generic;
using System.Linq;
using DBUtil;

namespace DataPieCore;

/// <summary>What kind of value an SQL Server expression has.</summary>
/// <remarks>DateTime and Date are both stored as text with the time, for example 2026-01-02 00:00:00.</remarks>
internal enum ValueKind { Unknown, Null, Bit, Integer, Decimal, Money, Text, DateTime, Date, Other }

/// <summary>Finds the kind of the columns that a statement uses, from the tables that it names.</summary>
internal sealed class SQLiteExpressionTypes
{
    private readonly Dictionary<string, ValueKind> variables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TableStruct> sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> dateColumns = new(StringComparer.OrdinalIgnoreCase);
    // Views, subqueries and names that stand for different tables: their columns are not known.
    private bool unknownSource;

    internal SQLiteExpressionTypes(List<string> statement, DbSchema schema, IEnumerable<(string Name, ValueKind Kind)> variables)
    {
        foreach (var (name, kind) in variables ?? []) this.variables[name] = kind;
        if (schema == null) return;
        foreach (var column in schema.Tables.SelectMany(table => table.Columns))
            if (KindOf(column.Type) is ValueKind.DateTime or ValueKind.Date) dateColumns.Add(column.Name);
        ReadSources(statement, schema);
    }

    /// <summary>The table that an UPDATE or INSERT changes, or null.</summary>
    internal TableStruct Target { get; private set; }

    internal Column TargetColumn(string token) => Target == null ? null : Find(Target, SqlText.Name(token));

    internal ValueKind Variable(string name) => variables.GetValueOrDefault(name);

    /// <summary>Finds a column by its name, which can start with the name or alias of its table.</summary>
    internal Column Column(IReadOnlyList<string> parts)
    {
        string name = parts[^1];
        if (parts.Count > 1)
            return sources.TryGetValue(parts[^2], out var table) && table != null ? Find(table, name) : null;
        if (unknownSource) return null;
        var found = sources.Values.Where(table => table != null).Distinct().Select(table => Find(table, name)).Where(column => column != null).ToList();
        return found.Count > 0 && found.All(column => KindOf(column.Type) == KindOf(found[0].Type) && column.Scale == found[0].Scale) ? found[0] : null;
    }

    /// <summary>Whether a column of this name, whose table is not known, could be a date.</summary>
    internal bool MayBeDate(string name) => dateColumns.Contains(name);

    private static Column Find(TableStruct table, string name)
        => table.Columns.FirstOrDefault(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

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

    private void ReadSources(List<string> tokens, DbSchema schema)
    {
        bool At(int index, string word) => index < tokens.Count && tokens[index].Equals(word, StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < tokens.Count; i++)
        {
            bool list = At(i, "FROM");
            if (!list && !At(i, "JOIN") && !At(i, "INTO") && !At(i, "APPLY") && !(i == 0 && At(i, "UPDATE"))) continue;
            for (int position = i + 1; position < tokens.Count;)
            {
                if (!SqlTokens.IsName(tokens[position])) { unknownSource = true; break; }
                var parts = new List<string> { SqlText.Name(tokens[position++]) };
                while (At(position, ".") && position + 1 < tokens.Count) { parts.Add(SqlText.Name(tokens[position + 1])); position += 2; }
                var table = At(position, "(") && list ? null : schema.Tables.FirstOrDefault(item => item.Name.Equals(parts[^1], StringComparison.OrdinalIgnoreCase) &&
                    (parts.Count == 1 || item.TableSchemaName.Equals(parts[^2], StringComparison.OrdinalIgnoreCase)));
                string alias = null;
                if (At(position, "AS")) position++;
                if (position < tokens.Count && SqlTokens.IsName(tokens[position])) alias = SqlText.Name(tokens[position++]);
                // UPDATE a ... FROM T AS a names the alias first.
                if (At(i, "INTO")) Target = table;
                else if (table != null || !At(i, "UPDATE")) Add(alias ?? parts[^1], table);
                if (!list || !At(position, ",")) break;
                position++;
            }
        }
        if (At(0, "UPDATE") && tokens.Count > 1 && SqlTokens.IsName(tokens[1])) Target = sources.GetValueOrDefault(UpdatedName(tokens));
    }

    // The alias if there is one, or else the name without its schema.
    private static string UpdatedName(List<string> tokens)
    {
        int set = tokens.FindIndex(token => token.Equals("SET", StringComparison.OrdinalIgnoreCase));
        return SqlText.Name(tokens[Math.Max(1, set - 1)]);
    }

    private void Add(string name, TableStruct table)
    {
        if (sources.TryGetValue(name, out var known) && known != table) table = null;
        sources[name] = table;
        if (table == null) unknownSource = true;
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
