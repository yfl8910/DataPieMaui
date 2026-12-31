using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static DataPie.SQLite.Procedures.ProcedureRuntime;

namespace DataPie.SQLite.Procedures;

/// <summary>
/// Reads the procedures of DataPie 3.1. It wrote a text file for each, beside the database, whose first line holds the parameters as JSON; an index lists them.
/// They are used until they are saved in the database. The files are never changed.
/// </summary>
internal static class ProcedureFiles
{
    private const string FirstLine = "-- DataPie SQLite procedure: ";
    private static readonly JsonSerializerOptions Json = new() { PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate };

    private sealed class Header
    {
        public string? DatabaseFile { get; set; }
        public string? Source { get; set; }
        public string? Error { get; set; }
        /// <summary>For a procedure written by the user, its text up to the first statement.</summary>
        public string? Declaration { get; set; }
        public List<string> Warnings { get; } = [];
        public List<Parameter> Parameters { get; } = [];
        public List<Parameter> Locals { get; } = [];
        public List<ConditionalAssignment> Assignments { get; } = [];
    }

    private sealed class Index
    {
        public string? DatabaseFile { get; set; }
        public List<Entry> Procedures { get; } = [];
    }

    private sealed class Entry { public string Name { get; set; } = ""; }

    /// <summary>The procedures that can be used, and the number of those that could not be converted or read.</summary>
    internal static (List<ProcedureStorage.Stored> Found, int Skipped) Read(string database)
    {
        var found = new List<ProcedureStorage.Stored>();
        if (string.IsNullOrEmpty(database) || database == ":memory:") return (found, 0);
        string beside = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(database))!, "StoredProcedures"), file = Path.GetFileName(database), folder = Path.Combine(beside, file);
        // Older versions kept the files of all databases in one folder.
        if (!Directory.Exists(folder)) folder = beside;
        string index = Path.Combine(folder, ".datapie-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.ToUpperInvariant())))[..12] + ".json");
        if (!File.Exists(index)) return (found, 0);
        int skipped = 0;
        foreach (string name in Names(File.ReadAllText(index), file).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(folder, name + ".txt");
            if (name != Path.GetFileName(name) || !File.Exists(path) || ReadFile(name, path, file) is not { } procedure) skipped++;
            else found.Add(procedure);
        }
        return (found, skipped);
    }

    private static IEnumerable<string> Names(string json, string file)
    {
        try
        {
            if (json.TrimStart().StartsWith('[')) return JsonSerializer.Deserialize<string[]>(json) ?? [];
            var index = JsonSerializer.Deserialize<Index>(json, Json);
            return Same(index?.DatabaseFile, file) ? index!.Procedures.Select(entry => entry.Name) : [];
        }
        catch (JsonException) { return []; }
    }

    private static ProcedureStorage.Stored? ReadFile(string name, string path, string file)
    {
        using var reader = File.OpenText(path);
        if (reader.ReadLine() is not { } first || !first.StartsWith(FirstLine, StringComparison.Ordinal)) return null;
        Header? header;
        try { header = JsonSerializer.Deserialize<Header>(first[FirstLine.Length..], Json); }
        catch (JsonException) { return null; }
        if (header == null || header.Error != null || !Same(header.DatabaseFile, file)) return null;
        var metadata = new Metadata();
        metadata.Parameters.AddRange(header.Parameters); metadata.Locals.AddRange(header.Locals); metadata.Assignments.AddRange(header.Assignments);
        string sql = reader.ReadToEnd();
        return new(name, header.Declaration != null ? header.Declaration + sql : WriteText(metadata, sql),
            header.Warnings.Count > 0 ? string.Join(" | ", header.Warnings) : null, header.Source is { Length: > 0 } source ? source : null, File.GetLastWriteTimeUtc(path), 1);
    }

    private static bool Same(string? name, string file) => string.Equals(name, file, StringComparison.OrdinalIgnoreCase);
}
