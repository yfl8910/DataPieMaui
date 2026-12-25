using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>Offers a database copy before a risky action. Only file-based databases have one.</summary>
public sealed class BackupOption(long size)
{
    public bool Enabled { get; set; }
    public string Size { get; } = SizeText(size);
    internal static string SizeText(long size) => size >= 1L << 30 ? $"{size / (double)(1L << 30):0.0} GB" : size >= 1L << 20 ? $"{size / (double)(1L << 20):0.0} MB" : $"{Math.Max(1, size / 1024)} KB";
}

public sealed class IndexColumnInput
{
    public string Name { get; set; } = "";
    public bool Descending { get; set; }
}

/// <summary>Input for one column or index. It stays open when the database rejects a change.</summary>
public sealed class StructureForm : IDialogForm
{
    public required string Table { get; init; }
    public required string DatabaseType { get; init; }
    public bool IsIndex { get; init; }
    public Column? Original { get; init; }
    public IReadOnlyList<Column> Columns { get; init; } = [];
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool Nullable { get; set; } = true;
    public string Default { get; set; } = "";
    public bool Unique { get; set; }
    public List<IndexColumnInput> IndexColumns { get; } = [new()];
    public string? Error { get; set; }
    public string? ChineseError { get; set; }
    public bool RenameOnly => Original != null && !TableStructure.CanRedefine(Original);

    public string Title => IsIndex ? "New index" : Original == null ? "Add column" : "Edit column";
    public string ChineseTitle => IsIndex ? "新建索引" : Original == null ? "新增字段" : "修改字段";

    internal static StructureForm ForColumn(string table, string databaseType, Column? original) => new()
    {
        Table = table, DatabaseType = databaseType, Original = original, Name = original?.Name ?? "", Type = original?.DisplayType(databaseType) ?? "",
        Nullable = original?.IsNullable ?? true, Default = original?.Default ?? ""
    };

    internal StructurePlan Plan(TableStructure structure)
    {
        if (IsIndex)
        {
            var columns = IndexColumns.Where(c => c.Name.Length > 0).Select(c => new IndexColumn(c.Name, c.Descending)).ToArray();
            string name = Name.Trim().Length > 0 || columns.Length == 0 ? Name : SuggestedName;
            return structure.CreateIndex(name, columns, Unique);
        }
        var definition = new ColumnSpec(Name, Type, Nullable, Default);
        return Original == null ? structure.AddColumn(definition) : structure.EditColumn(Original, definition);
    }

    public string SuggestedName
    {
        get
        {
            string name = "IX_" + Table[(Table.LastIndexOf('.') + 1)..] + string.Concat(IndexColumns.Where(c => c.Name.Length > 0).Select(c => "_" + c.Name));
            return name.Length > 120 ? name[..120] : name;
        }
    }
}
