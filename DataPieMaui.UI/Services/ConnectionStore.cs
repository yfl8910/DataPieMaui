using DataPieCore;
using System.Data.SQLite;

namespace DataPieMaui.Services
{
    internal sealed class ConnectionStore(string path) : LocalStore(path,
        "CREATE TABLE IF NOT EXISTS Dbinfo(Id INTEGER PRIMARY KEY AUTOINCREMENT, Dbname varchar(50) NOT NULL, ConnectionStrings varchar(255) NOT NULL, Dbtype varchar(20) NOT NULL)")
    {
        protected override void Upgrade(SQLiteConnection connection)
        {
            // Files from earlier versions have no usage time.
            if (Convert.ToInt32(Run(connection, "SELECT COUNT(*) FROM pragma_table_info('Dbinfo') WHERE name='LastUsedAt'")) > 0) return;
            // Another window may have added it meanwhile.
            try { Run(connection, "ALTER TABLE Dbinfo ADD COLUMN LastUsedAt TEXT"); } catch (SQLiteException ex) when (ex.Message.Contains("duplicate column")) { }
        }

        /// <summary>Returns the most recently used connections first, then the others in the order they were added.</summary>
        public List<Dbinfo> Load() => Use("SELECT Id, Dbname, ConnectionStrings, UPPER(Dbtype), LastUsedAt FROM Dbinfo WHERE UPPER(Dbtype) IN ('SQLSERVER', 'SQLITE') ORDER BY LastUsedAt IS NULL, LastUsedAt DESC, Id", command =>
        {
            using var reader = command.ExecuteReader();
            var records = new List<Dbinfo>();
            while (reader.Read())
                records.Add(new Dbinfo { Id = Convert.ToInt32(reader[0]), Dbname = reader.GetString(1), ConnectionStrings = reader.GetString(2), Dbtype = reader.GetString(3),
                    LastUsed = DateTime.TryParse(reader[4] as string, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var used) ? used.ToLocalTime() : null });
            return records;
        });

        public void Save(Dbinfo record, bool onlyIfMissing = false, bool used = false)
        {
            if (string.IsNullOrWhiteSpace(record.Dbname) || string.IsNullOrWhiteSpace(record.ConnectionStrings))
                throw new Shared.UserException("Please provide a name and connection string.", "请填写连接名称和连接信息。");
            if (record.Dbtype != DatabaseTypes.SqlServer && record.Dbtype != DatabaseTypes.SQLite)
                throw new ArgumentException("Unsupported database type.");
            string sql = record.Id > 0
                ? "UPDATE Dbinfo SET Dbname=@name, ConnectionStrings=@connection, Dbtype=@type WHERE Id=@id"
                : "INSERT INTO Dbinfo(Dbname, ConnectionStrings, Dbtype) SELECT @name, @connection, @type";
            if (record.Id == 0 && onlyIfMissing)
                sql += " WHERE NOT EXISTS (SELECT 1 FROM Dbinfo WHERE ConnectionStrings=@connection AND UPPER(Dbtype)=@type)";
            if (used) sql += record.Id > 0 ? "; UPDATE Dbinfo SET LastUsedAt=@used WHERE Id=@id"
                : "; UPDATE Dbinfo SET LastUsedAt=@used WHERE ConnectionStrings=@connection AND UPPER(Dbtype)=@type";
            Use(sql, command => command.ExecuteNonQuery(),
                ("@used", DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("@id", record.Id), ("@name", record.Dbname),
                ("@connection", record.Dbtype == DatabaseTypes.SQLite ? Shared.ConnectionCredentials.WithoutPassword(record.ConnectionStrings) : record.ConnectionStrings), ("@type", record.Dbtype));
        }

        public void Delete(int id) => Use("DELETE FROM Dbinfo WHERE Id=@id", command => command.ExecuteNonQuery(), ("@id", id));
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
