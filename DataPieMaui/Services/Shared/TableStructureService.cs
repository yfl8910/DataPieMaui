using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>Database backups and confirmed column and index changes.</summary>
public sealed class TableStructureService(WorkspaceContext context)
{
    private bool SQLite => context.Database.Connection?.DatabaseType == "SQLITE";
    internal Func<TableStruct, bool> IsEditing { get; set; } = _ => false;

    internal BackupOption? OfferBackup()
        => SQLite ? new BackupOption(SQLiteBackup.SizeOf(context.Database.Connection!.ConnectionString)) : null;

    internal async Task<string?> BackupAsync(BackupOption? option)
    {
        if (option is not { Enabled: true }) return null;
        return await context.Operations.BackupAsync(context.Database.Connection!.ConnectionString);
    }

    public Task BackupDatabaseAsync() => context.Operations.RunAsync("Back up database", async watch =>
    {
        if (OfferBackup() is not { } option) return;
        option.Enabled = true;
        watch.Start();
        try
        {
            string? path = await BackupAsync(option);
            context.State.SetStatus("Database backed up to " + path, "数据库已备份到 " + path);
        }
        catch (BackupCanceledException) { context.State.SetStatus("Backup canceled. No backup was kept.", "已取消备份，未保留备份文件。"); }
    });

    internal TableStructure Open(TableStruct table)
    {
        var connection = context.Database.Connection!;
        return new(connection.ConnectionString, connection.DatabaseType, table.TableSchemaName, table.Name);
    }

    /// <summary>Returns whether the table was changed.</summary>
    internal async Task<bool> EditAsync(TableStruct table, StructureForm form)
    {
        bool changed = false;
        await context.Operations.RunAsync(form.Title, async watch =>
        {
            RejectOpenEditor(table);
            var structure = Open(table);
            string? backup = null;
            while (await context.Dialogs.ShowStructureAsync(form))
            {
                form.Error = form.ChineseError = null;
                try
                {
                    var plan = await Task.Run(() => form.Plan(structure));
                    var option = plan.Destructive && backup == null ? OfferBackup() : null;
                    if (!await ConfirmAsync(form.Title, form.ChineseTitle, plan, option)) continue;
                    watch.Start();
                    backup = await BackupAsync(option) ?? backup;
                    await Task.Run(() => structure.Execute(plan));
                }
                catch (BackupCanceledException ex)
                {
                    // Back to the input, as after declining the confirmation.
                    watch.Reset();
                    context.State.SetStatus(ex.Message, ex.ChineseMessage);
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Keep the input so that it can be corrected.
                    watch.Reset();
                    form.Error = ex.Message;
                    form.ChineseError = ex.Chinese();
                    continue;
                }
                changed = true;
                await FinishAsync(form.Title, form.ChineseTitle, backup);
                return;
            }
        });
        return changed;
    }

    internal async Task<bool> DropAsync(TableStruct table, string title, string chineseTitle, Func<TableStructure, StructurePlan> create)
    {
        bool changed = false;
        await context.Operations.RunAsync(title, async watch =>
        {
            RejectOpenEditor(table);
            var structure = Open(table);
            var plan = await Task.Run(() => create(structure));
            var option = plan.Destructive ? OfferBackup() : null;
            if (!await ConfirmAsync(title, chineseTitle, plan, option)) return;
            watch.Start();
            string? backup = await BackupAsync(option);
            await Task.Run(() => structure.Execute(plan));
            changed = true;
            await FinishAsync(title, chineseTitle, backup);
        });
        return changed;
    }

    private void RejectOpenEditor(TableStruct table)
    {
        context.Database.EnsureWritable();
        if (IsEditing(table)) throw new StructureChangeException("Close this table's editing tab before changing its structure.", "请先关闭此表的编辑标签页，再修改结构。");
    }

    private Task<bool> ConfirmAsync(string title, string chineseTitle, StructurePlan plan, BackupOption? option)
        => context.Dialogs.ConfirmAsync(title,
            plan.Destructive ? "Run this SQL? Data may be converted or removed, and views, procedures or programs that use the column may need updating." : "Run this SQL?", "Run",
            chineseTitle, plan.Destructive ? "执行以下 SQL 吗？数据可能被转换或删除，使用此字段的视图、存储过程或程序可能需要同步修改。" : "执行以下 SQL 吗？", "执行", plan.Sql, option);

    private async Task FinishAsync(string title, string chineseTitle, string? backup)
    {
        context.ClearResults();
        string saved = backup == null ? "" : " Backup: " + backup, chineseSaved = backup == null ? "" : "备份：" + backup;
        context.State.SetStatus(title + " completed." + saved, chineseTitle + "已完成。" + chineseSaved);
        try { await context.RefreshSchemaAsync(); }
        catch (Exception ex)
        {
            await context.Dialogs.AlertAsync("Structure changed", "The structure was changed, but refreshing the objects failed. Reconnect to reload them. " + ex.Message,
                "结构已修改", "结构已修改，但刷新对象失败，请重新连接。" + ex.Message);
        }
    }
}
