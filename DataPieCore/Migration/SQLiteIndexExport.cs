#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DataPieCore;

/// <summary>Writes the CREATE INDEX statements for the indexes and unique constraints of a SQLite table.</summary>
internal static class SQLiteIndexExport
{
    internal sealed record Column(string Name, string Type, bool Nullable)
    {
        public bool IsLong => Type.EndsWith("(MAX)", StringComparison.Ordinal);
        public SqlKind Kind => Type switch
        {
            "BIGINT" => SqlKind.Integer, "FLOAT" => SqlKind.Real, "REAL" => SqlKind.Real, "BIT" => SqlKind.Bit,
            "DATETIME2" or "DATETIME" or "SMALLDATETIME" or "DATE" => SqlKind.Date, "UNIQUEIDENTIFIER" or "SQL_VARIANT" => SqlKind.Binary,
            _ => Type.Split('(')[0] is "NVARCHAR" or "NCHAR" or "VARCHAR" or "CHAR" ? SqlKind.Text : Type.StartsWith("VARBINARY", StringComparison.Ordinal) ? SqlKind.Binary : SqlKind.Number
        };
    }
    internal sealed record Key(string? Name, bool Descending);

    /// <summary>
    /// Returns the statement, or null and the reason in the issues. <paramref name="constraint"/> is true for a UNIQUE constraint, which has no name of its own.
    /// <paramref name="isKey"/> tells whether a foreign key can reference the columns.
    /// </summary>
    internal static string? Create(string table, string name, bool constraint, bool unique, IReadOnlyList<Key> keys, string? definition,
        IReadOnlyList<Column> columns, List<MigrationIssue> issues, out bool isKey)
    {
        isKey = false;
        string shown = constraint ? $"{table} ({string.Join(", ", keys.Select(key => key.Name))})" : name;
        string? Skip(string reason) { issues.Add(new(MigrationKind.Index, shown, MigrationOutcome.Skipped, reason)); return null; }
        if (keys.Any(key => key.Name == null)) return Skip("SQL Server needs a computed column for an index on an expression.");
        var used = keys.DistinctBy(key => key.Name, StringComparer.OrdinalIgnoreCase)
            .Select(key => (key.Descending, Column: columns.First(column => column.Name.Equals(key.Name, StringComparison.OrdinalIgnoreCase)))).ToArray();
        if (used.Any(key => key.Column.IsLong)) return Skip("SQL Server cannot index long texts or binary values.");
        if (used.Length > 32) return Skip("SQL Server allows up to 32 columns in an index.");

        var conditions = new List<string>();
        var tokens = definition == null ? [] : SQLiteViewExport.Tokenize(definition);
        int where = SQLiteViewExport.FindTopLevel(tokens, 0, tokens.Count, "WHERE");
        if (where >= 0)
        {
            var filter = ConvertFilter(tokens[(where + 1)..], columns);
            if (filter != null) conditions.AddRange(filter);
            else
            {
                // Without its condition, a unique index would refuse rows that SQLite allows.
                issues.Add(new(MigrationKind.Index, shown, MigrationOutcome.Different, $"condition {string.Join(" ", tokens.Skip(where + 1))} is not supported; created without it{(unique ? " as a non-unique index" : "")}."));
                unique = false;
            }
        }
        isKey = unique && conditions.Count == 0 && !used.Any(key => key.Column.Nullable);
        // SQLite allows many rows with NULL in a unique index, SQL Server only one.
        if (unique) conditions.AddRange(used.Where(key => key.Column.Nullable).Select(key => Quote(key.Column.Name) + " IS NOT NULL").Except(conditions).ToArray());

        if (constraint) name = "UQ_" + table + "_" + string.Join("_", used.Select(key => key.Column.Name));
        if (name.Length > 128) name = name[..128];
        return $"CREATE {(unique ? "UNIQUE " : "")}INDEX {Quote(name)} ON [dbo].{Quote(table)} (" +
            string.Join(", ", used.Select(key => Quote(key.Column.Name) + (key.Descending ? " DESC" : ""))) + ")" +
            (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions)) + ";";
    }

    // SQL Server only accepts comparisons of a column with fixed values, joined by AND. Returns null for others.
    private static List<string>? ConvertFilter(List<string> tokens, IReadOnlyList<Column> columns)
    {
        var result = new List<string>();
        int at = 0;
        bool Accept(string word) { if (at >= tokens.Count || !tokens[at].Equals(word, StringComparison.OrdinalIgnoreCase)) return false; at++; return true; }
        while (true)
        {
            if (at >= tokens.Count || !SQLiteViewExport.IsName(tokens[at])) return null;
            var column = columns.FirstOrDefault(item => item.Name.Equals(SQLiteViewExport.Name(tokens[at]), StringComparison.OrdinalIgnoreCase));
            if (column == null) return null;
            at++;
            string condition = Quote(column.Name);
            string? Fixed()
            {
                bool negative = Accept("-");
                if (at >= tokens.Count) return null;
                string token = tokens[at++];
                if (token[0] == '\'') return column.Kind == SqlKind.Text && !negative && !column.IsLong ? SQLiteViewExport.TextLiteral(SQLiteViewExport.Name(token)) : null;
                // Another number type would make SQL Server convert the column, which a filter cannot do.
                bool fits = column.Kind switch
                {
                    SqlKind.Integer => long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out long number) && number <= int.MaxValue,
                    SqlKind.Bit => token is "0" or "1" && !negative,
                    SqlKind.Number or SqlKind.Real => token.All(c => char.IsAsciiDigit(c) || c == '.') && token.Any(char.IsAsciiDigit) && token.Length <= 15,
                    _ => false
                };
                return fits ? (negative ? "-" : "") + token : null;
            }
            if (Accept("NOTNULL")) condition += " IS NOT NULL";
            else if (Accept("ISNULL")) condition += " IS NULL";
            else if (Accept("IS")) { condition += Accept("NOT") ? " IS NOT NULL" : " IS NULL"; if (!Accept("NULL")) return null; }
            else if (Accept("IN"))
            {
                if (!Accept("(")) return null;
                var values = new List<string>();
                do { if (Fixed() is not { } value) return null; values.Add(value); } while (Accept(","));
                if (!Accept(")")) return null;
                condition += " IN (" + string.Join(", ", values) + ")";
            }
            else
            {
                string sign = at < tokens.Count ? tokens[at++] : "";
                if (sign is not ("=" or "==" or "<>" or "!=" or "<" or ">" or "<=" or ">=") || Fixed() is not { } value) return null;
                condition += " " + (sign == "==" ? "=" : sign) + " " + value;
            }
            result.Add(condition);
            if (at == tokens.Count) return result;
            if (!Accept("AND")) return null;
        }
    }

    private static string Quote(string name) => SqlQueryBuilder.SqlServerName(name);
}
