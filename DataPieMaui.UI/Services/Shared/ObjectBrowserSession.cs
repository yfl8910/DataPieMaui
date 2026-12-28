using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>The object page while it is shown: the selected object, its preview and structure, and what can be done with it.</summary>
public sealed class ObjectBrowserSession(WorkspaceController workspace) : WorkspacePageActions(workspace.Context), IDisposable
{
    private int selectionVersion;
    private bool disposed;
    private Task previewTask = Task.CompletedTask;
    private CancellationTokenSource? previewCancellation;
    private DbSchema? boundSchema;

    public DefinitionObject? Selected { get => Context.ObjectBrowser.Selected; private set => Context.ObjectBrowser.Selected = value; }
    public QueryResultSnapshot? Preview { get; private set; }
    public Exception? PreviewError { get; private set; }
    public bool PreviewRunning => !previewTask.IsCompleted;
    /// <summary>Whether an import or export waits for the preview.</summary>
    public bool AwaitingPreview { get; private set; }
    public bool ShowStructure { get; private set; }
    public bool ShowIndexes { get; set; }
    public IReadOnlyList<Column> Columns { get; private set; } = [];
    public IReadOnlyList<TableIndex> Indexes { get; private set; } = [];

    /// <summary>Starts again after connecting to another database or reading its objects again.</summary>
    public async Task BindAsync()
    {
        if (ReferenceEquals(boundSchema, Database.Schema)) return;
        boundSchema = Database.Schema;
        Context.ObjectBrowser.Bind(boundSchema);
        selectionVersion++;
        previewCancellation?.Cancel();
        ClearDetails();
        if (Selected is { } item) await SelectAsync(item);
    }

    public void Dispose()
    {
        disposed = true;
        previewCancellation?.Cancel();
    }

    private void ClearDetails()
    {
        Columns = []; ShowStructure = false; Preview = null; PreviewError = null;
    }

    public Task RefreshAsync() => RunAsync("Refresh objects", async watch =>
    {
        watch.Start();
        await Context.RefreshSchemaAsync();
        Context.ObjectBrowser.Bind(Database.Schema);
        Selected = null;
        ClearDetails();
    });

    // Selection and preview

    public Task SelectAsync(DefinitionObject item) => SelectAsync(item, reload: false);

    // The first click usually starts the preview. A double-click can also arrive on its own.
    public Task PreviewOnDoubleClickAsync(DefinitionObject item)
        => item.Kind is not ("Table" or "View") || (Selected == item && Preview != null)
            ? Task.CompletedTask : SelectAsync(item);

    private Task SelectAsync(DefinitionObject item, bool reload)
    {
        if (State.Busy || disposed) return Task.CompletedTask;
        if (!reload && Selected == item && PreviewRunning) return previewTask;
        previewCancellation?.Cancel();
        int version = ++selectionVersion;
        Context.ObjectBrowser.Bind(Database.Schema);
        Selected = item;
        ClearDetails();
        if (item.Kind is not ("Table" or "View")) return Task.CompletedTask;
        var connection = Database.Connection!;
        var cancellation = new CancellationTokenSource();
        previewCancellation = cancellation;
        return previewTask = LoadPreviewAsync(item, connection, version, previewTask, cancellation);
    }

