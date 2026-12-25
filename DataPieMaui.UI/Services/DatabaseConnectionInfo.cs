using DataPieCore;

namespace DataPieMaui.Services
{
    public sealed class DatabaseConnectionInfo
    {
        public string DatabaseType { get; }
        public string ConnectionString { get; }
        public string DisplayName { get; }

        /// <summary>Identifies the database without credentials or connection options. Export plans, history and saved SQL are stored under it.</summary>
        internal string Key
        {
            get
            {
                if (DatabaseType == DatabaseTypes.SQLite)
                    return "SQLITE|" + Path.GetFullPath(new System.Data.SQLite.SQLiteConnectionStringBuilder(ConnectionString).DataSource).ToLowerInvariant();
                var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(ConnectionString);
                return ("SQLSERVER|" + builder.DataSource + "|" + builder.InitialCatalog).ToLowerInvariant();
            }
        }

        public DatabaseConnectionInfo(string databaseType, string connectionString, string displayName)
        {
            if (databaseType != DatabaseTypes.SqlServer && databaseType != DatabaseTypes.SQLite)
                throw new ArgumentException("Unsupported database type.", nameof(databaseType));
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new Shared.UserException("Please provide a connection string.", "请填写连接信息。");
            if (string.IsNullOrWhiteSpace(displayName))
                throw new Shared.UserException("Please provide a connection name.", "请填写连接名称。");
            DatabaseType = databaseType;
            ConnectionString = databaseType == DatabaseTypes.SqlServer
                ? new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString)
                {
                    Encrypt = Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Mandatory,
                    TrustServerCertificate = true
                }.ToString()
                : connectionString;
            DisplayName = displayName;
        }
    }
}

