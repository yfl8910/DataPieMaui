using System.Text.Json;

namespace DataPieMaui.Services;

public sealed record SavedPlan<T>(int Id, string Name, T Plan);

/// <summary>Plans with a name, kept beside the saved connections. A plan belongs to one database.</summary>
internal abstract class PlanStore<T>(string path, string table) : LocalStore(path,
    $"CREATE TABLE IF NOT EXISTS {table}(Id INTEGER PRIMARY KEY AUTOINCREMENT, DatabaseKey TEXT NOT NULL, Name TEXT NOT NULL COLLATE NOCASE, Content TEXT NOT NULL, UNIQUE(DatabaseKey, Name))")
{
    /// <summary>Whether the content that was read is usable.</summary>
    protected abstract bool Complete(T plan);

    public IReadOnlyList<SavedPlan<T>> Load(string database) => Use($"SELECT Id, Name, Content FROM {table} WHERE DatabaseKey=@database ORDER BY Name", command =>
    {
        using var reader = command.ExecuteReader();
        var plans = new List<SavedPlan<T>>();
        while (reader.Read())
        {
            try
            {
                if (JsonSerializer.Deserialize<T>(reader.GetString(2)) is { } plan && Complete(plan))
                    plans.Add(new(Convert.ToInt32(reader[0]), reader.GetString(1), plan));
            }
            // One damaged plan must not hide the others.
            catch (JsonException) { }
        }
        return plans;
    }, ("@database", database));

    /// <summary>Replaces a plan with the same name.</summary>
    public int Save(string database, string name, T plan) => Use(
        $"INSERT INTO {table}(DatabaseKey, Name, Content) VALUES(@database, @name, @content) ON CONFLICT(DatabaseKey, Name) DO UPDATE SET Name=excluded.Name, Content=excluded.Content; SELECT Id FROM {table} WHERE DatabaseKey=@database AND Name=@name",
        command => Convert.ToInt32(command.ExecuteScalar()), ("@database", database), ("@name", name), ("@content", JsonSerializer.Serialize(plan)));

    public void Delete(int id) => Use($"DELETE FROM {table} WHERE Id=@id", command => command.ExecuteNonQuery(), ("@id", id));
}