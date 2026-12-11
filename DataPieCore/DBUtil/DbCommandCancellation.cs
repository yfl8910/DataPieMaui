using System;
using System.Data;
using System.Diagnostics;
using System.Threading;

namespace DBUtil;

internal static class DbCommandCancellation
{
    public static CancellationTokenRegistration Register(IDbCommand command, CancellationToken cancellation)
        => cancellation.Register(() =>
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
        });
}
