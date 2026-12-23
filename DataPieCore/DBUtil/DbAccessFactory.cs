using System;
using System.IO;

namespace DBUtil
{
    public static class DbAccessFactory
    {
        public static IDbAccess Create(string connStr, string DBType)
            => Create(connStr, DBType, reuseBulkConnection: false);

        public static IDbAccess Create(string connStr, DataBaseType DBType)
            => Create(connStr, DBType.ToString());

        // Reuse the connection, but keep a separate transaction for each file.
        public static IDbAccess CreateBatchImportAccess(string connectionString, string databaseType)
            => Create(connectionString, databaseType, reuseBulkConnection: true);

        private static IDbAccess Create(string connStr, string databaseType, bool reuseBulkConnection)
            => (databaseType ?? "").ToUpperInvariant() switch
            {
                "SQLSERVER" => new SqlServerDbAccess(connStr, reuseBulkConnection),
                "SQLITE" => new SQLiteDbAccess(connStr, reuseBulkConnection),
                var type => throw new Exception($"暂不支持这种({type})数据库!")
            };

        public static void CreateSQLiteDB(string absPath)
        {
            if (File.Exists(absPath)) throw new Exception("要创建的数据库文件已存在，请核对：" + absPath);
            System.Data.SQLite.SQLiteConnection.CreateFile(absPath);
        }

        public static string GetSQLiteConnectionString(string absPath)
            => GetSQLiteConnectionString(absPath, null);
        public static string GetSQLiteConnectionString(string absPath, string pwd)
        {
            var builder = new System.Data.SQLite.SQLiteConnectionStringBuilder { DataSource = absPath };
            if (!string.IsNullOrEmpty(pwd)) builder.Password = pwd;
            return builder.ToString();
        }
    }
}