    private async Task LoadPreviewAsync(DefinitionObject item, DatabaseConnectionInfo connection, int version, Task previous,
        CancellationTokenSource cancellation)
    {
        bool IsCurrent() => !disposed && version == selectionVersion && Selected == item;
        try
        {
            await previous;
            if (cancellation.IsCancellationRequested || disposed || version != selectionVersion || !ReferenceEquals(connection, Database.Connection)) return;
            await Context.Operations.RunReadAsync("Select object", async watch =>
            {
                watch.Start();
                try
                {
                    var result = await Task.Run(() =>
                    {
                        string name = SqlName(item, connection.DatabaseType);
                        string sql = connection.DatabaseType == DatabaseTypes.SqlServer ? "SELECT TOP 101 * FROM " + name : "SELECT * FROM " + name + " LIMIT 101";
                        return QueryPreview.Load(connection.ConnectionString, connection.DatabaseType,
                            sql, 100, cancellation.Token, commandTimeout: 30, bounded: true);
                    });
                    if (IsCurrent()) Preview = new QueryResultSnapshot(result, State.Connection, TableSelection.Label(item, Type));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }, reportFailure: ex => { if (IsCurrent()) PreviewError = ex; });
        }
        finally
        {
            if (ReferenceEquals(previewCancellation, cancellation)) previewCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task ReloadPreviewAsync()
    {
        if (Selected is not { Kind: "Table" } item) return;
        string status = State.Status;
        string? chineseStatus = State.ChineseStatus;
        await SelectAsync(item, reload: true);
        if (!disposed && Selected == item && PreviewError == null) State.SetStatus(status, chineseStatus);
    }

    // Tables

    private static string SqlName(DefinitionObject item, string type) => TableSelection.SqlName(item.Schema, item.Name, type);

    private TableStruct SelectedTable()
    {
        if (Selected is not { Kind: "Table" } item) throw new UserException("Select a table.", "请选择表。");
        return Database.Schema!.Tables.SingleOrDefault(t => t.Name == item.Name && (Type != DatabaseTypes.SqlServer || t.TableSchemaName == item.Schema))
            ?? throw new UserException("The table is no longer available. Refresh the schema.", "此表已不可用，请刷新数据库结构。");
    }

    public Task ImportSelectedTableAsync() => AfterPreviewAsync(async table =>
    {
        var target = Selected;
        await Context.TableActions.ImportAsync(table);
        if (!disposed && Selected == target) await ReloadPreviewAsync();
    });

    public Task ExportSelectedTableAsync() => AfterPreviewAsync(Context.TableActions.ExportExcelAsync);

    private async Task AfterPreviewAsync(Func<TableStruct, Task> action)
    {
        if (AwaitingPreview || State.Busy || disposed || Selected is not { Kind: "Table" }) return;
        var target = SelectedTable();
        int version = selectionVersion;
        if (PreviewRunning)
        {
            AwaitingPreview = true;
            try { await previewTask; }
            finally { AwaitingPreview = false; }
        }
        if (!disposed && version == selectionVersion) await action(target);
    }

    public Task EditSelectedTableAsync() => Context.Operations.RunReadAsync("Open table editor", async watch =>
    {
        if (Selected is { Kind: "Table" }) await workspace.OpenTableEditorAsync(SelectedTable(), watch);
    });

    public async Task ClearSelectedTableAsync()
    {
        await Context.TableActions.ClearAsync(SelectedTable());
        await ReloadPreviewAsync();
    }

    public async Task DropSelectedTableAsync()
    {
        var table = SelectedTable();
        await Context.TableActions.DropAsync(table);
        if (Database.Schema!.Tables.Any(t => t.Name == table.Name && (Type != DatabaseTypes.SqlServer || t.TableSchemaName == table.TableSchemaName))) return;
        Selected = null;
        ClearDetails();
    }

    /// <summary>The date that SQLite could not read for the preview, or null.</summary>
    public string? UnreadableDate => Type == DatabaseTypes.SQLite && Selected is { Kind: "Table" } && PreviewError is { } error ? DatabaseMessages.UnreadableDate(error) : null;

    public async Task RepairDatesAsync()
    {
        if (State.Busy || disposed || Selected is not { Kind: "Table" }) return;
        var table = SelectedTable();
        WatchEditors();
        if (await Context.DateRepair.RunAsync(table)) await ReloadPreviewAsync();
    }

    private void WatchEditors()
    {
        var connection = Database.Connection!;
        Context.Structure.IsEditing = target => workspace.Tabs.Items.Any(tab => tab.Editor?.MatchesSource(connection.ConnectionString, connection.DatabaseType, target.TableSchemaName, target.Name) == true);
    }

    public async Task ShowSpaceAsync()
    {
        if (await Context.ServerTools.ShowSpaceAsync() is not { } table || disposed) return;
        // The list may be older than the sizes.
        if (Database.Schema!.Tables.Any(t => t.Name == table.Name && t.TableSchemaName == table.Schema)) await SelectAsync(table);
        else await Dialogs.AlertAsync("Table sizes", "This table is not in the list yet. Refresh the objects first.", "表空间", "对象列表中还没有这张表，请先刷新。");
    }

    // Views, procedures and SQL

    public Task QuerySelectedViewAsync() => Selected is { Kind: "View" } item ? Context.Preview.PreviewObjectAsync(item) : Task.CompletedTask;
    public Task RunSelectedProcedureAsync() => Selected is { Kind: "Procedure" } item ? Context.ProcedureActions.RunSingleAsync(item) : Task.CompletedTask;

    public Task ShowDefinitionAsync() => RunAsync("Read definition", async watch =>
    {
        if (Selected is not { Kind: "View" or "Procedure" } item || Database.Schema?.DefinitionObjects.Contains(item) != true) return;
        watch.Start();
        var definition = await Task.Run(() => { using var access = Database.OpenAccess(); return ((IDefinitionReader)access).ReadDefinition(item); });
        watch.Stop();
        await Dialogs.ShowDefinitionAsync(TableSelection.Label(item, Type), definition.Sql, definition.Notice, chineseNotice: definition.ChineseNotice);
    });

    /// <summary>Shows a SELECT of the object on the query page.</summary>
    public void OpenSql()
    {
        if (Context.Operations.IsRunning || Selected is not { Kind: "Table" or "View" } item) return;
        var workbench = Context.SqlWorkbench;
        try { workbench.Queries.Open("SELECT * FROM " + SqlName(item, Type)); }
        catch (TooManyQueriesException ex) { _ = Dialogs.AlertAsync("Open query", ex.Message, "打开查询", ex.ChineseMessage); return; }
        if (item.Kind == "Table") Context.Form.QueryTable = TableSelection.Key(SelectedTable(), Type);
        workbench.SelectedObject = item.Kind == "Table" ? "table:" + Context.Form.QueryTable : "view:" + item.Schema + "." + item.Name;
        workbench.DesignerOpen = false;
        workbench.Tab = "results";
        workspace.Navigate("Query");
    }

    // Structure

    public Task ToggleStructureAsync() => Context.Operations.RunReadAsync("Read table structure", async watch =>
    {
        watch.Start();
        if (ShowStructure) { ShowStructure = false; return; }
        await LoadStructureAsync();
    });

    private async Task LoadStructureAsync()
    {
        if (Selected is not { Kind: "Table" } item) return;
        var table = SelectedTable();
        int version = selectionVersion;
        var structure = Context.Structure.Open(table);
        IReadOnlyList<Column> loaded;
        if (Type == DatabaseTypes.SQLite) loaded = await Task.Run(() => { using var access = (SQLiteDbAccess)Database.OpenAccess(); return access.ReadSchemaColumns(item.Name); });
        else
        {
            await Database.EnsureColumnsAsync(table);
            loaded = table.Columns;
        }
        var found = await Task.Run(structure.ReadIndexes);
        if (version == selectionVersion && Selected == item) { Columns = loaded; Indexes = found; ShowStructure = true; }
    }

    public Task EditColumnAsync(Column? column) => ChangeStructureAsync(table =>
        Context.Structure.EditAsync(table, StructureForm.ForColumn(TableSelection.Label(table, Type), Type, column)));
    public Task AddIndexAsync() => ChangeStructureAsync(table =>
        Context.Structure.EditAsync(table, new StructureForm { Table = TableSelection.Label(table, Type), DatabaseType = Type, IsIndex = true, Columns = Columns }));
    public Task DropColumnAsync(Column column) => ChangeStructureAsync(table =>
        Context.Structure.DropAsync(table, $"Delete column {column.Name}", $"删除字段 {column.Name}", structure => structure.DropColumn(column.Name)));
    public Task DropIndexAsync(TableIndex index) => ChangeStructureAsync(table =>
        Context.Structure.DropAsync(table, $"Delete index {index.Name}", $"删除索引 {index.Name}", structure => structure.DropIndex(index)));

    private async Task ChangeStructureAsync(Func<TableStruct, Task<bool>> change)
    {
        if (State.Busy || disposed || Selected is not { Kind: "Table" } item) return;
        var table = SelectedTable();
        var connection = Database.Connection!;
        WatchEditors();
        if (!await change(table) || disposed || !ReferenceEquals(connection, Database.Connection)) return;
        // The refresh cleared the selection. Return to the same table and list.
        boundSchema = Database.Schema;
        Context.ObjectBrowser.Bind(boundSchema);
        Selected = item;
        await ReloadPreviewAsync();
        if (disposed || Selected != item) return;
        try { await LoadStructureAsync(); }
        catch (Exception ex) { await Dialogs.AlertAsync("Read table structure failed", ex.Message, "读取表结构失败", ex.Chinese()); }
    }
}
