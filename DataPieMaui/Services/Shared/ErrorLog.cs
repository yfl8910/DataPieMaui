using System.Data.SQLite;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DataPieMaui.Services.Shared;

/// <summary>
/// Writes errors to a local file. Exception messages can hold SQL, field values or connection details,
/// so only the operation, the exception type, its error code and the call stack are written.
/// </summary>
internal static class ErrorLog
{
    internal const int MaxSize = 1024 * 1024;
    private static readonly Lock gate = new();
    private static readonly Listener listener = new();
    private static bool headerWritten;
    private static Exception? last;
    public static string? Folder { get; private set; }

    /// <summary>Starts recording the errors and warnings that the application traces.</summary>
    public static void Start(string folder)
    {
        lock (gate) { Folder = folder; headerWritten = false; last = null; }
        if (!Trace.Listeners.Contains(listener)) Trace.Listeners.Add(listener);
    }

    internal static void Stop()
    {
        Trace.Listeners.Remove(listener);
        lock (gate) Folder = null;
    }

    public static void Write(string operation, Exception error)
    {
        try
        {
            lock (gate)
            {
                // Several handlers can report the same unhandled error.
                if (Folder == null || ReferenceEquals(last, error)) return;
                last = error;
                Directory.CreateDirectory(Folder);
                string path = Path.Combine(Folder, "errors.log");
                if (File.Exists(path) && new FileInfo(path).Length > MaxSize) File.Move(path, Path.Combine(Folder, "errors.old.log"), overwrite: true);
                var text = new StringBuilder();
                if (!headerWritten)
                    text.AppendLine($"===== DataPieMaui {Components.Pages.AboutPage.Version} · {Environment.OSVersion.VersionString} · .NET {Environment.Version} =====");
                text.AppendLine(CultureInfo.InvariantCulture, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {operation}");
                Describe(text, error, "");
                File.AppendAllText(path, text.AppendLine().ToString());
                headerWritten = true;
            }
        }
        // Logging must never cause another error.
        catch (Exception) { }
    }

    /// <summary>Records errors of finished background tasks now. The runtime reports them only when it collects the tasks.</summary>
    public static void Flush()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static void Describe(StringBuilder text, Exception error, string prefix)
    {
        text.Append(prefix).Append(error.GetType().FullName).AppendLine(error switch
        {
            Microsoft.Data.SqlClient.SqlException sql => $" (SQL Server {sql.Number})",
            SQLiteException sqlite => $" (SQLite {sqlite.ResultCode})",
            Microsoft.Data.Sqlite.SqliteException sqlite => $" (SQLite {sqlite.SqliteExtendedErrorCode})",
            _ => $" (0x{error.HResult:X8})"
        });
        if (error.StackTrace is { } stack) text.AppendLine(stack);
        foreach (var inner in error is AggregateException all ? all.InnerExceptions : error.InnerException is { } cause ? new[] { cause } : Enumerable.Empty<Exception>())
            Describe(text, inner, "---> ");
    }

    // Only traced exceptions are recorded. Other trace text can contain data.
    private sealed class Listener : TraceListener
    {
        public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? format, params object?[]? args)
        {
            if (type > TraceEventType.Warning || format == null || args?.OfType<Exception>().FirstOrDefault() is not { } error) return;
            ErrorLog.Write(string.Format(CultureInfo.InvariantCulture, format, args.Select(arg => arg is Exception ? "" : arg).ToArray()).TrimEnd(' ', ':'), error);
        }
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { }
    }
}
