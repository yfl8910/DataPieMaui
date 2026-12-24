using System.Data;

namespace DBUtil
{
    // IDataReader does not own its command by default. Keep their lifetimes together.
    internal sealed class OwnedDataReader : ForwardingDataReader
    {
        protected override IDataReader Reader { get; }
        private readonly IDbCommand command;
        private readonly IDbAccess access;
        private bool disposed;

        private OwnedDataReader(IDataReader reader, IDbCommand command, IDbAccess access)
        {
            Reader = reader;
            this.command = command;
            this.access = access;
        }

        public static IDataReader Open(IDbAccess access, string sql, int timeout)
        {
            var command = access.conn.CreateCommand();
            try
            {
                command.CommandText = sql;
                command.CommandTimeout = timeout;
                if (access.conn.State != ConnectionState.Open) access.conn.Open();
                return new OwnedDataReader(SqlServerValueReader.Wrap(command.ExecuteReader()), command, access);
            }
            catch
            {
                Release(command, access);
                throw;
            }
        }

        private static void Release(IDbCommand command, IDbAccess access)
        {
            try { command.Dispose(); }
            finally { access.conn.Close(); }
        }

        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { Reader.Dispose(); }
            finally { Release(command, access); }
        }
        public override bool IsClosed => disposed || Reader.IsClosed;
    }
}
