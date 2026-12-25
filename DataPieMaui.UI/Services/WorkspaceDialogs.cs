namespace DataPieMaui.Services;

/// <summary>A form shown in its own dialog. WorkspaceDialogView lists the component that shows each form.</summary>
public interface IDialogForm
{
    string Title { get; }
    string ChineseTitle { get; }
}

/// <summary>Dialog content that runs a database command. The dialog stays open until the command ends.</summary>
public interface IDialogTask
{
    bool Running { get; }
    /// <summary>Whether the window can close now without losing anything.</summary>
    bool CanClose => !Running;
    event Action? BecameIdle;
}

public sealed record WorkspaceDialog(string Title, string Message, string Accept, bool CanCancel, string? ChineseTitle = null, string? ChineseMessage = null, string? ChineseAccept = null,
    string? Sql = null, Shared.BackupOption? Backup = null, bool Danger = false, string Cancel = "Cancel", string ChineseCancel = "取消", object? Form = null);

public sealed class WorkspaceDialogs
{
    private TaskCompletionSource<bool>? completion;
    private WorkspaceDialog? unavailable;
    public WorkspaceDialog? Current { get; private set; }
    public event Action? Changed;

    public Task<bool> ConfirmAsync(string title, string message, string accept, string? chineseTitle = null, string? chineseMessage = null, string? chineseAccept = null, string? sql = null, Shared.BackupOption? backup = null, bool danger = false, string cancel = "Cancel", string chineseCancel = "取消")
        => OpenAsync(new(title, message, accept, true, Sql: sql, ChineseTitle: chineseTitle, ChineseMessage: chineseMessage, ChineseAccept: chineseAccept, Backup: backup, Danger: danger, Cancel: cancel, ChineseCancel: chineseCancel));
    public Task<bool> AlertAsync(string title, string message, string? chineseTitle = null, string? chineseMessage = null)
        => OpenAsync(new(title, message, "OK", false, ChineseTitle: chineseTitle, ChineseMessage: chineseMessage, ChineseAccept: "确定"));

    public Task<bool> ShowDefinitionAsync(string title, string sql, string notice, Shared.DefinitionEditorSession? editor = null, string? chineseNotice = null) => OpenAsync(new(title, notice, "Close", false, Sql: sql, Form: editor, ChineseMessage: chineseNotice, ChineseAccept: "关闭"));

    /// <summary>Shows a form. The result is true when the user accepts it.</summary>
    public Task<bool> ShowAsync(IDialogForm form) => OpenAsync(new(form.Title, "", "", true, ChineseTitle: form.ChineseTitle, Form: form));

    private Task<bool> OpenAsync(WorkspaceDialog dialog)
    {
        if (completion != null) throw new InvalidOperationException("Another dialog is already open.");
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        completion = pending;
        Current = dialog;
        if (dialog.Form is IDialogTask task) task.BecameIdle += CompleteUnavailable;
        Changed?.Invoke();
        return pending.Task;
    }

    public void Complete(bool accepted)
    {
        var pending = completion;
        if (Current?.Form is IDialogTask task) task.BecameIdle -= CompleteUnavailable;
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
        if (expected.Form is IDialogTask { Running: true })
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
