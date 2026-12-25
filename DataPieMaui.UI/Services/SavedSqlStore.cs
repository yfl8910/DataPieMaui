using System.Data.SQLite;
using System.Text.Json;

namespace DataPieMaui.Services;

/// <summary>A named statement and the values used last. A shared one is offered for every database of its type.</summary>
public sealed record SavedSql(int Id, string Name, string Sql, bool Shared, IReadOnlyDictionary<string, string> Values);

/// <summary>Named statements, kept as plain text beside the saved connections.</summary>
internal sealed class SavedSqlStore(string path) : LocalStore(path, SecureDelete +
    "CREATE TABLE IF NOT EXISTS SavedSql(Id INTEGER PRIMARY KEY AUTOINCREMENT, DatabaseKey TEXT NOT NULL, Name TEXT NOT NULL COLLATE NOCASE, Sql TEXT NOT NULL, ParameterValues TEXT NOT NULL DEFAULT '{}', UNIQUE(DatabaseKey, Name))")
{
    public const int NameLength = 80;

    // A shared statement is stored under the database type alone.
    private static string SharedKey(string database) => database[..database.IndexOf('|')].ToUpperInvariant();

    public IReadOnlyList<SavedSql> Load(string database) => Use(connection => Load(connection, database));

    private static IReadOnlyList<SavedSql> Load(SQLiteConnection connection, string database)
    {
        using var command = Command(connection, "SELECT Id, Name, Sql, DatabaseKey, ParameterValues FROM SavedSql WHERE DatabaseKey IN (@database, @shared)", ("@database", database), ("@shared", SharedKey(database)));
        using var reader = command.ExecuteReader();
        var items = new List<SavedSql>();
        while (reader.Read())
        {
            Dictionary<string, string>? values = null;
            // Without the last values the statement can still be used.
            try { values = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4)); } catch (JsonException) { }
            items.Add(new(Convert.ToInt32(reader[0]), reader.GetString(1), reader.GetString(2), reader.GetString(3) != database, values ?? []));
        }
        return items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary>Adds statements from a file, all or none. Returns how many were added and replaced, and one of them to select.</summary>
    public (int Added, int Replaced, int? Select) Import(string database, IReadOnlyList<SavedSqlFileItem> items, SavedSqlConflict conflict) => Use(connection =>
    {
        using var transaction = connection.BeginTransaction();
        int added = 0, replaced = 0; int? select = null;
        var existing = Load(connection, database);
        // New names must not take one that the file still brings.
        var used = existing.Select(item => item.Name).Concat(items.Select(item => item.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            string name = item.Name;
            if (Find(existing, name) is { } current)
            {
                if (current.Sql == item.Sql || conflict == SavedSqlConflict.Skip) continue;
                if (conflict == SavedSqlConflict.Replace)
                {
                    // It stays offered where it was, and keeps its values unless the file has some.
                    Run(connection, "UPDATE SavedSql SET Sql=@sql, ParameterValues=COALESCE(@values, ParameterValues) WHERE Id=@id", ("@sql", item.Sql), ("@values", Values(item) ?? (object)DBNull.Value), ("@id", current.Id));
                    select ??= current.Id; replaced++;
                    continue;
                }
                name = FreeName(name, used);
            }
            int id = Convert.ToInt32(Run(connection, "INSERT INTO SavedSql(DatabaseKey, Name, Sql, ParameterValues) VALUES(@key, @name, @sql, @values); SELECT last_insert_rowid()",
                ("@key", item.Shared ? SharedKey(database) : database), ("@name", name), ("@sql", item.Sql), ("@values", Values(item) ?? "{}")));
            select ??= id; added++;
        }
        transaction.Commit();
        return (added, replaced, select);
    });

    /// <summary>The saved statement with this name. One for this database comes before a shared one.</summary>
    internal static SavedSql? Find(IEnumerable<SavedSql> items, string name)
        => items.Where(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).MinBy(item => item.Shared);

    private static string? Values(SavedSqlFileItem item) => item.Values is { Count: > 0 } values ? JsonSerializer.Serialize(values) : null;

    private static string FreeName(string name, HashSet<string> used)
    {
        for (int number = 2; ; number++)
        {
            string suffix = $" ({number})", next = name[..Math.Min(name.Length, NameLength - suffix.Length)] + suffix;
            if (used.Add(next)) return next;
        }
    }

    /// <summary>Adds a statement, or changes the one with this id. Returns null when the name is already used.</summary>
    public int? Save(string database, int? id, string name, string sql, bool shared)
    {
        string key = shared ? SharedKey(database) : database;
        try
        {
            return Use("SELECT COUNT(*) FROM SavedSql WHERE DatabaseKey IN (@database, @shared) AND Name=@name AND Id<>@id", command =>
            {
                if (Convert.ToInt32(command.ExecuteScalar()) > 0) return (int?)null;
                command.CommandText = "UPDATE SavedSql SET DatabaseKey=@key, Name=@name, Sql=@sql WHERE Id=@id";
                command.Parameters.AddWithValue("@key", key);
                command.Parameters.AddWithValue("@sql", sql);
                if (id is { } existing && command.ExecuteNonQuery() > 0) return existing;
                command.CommandText = "INSERT INTO SavedSql(DatabaseKey, Name, Sql) VALUES(@key, @name, @sql); SELECT last_insert_rowid()";
                return Convert.ToInt32(command.ExecuteScalar());
            }, ("@database", database), ("@shared", SharedKey(database)), ("@name", name), ("@id", id ?? 0));
        }
        catch (SQLiteException ex) when (ex.ResultCode == SQLiteErrorCode.Constraint) { return null; }
    }

    public void SaveValues(int id, IReadOnlyDictionary<string, string> values) => Use("UPDATE SavedSql SET ParameterValues=@values WHERE Id=@id",
        command => command.ExecuteNonQuery(), ("@id", id), ("@values", JsonSerializer.Serialize(values)));

    public void Delete(int id) => Use("DELETE FROM SavedSql WHERE Id=@id", command => command.ExecuteNonQuery(), ("@id", id));
}
