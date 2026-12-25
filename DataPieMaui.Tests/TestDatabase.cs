using System.Data.SQLite;

/// <summary>Steps for checks that work directly on a SQLite file.</summary>
internal static class TestDatabase
{
    public static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    public static string Connection(string path) => new SQLiteConnectionStringBuilder { DataSource = path, FailIfMissing = true }.ToString();
    public static void Sql(string path, string sql)
    {
        using var connection = new SQLiteConnection(Connection(path)); connection.Open();
        using var command = new SQLiteCommand(sql, connection); command.ExecuteNonQuery();
    }
    public static long Count(string path, string table)
    {
        using var connection = new SQLiteConnection(Connection(path)); connection.Open();
        using var command = new SQLiteCommand($"SELECT COUNT(*) FROM [{table}]", connection); return (long)command.ExecuteScalar();
    }
}
