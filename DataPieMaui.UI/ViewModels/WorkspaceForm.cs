using DataPieCore;

namespace DataPieMaui.ViewModels;

// Page inputs outlive individual Razor components when navigating between sections.
public sealed class WorkspaceForm
{
    public Services.Shared.TableImportOptions ImportOptions { get; } = new("", () => Task.FromResult<string?>(null), () => Task.FromResult<string?>(null));

    public string CreateTablePath { get; set; } = "";
    public string CreateTableSheet { get; set; } = "";
    public string CreateTableSql { get; set; } = "";
    internal (string File, string Sheet, string Sql)? GeneratedTableSql { get; set; }
    public string[] CreateTableSheets { get; set; } = [];
    public Services.Shared.CreatedTable? CreatedTable { get; set; }
    /// <summary>The worksheet to import when the table was created from it. Otherwise the worksheet named like the table is used.</summary>
    public string? ImportWorksheet => !ImportOptions.Batch && CreatedTable is { } created && created.IsFor(ImportPath, ImportTable) ? created.Sheet : null;

    public string? ProcedureTab { get; set; }
    public string ProcedureSearch { get; set; } = "";
    public string ExportTab { get; set; } = "Table";
    /// <summary>The Excel writer: "standard", "formatted" or "mini". The application remembers it.</summary>
    public string ExcelExportMode
    {
        get;
        set
        {
            value = value is "formatted" or "mini" ? value : "standard";
            if (field == value) return;
            field = value;
            ExcelExportModeChanged?.Invoke(value);
        }
    } = "standard";
    public event Action<string>? ExcelExportModeChanged;
    /// <summary>Exports without a choice of their own are formatted too.</summary>
    public bool FormattedExcel => ExcelExportMode == "formatted";
    /// <summary>The look of formatted workbooks. The application remembers it.</summary>
    public ExcelStyle ExcelStyle
    {
        get;
        set
        {
            if (!Enum.IsDefined(value)) value = ExcelStyle.Compact;
            if (field == value) return;
            field = value;
            ExcelStyleChanged?.Invoke(value);
        }
    }
    public event Action<ExcelStyle>? ExcelStyleChanged;
    /// <summary>Null exports a plain workbook.</summary>
    public ExcelStyle? ExportStyle => FormattedExcel ? ExcelStyle : null;
    public string ExportSearch { get; set; } = "";
    // Empty until the connection page decides between the saved list and a new connection.
    public string ConnectionTab { get; set; } = "";
    public string NewConnectionTab { get; set; } = "SqlServer";
    /// <summary>Opens the new connection read-only.</summary>
    public bool NewReadOnly { get; set; }
    public string Server { get; set; } = "(local)";
    public string Authentication { get; set; } = "Windows";
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    public string SqlitePath
    {
        get;
        set
        {
            // What was found out about one file does not hold for another.
            if (field != value && encryptionDetected) SqliteEncrypted = false;
            field = value;
        }
    } = "";
    public string SqlitePassword { get; set; } = "";
    /// <summary>Shows the password of a new SQLite connection. Turning it off also forgets the password.</summary>
    public bool SqliteEncrypted
    {
        get;
        set { field = value; encryptionDetected = false; if (!value) SqlitePassword = ""; }
    }
    private bool encryptionDetected;
    /// <summary>Asks for the password of the current file only.</summary>
    internal void DetectEncrypted(bool encrypted) { SqliteEncrypted = encrypted; encryptionDetected = encrypted; }
    public int SelectedConnectionId { get; set; }
    public string ConnectionString { get; set; } = "";
    public string QueryTable { get; set; } = "";
    /// <summary>The open SQL queries. <see cref="Sql"/> is the text of the one shown.</summary>
    internal Services.Shared.SqlQueryTabs Queries { get; init; } = new();
    public string Sql { get => Queries.Active.Sql; set => Queries.Active.Sql = value; }

    public string ImportTable { get; set; } = "";
    public string ImportPath { get => ImportOptions.Path; set => ImportOptions.Path = value; }
    public string ImportFolder { get => ImportOptions.Folder; set => ImportOptions.Folder = value; }
}

public sealed class SelectableObject(string name, string kind)
{
    public string Name { get; } = name;
    public string Kind { get; } = kind;
    public DBUtil.DefinitionObject? DefinitionObject { get; init; }
    public string? TableSchema { get; init; }
    public string? Schema => DefinitionObject?.Schema ?? TableSchema;
    // SQLite reports every object in "main", which tells the user nothing.
    public bool HideSchema { get; init; }
    public string DisplayName => HideSchema || string.IsNullOrEmpty(Schema) ? Name : Schema + "." + Name;
    private static long selections;
    public bool Selected
    {
        get;
        set
        {
            if (value && !field) SelectionOrder = Interlocked.Increment(ref selections);
            field = value;
        }
    }
    /// <summary>Selected procedures run from the lowest to the highest. Starts as the order in which the objects were selected.</summary>
    public long SelectionOrder { get; set; }
    public Services.Shared.ExportSettings Export { get; set; } = new();
}
