using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace DataPie.SQLite.Procedures;

/// <summary>
/// SQLite procedures, converted from SQL Server or written by the user. Each one is a text file next to the database, whose first line holds
/// its parameters; an index lists the procedures of the current conversion. This part finds and reads these files.
/// </summary>
internal static partial class ProcedureRuntime
{
    internal const string Header = "-- DataPie SQLite procedure: ";
    internal static readonly JsonSerializerOptions ReadableMetadataJson = new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    internal sealed class Parameter
    {
        public string Name { get; set; } = null!;
        public DbType Type { get; set; }
        public bool HasDefault { get; set; }
        public string? DefaultValue { get; set; }
        public string? Initializer { get; set; }
        public string? SourceVariable { get; set; }
        public long Offset { get; set; }
        /// <summary>For a local variable, the number of conditional assignments that run before it gets its value.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int After { get; set; }
        /// <summary>The size of a varchar that gets its value while the script runs. Chinese characters take two bytes.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int MaxBytes { get; set; }
        /// <summary>The SQL Server type, if values have to be cut, rounded or filled with spaces for it, for example varchar(20).</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string? Declared { get; set; }
        /// <summary>The SQL Server type. Only known during the conversion.</summary>
        [JsonIgnore]
        public string? SqlType { get; set; }
        /// <summary>The size of the SQL Server type, for example (50). Null if there is none. Only known during the conversion.</summary>
        [JsonIgnore]
        public string? Size { get; set; }
    }

    internal sealed class Metadata
    {
        public string DatabaseFile { get; set; } = null!;
        public string Source { get; set; } = null!;
        public string? Error { get; set; }
        /// <summary>For a procedure written by the user, its text up to the first statement: parameters, AS and DECLARE.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Declaration { get; set; }
        public bool ReadOnly { get; set; }
        /// <summary>The number of statements that were left out. Only known during the conversion.</summary>
        [JsonIgnore]
        public int SkippedParts { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
        /// <summary>What was converted, but can return other values. Only known during the conversion.</summary>
        [JsonIgnore]
        public List<string> Notes { get; } = new List<string>();
        public List<Parameter> Parameters { get; set; } = new List<Parameter>();
        public List<Parameter> Locals { get; set; } = new List<Parameter>();
        public List<ConditionalAssignment> Assignments { get; set; } = new List<ConditionalAssignment>();
    }

    internal sealed class ProcedureExportIndex
    {
        public int Version { get; set; } = 2;
        public string DatabaseFile { get; set; } = null!;
        public DateTime GeneratedUtc { get; set; }
        public List<ProcedureExportEntry> Procedures { get; set; } = new();
    }
    internal sealed class ProcedureExportEntry
    {
        public string Name { get; set; } = null!;
        public string ScriptFile { get; set; } = null!;
        public string Source { get; set; } = null!;
        public string Status { get; set; } = null!;
        public bool Success { get; set; }
        public List<string> Warnings { get; set; } = new();
        public string? Error { get; set; }
        public string SourceSchema { get; set; } = null!;
        public string SourceName { get; set; } = null!;
    }

    internal sealed class ConditionalAssignment
    {
        public string Left { get; set; } = null!;
        public string Operator { get; set; } = null!;
        public string? Right { get; set; }
        public string? Target { get; set; }
        public string? Expression { get; set; }
    }

    internal sealed class Script
    {
        public Metadata Metadata { get; set; } = null!;
        public string Sql { get; set; } = null!;
    }

