using DataPieCore;

namespace DataPieMaui.Services.Shared;

public sealed record SQLiteConversion(int Tables, long Rows, int Indexes, IReadOnlyList<MigrationIssue> Issues);

/// <summary>The result of a conversion or script export, with what the user should check.</summary>
public sealed class MigrationReport(IDesktopServices desktop, string title, string chineseTitle, string summary, string chineseSummary, string path, IReadOnlyList<MigrationIssue> issues) : IDialogForm
{
    public string Title => title;
    public string ChineseTitle => chineseTitle;
    public string Summary => summary;
    public string ChineseSummary => chineseSummary;
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    /// <summary>One row for each object and outcome; an object can have several reasons.</summary>
    public IReadOnlyList<IGrouping<MigrationKind, MigrationIssue>> Groups { get; } = issues
        .GroupBy(issue => (issue.Kind, issue.Name, issue.Outcome))
        .Select(same => new MigrationIssue(same.Key.Kind, same.Key.Name, same.Key.Outcome, same.SelectMany(issue => issue.Reasons).Distinct().ToArray(), same.Sum(issue => issue.SkippedParts)))
        .GroupBy(issue => issue.Kind).OrderBy(group => group.Key).ToArray();

    /// <summary>The number of objects to check.</summary>
    public int Count { get; } = issues.DistinctBy(issue => (issue.Kind, issue.Name)).Count();
    public string CountText => Count == 0 ? "" : Count == 1 ? "1 object needs checking." : $"{Count:N0} objects need checking.";
    public string ChineseCountText => Count == 0 ? "" : $"{Count:N0} 个对象需要检查。";

    /// <summary>The result in one line, for example for the status bar.</summary>
    public string Line => (Title + ". " + CountText).TrimEnd();
    public string ChineseLine => Count == 0 ? ChineseTitle + "。" : ChineseTitle + "，" + ChineseCountText;

    public static string Reason(MigrationIssue issue)
        => (issue.SkippedParts > 1 ? $"{Plural.Of(issue.SkippedParts, "statement")} skipped: " : "") + string.Join("; ", issue.Reasons.Select(MigrationMessages.English));
    public static string ChineseReason(MigrationIssue issue)
        => (issue.SkippedParts > 1 ? $"跳过 {issue.SkippedParts} 条语句：" : "") + string.Join("；", issue.Reasons.Select(MigrationMessages.Chinese).Distinct());

    /// <summary>The details as text, in the language chosen by <paramref name="text"/>.</summary>
    public string Details(Func<string, string, string> text) => string.Join(Environment.NewLine, Groups.SelectMany(group =>
    {
        var name = MigrationMessages.Name(group.Key);
        return group.Select(issue =>
        {
            var outcome = MigrationMessages.Name(issue.Outcome);
            return string.Join("\t", text(name.English, name.Chinese), issue.Name, text(outcome.English, outcome.Chinese), text(Reason(issue), ChineseReason(issue)));
        });
    }));

    /// <summary>Why the folder could not be opened, or the details could not be copied.</summary>
    public Exception? Error { get; private set; }
    public async Task<bool> CopyAsync(Func<string, string, string> text)
    {
        Error = null;
        try { await desktop.CopyTextAsync(Details(text)); return true; }
        catch (Exception ex) { ErrorLog.Write("Copy migration details failed", ex); Error = ex; return false; }
    }
    public async Task OpenFolderAsync()
    {
        Error = null;
        try
        {
            if (!File.Exists(Path)) throw new UserException("The file was moved or deleted: " + Path, "文件已被移动或删除：" + Path);
            await desktop.OpenFileAsync(Path, inFolder: true);
        }
        catch (Exception ex) { ErrorLog.Write("Open converted file failed", ex); Error = ex; }
    }
}
