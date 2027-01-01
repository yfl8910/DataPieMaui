using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

// One dialog owns one draft. It is discarded when the dialog closes; no global SQL cache.
public sealed class DefinitionEditorSession(
    DefinitionObject target, ObjectDefinition original, string database,
    Func<ObjectDefinition, string, Task<ObjectDefinition>> save,
    Func<string, string>? prepare = null) : IDialogTask
{
    public DefinitionObject Target { get; } = target;
    // Only SQLite supplies its own validator; its schema is always "main".
    public string TargetName => prepare is null ? Target.DisplayName : Target.Name;
    public string Database { get; } = database;
    public ObjectDefinition Original { get; private set; } = original;
    private string draft = original.Sql;
    public string Draft
    {
        get => draft;
        set { if (draft != value) { draft = value; ReviewSql = null; Error = ""; Message = ""; } }
    }
    public bool Editing { get; private set; }
    public bool Saving { get; private set; }
    bool IDialogTask.Running => Saving;
    bool IDialogTask.CanClose => !Saving && !Dirty;
    public event Action? BecameIdle;
    public bool Dirty => Draft != Original.Sql;
    public string? ReviewSql { get; private set; }
    public string Error { get; private set; } = "";
    public string ChineseError { get; private set; } = "";
    public string Message { get; private set; } = "";
    public string ChineseMessage { get; private set; } = "";
    public string? DiscardAction { get; private set; }
    /// <summary>The earlier definition that is compared with the current one, or null while the history is closed.</summary>
    public DataPie.SQLite.Procedures.SQLiteProcedureVersion? Earlier { get; private set; }
    public void ShowEarlier(DataPie.SQLite.Procedures.SQLiteProcedureVersion? version)
    {
        if (Saving || Editing) return;
        Earlier = version; Error = ""; Message = "";
    }
    public async Task RestoreAsync()
    {
        if (Earlier is not { } version || Saving || Editing) return;
        Saving = true; Error = "";
        try
        {
            Original = await save(Original, version.Definition);
            Earlier = null; ResetEdit(); Message = "The earlier text was restored. The one before is in the history."; ChineseMessage = "已恢复旧内容。恢复前的内容可在历史记录中找到。";
        }
        catch (Exception ex) { Error = ex.Message; ChineseError = ex.Chinese(); }
        finally { Saving = false; BecameIdle?.Invoke(); }
    }
    public void BeginEdit()
    {
        if (!Original.CanEdit || Saving) return;
        draft = Original.Sql; Editing = true; ReviewSql = null; Error = ""; Message = "";
    }
    public void Review()
    {
        if (!Editing || Saving || !Dirty) return;
        try { ReviewSql = prepare is null ? DefinitionSqlValidator.PrepareAlter(Target, Draft, Original.QuotedIdentifier) : prepare(Draft); Error = ""; }
        catch (Exception ex) { Error = ex.Message; ChineseError = ex.Chinese(); ReviewSql = null; }
    }
    public void FormatDraft()
    {
        if (!Editing || Saving || !Original.CanEdit || ReviewSql != null || DiscardAction != null) return;
        try
        {
            var formatted = SqlDisplayFormatter.Format(Draft);
            Draft = formatted;
            Error = "";
            Message = "Draft formatted. Review and confirm save to update the definition.";
            ChineseMessage = "草稿已格式化。检查并确认保存后才会更新定义。";
        }
        catch (Exception ex)
        {
            Error = "Formatting failed: " + ex.Message;
            ChineseError = "格式化失败：" + ex.Chinese();
            Message = "";
        }
    }
    public void BackToEdit() { if (!Saving) ReviewSql = null; }
    public void CancelEditing()
    {
        if (Saving) return;
        if (Dirty) { DiscardAction = "edit"; return; }
        ResetEdit();
    }
    public bool RequestClose()
    {
        if (Saving) return false;
        if (Dirty) { DiscardAction = "close"; return false; }
        return true;
    }
    public void KeepEditing() => DiscardAction = null;
    public bool Discard()
    {
        if (Saving) return false;
        bool close = DiscardAction == "close";
        ResetEdit(); return close;
    }
    private void ResetEdit()
    {
        draft = Original.Sql; Editing = false; ReviewSql = null; Error = ""; DiscardAction = null;
    }
    public Task SaveAsync()
    {
        if (!Editing || Saving || !Dirty || DiscardAction != null || !Original.CanEdit) return Task.CompletedTask;
        Review();
        return ConfirmSaveAsync();
    }

    public async Task ConfirmSaveAsync()
    {
        if (Saving || ReviewSql is not { } sql || !Original.CanEdit || DiscardAction != null) return;
        Saving = true; Error = "";
        try
        {
            var saved = await save(Original, sql);
            Original = saved; ResetEdit(); Message = "Definition saved and reloaded."; ChineseMessage = "定义已保存并重新读取。";
        }
        catch (Exception ex) { Error = ex.Message; ChineseError = ex.Chinese(); ReviewSql = null; }
        finally { Saving = false; BecameIdle?.Invoke(); }
    }

    public IEnumerable<(string Kind, string Text)> Difference()
    {
        var before = Original.Sql.Replace("\r\n", "\n").Split('\n');
        var after = (Earlier?.Definition ?? ReviewSql ?? Draft).Replace("\r\n", "\n").Split('\n');
        int prefix = 0, suffix = 0;
        while (prefix < Math.Min(before.Length, after.Length) && before[prefix] == after[prefix]) prefix++;
        while (suffix < Math.Min(before.Length, after.Length) - prefix && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;
        foreach (var line in before.Take(prefix).TakeLast(2)) yield return ("context", "  " + line);
        foreach (var line in before.Skip(prefix).Take(before.Length - prefix - suffix)) yield return ("removed", "- " + line);
        foreach (var line in after.Skip(prefix).Take(after.Length - prefix - suffix)) yield return ("added", "+ " + line);
        foreach (var line in after.Skip(after.Length - suffix).Take(2)) yield return ("context", "  " + line);
    }
}
