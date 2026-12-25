using DataPieMaui.Services.Shared;

namespace DataPieMaui.Services;

/// <summary>Composes the workspace and coordinates navigation and native-window lifecycle.</summary>
public sealed class WorkspaceController
{
    public WorkspaceContext Context { get; }
    internal WorkspaceTabs Tabs { get; }
    public DatabaseConversionService Conversion { get; }
    public bool IsOperationRunning => Context.Operations.IsRunning;
    public bool CanClose => Context.Dialogs.Current?.Procedure is { } procedure ? !procedure.Running : Context.Dialogs.Current?.Batched is { } batched ? !batched.Running : Context.Dialogs.Current?.Editor is { } editor
        ? !editor.Saving && !editor.Dirty
        : !IsOperationRunning || Context.Dialogs.Current != null;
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
        Context.Section = section == "About" || section == "Connections" || Context.State.IsConnected
            ? section : "Connections";
        Tabs.Activate(null);
        Context.Notify();
    }


    public void NotifyCloseBlocked()
    {
        if (Context.Dialogs.Current?.Editor is { } editor)
        {
            editor.RequestClose();
            Context.Notify();
            return;
        }
        if (Context.State.Converting) _ = Conversion.CancelConversion();
        else Context.State.SetStatus("An operation is running. Please wait until it finishes before closing the window.",
            "操作正在运行，请等待完成后再关闭窗口。");
    }
}
