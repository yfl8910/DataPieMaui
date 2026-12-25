using System.Text.Encodings.Web;
using System.Text.Json;
using DataPieMaui.Services.Shared;

namespace DataPieMaui.Services;

/// <summary>A statement in a file. Values are the ones used last, if they were exported.</summary>
public sealed record SavedSqlFileItem(string Name, string Sql, bool Shared, Dictionary<string, string>? Values = null);

/// <summary>What happens to statements whose name is already used for other SQL.</summary>
public enum SavedSqlConflict { Skip, Replace, KeepBoth }

/// <summary>Saved statements in a file, to take them to another computer. It names the database type but no server or file.</summary>
public sealed record SavedSqlFile(string Format, int Version, string DatabaseType, SavedSqlFileItem[] Items)
{
    private const string FormatName = "DataPie saved SQL";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Write(string path, string databaseType, IEnumerable<SavedSql> items, bool includeValues) => SqlFile.Write(path, JsonSerializer.Serialize(
        new SavedSqlFile(FormatName, 1, databaseType, items.Select(item => new SavedSqlFileItem(item.Name, item.Sql, item.Shared, includeValues && item.Values.Count > 0 ? new(item.Values) : null)).ToArray()), Json));

    /// <summary>Reads a file that <see cref="Write"/> made. Anything else is refused as a whole.</summary>
    public static SavedSqlFile Read(string path)
    {
        SavedSqlFile? file = null;
        try { file = JsonSerializer.Deserialize<SavedSqlFile>(SqlFile.Read(path), Json); }
        catch (JsonException) { }
        if (file is not { Format: FormatName, Items: not null }) throw new UserException("This is not a saved SQL file from DataPie, or it is damaged.", "这不是 DataPie 导出的常用 SQL 文件，或者文件已损坏。");
        if (file.Version != 1) throw new UserException("This file was made by a newer version of DataPie.", "这个文件由更新版本的 DataPie 导出，请先更新程序。");
        var items = file.Items.Select(item => string.IsNullOrWhiteSpace(item?.Name) || string.IsNullOrWhiteSpace(item.Sql)
            ? throw new UserException("A statement in this file has no name or no SQL.", "文件中有的语句缺少名称或 SQL。") : item with { Name = item.Name.Trim() }).ToArray();
        if (items.Length == 0) throw new UserException("There is no saved SQL in this file.", "文件中没有常用 SQL。");
        if (items.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            throw new UserException($"The name “{repeated.Key}” is used more than once in this file.", $"文件中有重复的名称“{repeated.Key}”。");
        return file with { Items = items };
    }
}
