using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using DataPieCore;
using static DataPieCore.SqlQueryBuilder;

namespace DBUtil;

/// <summary>
/// Checks references that SQLite does not check by itself. Turning its own check on would also delete the
/// referencing rows of ON DELETE CASCADE, and would require parents to come before children in a file.
/// </summary>
internal static class SQLiteForeignKeys
{
    private sealed record Key(string Child, string Parent, string[] ChildColumns, string[] ParentColumns)
    {
        // The parent column comes first, because its type and collation decide the comparison.
        public string Exists => $"EXISTS (SELECT 1 FROM {SQLiteName(Parent)} AS parent WHERE "
            + string.Join(" AND ", ParentColumns.Zip(ChildColumns, (parent, child) => $"parent.{SQLiteName(parent)} = child.{SQLiteName(child)}")) + ")";
        public string HasValue => string.Join(" AND ", ChildColumns.Select(column => $"child.{SQLiteName(column)} IS NOT NULL"));
    }

    /// <summary>Encrypted files start with the check of SQLite turned on. Must run before the transaction begins.</summary>
    public static void TurnOff(DbConnection connection)
    {
        using var command = SQLiteConnections.Command("PRAGMA foreign_keys=OFF", connection);
        command.ExecuteNonQuery();
    }

    /// <summary>Refuses to clear a table while rows of other tables reference it.</summary>
    public static void RefuseClearing(DbConnection connection, DbTransaction transaction, string table)
    {
        var tables = Read(connection, transaction, "SELECT name FROM sqlite_schema WHERE type='table'", reader => reader.GetString(0));
        foreach (string child in tables.Where(name => !name.Equals(table, StringComparison.OrdinalIgnoreCase)))
            foreach (var key in Keys(connection, transaction, child, table))
                if (Read(connection, transaction, $"SELECT 1 FROM {SQLiteName(child)} AS child WHERE {key.HasValue} AND {key.Exists} LIMIT 1", _ => true).Count > 0)
                    throw new RefusedOperationException($"{table} cannot be cleared because rows of {child} still reference it. Clear {child} first.",
                        $"无法清空 {table}：表 {child} 中还有记录引用它。请先清空 {child}。");
    }

    /// <summary>Refuses an import whose rows reference missing rows. Rows that were there before are not checked.</summary>
    internal sealed class ImportCheck
    {
        private readonly DbConnection connection;
        private readonly DbTransaction transaction;
        private readonly string table;
        private readonly List<Key> keys;
        // Null for a table without row numbers. All of its rows are counted before and after the import.
        private readonly string rowId;
        private readonly long[] before;
        private long first;

        public ImportCheck(DbConnection connection, DbTransaction transaction, string table, IReadOnlyCollection<string> columns)
        {
            this.connection = connection; this.transaction = transaction; this.table = table;
            keys = Keys(connection, transaction, table, null);
            if (keys.Count == 0) return;
            bool withoutRowId = Read(connection, transaction, $"SELECT wr FROM pragma_table_list WHERE schema='main' AND name={Text(table)} COLLATE NOCASE", reader => Convert.ToInt32(reader[0]) != 0).Contains(true);
            rowId = withoutRowId ? null : new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(name => !columns.Contains(name, StringComparer.OrdinalIgnoreCase));
            if (rowId == null) before = keys.Select(Missing).ToArray();
        }

        /// <summary>Called after the first row. New rows are numbered from there.</summary>
        public void FirstRowInserted()
        {
            if (keys.Count > 0) first = Read(connection, transaction, "SELECT last_insert_rowid()", reader => Convert.ToInt64(reader[0]))[0];
        }

        public void Finish()
        {
            for (int i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                long missing = Missing(key) - (before?[i] ?? 0);
                if (missing <= 0) continue;
                string names = string.Join(", ", key.ChildColumns), english = "", chinese = "";
                if (rowId != null)
                {
                    string value = string.Join(", ", Read(connection, transaction, $"SELECT {string.Join(", ", key.ChildColumns.Select(column => $"CAST(child.{SQLiteName(column)} AS TEXT)"))} {From(key)} LIMIT 1",
                        reader => Enumerable.Range(0, reader.FieldCount).Select(column => Convert.ToString(reader[column])).ToArray())[0]);
                    english = $", for example \"{value}\""; chinese = $"，例如“{value}”";
                }
                throw new RefusedOperationException($"Import into {table} failed and nothing was written. Values of {names} that do not exist in {key.Parent}: {missing:N0}{english}. Import {key.Parent} first or correct the file.",
                    $"导入 {table} 失败，没有写入数据。有 {missing:N0} 行的 {names} 在表 {key.Parent} 中找不到{chinese}。请先导入 {key.Parent}，或修改文件。");
            }
        }

        private long Missing(Key key) => Read(connection, transaction, "SELECT COUNT(*) " + From(key), reader => Convert.ToInt64(reader[0]))[0];
        private string From(Key key) => $"FROM {SQLiteName(table)} AS child WHERE {(rowId == null ? "" : $"child.{rowId} >= {first} AND ")}{key.HasValue} AND NOT {key.Exists}";
    }

    /// <summary>The foreign keys of a table, or only those to one parent. Keys to missing tables or columns cannot be checked.</summary>
    private static List<Key> Keys(DbConnection connection, DbTransaction transaction, string child, string parent)
    {
        var parts = Read(connection, transaction, $"SELECT id, \"table\", \"from\", \"to\" FROM pragma_foreign_key_list({Text(child)}) ORDER BY id, seq",
            reader => (Id: Convert.ToInt32(reader[0]), Parent: reader.GetString(1), From: reader.GetString(2), To: reader.IsDBNull(3) ? null : reader.GetString(3)));
        var keys = new List<Key>();
        foreach (var group in parts.GroupBy(part => part.Id))
        {
            string target = group.First().Parent;
            if (parent != null && !target.Equals(parent, StringComparison.OrdinalIgnoreCase)) continue;
            var columns = Read(connection, transaction, $"SELECT name, pk FROM pragma_table_info({Text(target)})", reader => (Name: reader.GetString(0), Key: Convert.ToInt32(reader[1])));
            // Without column names, the key references the primary key.
            var to = group.All(part => part.To != null) ? group.Select(part => part.To).ToArray()
                : columns.Where(column => column.Key > 0).OrderBy(column => column.Key).Select(column => column.Name).ToArray();
            var from = group.Select(part => part.From).ToArray();
            if (to.Length == from.Length && to.All(name => columns.Any(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))) keys.Add(new(child, target, from, to));
        }
        return keys;
    }

    private static string Text(string value) => "'" + value.Replace("'", "''") + "'";

    private static List<T> Read<T>(DbConnection connection, DbTransaction transaction, string sql, Func<DbDataReader, T> row)
    {
        using var command = SQLiteConnections.Command(sql, connection);
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(row(reader));
        return rows;
    }
}
