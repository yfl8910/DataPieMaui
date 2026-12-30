using System.Runtime.CompilerServices;

/// <summary>The SQL Server for the checks that need one. They create and drop their own databases.</summary>
internal static class TestServer
{
    private const string Variable = "DATAPIE_TEST_SQLSERVER";
    private static readonly SortedDictionary<string, int> skipped = new(StringComparer.Ordinal);

    /// <summary>Uses the LocalDB instance that Visual Studio installs.</summary>
    public static void UseLocalDb() => Environment.SetEnvironmentVariable(Variable, @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=60");

    /// <summary>The connection string, or null when there is none. Then <paramref name="checks"/>, the number of checks that need it, are reported as skipped.</summary>
    public static string? Connection(int checks = 1, [CallerFilePath] string file = "")
    {
        if (Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } server) return server;
        string group = Path.GetFileNameWithoutExtension(file).Replace("Checks", "");
        skipped[group] = skipped.GetValueOrDefault(group) + checks;
        return null;
    }

    /// <summary>Tells which checks did not run, or null when all did.</summary>
    public static string? SkippedText => skipped.Count == 0 ? null
        : $"SKIPPED {skipped.Values.Sum()} checks that need SQL Server ({string.Join(", ", skipped.Select(group => $"{group.Key} {group.Value}"))}). Run with --localdb, or set {Variable} to a connection string.";
}
