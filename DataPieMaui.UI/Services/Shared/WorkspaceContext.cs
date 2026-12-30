using DataPieCore;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

/// <summary>State and shared capabilities owned by one desktop workspace, not by a rendered page.</summary>
public sealed class WorkspaceContext
{
    internal bool ConnectionsInitialized { get; set; }
    internal ConnectionStore ConnectionStore => connectionStore ??= new ConnectionStore(StorePath);
    private ConnectionStore? connectionStore;

    internal DatabaseOperations Database { get; } = new();
    internal IDesktopServices Desktop { get; }
    internal string StorePath { get; }
    public WorkspaceState State { get; } = new();
    public SqlWorkbenchState SqlWorkbench { get; } = new();
    public WorkspaceForm Form { get; }
    public ObjectBrowserState ObjectBrowser { get; } = new();
    public PanelLayout Panels { get; } = new();
    public WorkspaceDialogs Dialogs { get; } = new();
    /// <summary>Results of the SQL query shown in the editor.</summary>
    public QueryResultSession Results => SqlWorkbench.Queries.Active.Results;
    public QueryResultSession ObjectResults { get; } = new();
    public WorkspaceOperationRunner Operations { get; }
    public ConnectionActionService ConnectionActions { get; }
    public QueryPreviewService Preview { get; }
    public DefinitionService Definitions { get; }
    public TableActionService TableActions { get; }
    internal BatchImportSessions BatchImports { get; } = new();
    public TableStructureService Structure { get; }
    public LogShrinkService LogShrink { get; }
    public DateRepairService DateRepair { get; }
    public BatchedChangeService Batches { get; }
    public ServerToolsService ServerTools { get; }
    public ProcedureActionService ProcedureActions { get; }
    public ExportService Exporting { get; }
    internal ExportPlanService ExportPlans { get; }
    public SqlHistoryService SqlHistory { get; }
    public SavedSqlService SavedSql { get; }
    public SqlRunService SqlRuns { get; }
    public SqlObjectService SqlObjects { get; }
    public SqlFileService SqlFiles { get; }
    public SqlCompletionService SqlCompletion { get; }
    public SqlDraftService SqlDrafts { get; }
    public string Section { get; internal set; } = "Connections";
    public IReadOnlyList<Dbinfo> Connections { get; internal set; } = [];
    public IReadOnlyList<string> Databases { get; internal set; } = [];
    public List<SelectableObject> Exports { get; } = [];
    public List<SelectableObject> Procedures { get; } = [];
    public event Action? Changed;

    public WorkspaceContext(IDesktopServices desktop, string storePath)
    {
        Desktop = new ReportedPickers(desktop, State);
        StorePath = storePath;
        Form = new() { Queries = SqlWorkbench.Queries };
        Operations = new WorkspaceOperationRunner(State, Dialogs);
        Operations.ReadCompleted += Notify;
        ConnectionActions = new ConnectionActionService(this);
        Preview = new QueryPreviewService(this);
        Definitions = new DefinitionService(this);
        TableActions = new TableActionService(this);
        Structure = new TableStructureService(this);
        LogShrink = new LogShrinkService(this);
        DateRepair = new DateRepairService(this);
        ServerTools = new ServerToolsService(this);
        Batches = new BatchedChangeService(this);
        ProcedureActions = new ProcedureActionService(this);
        Exporting = new ExportService(this);
        ExportPlans = new ExportPlanService(this, Exporting);
        SavedSql = new SavedSqlService(this);
        SqlHistory = new SqlHistoryService(this);
        SqlRuns = new SqlRunService(this);
        SqlObjects = new SqlObjectService(this);
        SqlFiles = new SqlFileService(this);
        SqlCompletion = new SqlCompletionService(this);
        SqlDrafts = new SqlDraftService(this);
        State.Changed += Notify;
        Dialogs.Changed += Notify;
    }

    internal async Task RefreshSchemaAsync()
    {
        await Database.ConnectAsync(Database.Connection!);
        LoadExportObjects(preserveSelection: true);
        if (!Database.Schema!.Tables.Any(t => TableSelection.Key(t, Database.Connection!.DatabaseType) == Form.ImportTable)) Form.ImportTable = "";
        if (!Database.Schema.Tables.Any(t => TableSelection.Key(t, Database.Connection!.DatabaseType) == Form.QueryTable)) Form.QueryTable = "";
        Notify();
    }

    /// <summary>Reads the objects again after a change that is already done. Explains a failure and returns false.</summary>
    internal async Task<bool> RefreshAfterChangeAsync(string title, string done, string chineseDone)
    {
        try { await RefreshSchemaAsync(); return true; }
        catch (Exception ex)
        {
            await Dialogs.AlertAsync(title, done + ", but refreshing the objects failed. Reconnect to reload them. " + ex.Message,
                chineseDone, chineseDone + "，但刷新对象失败，请重新连接。" + ex.Chinese());
            return false;
        }
    }

    internal void LoadExportObjects(bool preserveSelection)
    {
        var selected = Exports.Where(x => preserveSelection && x.Selected)
            .Select(x => (x.Kind, x.Schema, x.Name)).ToHashSet();
        var settings = Exports.Where(_ => preserveSelection).ToDictionary(x => (x.Kind, x.Schema, x.Name), x => x.Export);
        // Fields may have changed.
        foreach (var item in settings.Values) item.Available = null;
        if (!preserveSelection) ExportPlans.Reset();
        bool sqlite = Database.Connection!.DatabaseType == DatabaseTypes.SQLite;
        Exports.Clear();
        Exports.AddRange(Database.Schema!.Tables.Select(table => new SelectableObject(table.Name, "Table")
        {
            TableSchema = table.TableSchemaName,
            HideSchema = sqlite,
            Selected = selected.Contains(("Table", table.TableSchemaName, table.Name))
        }));
        Exports.AddRange(Database.Schema.DefinitionObjects.Where(o => o.Kind == "View").Select(o => new SelectableObject(o.Name, o.Kind)
        {
            DefinitionObject = o,
            HideSchema = sqlite,
            Selected = selected.Contains((o.Kind, o.Schema, o.Name))
        }));
        foreach (var item in Exports) if (settings.TryGetValue((item.Kind, item.Schema, item.Name), out var kept)) item.Export = kept;
    }

    internal void ClearResults()
    {
        SqlWorkbench.Queries.ClearResults();
        ObjectResults.Set(null);
    }

    internal void Notify() => Changed?.Invoke();
}
