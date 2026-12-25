using System.Data.SQLite;

namespace DataPieMaui.Services;

/// <summary>Part of the file that keeps the saved connections and everything belonging to them. Each part creates its own tables.</summary>
internal abstract class LocalStore(string path, string tables)
{
    /// <summary>For parts that keep SQL: deleted SQL must not stay readable in the file.</summary>
    protected const string SecureDelete = "PRAGMA secure_delete=ON; ";
    private readonly string connectionString = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();

    /// <summary>Brings tables of earlier versions up to date.</summary>
    protected virtual void Upgrade(SQLiteConnection connection) { }

    protected T Use<T>(Func<SQLiteConnection, T> action)
    {
        using var connection = new SQLiteConnection(connectionString);
        connection.Open();
        using (var create = new SQLiteCommand(tables, connection)) create.ExecuteNonQuery();
        Upgrade(connection);
        return action(connection);
    }

    protected T Use<T>(string sql, Func<SQLiteCommand, T> action, params (string Name, object Value)[] parameters) => Use(connection =>
    {
        using var command = Command(connection, sql, parameters);
        return action(command);
    });

    /// <summary>Runs statements and returns the first value, if any.</summary>
    protected static object? Run(SQLiteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        return command.ExecuteScalar();
    }

    protected static SQLiteCommand Command(SQLiteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = new SQLiteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
