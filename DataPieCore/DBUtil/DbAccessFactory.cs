using System;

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
    }
}
