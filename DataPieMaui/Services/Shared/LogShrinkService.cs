using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>The choices for shrinking a SQL Server log.</summary>
public sealed class LogShrinkForm(SqlServerLogStatus status) : IDialogForm
{
    public string Title => "Shrink log · " + Status.Database;
    public string ChineseTitle => "收缩日志 · " + Status.Database;
    public SqlServerLogStatus Status { get; } = status;
    public bool SetSimple { get; set; } = status.CanSetSimple && !status.LogShipping;
    public bool Shrink { get; set; } = status.CanShrink;
    public long TargetMb { get; set; } = status.SuggestedMb;
    public bool SetGrowth { get; set; } = status.GrowthNeedsChange;
    /// <summary>Whether the target makes the file smaller without going below the useful minimum.</summary>
    public bool TargetValid => !Shrink || TargetMb >= SqlServerLog.MinimumMb && TargetMb < Status.SizeMb;
    public bool CanRun => TargetValid && (SetSimple || Shrink || SetGrowth);
    internal IReadOnlyList<string> Statements => SqlServerLog.Statements(Status, SetSimple, SetGrowth, Shrink ? TargetMb : null);
    public string Sql => string.Join(Environment.NewLine, Statements);
}

public sealed class LogShrinkService(WorkspaceContext context)
{
    public Task RunAsync() => context.Operations.RunAsync("Shrink log", async watch =>
    {
        if (context.Database.Connection is not { DatabaseType: DatabaseTypes.SqlServer } connection) return;
        context.Database.EnsureWritable();
        var before = await Task.Run(() => SqlServerLog.Read(connection.ConnectionString));
        if (!before.CanShrink && !before.CanSetSimple && !before.GrowthNeedsChange)
        {
            await context.Dialogs.AlertAsync("Shrink log", $"The log file is only {Size(before.SizeMb)}. There is nothing to do.", "收缩日志", $"日志文件只有 {Size(before.SizeMb)}，不需要收缩。");
            return;
        }
        var form = new LogShrinkForm(before);
        if (!await context.Dialogs.ShowAsync(form) || !form.CanRun) return;
        watch.Start();
        try
        {
            await context.Operations.RunCancelableAsync(cancellation =>
            {
                SqlServerLog.Run(connection.ConnectionString, before, form.SetSimple, form.SetGrowth, form.Shrink ? form.TargetMb : null, cancellation);
                return true;
            }, "Shrinking the log…", "正在收缩日志…", ("Cancel", "取消"));
        }
        catch (Exception ex)
        {
            // Changing the recovery model comes first and stays in effect.
            bool changed = form.SetSimple && await IsSimpleAsync(connection.ConnectionString);
            if (ex is OperationCanceledException)
            {
                context.State.SetStatus("Shrinking the log was canceled." + (changed ? " The recovery model was already changed to simple." : ""),
                    "已取消收缩日志。" + (changed ? "恢复模式已经改为“简单”。" : ""));
                return;
            }
            if (!changed) throw;
            throw new UserException("The recovery model was changed to simple, but the log could not be shrunk. " + ex.Message, "恢复模式已改为“简单”，但收缩日志失败。" + ex.Chinese());
        }
        var after = await Task.Run(() => SqlServerLog.Read(connection.ConnectionString));
        List<string> done = [], chineseDone = [];
        if (form.Shrink) { done.Add($"Log file: {Size(before.SizeMb)} → {Size(after.SizeMb)}."); chineseDone.Add($"日志文件：{Size(before.SizeMb)} → {Size(after.SizeMb)}。"); }
        if (form.SetSimple) { done.Add("Changed to the simple recovery model."); chineseDone.Add("已改为“简单”恢复模式。"); }
        if (form.SetGrowth) { done.Add($"Grows by {SqlServerLog.GrowthMb} MB each time."); chineseDone.Add($"每次固定增长 {SqlServerLog.GrowthMb} MB。"); }
        context.State.SetStatus(string.Join(" ", done), string.Concat(chineseDone));
        bool missed = form.Shrink && Missed(after, form.TargetMb);
        if (missed)
        {
            var (why, chineseWhy) = Reason(after);
            done.Add($"\nThe target of {Size(form.TargetMb)} was not reached. {why}");
            chineseDone.Add($"\n没有收缩到目标大小 {Size(form.TargetMb)}。{chineseWhy}");
        }
        // The status bar alone is easy to miss after the dialog has closed.
        await context.Dialogs.AlertAsync(missed ? "Log not fully shrunk" : "Log processed", string.Join("\n", done), missed ? "日志没有收缩到位" : "日志处理完成", string.Join("\n", chineseDone));
    });

    /// <summary>The server removes whole blocks, so a file somewhat larger than the target is normal unless something holds the log.</summary>
    internal static bool Missed(SqlServerLogStatus after, long targetMb) => after.SizeMb > targetMb + targetMb / 10
        && (after.OpenTransaction != null || after.ReuseWait is not ("NOTHING" or "CHECKPOINT" or "OLDEST_PAGE") || after.SizeMb > targetMb + targetMb / 2);

    private static async Task<bool> IsSimpleAsync(string connection)
    {
        try { return await Task.Run(() => SqlServerLog.Read(connection).IsSimple); }
        catch (Exception) { return false; }
    }

    internal static string Size(long megabytes) => BackupOption.SizeText(megabytes << 20);

    /// <summary>Why the old content of the log cannot be cleared now.</summary>
    internal static (string English, string Chinese) Reason(SqlServerLogStatus status)
    {
        if (status.OpenTransaction is { } open)
        {
            string client = string.Join(" · ", new[] { open.Host, open.Program }.Where(text => text.Length > 0));
            return ($"A transaction has been open since {open.Since:yyyy-MM-dd HH:mm} (session {open.Session}, {client}). Until it ends, the log may not reach the target size.",
                $"有一个事务从 {open.Since:yyyy-MM-dd HH:mm} 开始一直没有结束（会话 {open.Session}，{client}）。在它结束前，日志可能收缩不到目标大小。");
        }
        return status.ReuseWait switch
        {
            "LOG_BACKUP" => ("The full recovery model keeps everything until the log is backed up.", "当前恢复模式会保留全部日志，直到备份日志。"),
            "ACTIVE_TRANSACTION" => ("A transaction has not ended. Until it ends, the log may not reach the target size.", "有事务一直没有结束，在它结束前，日志可能收缩不到目标大小。"),
            "ACTIVE_BACKUP_OR_RESTORE" => ("A backup is running. Try again when it finishes.", "正在备份数据库，请在备份完成后重试。"),
            "REPLICATION" => ("Replication or change data capture has not read the log yet. Ask the administrator to check it.", "复制或变更数据捕获还没有读完日志，请联系管理员检查。"),
            "AVAILABILITY_REPLICA" or "DATABASE_MIRRORING" => ("Another replica has not received the log yet. Ask the administrator to check it.", "其他副本还没有收到日志，请联系管理员检查。"),
            _ => ("The part in use is at the end of the file. Try again later.", "正在使用的部分还在文件末尾，请稍后重试。")
        };
    }
}
