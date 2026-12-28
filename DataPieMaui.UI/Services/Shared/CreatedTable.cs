namespace DataPieMaui.Services.Shared;

/// <summary>The table last created from a worksheet, so that the data of that worksheet can be imported next.</summary>
public sealed class CreatedTable(string file, string sheet, string key, string label)
{
    public string File { get; } = file;
    public string Sheet { get; } = sheet;
    public string Key { get; } = key;
    public string Label { get; } = label;
    public bool Imported { get; set; }
    public bool IsFor(string path, string table) => table == Key && path.Trim().Equals(File, StringComparison.OrdinalIgnoreCase);
}
