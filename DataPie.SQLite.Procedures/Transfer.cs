using System.Data.Common;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace DataPie.SQLite.Procedures;

/// <summary>How to handle names that already exist in the target database.</summary>
public enum ProcedureConflict
{
    /// <summary>Reject the whole batch.</summary>
    Error,
    /// <summary>Leave existing definitions alone.</summary>
    Skip,
    /// <summary>Keep the old definition in history before replacing it.</summary>
    Replace,
    /// <summary>Choose an unused name ending in _2, _3, etc.</summary>
    Rename
}

/// <summary>One reviewed change. CurrentDefinition is null when the name was unused.</summary>
public sealed record ProcedureImportItem(string Name, string Definition, int Format, string? CurrentDefinition,
    string? Note, string? Source);

/// <summary>Snapshot of definitions read from disk and the matching database entries.</summary>
public sealed class ProcedureImportPlan
{
    internal ProcedureImportPlan(List<ProcedureImportItem> items) => Items = items.AsReadOnly();
    /// <summary>The exact definitions that will be installed, without re-reading files.</summary>
    public IReadOnlyList<ProcedureImportItem> Items { get; }
    /// <summary>Names already present when this plan was prepared.</summary>
    public IEnumerable<string> Conflicts => Items.Where(i => i.CurrentDefinition != null).Select(i => i.Name);
}

/// <summary>Compare Version.Definition to CurrentDefinition before restoring.</summary>
public sealed record ProcedureRestorePreview(SQLiteProcedureVersion Version, string? CurrentDefinition);

public static partial class SQLiteProcedures
{
    private sealed record Entry(string Name, int Format, string? Note, string? Source, string? Definition);
    private sealed record Manifest(int Version, Entry[] Entries);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static Entry ForExport(ProcedureStorage.Stored row)
    {
        ProcedureStorage.Known(row);
        int format = ProcedureRuntime.ParseText(row.Definition).MinimumFormat;
        return new(row.Name, format, row.Note, row.Source, row.Definition);
    }

