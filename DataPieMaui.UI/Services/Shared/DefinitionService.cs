using DataPieCore;
using DBUtil;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

public sealed class DefinitionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    public Task ShowAsync(SelectableObject item) => item.DefinitionObject is { } key ? ShowAsync(key) : Task.CompletedTask;

    /// <summary>Shows the definition of a view or procedure. It can be edited there when the database allows it.</summary>
    /// <param name="saved">Called after each save, while the dialog is still open.</param>
    public Task ShowAsync(DefinitionObject key, Action? saved = null) => RunAsync("Load definition", async watch =>
    {
        var current = Database.Connection;
        if (current is null || key.Kind is not ("View" or "Procedure") || Database.Schema?.DefinitionObjects.Contains(key) != true) return;
        watch.Start();
        var result = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(current.ConnectionString, current.DatabaseType);
            return access.ReadDefinition(key);
        });
        watch.Stop();
        if (!ReferenceEquals(current, Database.Connection)) return;
        DefinitionEditorSession? editor = null;
        if (current.DatabaseType == DatabaseTypes.SqlServer && !string.IsNullOrEmpty(result.Sql))
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(current.ConnectionString);
            editor = new DefinitionEditorSession(key, result, builder.DataSource + " / " + builder.InitialCatalog, SaveAsync);
        }
        else if (current.DatabaseType == DatabaseTypes.SQLite)
        {
            var builder = new System.Data.SQLite.SQLiteConnectionStringBuilder(current.ConnectionString);
            editor = new DefinitionEditorSession(key, result, builder.DataSource, SaveAsync, draft => DataPieCore.SQLiteDefinitionValidator.Prepare(key, draft));
            if (key.Kind == "Procedure" && result.CanEdit) result = result with
            {
                Notice = result.Notice.Trim() + " Saving edits the script file only; parameters, local initializers and conversion warnings are retained.",
                ChineseNotice = result.ChineseNotice + "保存只修改脚本文件，参数、变量初始值和转换说明保持不变。"
            };
        }
        await Dialogs.ShowDefinitionAsync(TableSelection.Label(key, current.DatabaseType), result.Sql, result.Notice, editor, result.ChineseNotice);

        async Task<ObjectDefinition> SaveAsync(ObjectDefinition original, string draft)
        {
            if (!ReferenceEquals(current, Database.Connection)) throw new UserException("Connection changed. Reopen the definition.", "数据库连接已变化，请重新打开定义。");
            var result = await Task.Run(() =>
            {
                using var access = DbAccessFactory.Create(current.ConnectionString, current.DatabaseType);
                return access.SaveDefinition(key, original, draft);
            });
            if (key.Kind == "View")
            {
                try { await Context.RefreshSchemaAsync(afterChange: true, keepBrowserSelection: true); }
                catch (Exception ex)
                {
                    // The save committed and this dialog already owns the workspace dialog slot.
                    System.Diagnostics.Trace.TraceWarning("The view was saved but the object list could not be refreshed: {0}", ex);
                    State.SetStatus("View saved. Refresh the object list to reload the schema.", "视图已保存。请刷新对象列表以重新读取数据库结构。");
                }
            }
            saved?.Invoke();
            return result;
        }
    });
}
