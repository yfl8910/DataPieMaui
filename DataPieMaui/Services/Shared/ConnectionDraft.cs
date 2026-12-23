using Microsoft.Data.SqlClient;
using System.Data.SQLite;

namespace DataPieMaui.Services.Shared;

/// <summary>Editable copy of a saved connection. The stored password is kept but never exposed to the page.</summary>
internal sealed class ConnectionDraft
{
    private readonly Dbinfo original;
    private readonly (string Server, string Database, string Authentication, string UserName, string Path) loaded;

    public int Id => original.Id;
    public bool IsSqlite => original.Dbtype == "SQLITE";
    public string Name { get; set; }
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public string Authentication { get; set; } = "Windows";
    public string UserName { get; set; } = "";
    /// <summary>A replacement password. Empty keeps the stored one.</summary>
    public string Password { get; set; } = "";
    public string Path { get; set; } = "";
    public bool PathChanged => Path.Trim() != loaded.Path;

    public ConnectionDraft(Dbinfo record)
    {
        original = record;
        Name = record.Dbname;
        try
        {
            if (IsSqlite) Path = new SQLiteConnectionStringBuilder(record.ConnectionStrings).DataSource;
            else
            {
                var builder = new SqlConnectionStringBuilder(record.ConnectionStrings);
                Server = builder.DataSource;
                Database = builder.InitialCatalog;
                Authentication = builder.IntegratedSecurity ? "Windows" : "SQL Server";
                UserName = builder.UserID;
            }
        }
        // Leave the fields of a damaged entry empty so that it can be repaired.
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException) { damaged = true; }
        loaded = (Server, Database, Authentication, UserName, Path);
    }
    private readonly bool damaged;

    public Dbinfo ToRecord() => new()
    {
        Id = original.Id, Dbtype = original.Dbtype, Dbname = Name.Trim(), ConnectionStrings = BuildConnectionString()
    };

    private string BuildConnectionString()
    {
        // Renaming must not rewrite the connection itself.
        if (!damaged && Password.Length == 0 && loaded == (Server.Trim(), Database.Trim(), Authentication, UserName.Trim(), Path.Trim()))
            return original.ConnectionStrings;
        if (IsSqlite)
            return new SQLiteConnectionStringBuilder(damaged ? "" : original.ConnectionStrings) { DataSource = Path.Trim(), FailIfMissing = true }.ToString();
        if (damaged)
            return new DBConfig { ProviderName = "SQLSERVER", ServerName = Server.Trim(), DataBase = Database.Trim(), ValidataType = Authentication, UserName = UserName.Trim(), UserPwd = Password }.GetConstring();
        var builder = new SqlConnectionStringBuilder(original.ConnectionStrings) { DataSource = Server.Trim(), InitialCatalog = Database.Trim() };
        if (Authentication == "Windows")
        {
            builder.Remove("User ID");
            builder.Remove("Password");
            builder.IntegratedSecurity = true;
        }
        else
        {
            builder.IntegratedSecurity = false;
            builder.UserID = UserName.Trim();
            if (Password.Length > 0) builder.Password = Password;
        }
        return builder.ToString();
    }
}
