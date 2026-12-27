using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>Database backups and confirmed column and index changes.</summary>
public sealed class TableStructureService(WorkspaceContext context)
{
    private bool SQLite => context.Database.Connection?.DatabaseType == DatabaseTypes.SQLite;
    internal Func<TableStruct, bool> IsEditing { get; set; } = _ => false;

    /// <summary>Whether a table editor is open. Its drafts refer to the current rows of the file.</summary>
    internal Func<bool> HasOpenEditors { get; set; } = () => false;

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

    private void EnsureFileCanBeReplaced()
    {
        context.Database.EnsureWritable();
        if (HasOpenEditors()) throw new UserException("Close the table editing tabs first.", "请先关闭表编辑标签页。");
    }

    public Task RestoreDatabaseAsync() => context.Operations.RunAsync("Restore from backup", async watch =>
    {
        if (OfferBackup() is not { } option) return;
        EnsureFileCanBeReplaced();
        string connection = context.Database.Connection!.ConnectionString;
        option.Enabled = true;
        var form = new RestoreForm(await Task.Run(() => SQLiteBackup.List(connection)), option, () => context.Desktop.OpenAsync(".db", ".sqlite", ".sqlite3"));
        if (!await context.Dialogs.ShowAsync(form) || form.Path is not { } path) return;
        watch.Start();
        string? saved = await BackupAsync(option);
        string kept = saved == null ? "" : " Backup of the previous content: " + saved, chineseKept = saved == null ? "" : "恢复前的备份：" + saved;
        try
        {
            await context.Operations.RunWithProgressAsync<bool>((report, cancellation) => { SQLiteBackup.Restore(connection, path, report, cancellation); return true; },
                "Restoring the database…", "正在恢复数据库…", "Finishing…", "正在完成…", ("Cancel restore", "取消恢复"));
        }
        catch (OperationCanceledException)
        {
            context.State.SetStatus("Restore canceled. The database was not changed." + kept, "已取消恢复，数据库没有改变。" + chineseKept);
            return;
        }
        context.ClearResults();
        context.State.SetStatus("Database restored from " + path + "." + kept, "已从备份恢复：" + path + "。" + chineseKept);
        try { await context.RefreshSchemaAsync(); }
        catch (Exception ex)
        {
            await context.Dialogs.AlertAsync("Database restored", "The database was restored, but refreshing the objects failed. Reconnect to reload them. " + ex.Message,
                "数据库已恢复", "数据库已恢复，但刷新对象失败，请重新连接。" + ex.Chinese());
            return;
        }
        // The status bar alone is easy to miss after the dialog has closed.
        await context.Dialogs.AlertAsync("Database restored", "Restored from:\n" + path + (saved == null ? "" : "\n\nBackup of the previous content:\n" + saved),
            "数据库已恢复", "恢复自：\n" + path + (saved == null ? "" : "\n\n恢复前的备份：\n" + saved));
    });

    public Task CompactDatabaseAsync() => context.Operations.RunAsync("Compact database file", async watch =>
    {
        if (!SQLite) return;
        EnsureFileCanBeReplaced();
        string connection = context.Database.Connection!.ConnectionString;
        var (size, free) = await Task.Run(() => SQLiteCompaction.Measure(connection));
        if (free == 0)
        {
            await context.Dialogs.AlertAsync("Compact database file", $"The file ({BackupOption.SizeText(size)}) has no unused space. There is nothing to do.",
                "整理数据库文件", $"文件（{BackupOption.SizeText(size)}）中没有未使用的空间，不需要整理。");
            return;
        }
        // The new content is written to a temporary file, and the old content is kept until the end.
        string now = BackupOption.SizeText(size), gain = BackupOption.SizeText(free), space = BackupOption.SizeText(size + size - free);
        if (!await context.Dialogs.ConfirmAsync("Compact database file", $"Current size: {now}\nExpected to be freed: about {gain}\n\nThe data does not change. Up to {space} of temporary disk space is needed.", "Compact",
            "整理数据库文件", $"当前大小：{now}\n预计可释放：约 {gain}\n\n数据不会改变，整理时最多需要约 {space} 临时磁盘空间。", "开始整理")) return;
        watch.Start();
        try
        {
            await context.Operations.RunCancelableAsync(cancellation => { SQLiteCompaction.Run(connection, cancellation); return true; },
                "Compacting the database file…", "正在整理数据库文件…", ("Cancel compacting", "取消整理"));
        }
        catch (OperationCanceledException)
        {
            context.State.SetStatus("Compacting canceled. The database was not changed.", "已取消整理，数据库没有改变。");
            return;
        }
        string after = BackupOption.SizeText(await Task.Run(() => SQLiteCompaction.Measure(connection).Size));
        context.State.SetStatus($"Database file compacted: {now} → {after}", $"数据库文件已整理：{now} → {after}");
        await context.Dialogs.AlertAsync("Database file compacted", $"File size: {now} → {after}\n\nThe data has not changed.", "数据库文件已整理", $"文件大小：{now} → {after}\n\n数据没有改变。");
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
            while (await context.Dialogs.ShowAsync(form))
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

    private void RejectOpenEditor(TableStruct table) => RejectOpenEditor(table, "Close this table's editing tab before changing its structure.", "请先关闭此表的编辑标签页，再修改结构。");

    internal void RejectOpenEditor(TableStruct table, string message, string chineseMessage)
    {
        context.Database.EnsureWritable();
        if (IsEditing(table)) throw new StructureChangeException(message, chineseMessage);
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
                "结构已修改", "结构已修改，但刷新对象失败，请重新连接。" + ex.Chinese());
        }
    }
}
