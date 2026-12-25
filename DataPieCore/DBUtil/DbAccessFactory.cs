using DataPieCore;
using System;

namespace DBUtil
{
    public static class DbAccessFactory
    {
        public static IDbAccess Create(string connStr, string DBType)
            => Create(connStr, DBType, reuseBulkConnection: false);

        // Reuse the connection, but keep a separate transaction for each file.
        public static IDbAccess CreateBatchImportAccess(string connectionString, string databaseType)
            => Create(connectionString, databaseType, reuseBulkConnection: true);

        private static IDbAccess Create(string connStr, string databaseType, bool reuseBulkConnection)
            => (databaseType ?? "").ToUpperInvariant() switch
            {
                DatabaseTypes.SqlServer => new SqlServerDbAccess(connStr, reuseBulkConnection),
                DatabaseTypes.SQLite => new SQLiteDbAccess(connStr, reuseBulkConnection),
                var type => throw new Exception($"暂不支持这种({type})数据库!")
            };
    }
}
