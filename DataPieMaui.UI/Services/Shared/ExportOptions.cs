using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>What to export from one table or view. The defaults export everything.</summary>
public sealed class ExportSettings
{
    /// <summary>Null exports all fields, including fields added later.</summary>
    public IReadOnlyList<string>? Columns { get; set; }
    public string FilterColumn { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Value { get; set; } = "";
    public string EndValue { get; set; } = "";
    public int? Rows { get; set; }
    /// <summary>Read when the settings are opened.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<ExportColumn>? Available { get; set; }

    internal ExportFilter? Filter => FilterColumn.Length == 0 ? null : new(FilterColumn, Operation, Value, EndValue);
    internal bool IsDefault => Columns == null && Filter == null && Rows == null;

    public bool Includes(string column) => Columns?.Contains(column) ?? true;
    public void Include(IReadOnlyCollection<string> columns, bool include)
    {
        var chosen = Available!.Select(c => c.Name).Where(c => columns.Contains(c) ? include : Includes(c)).ToArray();
        Columns = chosen.Length == Available!.Count ? null : chosen;
    }
    public void FilterBy(string column, string databaseType)
    {
        FilterColumn = column; Value = EndValue = "";
        Operation = column.Length == 0 ? "" : ExportQuery.Operations(Available!.Single(c => c.Name == column).Kind, databaseType)[0];
    }
}

/// <summary>Output choices of the export page. Saved as part of a plan.</summary>
public sealed class ExportOutput
{
    public bool Csv { get; set; }
    public bool Separate { get; set; }
    public string Engine { get; set; } = "standard";
    /// <summary>Used by the formatted engine.</summary>
    public ExcelStyle Style { get; set; }
    public string Encoding { get; set; } = "utf-8";
    public string Separator { get; set; } = ",";
    public string Folder { get; set; } = "";
    /// <summary>Blank uses the default. Supports {date}, {time} and, for separate files, {name}.</summary>
    public string FileName { get; set; } = "";
    public string ItemName { get; set; } = "";
    internal bool OnePerObject => Csv || Separate;
    internal ExportOutput Copy() => (ExportOutput)MemberwiseClone();
}

public sealed record ExportPlanItem(string Kind, string? Schema, string Name, ExportSettings Settings);
public sealed record ExportPlan(IReadOnlyList<ExportPlanItem> Items, ExportOutput Output);
public sealed record SavedExportPlan(int Id, string Name, ExportPlan Plan);
