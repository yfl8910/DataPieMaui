using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.SQLite;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using DBUtil;

namespace DataPieCore;

/// <summary>Creates the indexes and unique constraints of SQL Server tables in the converted SQLite database.</summary>
internal static class SQLiteIndexMigration
{
    /// <summary>Creates the indexes after the rows were copied. Adds those that differ or are missing to the issues; returns the number created.</summary>
    internal static int Create(DbConnection connection, DbSchema schema, List<MigrationIssue> issues,
        Action<string> progress = null, CancellationToken cancellation = default)
    {
        var usedNames = ReadNames(connection);
        int created = 0;
        using var transaction = connection.BeginTransaction();
        foreach (var table in schema.Tables)
            foreach (var index in table.Indexes)
            {
                cancellation.ThrowIfCancellationRequested();
                string source = $"{table.TableSchemaName}.{table.Name}.{index.Name}";
                if (index.Type is not ("CLUSTERED" or "NONCLUSTERED" or "NONCLUSTERED HASH"))
                {
                    issues.Add(new(MigrationKind.Index, source, MigrationOutcome.Skipped, $"{index.Type} indexes are not supported by SQLite."));
                    continue;
                }
                progress?.Invoke(source);
                string filter = ConvertFilter(index.Filter);
                // Without its condition, a unique index would refuse rows that SQL Server allows.
                bool filterLost = filter == null && !string.IsNullOrEmpty(index.Filter);
                bool unique = index.IsUnique && !filterLost;
                string name = UniqueName(index.Name, table.Name, usedNames);
                void Run(bool asUnique)
                {
                    using var command = SQLiteConnections.Command($"CREATE {(asUnique ? "UNIQUE " : "")}INDEX {Quote(name)} ON {Quote(table.Name)} (" +
                        string.Join(", ", index.Columns.Select(column => Quote(column.Name) + (column.Descending ? " DESC" : ""))) + ")" +
                        (filter == null ? "" : " WHERE " + filter), connection);
                    command.Transaction = transaction;
                    DbCommandCancellation.ExecuteNonQuery(command, cancellation);
                }
                try
                {
                    try { Run(unique); }
                    catch (DbException ex) when (unique && ErrorCode(ex) == SQLiteErrorCode.Constraint)
                    {
                        // Decimals keep about 15 digits in SQLite, so different values can become equal.
                        Run(false);
                        issues.Add(new(MigrationKind.Index, source, MigrationOutcome.Different, "values are no longer unique after conversion; created as a non-unique index."));
                    }
                }
                catch (DbException ex) when (ErrorCode(ex) == SQLiteErrorCode.Error)
                {
                    usedNames.Remove(name);
                    issues.Add(new(MigrationKind.Index, source, MigrationOutcome.Skipped, ex.Message));
                    continue;
                }
                created++;
                if (filterLost)
                    issues.Add(new(MigrationKind.Index, source, MigrationOutcome.Different, $"condition {index.Filter} is not supported; created without it{(index.IsUnique ? " as a non-unique index" : "")}."));
            }
        cancellation.ThrowIfCancellationRequested();
        transaction.Commit();
        return created;
    }

    /// <summary>Whether one of the indexes will make these columns unique, as a foreign key that references them requires.</summary>
    internal static bool HasUniqueKey(TableStruct table, IEnumerable<string> columns)
        => table.Indexes.Any(index => index.IsUnique && string.IsNullOrEmpty(index.Filter) &&
            index.Columns.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(columns));

    // Only conditions that mean the same in both databases: text and dates are compared or stored differently in SQLite.
    private static string ConvertFilter(string filter)
    {
        if (string.IsNullOrEmpty(filter)) return null;
        var tokens = SQLiteViewMigration.Tokenize(filter);
        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];
            if (token.StartsWith('[')) tokens[i] = Quote(SqlText.Name(token));
            else if (!Regex.IsMatch(token, @"^(\d+(\.\d+)?|IS|NOT|NULL|AND|OR|IN|=|<>|!=|<|>|<=|>=|-|\(|\)|,)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return null;
        }
        return string.Join(" ", tokens);
    }

    // SQL Server index names belong to their table. In SQLite they share one list with tables and views.
    private static string UniqueName(string name, string table, HashSet<string> usedNames)
    {
        if (!name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) && usedNames.Add(name)) return name;
        string candidate = table + "_" + name;
        for (int number = 2; !usedNames.Add(candidate); number++) candidate = table + "_" + name + "_" + number;
        return candidate;
    }

    private static HashSet<string> ReadNames(DbConnection connection)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var command = SQLiteConnections.Command("SELECT name FROM sqlite_master", connection);
        using var reader = command.ExecuteReader();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static SQLiteErrorCode ErrorCode(DbException ex) => ex switch
    {
        SQLiteException plain => (SQLiteErrorCode)((int)plain.ResultCode & 0xFF),
        Microsoft.Data.Sqlite.SqliteException encrypted => (SQLiteErrorCode)encrypted.SqliteErrorCode,
        _ => SQLiteErrorCode.Unknown
    };

    private static string Quote(string name) => SqlQueryBuilder.QuoteIdentifier(name, DatabaseTypes.SQLite);
}
