using System.Diagnostics;
using DataPieCore;
using DataPieMaui.Services.Shared;

namespace DataPieMaui.Services;

/// <summary>Composes the workspace and coordinates navigation and native-window lifecycle.</summary>
public sealed class WorkspaceController
{
    public WorkspaceContext Context { get; }
    internal WorkspaceTabs Tabs { get; }
    public DatabaseConversionService Conversion { get; }
    public bool IsOperationRunning => Context.Operations.IsRunning;
    public bool CanClose => Context.Dialogs.Current is { } dialog ? dialog.Form is not IDialogTask task || task.CanClose : !IsOperationRunning;
    public event Action? Changed
    {
        add => Context.Changed += value;
        remove => Context.Changed -= value;
    }

    public WorkspaceController(IDesktopServices desktop, string storePath)
        : this(desktop, storePath, new WorkspaceTabs()) { }

    internal WorkspaceController(IDesktopServices desktop, string storePath, WorkspaceTabs tabs)
    {
        Tabs = tabs;
        Context = new WorkspaceContext(desktop, storePath);
        Conversion = new DatabaseConversionService(Context);
        Context.Structure.HasOpenEditors = () => Tabs.Items.Any(tab => tab.Editor != null);
    }

    public void Navigate(string section)
    {
        if (Context.State.Busy || Context.Dialogs.Current != null) return;
        string previous = Context.Section;
        Context.Section = section == "About" || section == "Connections" || Context.State.IsConnected
            ? section : "Connections";
        // A running read still reports its progress and result.
        if (Context.Section != previous && !IsOperationRunning) Context.State.ClearStatus();
        Tabs.Activate(null);
        Context.Notify();
    }

    /// <summary>Shows the editor of the table, in its own tab. Called inside the shared operation gate.</summary>
    internal async Task OpenTableEditorAsync(DBUtil.TableStruct table, Stopwatch watch)
    {
        var connection = Context.Database.Connection!;
        watch.Start();
        if (Tabs.TryActivateEditor(connection.ConnectionString, connection.DatabaseType, table.TableSchemaName, table.Name)) return;
        string label = Context.State.Connection;
        var session = await Task.Run(() => TableEditorSession.Open(connection.ConnectionString, connection.DatabaseType, table.TableSchemaName, table.Name, countOnDemand: true));
        await Context.Desktop.ShowTableEditorAsync(session, label);
    }

    public void NotifyCloseBlocked()
    {
        if (Context.Dialogs.Current?.Form is DefinitionEditorSession editor)
        {
            editor.RequestClose();
            Context.Notify();
            return;
        }
        if (Context.Dialogs.Current?.Form is NewDefinitionForm { Running: false } draft)
        {
            draft.RequestClose();
            Context.Notify();
            return;
        }
        if (Context.State.Converting) _ = Conversion.CancelConversion();
        else Context.State.SetStatus("An operation is running. Please wait until it finishes before closing the window.",
            "操作正在运行，请等待完成后再关闭窗口。");
    }
}
