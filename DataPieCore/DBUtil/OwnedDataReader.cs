using System;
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

        public static IDataReader Open(IDbAccess access, string sql, IDbDataParameter[] parameters, int timeout)
        {
            var command = access.conn.CreateCommand();
            try
            {
                command.CommandText = sql;
                command.CommandTimeout = timeout;
                if (parameters != null)
                    foreach (var parameter in parameters)
                    {
                        if ((parameter.Direction == ParameterDirection.Input || parameter.Direction == ParameterDirection.InputOutput)
                            && parameter.Value == null) parameter.Value = DBNull.Value;
                        if (access is SQLiteDbAccess) SQLiteConnections.AddParameters(command, new[] { parameter });
                        else command.Parameters.Add(parameter);
                    }
                if (access.conn.State != ConnectionState.Open) access.conn.Open();
                return new OwnedDataReader(command.ExecuteReader(), command, access);
            }
            catch
            {
                try { command.Parameters.Clear(); command.Dispose(); }
                finally { access.conn.Close(); }
                throw;
            }
        }

        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { Reader.Dispose(); }
            finally
            {
                try { command.Parameters.Clear(); command.Dispose(); }
                finally { access.conn.Close(); }
            }
        }
        public override bool IsClosed => disposed || Reader.IsClosed;
    }
}
