using System.Data.SQLite;
using System.Text.Json;

namespace DataPieMaui.Services;

/// <summary>A named statement and the values used last. A shared one is offered for every database of its type.</summary>
public sealed record SavedSql(int Id, string Name, string Sql, bool Shared, IReadOnlyDictionary<string, string> Values);

/// <summary>Named statements, kept as plain text beside the saved connections.</summary>
internal sealed class SavedSqlStore(string path)
{
    private readonly string connectionString = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();

    // A shared statement is stored under the database type alone.
    private static string SharedKey(string database) => database[..database.IndexOf('|')].ToUpperInvariant();

    private T Use<T>(string sql, Func<SQLiteCommand, T> action, params (string Name, object Value)[] parameters)
    {
        using var connection = new SQLiteConnection(connectionString);
        connection.Open();
        // Deleted SQL must not stay readable in the file.
        using (var create = new SQLiteCommand("PRAGMA secure_delete=ON; CREATE TABLE IF NOT EXISTS SavedSql(Id INTEGER PRIMARY KEY AUTOINCREMENT, DatabaseKey TEXT NOT NULL, Name TEXT NOT NULL COLLATE NOCASE, Sql TEXT NOT NULL, ParameterValues TEXT NOT NULL DEFAULT '{}', UNIQUE(DatabaseKey, Name))", connection))
            create.ExecuteNonQuery();
        using var command = new SQLiteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return action(command);
    }

    public IReadOnlyList<SavedSql> Load(string database) => Use("SELECT Id, Name, Sql, DatabaseKey, ParameterValues FROM SavedSql WHERE DatabaseKey IN (@database, @shared)", command =>
    {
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
    }, ("@database", database), ("@shared", SharedKey(database)));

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
