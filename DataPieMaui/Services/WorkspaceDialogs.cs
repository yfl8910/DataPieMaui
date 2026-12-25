namespace DataPieMaui.Services;

public sealed record WorkspaceDialog(string Title, string Message, string Accept, bool CanCancel, string? Sql = null, Shared.DefinitionEditorSession? Editor = null, Shared.ProcedureExecutionSession? Procedure = null, Shared.TableImportOptions? TableImport = null, string? ChineseTitle = null, string? ChineseMessage = null, string? ChineseAccept = null, Shared.BackupOption? Backup = null, Shared.StructureForm? Structure = null, bool Danger = false, string Cancel = "Cancel", string ChineseCancel = "取消", Shared.RestoreForm? Restore = null, Shared.LogShrinkForm? LogShrink = null, Shared.BatchedChangeSession? Batched = null, Shared.ServerBackupForm? ServerBackup = null, Shared.TableSpaceForm? TableSpace = null, Shared.SavedSqlForm? SavedSql = null, Shared.SavedSqlEditForm? SavedSqlEdit = null);

public sealed class WorkspaceDialogs
{
    private TaskCompletionSource<bool>? completion;
    private WorkspaceDialog? unavailable;
    public WorkspaceDialog? Current { get; private set; }
    public event Action? Changed;

    public Task<bool> ConfirmAsync(string title, string message, string accept, string? chineseTitle = null, string? chineseMessage = null, string? chineseAccept = null, string? sql = null, Shared.BackupOption? backup = null, bool danger = false, string cancel = "Cancel", string chineseCancel = "取消")
        => ShowAsync(new(title, message, accept, true, Sql: sql, ChineseTitle: chineseTitle, ChineseMessage: chineseMessage, ChineseAccept: chineseAccept, Backup: backup, Danger: danger, Cancel: cancel, ChineseCancel: chineseCancel));
    public Task<bool> ShowTableImportAsync(Shared.TableImportOptions options) => ShowAsync(new("Import file", "", "Import file", true, TableImport: options, ChineseTitle: "导入文件"));
    public Task<bool> ShowStructureAsync(Shared.StructureForm form) => ShowAsync(new(form.Title, "", "Review SQL", true, Structure: form, ChineseTitle: form.ChineseTitle));
    public Task<bool> ShowRestoreAsync(Shared.RestoreForm form) => ShowAsync(new("Restore from backup", "", "Restore", true, Restore: form, ChineseTitle: "从备份恢复"));
    public Task<bool> ShowLogShrinkAsync(Shared.LogShrinkForm form) => ShowAsync(new("Shrink log · " + form.Status.Database, "", "Start", true, LogShrink: form, ChineseTitle: "收缩日志 · " + form.Status.Database));
    public Task<bool> AlertAsync(string title, string message, string? chineseTitle = null, string? chineseMessage = null)
        => ShowAsync(new(title, message, "OK", false, ChineseTitle: chineseTitle, ChineseMessage: chineseMessage, ChineseAccept: "确定"));
    public Task<bool> ShowServerBackupAsync(Shared.ServerBackupForm form) => ShowAsync(new(form.Result == null ? "Back up database · " + form.Plan.Database : "Backup completed", "", "Back up", true, ServerBackup: form, ChineseTitle: form.Result == null ? "备份数据库 · " + form.Plan.Database : "备份完成"));
    public Task<bool> ShowTableSpaceAsync(Shared.TableSpaceForm form) => ShowAsync(new("Table sizes · " + form.Space.Database, "", "Close", true, TableSpace: form, ChineseTitle: "表空间 · " + form.Space.Database));
    public Task<bool> ShowSavedSqlAsync(Shared.SavedSqlForm form) => ShowAsync(new("Saved SQL", "", "Run", true, SavedSql: form, ChineseTitle: "常用 SQL"));
    public Task<bool> ShowSavedSqlEditAsync(Shared.SavedSqlEditForm form) => ShowAsync(new(form.Item == null ? "Save SQL" : "Edit saved SQL", "", "Save", true, SavedSqlEdit: form, ChineseTitle: form.Item == null ? "保存为常用 SQL" : "修改常用 SQL"));
    public Task<bool> ShowBatchedAsync(Shared.BatchedChangeSession session) => ShowAsync(new("Run in batches · " + session.Database, "", "Close", false, Batched: session, ChineseTitle: "分批执行 · " + session.Database));
    public Task<bool> ShowProcedureAsync(Shared.ProcedureExecutionSession session) => ShowAsync(new("Run with parameters", "", "Close", false, Procedure: session, ChineseTitle: "带参数运行"));

    public Task<bool> ShowDefinitionAsync(string title, string sql, string notice, Shared.DefinitionEditorSession? editor = null, string? chineseNotice = null) => ShowAsync(new(title, notice, "Close", false, sql, editor, ChineseMessage: chineseNotice, ChineseAccept: "关闭"));

    private Task<bool> ShowAsync(WorkspaceDialog dialog)
    {
        if (completion != null) throw new InvalidOperationException("Another dialog is already open.");
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        completion = pending;
        Current = dialog;
        if (dialog.Editor is { } editor) editor.BecameIdle += CompleteUnavailable;
        if (dialog.Procedure is { } procedure) procedure.BecameIdle += CompleteUnavailable;
        if (dialog.Batched is { } batched) batched.BecameIdle += CompleteUnavailable;
        Changed?.Invoke();
        return pending.Task;
    }

    public void Complete(bool accepted)
    {
        var pending = completion;
        if (Current?.Editor is { } editor) editor.BecameIdle -= CompleteUnavailable;
        if (Current?.Procedure is { } procedure) procedure.BecameIdle -= CompleteUnavailable;
        if (Current?.Batched is { } batched) batched.BecameIdle -= CompleteUnavailable;
        unavailable = null;
        completion = null;
        Current = null;
        Changed?.Invoke();
        pending?.TrySetResult(accepted);
    }

    // A stale render or a disappearing WebView must not dismiss a newer dialog,
    // or release the operation gate while a database command is still running.
    public bool TryCancelUnavailable(WorkspaceDialog expected)
    {
        if (!ReferenceEquals(Current, expected)) return false;
        if (expected.Editor?.Saving == true || expected.Procedure?.Running == true || expected.Batched?.Running == true)
        {
            unavailable = expected;
            return false;
        }
        Complete(false);
        return true;
    }
    private void CompleteUnavailable()
    {
        if (unavailable is { } dialog) TryCancelUnavailable(dialog);
    }
}
