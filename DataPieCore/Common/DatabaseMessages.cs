using System;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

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
        if (UnreadableDate(ex) is { } date) return $"有日期不是 SQLite 能识别的写法，例如“{date}”。可以在“数据库对象”中选择此表，点击“检查日期”。";
        if (ex is not DbException) return ex.Message;
        string message = ex.Message.Trim();
        if (ex is SqlException { Errors.Count: > 0 } server && SqlServer(server.Errors[0].Number, server.Errors[0].Message) is { } explained) return explained;
        foreach (var (pattern, chinese) in Patterns)
            if (pattern.Match(message) is { Success: true } match) return chinese.Replace("{0}", match.Groups[1].Value);
        return ex.Message;
    }

    private static readonly Regex DatePattern = new(@"^String '(.*)' was not recognized as a valid DateTime\.", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>The value that SQLite could not read as a date, or null for other errors.</summary>
    internal static string UnreadableDate(Exception ex) => ex is FormatException && DatePattern.Match(ex.Message) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>Explains an error of SQL Server by its number, because the text depends on the language of the server.</summary>
    internal static string SqlServer(int number, string message)
    {
        // Names are quoted with ', " or typographic marks.
        string[] names = Regex.Matches(message, "['\"\u201c\u2018]([^'\"\u201d\u2019]+)['\"\u201d\u2019]").Select(m => m.Groups[1].Value).ToArray();
        string First(string label) => names.Length > 0 ? label + names[0] : "";
        return number switch
        {
            547 when message.Contains("CHECK", StringComparison.OrdinalIgnoreCase) => $"不满足检查约束{First(" ")}。",
            547 => $"不满足外键约束{First(" ")}：引用的记录不存在，或仍被其他记录引用。",
            2601 or 2627 => "值重复：主键或唯一索引中已有相同的值。" + (message.LastIndexOf('(') is >= 0 and var at && message.LastIndexOf(')') is var end && end > at ? $"重复的值为 {message[(at + 1)..end]}。" : ""),
            515 => names.Length > 0 ? $"{names[0]} 不能为空。" : "必填的列不能为空。",
            8152 => "文本过长，超过了列的长度上限。",
            2628 => names.Length > 1 ? $"文本过长，超过了 {names[1]} 列的长度上限。" : "文本过长，超过了列的长度上限。",
            8115 or 220 or 232 or 248 => "数值超出了列允许的范围。",
            241 or 242 or 295 => "文字无法转换为日期或时间，或日期超出了允许的范围。",
            245 or 8114 => "值的类型不符，无法转换。" + (names.Length > 0 ? "数据库提示：" + message : ""),
            _ => null
        };
    }

    private static readonly Regex WrongTypePattern = new(@"^The given value '(?<value>.*)' of type \w+ from the data source cannot be converted to type (?<type>\w+) for Column \d+ \[(?<column>.*?)\]",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>The value that a bulk copy could not convert, or null for other errors.</summary>
    internal static (string Value, string Type, string Column)? WrongType(Exception ex)
        => ex is InvalidOperationException && WrongTypePattern.Match(ex.Message) is { Success: true } match
            ? (match.Groups["value"].Value, match.Groups["type"].Value, match.Groups["column"].Value) : null;
}