    private static void WriteManifest(string path, Entry[] entries)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, new Manifest(1, entries), Json);
    }

    /// <summary>Export a single procedure as a new self-contained JSON file.</summary>
    public static void Export(DbConnection connection, string name, string path, DbTransaction? transaction = null)
        => WriteManifest(path, [ForExport(ProcedureStorage.Find(connection, name, transaction))]);

    private static string FileName(int index) => FormattableString.Invariant($"{index + 1:D6}.sql");

    /// <summary>Publish a new folder containing a manifest and one numbered UTF-8 SQL file per definition.</summary>
    public static void ExportAll(DbConnection connection, string folder, DbTransaction? transaction = null)
    {
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("Choose a new export folder.");
        var entries = ProcedureStorage.Read(connection, transaction).Select(ForExport).ToArray();
        string stage = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(stage);
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                File.WriteAllText(Path.Combine(stage, FileName(i)), entries[i].Definition!, Utf8);
                entries[i] = entries[i] with { Definition = null };
            }
            WriteManifest(Path.Combine(stage, "manifest.json"), entries);
            Directory.Move(stage, target);
        }
        catch
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning(ex.Message); }
            throw;
        }
    }

    /// <summary>Validate a trusted single file or export folder against the target schema without modifying it.</summary>
    public static ProcedureImportPlan PreviewImport(DbConnection connection, string path, DbTransaction? transaction = null)
    {
        bool batch = Directory.Exists(path);
        string file = batch ? Path.Combine(path, "manifest.json") : path;
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(file), Json);
        if (manifest is not { Version: 1, Entries: not null } || !batch && manifest.Entries.Length != 1)
            throw new InvalidDataException("Invalid or unsupported procedure manifest.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<ProcedureImportItem>();
        for (int i = 0; i < manifest.Entries.Length; i++)
        {
            var entry = manifest.Entries[i] ?? throw new InvalidDataException("Missing procedure entry.");
            ProcedureStorage.CheckName(entry.Name);
            if (!names.Add(entry.Name) || entry.Format is < 1 or > ProcedureStorage.Format ||
                batch != (entry.Definition == null)) throw new InvalidDataException($"Invalid or duplicate entry: {entry.Name}");
            string definition = entry.Definition ?? File.ReadAllText(Path.Combine(path, FileName(i)), Utf8);
            var script = ProcedureRuntime.ParseText(definition);
            if (script.MinimumFormat > entry.Format) throw new InvalidDataException($"Incorrect format for {entry.Name}");
            ProcedureStorage.Check(connection, script, transaction);
            var existing = ProcedureStorage.Read(connection, transaction, entry.Name).SingleOrDefault();
            items.Add(new(entry.Name, definition, entry.Format, existing == null ? null : ProcedureStorage.Known(existing).Definition,
                entry.Note, entry.Source));
        }
        return new(items);
    }

    /// <summary>Import a single JSON file. The default policy refuses existing names.</summary>
    public static int Import(DbConnection connection, string path, ProcedureConflict conflict = ProcedureConflict.Error, DbTransaction? transaction = null)
    {
        if (Directory.Exists(path)) throw new ArgumentException("Use ImportAll for a folder.", nameof(path));
        return ApplyImport(connection, PreviewImport(connection, path, transaction), conflict, transaction);
    }

    /// <summary>Import an exported folder atomically. Returns the number of definitions written.</summary>
    public static int ImportAll(DbConnection connection, string folder, ProcedureConflict conflict = ProcedureConflict.Error, DbTransaction? transaction = null)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        return ApplyImport(connection, PreviewImport(connection, folder, transaction), conflict, transaction);
    }

    /// <summary>Apply a reviewed snapshot atomically. Refuse stale targets even with Replace.</summary>
    public static int ApplyImport(DbConnection connection, ProcedureImportPlan plan, ProcedureConflict conflict = ProcedureConflict.Error,
        DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!Enum.IsDefined(conflict)) throw new ArgumentOutOfRangeException(nameof(conflict));
        int count = 0;
        ProcedureStorage.Write(connection, transaction, tx =>
        {
            var reserved = plan.Items.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in plan.Items)
            {
                string name = item.Name;
                var current = ProcedureStorage.Read(connection, tx, name).SingleOrDefault();
                if (current?.Definition != item.CurrentDefinition)
                    throw new InvalidInputException($"Preview {name} again.", $"目标 {name} 已变化，请重新预览。")
                        { Code = "DP3003", ProcedureName = name };
                if (current != null)
                {
                    ProcedureStorage.Known(current);
                    if (conflict == ProcedureConflict.Skip) continue;
                    if (conflict == ProcedureConflict.Error)
                        throw new InvalidInputException($"{name} already exists.", $"{name} 已存在。") { Code = "DP3002", ProcedureName = name };
                    if (conflict == ProcedureConflict.Rename)
                    {
                        for (int n = 2; ; n++)
                        {
                            string suffix = "_" + n;
                            name = item.Name[..Math.Min(item.Name.Length, 128 - suffix.Length)] + suffix;
                            if (reserved.Add(name) && ProcedureStorage.Read(connection, tx, name).Count == 0) break;
                        }
                    }
                    else if (current.Definition == item.Definition) continue;
                }
                ProcedureStorage.Install(connection, tx, name, item, current != null && conflict == ProcedureConflict.Replace);
                count++;
            }
        });
        return count;
    }

    /// <summary>Read the earlier and current texts, including a deleted target.</summary>
    public static ProcedureRestorePreview PreviewRestore(DbConnection connection, long id, DbTransaction? transaction = null)
    {
        var version = ProcedureStorage.ReadHistory(connection, transaction, id: id).SingleOrDefault()
            ?? throw new InvalidInputException("Version no longer available.", "历史版本已失效。");
        var current = ProcedureStorage.Read(connection, transaction, version.Name).SingleOrDefault();
        return new(version, current == null ? null : ProcedureStorage.Known(current).Definition);
    }

    /// <summary>Restore only if both the selected version and the target still match the preview.</summary>
    public static void RestoreReviewed(DbConnection connection, ProcedureRestorePreview preview, DbTransaction? transaction = null)
        => ProcedureStorage.Restore(connection, preview.Version.Id, preview.CurrentDefinition, transaction, preview.Version);
}
