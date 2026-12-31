using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>Database backups and confirmed column and index changes.</summary>
public sealed class TableStructureService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private bool SQLite => Database.Connection?.DatabaseType == DatabaseTypes.SQLite;
    internal Func<TableStruct, bool> IsEditing { get; set; } = _ => false;

    /// <summary>Whether a table editor is open. Its drafts refer to the current rows of the file.</summary>
    internal Func<bool> HasOpenEditors { get; set; } = () => false;

    internal BackupOption? OfferBackup()
        => SQLite ? new BackupOption(SQLiteBackup.SizeOf(Database.Connection!.ConnectionString)) : null;

    internal async Task<string?> BackupAsync(BackupOption? option)
    {
        if (option is not { Enabled: true }) return null;
        return await Context.Operations.BackupAsync(Database.Connection!.ConnectionString);
    }

    public Task BackupDatabaseAsync() => RunAsync("Back up database", async watch =>
    {
        if (OfferBackup() is not { } option) return;
        option.Enabled = true;
        watch.Start();
        try
        {
            string? path = await BackupAsync(option);
            State.SetStatus("Database backed up to " + path, "数据库已备份到 " + path);
        }
        catch (BackupCanceledException) { State.SetStatus("Backup canceled. No backup was kept.", "已取消备份，未保留备份文件。"); }
    });

    private void EnsureFileCanBeReplaced()
    {
        Database.EnsureWritable();
        if (HasOpenEditors()) throw new UserException("Close the table editing tabs first.", "请先关闭表编辑标签页。");
    }

    public Task RestoreDatabaseAsync() => RunAsync("Restore from backup", async watch =>
    {
        if (OfferBackup() is not { } option) return;
        EnsureFileCanBeReplaced();
        string connection = Database.Connection!.ConnectionString;
        option.Enabled = true;
        var form = new RestoreForm(await Task.Run(() => SQLiteBackup.List(connection)), option, () => Desktop.OpenAsync(".db", ".sqlite", ".sqlite3"));
        if (!await Dialogs.ShowAsync(form) || form.Path is not { } path) return;
        var (lost, files) = await Task.Run(() => SQLiteBackup.LostProcedures(connection, path));
        if (lost > 0 && !await Dialogs.ConfirmAsync("Restore without stored procedures", $"This backup has no stored procedures. After the restore, {Plural.Of(lost, "procedure")} of the current database will be " + (files ? "replaced by those in the folder StoredProcedures, without later changes." : "gone.")
                + (option.Enabled ? " You can get them back from the backup that is made now." : " No backup of the current content will be made."), "Restore anyway",
            "备份中没有存储过程", $"这个备份中没有存储过程。恢复后，当前数据库中的 {lost:N0} 个存储过程" + (files ? "会换回 StoredProcedures 文件夹中的旧内容，存入数据库之后的修改不再显示。" : "将不再显示。") + (option.Enabled ? "需要时可从恢复前的备份找回。" : "你没有选择先备份当前内容，之后无法找回。"), "继续恢复", danger: !option.Enabled)) return;
        watch.Start();
        string? saved = await BackupAsync(option);
        var (kept, chineseKept) = BackupNote(saved, " Backup of the previous content: ", "恢复前的备份：");
        try
        {
            await Context.Operations.RunWithProgressAsync<bool>((report, cancellation) => { SQLiteBackup.Restore(connection, path, report, cancellation); return true; },
                "Restoring the database…", "正在恢复数据库…", "Finishing…", "正在完成…", ("Cancel restore", "取消恢复"));
        }
        catch (OperationCanceledException)
        {
            State.SetStatus("Restore canceled. The database was not changed." + kept, "已取消恢复，数据库没有改变。" + chineseKept);
            return;
        }
        Context.BatchImports.Forget(connection, Type);
        Context.ClearResults();
        State.SetStatus("Database restored from " + path + "." + kept, "已从备份恢复：" + path + "。" + chineseKept);
        if (!await Context.RefreshAfterChangeAsync("Database restored", "The database was restored", "数据库已恢复")) return;
        // The status bar alone is easy to miss after the dialog has closed.
        await Dialogs.AlertAsync("Database restored", "Restored from:\n" + path + (saved == null ? "" : "\n\nBackup of the previous content:\n" + saved),
            "数据库已恢复", "恢复自：\n" + path + (saved == null ? "" : "\n\n恢复前的备份：\n" + saved));
    });

    public Task CompactDatabaseAsync() => RunAsync("Compact database file", async watch =>
    {
        if (!SQLite) return;
        EnsureFileCanBeReplaced();
        string connection = Database.Connection!.ConnectionString;
        var (size, free) = await Task.Run(() => SQLiteCompaction.Measure(connection));
        if (free == 0)
        {
            await Dialogs.AlertAsync("Compact database file", $"The file ({BackupOption.SizeText(size)}) has no unused space. There is nothing to do.",
                "整理数据库文件", $"文件（{BackupOption.SizeText(size)}）中没有未使用的空间，不需要整理。");
            return;
        }
        // The new content is written to a temporary file, and the old content is kept until the end.
        string now = BackupOption.SizeText(size), gain = BackupOption.SizeText(free), space = BackupOption.SizeText(size + size - free);
        if (!await Dialogs.ConfirmAsync("Compact database file", $"Current size: {now}\nExpected to be freed: about {gain}\n\nThe data does not change. Up to {space} of temporary disk space is needed.", "Compact",
            "整理数据库文件", $"当前大小：{now}\n预计可释放：约 {gain}\n\n数据不会改变，整理时最多需要约 {space} 临时磁盘空间。", "开始整理")) return;
        watch.Start();
        try
        {
            await Context.Operations.RunCancelableAsync(cancellation => { SQLiteCompaction.Run(connection, cancellation); return true; },
                "Compacting the database file…", "正在整理数据库文件…", ("Cancel compacting", "取消整理"));
        }
        catch (OperationCanceledException)
        {
            State.SetStatus("Compacting canceled. The database was not changed.", "已取消整理，数据库没有改变。");
            return;
        }
        string after = BackupOption.SizeText(await Task.Run(() => SQLiteCompaction.Measure(connection).Size));
        State.SetStatus($"Database file compacted: {now} → {after}", $"数据库文件已整理：{now} → {after}");
        await Dialogs.AlertAsync("Database file compacted", $"File size: {now} → {after}\n\nThe data has not changed.", "数据库文件已整理", $"文件大小：{now} → {after}\n\n数据没有改变。");
    });

    internal TableStructure Open(TableStruct table)
    {
        var connection = Database.Connection!;
        return new(connection.ConnectionString, connection.DatabaseType, table.TableSchemaName, table.Name);
    }

    /// <summary>Returns whether the table was changed.</summary>
    internal async Task<bool> EditAsync(TableStruct table, StructureForm form)
    {
        bool changed = false;
        await RunAsync(form.Title, async watch =>
        {
            RejectOpenEditor(table);
            var structure = Open(table);
            string? backup = null;
            while (await Dialogs.ShowAsync(form))
            {
                form.Error = form.ChineseError = null;
                try
                {
                    var plan = await Task.Run(() => form.Plan(structure));
                    var option = plan.Destructive && backup == null ? OfferBackup() : null;
                    if (!await ConfirmAsync(form.Title, form.ChineseTitle, table, plan, option)) continue;
                    watch.Start();
                    backup = await BackupAsync(option) ?? backup;
                    await Task.Run(() => structure.Execute(plan));
                }
                catch (BackupCanceledException ex)
                {
                    // Back to the input, as after declining the confirmation.
                    watch.Reset();
                    State.SetStatus(ex.Message, ex.ChineseMessage);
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
        await RunAsync(title, async watch =>
        {
            RejectOpenEditor(table);
            var structure = Open(table);
            var plan = await Task.Run(() => create(structure));
            var option = plan.Destructive ? OfferBackup() : null;
            if (!await ConfirmAsync(title, chineseTitle, table, plan, option)) return;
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
        Database.EnsureWritable();
        if (IsEditing(table)) throw new StructureChangeException(message, chineseMessage);
    }

    private async Task<bool> ConfirmAsync(string title, string chineseTitle, TableStruct table, StructurePlan plan, BackupOption? option)
    {
        string message = "Run this SQL?", chineseMessage = "执行以下 SQL 吗？";
        if (plan is { Destructive: true, Change: { } change })
        {
            if (!change.RenameOnly) { message += " Data may be converted or removed."; chineseMessage += "数据可能被转换或删除。"; }
            message += " Programs that use the column may need updating."; chineseMessage += "使用此字段的程序可能需要同步修改。";
            var uses = await Task.Run(() => { using var access = Database.OpenAccess(); return access.ReadUses(table, change); });
            var (used, chineseUsed) = UsesText(uses, "These objects may use the column. Check them after the change:", "以下对象可能使用此字段，修改后请检查：");
            message += used; chineseMessage += chineseUsed;
        }
        return await Dialogs.ConfirmAsync(title, message, "Run", chineseTitle, chineseMessage, "执行", plan.Sql, option);
    }

    /// <summary>Lists what a change may affect, for a question. Empty if nothing is known.</summary>
    internal static (string English, string Chinese) UsesText(DefinitionUses uses, string users, string chineseUsers)
    {
        static string List(IReadOnlyList<string> names) => string.Join("\n", names.Take(10).Select(name => "• " + name)) + (names.Count > 10 ? $"\n… (+{names.Count - 10})" : "");
        string english = "", chinese = "";
        if (uses.Users.Count > 0)
        {
            english += $"\n\n{users}\n" + List(uses.Users);
            chinese += $"\n\n{chineseUsers}\n" + List(uses.Users);
        }
        if (uses.Triggers.Count > 0)
        {
            english += "\n\nIts triggers are deleted too:\n" + List(uses.Triggers);
            chinese += "\n\n它的触发器会一起删除：\n" + List(uses.Triggers);
        }
        return (english, chinese);
    }
    internal static (string English, string Chinese) DeletionText(DefinitionUses uses)
        => UsesText(uses, "These objects appear to use it and may stop working:", "以下对象似乎在使用它，删除后可能出错：");

    private async Task FinishAsync(string title, string chineseTitle, string? backup)
    {
        Context.ClearResults();
        var (saved, chineseSaved) = BackupNote(backup);
        State.SetStatus(title + " completed." + saved, chineseTitle + "已完成。" + chineseSaved);
        await Context.RefreshAfterChangeAsync("Structure changed", "The structure was changed", "结构已修改");
    }
}
