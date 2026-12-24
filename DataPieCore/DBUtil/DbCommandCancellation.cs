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
        catch (Exception ex) { Trace.TraceWarning("Database command cancellation failed: {0}", ex.Message); }
    }

    /// <summary>Runs statements that can be stopped. Uncommitted changes are rolled back; a normal return means that everything ran.</summary>
    public static int ExecuteNonQuery(IDbCommand command, CancellationToken cancellation)
    {
        if (!cancellation.CanBeCanceled) return command.ExecuteNonQuery();
        cancellation.ThrowIfCancellationRequested();
        var gate = new object();
        bool finished = false;
        // An interrupt between two statements of a script has no effect, so repeat it until the command ends.
        using var timer = new Timer(_ =>
        {
            if (!Monitor.TryEnter(gate)) return;
            try { if (!finished) Interrupt(command); }
            finally { Monitor.Exit(gate); }
        });
        using var registration = cancellation.Register(() => timer.Change(0, 20));
        try { return command.ExecuteNonQuery(); }
        catch (System.Data.Common.DbException ex) when (cancellation.IsCancellationRequested)
        {
            Finish();
            Rollback(command.Connection);
            throw new OperationCanceledException("SQL execution canceled.", ex, cancellation);
        }
        finally { Finish(); }

        void Finish() { lock (gate) finished = true; }
    }

    // SQL Server keeps a transaction opened by the script, and a pooled connection would hold its locks. SQLite rolls back when it closes.
    private static void Rollback(IDbConnection connection)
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
            Trace.TraceWarning("Rolling back failed: {0}", ex.Message);
            Microsoft.Data.SqlClient.SqlConnection.ClearPool(server);
        }
    }
}