    internal static Script LoadFile(string database, string name)
    {
        if (!IsFileName(name)) throw new ArgumentException("Invalid procedure script name.", nameof(name));
        if (!ActiveNames(database).Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new FileNotFoundException($"Procedure is not in this database's current export: {name}");
        var script = Read(Path.Combine(Folder(database), name + ".txt"));
        if (!BelongsTo(script.Metadata, database))
            throw new InvalidOperationException("Procedure script belongs to a different database.");
        if (script.Metadata.Error != null) throw new NotSupportedException(script.Metadata.Error);
        return script;
    }

    /// <summary>The procedures that can be loaded. Those that could not be converted are left out.</summary>
    internal static IEnumerable<(string Name, Metadata Metadata)> ListFiles(string database)
    {
        foreach (string name in ActiveNames(database))
        {
            using var reader = File.OpenText(Path.Combine(Folder(database), name + ".txt"));
            if (TryReadMetadata(reader.ReadLine(), out var metadata) && metadata.Error == null && BelongsTo(metadata, database))
                yield return (name, metadata);
        }
    }

    internal static void ValidateMigrationExport(string database)
    {
        string folder = MigrationFolder(database);
        if (!Directory.Exists(folder) || !File.Exists(IndexPath(database)))
            throw new IOException("The migrated procedure index is missing.");
        foreach (string name in ActiveNames(database))
            if (!BelongsTo(Read(Path.Combine(folder, name + ".txt")).Metadata, database))
                throw new IOException($"The migrated procedure '{name}' belongs to another database.");
    }

    internal static Script Read(string path)
    {
        using var reader = File.OpenText(path);
        if (!TryReadMetadata(reader.ReadLine(), out var metadata))
            throw new IOException($"Not a DataPie procedure script: {path}");
        return new Script { Metadata = metadata, Sql = reader.ReadToEnd() };
    }

    internal static bool TryReadMetadata(string? firstLine, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Metadata? metadata)
    {
        metadata = firstLine != null && firstLine.StartsWith(Header, StringComparison.Ordinal)
            ? JsonSerializer.Deserialize<Metadata>(firstLine.Substring(Header.Length)) : null;
        return metadata != null;
    }

    internal static bool BelongsTo(Metadata metadata, string database) => IsNameOf(metadata.DatabaseFile, database);

    internal static bool IsNameOf(string? file, string database)
        => string.Equals(file, Path.GetFileName(database), StringComparison.OrdinalIgnoreCase);

    internal static string LegacyFolder(string database)
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(database))!, "StoredProcedures");

    internal static string MigrationFolder(string database)
        => Path.Combine(LegacyFolder(database), Path.GetFileName(database));

    internal static string Folder(string database)
    {
        string scoped = MigrationFolder(database);
        return Directory.Exists(scoped) ? scoped : LegacyFolder(database);
    }

    internal static string IndexPath(string database)
        => Path.Combine(Folder(database), ".datapie-" + Hash(Path.GetFileName(database).ToUpperInvariant()) + ".json");

    internal static string[] ActiveNames(string database)
    {
        string path = IndexPath(database);
        if (!File.Exists(path)) return Array.Empty<string>();
        string json = File.ReadAllText(path);
        using var document = JsonDocument.Parse(json);
        string[]? names;
        // Earlier versions stored only the names.
        if (document.RootElement.ValueKind == JsonValueKind.Array)
            names = JsonSerializer.Deserialize<string[]>(json);
        else
        {
            var index = JsonSerializer.Deserialize<ProcedureExportIndex>(json);
            if (index == null || index.Version != 2 || index.Procedures == null || !IsNameOf(index.DatabaseFile, database))
                throw new IOException("Invalid procedure export index.");
            names = index.Procedures.Select(entry => entry.Name).ToArray();
        }
        if (names == null || !names.All(IsFileName)) throw new IOException("Invalid procedure export index.");
        return names;
    }

    internal static bool IsFileName(string name) => !string.IsNullOrWhiteSpace(name) &&
        name == Path.GetFileName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    internal static string SafeName(string name)
    {
        string safe = new string(name.Select(ch => Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch).ToArray()).TrimEnd('.', ' ');
        if (safe != name || Regex.IsMatch(safe, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase))
            safe = "_" + safe + "_" + Hash(name);
        return safe;
    }

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).Substring(0, 12);
}
