using System.Diagnostics;

namespace DataPie.SQLite.Procedures;

/// <summary>Stops a command that runs several statements. An interrupt between two statements has no effect, so it is repeated until this is disposed.</summary>
internal sealed class Interrupter : IDisposable
{
    private readonly object gate = new();
    private readonly Timer? timer;
    private readonly CancellationTokenRegistration registration;
    private bool finished;

    public Interrupter(Action interrupt, CancellationToken cancellation)
    {
        if (!cancellation.CanBeCanceled) return;
        timer = new Timer(_ =>
        {
            if (!Monitor.TryEnter(gate)) return;
            try { if (!finished) interrupt(); }
            // An exception here would end the application.
            catch (Exception ex) { Trace.TraceWarning("Database command cancellation failed: {0}", ex); }
            finally { Monitor.Exit(gate); }
        });
        registration = cancellation.Register(() => timer.Change(0, 20));
    }

    public void Dispose()
    {
        registration.Dispose();
        lock (gate) finished = true;
        timer?.Dispose();
    }
}
