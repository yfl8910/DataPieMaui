using DataPieCore;

namespace DataPieMaui.Services.Shared;

internal sealed class WorkspaceTab
{
    public QueryResultSession? Preview { get; init; }
    public TableEditorSession? Editor { get; init; }
    public DataAnalysisSession? Analysis { get; init; }
    public string ConnectionLabel { get; init; } = "";
    public bool IsBusy => Editor?.IsBusy == true || Analysis?.Busy == true;
    public bool HasDraft => Editor?.HasDraft == true;

    public void Release()
    {
        Preview?.Current?.CancelCapture();
        Editor?.Dispose();
    }
}

internal sealed class WorkspaceTabs
{
    private readonly List<WorkspaceTab> tabs = [];
    public IReadOnlyList<WorkspaceTab> Items => tabs;
    public WorkspaceTab? Active { get; private set; }
    public bool HasPendingEdits => tabs.Any(tab => tab.HasDraft || tab.IsBusy);
    public event Action? Changed;

    public void ShowPreview(QueryResultSession session)
    {
        var tab = tabs.Find(tab => ReferenceEquals(tab.Preview, session));
        if (tab == null)
        {
            tab = new() { Preview = session };
            tabs.Add(tab);
        }
        Activate(tab);
    }

    public void ShowEditor(TableEditorSession session, string connectionLabel)
    {
        var existing = tabs.Find(tab => tab.Editor?.MatchesSource(session) == true);
        if (existing != null)
        {
            if (!ReferenceEquals(existing.Editor, session)) session.Dispose();
            Activate(existing);
            return;
        }
        var tab = new WorkspaceTab { Editor = session, ConnectionLabel = connectionLabel };
        tabs.Add(tab);
        Activate(tab);
    }

    public void ShowAnalysis(DataAnalysisSession session)
    {
        var existing = tabs.Find(tab => tab.Analysis?.Source.MatchesSource(session.Source) == true);
        if (existing != null) { Activate(existing); return; }
        var tab = new WorkspaceTab { Analysis = session };
        tabs.Add(tab);
        Activate(tab);
    }

    public void Activate(WorkspaceTab? tab)
    {
        Active = tab;
        Changed?.Invoke();
    }

    public bool TryActivateEditor(string connection, string provider, string schema, string name)
    {
        var tab = tabs.Find(tab => tab.Editor?.MatchesSource(connection, provider, schema, name) == true);
        if (tab == null) return false;
        Activate(tab);
        return true;
    }

    public void Close(WorkspaceTab tab, bool discardDraft)
    {
        if (tab.IsBusy || (tab.HasDraft && !discardDraft)) return;
        int index = tabs.IndexOf(tab);
        if (index < 0) return;
        tabs.RemoveAt(index);
        if (ReferenceEquals(Active, tab))
            Active = tabs.Count == 0 ? null : tabs[Math.Min(index, tabs.Count - 1)];
        tab.Release();
        Changed?.Invoke();
    }

    public void Release()
    {
        foreach (var tab in tabs) tab.Release();
        tabs.Clear();
        Active = null;
        Changed?.Invoke();
    }
}
