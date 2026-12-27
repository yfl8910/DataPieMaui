using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>What to do with one kind of unreadable dates.</summary>
public sealed class DateRepairItem(DateIssue issue)
{
    public DateIssue Issue { get; } = issue;
    /// <summary>"mdy", "dmy", or empty until it is known.</summary>
    public string Order
    {
        get;
        set
        {
            field = value;
            Selected = value.Length > 0;
        }
    } = issue.MonthFirst switch { true => "mdy", false => "dmy", _ => "" };
    public bool CanSelect => Issue.Problem switch { DateProblem.YearLast => Order.Length > 0, DateProblem.NotDate => Issue.Nullable, _ => true };
    // Removing values is never the default.
    public bool Selected { get; set; } = issue.Problem is DateProblem.Notation or DateProblem.ExcelNumber || issue.MonthFirst != null;
    internal bool Included => Selected && CanSelect;
    public string? Convert(string text) => Issue.Convert(text, Order == "mdy");
}

public sealed class DateRepairForm(string table, DateCheck check, BackupOption? backup) : IDialogForm
{
    public string Title => "Check dates · " + table;
    public string ChineseTitle => "检查日期 · " + table;
    public DateCheck Check { get; } = check;
    public BackupOption? Backup { get; } = backup;
    public IReadOnlyList<DateRepairItem> Items { get; } = check.Issues.Select(issue => new DateRepairItem(issue)).ToArray();
    public long Total => Items.Sum(item => item.Issue.Count);
    public long Count => Items.Where(item => item.Included).Sum(item => item.Issue.Count);
    internal IReadOnlyList<DateFix> Fixes => Items.Where(item => item.Included).Select(item => new DateFix(item.Issue, item.Order == "mdy")).ToArray();
}

/// <summary>Finds dates that SQLite cannot read, and repairs those that the user chooses.</summary>
public sealed class DateRepairService(WorkspaceContext context)
{
    /// <summary>Returns whether the table was changed.</summary>
    internal async Task<bool> RunAsync(TableStruct table)
    {
        bool changed = false;
        await context.Operations.RunAsync("Check dates", async watch =>
        {
            if (context.Database.Connection is not { DatabaseType: DatabaseTypes.SQLite } connection) return;
            context.Structure.RejectOpenEditor(table, "Close this table's editing tab before checking its dates.", "请先关闭此表的编辑标签页，再检查日期。");
            DateCheck check;
            try
            {
                check = await context.Operations.RunCancelableAsync(cancellation => SQLiteDateRepair.Check(connection.ConnectionString, table.Name, cancellation),
                    "Checking dates…", "正在检查日期…", ("Cancel checking", "取消检查"));
            }
            catch (OperationCanceledException ex) { throw new StoppedException("Checking dates was canceled.", "已取消检查日期。", ex); }
            if (check.Issues.Count == 0)
            {
                var (english, chinese) = check.DateColumns == 0 ? ("This table has no date columns.", "此表没有日期字段。")
                    : ($"All dates can be read. {Plural.Of(check.Rows, "row was", "rows were")} checked.", $"已检查 {check.Rows:N0} 行，所有日期都能识别。");
                context.State.SetStatus(english, chinese);
                await context.Dialogs.AlertAsync("Check dates", english, "检查日期", chinese);
                return;
            }
            var form = new DateRepairForm(table.Name, check, context.Structure.OfferBackup());
            if (!await context.Dialogs.ShowAsync(form) || form.Fixes is not { Count: > 0 } fixes)
            {
                context.State.SetStatus("No dates were changed.", "没有修改日期。");
                return;
            }
            watch.Start();
            string? saved = await context.Structure.BackupAsync(form.Backup);
            string kept = saved == null ? "" : "\n\nBackup:\n" + saved, chineseKept = saved == null ? "" : "\n\n备份：\n" + saved;
            long count;
            try
            {
                count = await context.Operations.RunCancelableAsync(cancellation => SQLiteDateRepair.Repair(connection.ConnectionString, table.Name, fixes, cancellation),
                    "Repairing dates…", "正在修复日期…", ("Cancel repair", "取消修复"));
            }
            catch (OperationCanceledException ex) { throw new StoppedException("Repair canceled. No dates were changed.", "已取消修复，日期没有改变。", ex); }
            changed = true;
            long left = form.Total - form.Count;
            string done = $"{Plural.Of(count, "date was", "dates were")} repaired." + (left == 0 ? "" : $" {Plural.Of(left, "date was", "dates were")} left unchanged."), chineseDone = $"已修复 {count:N0} 个日期。" + (left == 0 ? "" : $"还有 {left:N0} 个保持不变。");
            context.State.SetStatus(done, chineseDone);
            await context.Dialogs.AlertAsync("Dates repaired", done + kept, "日期已修复", chineseDone + chineseKept);
        });
        return changed;
    }
}
