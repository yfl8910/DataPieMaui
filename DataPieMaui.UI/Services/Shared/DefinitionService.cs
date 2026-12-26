using DataPieCore;
using DBUtil;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

public sealed class DefinitionService(WorkspaceContext context)
{
    public Task ShowAsync(SelectableObject item) => context.Operations.RunAsync("Load definition", async watch =>
    {
        var current = context.Database.Connection;
        if (current is null || item.DefinitionObject is not { } key ||
            !(context.Exports.Contains(item) || context.Procedures.Contains(item))) return;
        watch.Start();
        var result = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(current.ConnectionString, current.DatabaseType);
            return ((IDefinitionReader)access).ReadDefinition(key);
        });
        watch.Stop();
        if (!ReferenceEquals(current, context.Database.Connection)) return;
        DefinitionEditorSession? editor = null;
        if (current.DatabaseType == DatabaseTypes.SqlServer && !string.IsNullOrEmpty(result.Sql))
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(current.ConnectionString);
            editor = new DefinitionEditorSession(key, result, builder.DataSource + " / " + builder.InitialCatalog, async (original, draft) =>
            {
                if (!ReferenceEquals(current, context.Database.Connection)) throw new UserException("Connection changed. Reopen the definition.", "数据库连接已变化，请重新打开定义。");
                return await Task.Run(() =>
                {
                    using var access = (SqlServerDbAccess)DbAccessFactory.Create(current.ConnectionString, current.DatabaseType);
                    return access.SaveDefinition(key, original, draft);
                });
            });
        }
        else if (current.DatabaseType == DatabaseTypes.SQLite)
        {
            var builder = new System.Data.SQLite.SQLiteConnectionStringBuilder(current.ConnectionString);
            editor = new DefinitionEditorSession(key, result, builder.DataSource, async (original, draft) =>
            {
                if (!ReferenceEquals(current, context.Database.Connection)) throw new UserException("Connection changed. Reopen the definition.", "数据库连接已变化，请重新打开定义。");
                return await Task.Run(() =>
                {
                    using var access = (SQLiteDbAccess)DbAccessFactory.Create(current.ConnectionString, current.DatabaseType);
                    return access.SaveDefinition(key, original, draft);
                });
            }, draft => DataPieCore.SQLiteDefinitionValidator.Prepare(key, draft));
            if (key.Kind == "Procedure" && result.CanEdit) result = result with
            {
                Notice = result.Notice.Trim() + " Saving edits the script file only; parameters, local initializers and conversion warnings are retained.",
                ChineseNotice = result.ChineseNotice + "保存只修改脚本文件，参数、变量初始值和转换说明保持不变。"
            };
        }
        await context.Dialogs.ShowDefinitionAsync(TableSelection.Label(key, current.DatabaseType), result.Sql, result.Notice, editor, result.ChineseNotice);
    });
}
