using System;
using System.Collections.Generic;
using System.Data.SQLite;

namespace DataPieMaui.Services
{
    internal sealed class ConnectionStore
    {
        private readonly string connectionString;
        public ConnectionStore(string path = "data.db")
            => connectionString = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();

        private SQLiteConnection Open()
        {
            var connection = new SQLiteConnection(connectionString);
            try
            {
                connection.Open();
                using var command = new SQLiteCommand("CREATE TABLE IF NOT EXISTS Dbinfo(Id INTEGER PRIMARY KEY AUTOINCREMENT, Dbname varchar(50) NOT NULL, ConnectionStrings varchar(255) NOT NULL, Dbtype varchar(20) NOT NULL)", connection);
                command.ExecuteNonQuery();
                // Files from earlier versions have no usage time.
                command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Dbinfo') WHERE name='LastUsedAt'";
                if (Convert.ToInt32(command.ExecuteScalar()) == 0)
                {
                    command.CommandText = "ALTER TABLE Dbinfo ADD COLUMN LastUsedAt TEXT";
                    // Another window may have added it meanwhile.
                    try { command.ExecuteNonQuery(); } catch (SQLiteException ex) when (ex.Message.Contains("duplicate column")) { }
                }
                return connection;
            }
            catch { connection.Dispose(); throw; }
        }

        /// <summary>Returns the most recently used connections first, then the others in the order they were added.</summary>
        public List<Dbinfo> Load()
        {
            using var connection = Open();
            using var command = new SQLiteCommand("SELECT Id, Dbname, ConnectionStrings, UPPER(Dbtype), LastUsedAt FROM Dbinfo WHERE UPPER(Dbtype) IN ('SQLSERVER', 'SQLITE') ORDER BY LastUsedAt IS NULL, LastUsedAt DESC, Id", connection);
            using var reader = command.ExecuteReader();
            var records = new List<Dbinfo>();
            while (reader.Read())
                records.Add(new Dbinfo { Id = Convert.ToInt32(reader[0]), Dbname = reader.GetString(1), ConnectionStrings = reader.GetString(2), Dbtype = reader.GetString(3),
                    LastUsed = DateTime.TryParse(reader[4] as string, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var used) ? used.ToLocalTime() : null });
            return records;
        }

        public void Save(Dbinfo record, bool onlyIfMissing = false, bool used = false)
        {
            if (string.IsNullOrWhiteSpace(record.Dbname) || string.IsNullOrWhiteSpace(record.ConnectionStrings))
                throw new ArgumentException("Please provide a name and connection string.");
            if (record.Dbtype != "SQLSERVER" && record.Dbtype != "SQLITE")
                throw new ArgumentException("Unsupported database type.");
            using var connection = Open();
            string sql = record.Id > 0
                ? "UPDATE Dbinfo SET Dbname=@name, ConnectionStrings=@connection, Dbtype=@type WHERE Id=@id"
                : "INSERT INTO Dbinfo(Dbname, ConnectionStrings, Dbtype) SELECT @name, @connection, @type";
            if (record.Id == 0 && onlyIfMissing)
                sql += " WHERE NOT EXISTS (SELECT 1 FROM Dbinfo WHERE ConnectionStrings=@connection AND UPPER(Dbtype)=@type)";
            if (used) sql += record.Id > 0 ? "; UPDATE Dbinfo SET LastUsedAt=@used WHERE Id=@id"
                : "; UPDATE Dbinfo SET LastUsedAt=@used WHERE ConnectionStrings=@connection AND UPPER(Dbtype)=@type";
            using var command = new SQLiteCommand(sql, connection);
            command.Parameters.AddWithValue("@used", DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("@id", record.Id);
            command.Parameters.AddWithValue("@name", record.Dbname);
            command.Parameters.AddWithValue("@connection", record.Dbtype == "SQLITE"
                ? Shared.ConnectionCredentials.WithoutPassword(record.ConnectionStrings) : record.ConnectionStrings);
            command.Parameters.AddWithValue("@type", record.Dbtype);
            command.ExecuteNonQuery();
        }

        public void Delete(int id)
        {
            using var connection = Open();
            using var command = new SQLiteCommand("DELETE FROM Dbinfo WHERE Id=@id", connection);
            command.Parameters.AddWithValue("@id", id);
            command.ExecuteNonQuery();
        }
    }

    public class Dbinfo
    {
        public int Id { get; set; }
        public string Dbname { get; set; } = string.Empty;
        public string ConnectionStrings { get; set; } = string.Empty;
        public string Dbtype { get; set; } = string.Empty;
        /// <summary>Local time of the last successful connection.</summary>
        public DateTime? LastUsed { get; set; }
    }
}
