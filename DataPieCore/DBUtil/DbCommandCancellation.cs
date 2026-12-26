using System;
using System.Data;
using System.Diagnostics;
using System.Threading;

namespace DBUtil;

internal static class DbCommandCancellation
{
    public static CancellationTokenRegistration Register(IDbCommand command, CancellationToken cancellation)
        => cancellation.Register(() => Interrupt(command));

    private static void Interrupt(IDbCommand command)
    {
        try
        {
            if (command.Connection is Microsoft.Data.Sqlite.SqliteConnection encrypted)
                SQLitePCL.raw.sqlite3_interrupt(encrypted.Handle);
            else if (command.Connection is System.Data.SQLite.SQLiteConnection sqlite)
                sqlite.Cancel();
            else
                command.Cancel();
        }
        catch (Exception ex) { Trace.TraceWarning("Database command cancellation failed: {0}", ex); }
    }

    /// <summary>Runs statements that can be stopped. Uncommitted changes are rolled back; a normal return means that everything ran.</summary>
    public static int ExecuteNonQuery(IDbCommand command, CancellationToken cancellation)
    {
        if (!cancellation.CanBeCanceled) return command.ExecuteNonQuery();
        cancellation.ThrowIfCancellationRequested();
        using var interrupter = new Interrupter(command, cancellation);
        try { return command.ExecuteNonQuery(); }
        catch (System.Data.Common.DbException ex) when (cancellation.IsCancellationRequested)
        {
            interrupter.Dispose();
            Rollback(command.Connection);
            throw new OperationCanceledException("SQL execution canceled.", ex, cancellation);
        }
    }

    /// <summary>Stops a command that runs several statements. An interrupt between two statements has no effect, so it is repeated until this is disposed.</summary>
    internal sealed class Interrupter : IDisposable
    {
        private readonly object gate = new();
        private readonly Timer timer;
        private readonly CancellationTokenRegistration registration;
        private bool finished;

        public Interrupter(IDbCommand command, CancellationToken cancellation)
        {
            timer = new Timer(_ =>
            {
                if (!Monitor.TryEnter(gate)) return;
                try { if (!finished) Interrupt(command); }
                finally { Monitor.Exit(gate); }
            });
            registration = cancellation.Register(() => timer.Change(0, 20));
        }

        public void Dispose()
        {
            registration.Dispose();
            lock (gate) finished = true;
            timer.Dispose();
        }
    }

    // SQL Server keeps a transaction opened by the script, and a pooled connection would hold its locks. SQLite rolls back when it closes.
    internal static void Rollback(IDbConnection connection)
    {
        if (connection is not Microsoft.Data.SqlClient.SqlConnection { State: ConnectionState.Open } server) return;
        try
        {
            using var command = server.CreateCommand();
            command.CommandText = "IF @@TRANCOUNT > 0 ROLLBACK";
            command.ExecuteNonQuery();
        }
        catch (System.Data.Common.DbException ex)
        {
            Trace.TraceWarning("Rolling back failed: {0}", ex);
            Microsoft.Data.SqlClient.SqlConnection.ClearPool(server);
        }
    }
}
