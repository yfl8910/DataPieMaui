using System;
using System.Data;
using System.Data.Common;
using System.Threading;

namespace DBUtil
{
    // IDataReader does not own its command by default. Keep their lifetimes together.
    internal sealed class OwnedDataReader : ForwardingDataReader
    {
        protected override IDataReader Reader { get; }
        private readonly IDbCommand command;
        private readonly IDbAccess access;
        private readonly CancellationToken cancellation;
        private readonly CancellationTokenRegistration registration;
        private bool disposed;

        private OwnedDataReader(IDataReader reader, IDbCommand command, IDbAccess access, CancellationTokenRegistration registration, CancellationToken cancellation)
        {
            Reader = reader;
            this.command = command;
            this.access = access;
            this.registration = registration;
            this.cancellation = cancellation;
        }

        /// <summary>Canceling stops the command and makes the next read throw OperationCanceledException.</summary>
        public static IDataReader Open(IDbAccess access, string sql, int timeout, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            var command = access.conn.CreateCommand();
            CancellationTokenRegistration registration = default;
            try
            {
                command.CommandText = sql;
                command.CommandTimeout = timeout;
                if (access.conn.State != ConnectionState.Open) access.conn.Open();
                registration = DbCommandCancellation.Register(command, cancellation);
                return new OwnedDataReader(SqlServerValueReader.Wrap(command.ExecuteReader()), command, access, registration, cancellation);
            }
            catch (Exception ex)
            {
                registration.Dispose();
                Release(command, access);
                if (ex is DbException && cancellation.IsCancellationRequested) throw new OperationCanceledException("Reading canceled.", ex, cancellation);
                throw;
            }
        }

        public override bool Read() => Next(Reader.Read);
        public override bool NextResult() => Next(Reader.NextResult);

        private bool Next(Func<bool> next)
        {
            cancellation.ThrowIfCancellationRequested();
            bool found;
            try { found = next(); }
            catch (DbException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("Reading canceled.", ex, cancellation); }
            // An interrupted SQLite query sometimes ends as if there were no more rows.
            if (!found) cancellation.ThrowIfCancellationRequested();
            return found;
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
            registration.Dispose();
            try { Reader.Dispose(); }
            catch (DbException) when (cancellation.IsCancellationRequested) { }
            finally { Release(command, access); }
        }
        public override bool IsClosed => disposed || Reader.IsClosed;
    }
}
