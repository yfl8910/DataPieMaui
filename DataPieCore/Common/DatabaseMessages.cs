using System;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using DataPie.SQLite.Procedures;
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
        (@"\btable .+ has no column named (.+)$", "找不到列 {0}。"),
        (@"\btable (.+) has \d+ columns but \d+ values were supplied$", "写入表 {0} 的值的个数与列数不一致，请写明列名。"),
        (@"\bnear ""(.+)"": syntax error$", "“{0}”附近有语法错误。"),
        (@"\bNOT NULL constraint failed: (.+)$", "{0} 不能为空。"),
        (@"\bUNIQUE constraint failed: (.+)$", "{0} 的值重复。"),
        (@"\bCHECK constraint failed: (.+)$", "不满足检查约束 {0}。"),
        (@"\bFOREIGN KEY constraint failed$", "不满足外键约束：引用的记录不存在，或仍被其他记录引用。"),
        (@"\bfile is not a database$", "这不是可以打开的 SQLite 数据库：文件格式不对，或文件已加密而密码不正确。"),
        (@"\battempt to write a readonly database$", "数据库是只读的，无法修改。请检查文件是否设为只读，以及所在文件夹是否允许写入。"),
        (@"\bunable to open database file$", "无法打开数据库文件。请检查文件是否存在，以及是否有权访问。"),
        (@"\bdatabase (?:table )?is locked$", "数据库正在被其他程序或操作使用。请稍后重试，或关闭正在使用它的程序。"),
        (@"\bdatabase or disk is full$", "磁盘空间不足，或数据库已达到大小上限。"),
        (@"\bdatabase disk image is malformed$", "数据库文件已损坏。请从备份恢复。"),
        // SQL Server
        (@"^There is already an object named '(.+)' in the database\.$", "数据库中已有名为 {0} 的对象，请换一个名称。")
    }.Select(item => (new Regex(item.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), item.Chinese)).ToArray();

    /// <summary>The explanation in Chinese, or the original message if the error is not known.</summary>
    public static string Chinese(Exception ex)
    {
        if (ex is ProcedureStatementException { InnerException: { } cause } failed) return $"第 {failed.Line} 行（{failed.Statement}）：" + Chinese(cause);
        if (ex is ILocalizedError localized) return localized.ChineseMessage;
        if (UnreadableDate(ex) is { } date) return $"有日期不是 SQLite 能识别的写法，例如“{date}”。可以在“数据库对象”中选择此表，点击“检查日期”。";
        if (ex is not DbException) return FileMessages.Chinese(ex) ?? ex.Message;
        string message = ex.Message.Trim();
        if (ex is SqlException { Errors.Count: > 0 } server && SqlServer(server.Errors[0].Number, server.Errors[0].Message) is { } explained) return explained;
        foreach (var (pattern, chinese) in Patterns)
            if (pattern.Match(message) is { Success: true } match) return chinese.Replace("{0}", match.Groups[1].Value);
        return ex.Message;
    }

    private static readonly Regex DatePattern = new(@"^String '(.*)' was not recognized as a valid DateTime\.", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>The value that SQLite could not read as a date, or null for other errors.</summary>
    internal static string? UnreadableDate(Exception ex) => ex is FormatException && DatePattern.Match(ex.Message) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>Explains an error of SQL Server by its number, because the text depends on the language of the server.</summary>
    internal static string? SqlServer(int number, string message)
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
            18456 => "登录失败：用户名或密码不正确，或该账号无权登录" + (names.Length > 0 && names[0].Length > 0 ? $"（{names[0]}）" : "") + "。",
            18452 => "登录失败：服务器不接受此 Windows 账号。请改用 SQL Server 身份验证，或联系管理员。",
            18470 or 18486 => "登录失败：该账号已被停用或锁定，请联系管理员。",
            18487 or 18488 => "登录失败：密码已过期或必须修改，请先修改密码。",
            4060 => $"无法打开数据库{First(" ")}：数据库不存在，或该账号无权访问。",
            -2 when message.StartsWith("Connection", StringComparison.OrdinalIgnoreCase) => "连接服务器超时。请检查服务器名称和网络，然后重试。",
            -2 => "执行超时，操作没有在规定时间内完成。",
            102 or 156 => names.Length > 0 ? $"“{names[0]}”附近有语法错误。" : "SQL 有语法错误。",
            207 => names.Length > 0 ? $"找不到列 {names[0]}。" : null,
            208 => names.Length > 0 ? $"找不到表或视图 {names[0]}。" : null,
            262 => "当前账号没有执行此操作的权限，请联系管理员。数据库提示：" + message,
            2760 => $"架构{First(" ")} 不存在，或当前账号无权使用。",
            3701 => $"无法删除{First(" ")}：对象不存在，或当前账号没有删除权限。",
            3729 => names.Length > 1 ? $"无法删除 {names[^2]}：{names[^1]} 与它绑定（SCHEMABINDING），请先处理 {names[^1]}。" : "无法删除：有其他对象与它绑定（SCHEMABINDING）。",
            4506 => names.Length > 0 ? $"查询中有两列都叫 {names[0]}，请用 AS 给其中一列改名。" : "查询中有同名的列，请用 AS 改名。",
            4511 => "查询中有一列没有名称，请用 AS 为它命名。数据库提示：" + message,
            1222 => "等待时间过长：其他连接一直锁定着需要的数据。请稍后重试。",
            _ when message.StartsWith("A transport-level error", StringComparison.Ordinal) => "与服务器的连接已中断。请检查网络，然后重新连接。",
            _ when message.Contains("error occurred during the login process", StringComparison.Ordinal) => "已连上服务器，但在登录过程中被断开。请检查用户名和密码，以及服务器是否允许 SQL Server 身份验证。",
            // Errors of the network or of the client: the number depends on the protocol, so the text decides too.
            _ when message.Contains("error: 50 ", StringComparison.Ordinal) => "找不到或无法启动这个 LocalDB 实例。请检查实例名称。",
            _ when message.Contains("error: 26 ", StringComparison.Ordinal) => "找不到指定的 SQL Server 实例。请检查服务器名和实例名，并确认 SQL Server Browser 服务已启动。",
            2 or 53 or 258 or 1225 or 10060 or 10061 or 11001 => "无法连接到 SQL Server。请检查服务器名称是否正确、SQL Server 服务是否已启动，以及是否允许远程连接。",
            _ when message.Contains("error occurred while establishing a connection", StringComparison.Ordinal) => "无法连接到 SQL Server。请检查服务器名称是否正确、SQL Server 服务是否已启动，以及是否允许远程连接。",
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
