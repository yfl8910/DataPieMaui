using System;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>Explains the most common errors of the databases in Chinese.</summary>
public static class DatabaseMessages
{
    private static readonly (Regex Pattern, string Chinese)[] Patterns = new (string Pattern, string Chinese)[]
    {
        // SQLite
        (@"\btable [""\[]?(.+?)[""\]]? already exists$", "表 {0} 已存在，请换一个名称。"),
        (@"\bview [""\[]?(.+?)[""\]]? already exists$", "视图 {0} 已存在，请换一个名称。"),
        (@"\bindex [""\[]?(.+?)[""\]]? already exists$", "索引 {0} 已存在，请换一个名称。"),
        (@"there is already an? (?:table|index|view) named (.+)$", "已有名为 {0} 的对象，请换一个名称。"),
        (@"\bno such table: (.+)$", "找不到表 {0}。"),
        (@"\bno such column: (.+)$", "找不到列 {0}。"),
        (@"\bnear ""(.+)"": syntax error$", "“{0}”附近有语法错误。"),
        (@"\bNOT NULL constraint failed: (.+)$", "{0} 不能为空。"),
        (@"\bUNIQUE constraint failed: (.+)$", "{0} 的值重复。"),
        (@"\bCHECK constraint failed: (.+)$", "不满足检查约束 {0}。"),
        (@"\bFOREIGN KEY constraint failed$", "不满足外键约束：引用的记录不存在，或仍被其他记录引用。"),
        // SQL Server
        (@"^There is already an object named '(.+)' in the database\.$", "数据库中已有名为 {0} 的对象，请换一个名称。")
    }.Select(item => (new Regex(item.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), item.Chinese)).ToArray();

    /// <summary>The explanation in Chinese, or the original message if the error is not known.</summary>
    public static string Chinese(Exception ex)
    {
        if (ex is ILocalizedError localized) return localized.ChineseMessage;
        if (ex is not DbException) return ex.Message;
        string message = ex.Message.Trim();
        foreach (var (pattern, chinese) in Patterns)
            if (pattern.Match(message) is { Success: true } match) return chinese.Replace("{0}", match.Groups[1].Value);
        return ex.Message;
    }

    private static readonly Regex WrongTypePattern = new(@"^The given value '(?<value>.*)' of type \w+ from the data source cannot be converted to type (?<type>\w+) for Column \d+ \[(?<column>.*?)\]",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>The value that a bulk copy could not convert, or null for other errors.</summary>
    internal static (string Value, string Type, string Column)? WrongType(Exception ex)
        => ex is InvalidOperationException && WrongTypePattern.Match(ex.Message) is { Success: true } match
            ? (match.Groups["value"].Value, match.Groups["type"].Value, match.Groups["column"].Value) : null;
}
