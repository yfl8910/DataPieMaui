using System.Text.Json;
using DataPieMaui.Services.Shared;

namespace DataPieMaui.Services;

/// <summary>Export plans, kept beside the saved connections. A plan belongs to one database.</summary>
internal sealed class ExportPlanStore(string path) : LocalStore(path,
    "CREATE TABLE IF NOT EXISTS ExportPlan(Id INTEGER PRIMARY KEY AUTOINCREMENT, DatabaseKey TEXT NOT NULL, Name TEXT NOT NULL COLLATE NOCASE, Content TEXT NOT NULL, UNIQUE(DatabaseKey, Name))")
{
    public IReadOnlyList<SavedExportPlan> Load(string database) => Use("SELECT Id, Name, Content FROM ExportPlan WHERE DatabaseKey=@database ORDER BY Name", command =>
    {
        using var reader = command.ExecuteReader();
        var plans = new List<SavedExportPlan>();
        while (reader.Read())
        {
            try
            {
                if (JsonSerializer.Deserialize<ExportPlan>(reader.GetString(2)) is { Items: not null, Output: not null } plan)
                    plans.Add(new(Convert.ToInt32(reader[0]), reader.GetString(1), plan));
            }
            // One damaged plan must not hide the others.
            catch (JsonException) { }
        }
        return plans;
    }, ("@database", database));

    /// <summary>Replaces a plan with the same name.</summary>
    public int Save(string database, string name, ExportPlan plan) => Use(
        "INSERT INTO ExportPlan(DatabaseKey, Name, Content) VALUES(@database, @name, @content) ON CONFLICT(DatabaseKey, Name) DO UPDATE SET Name=excluded.Name, Content=excluded.Content; SELECT Id FROM ExportPlan WHERE DatabaseKey=@database AND Name=@name",
        command => Convert.ToInt32(command.ExecuteScalar()), ("@database", database), ("@name", name), ("@content", JsonSerializer.Serialize(plan)));

    public void Delete(int id) => Use("DELETE FROM ExportPlan WHERE Id=@id", command => command.ExecuteNonQuery(), ("@id", id));
}
