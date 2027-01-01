using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>
/// Explains migration messages in Chinese. The messages are written to script files in English,
/// and those of SQLite only exist in English, so they are translated when they are shown.
/// </summary>
public static class MigrationMessages
{
    public static (string English, string Chinese) Name(MigrationKind kind) => kind switch
    {
        MigrationKind.Default => ("Default values", "默认值"),
        MigrationKind.Index => ("Indexes", "索引"),
        MigrationKind.Table => ("Tables", "表"),
        MigrationKind.View => ("Views", "视图"),
        MigrationKind.Procedure => ("Stored procedures", "存储过程"),
        MigrationKind.Trigger => ("Triggers", "触发器"),
        _ => ("Other", "其他")
    };

    public static (string English, string Chinese) Name(MigrationOutcome outcome) => outcome switch
    {
        MigrationOutcome.Skipped => ("Not converted", "未转换"),
        MigrationOutcome.Partial => ("Partly converted", "部分转换"),
        MigrationOutcome.Different => ("Different", "有差异"),
        MigrationOutcome.Omitted => ("Left out", "未保留"),
        _ => ("Check", "请检查")
    };

    /// <summary>The message on one line, without the full stop.</summary>
    public static string English(string message) => Regex.Replace(message, @"\s+", " ").Trim().TrimEnd('.');

    /// <summary>The message in Chinese, or as it is if it is not known.</summary>
    public static string Chinese(string message)
    {
        string text = English(message);
        if (Regex.Match(text, @"^Line (\d+): (.+)$") is { Success: true } line)
            return $"第 {line.Groups[1].Value} 行：{Chinese(line.Groups[2].Value)}";
        foreach (var (pattern, chinese) in Patterns)
            if (pattern.Match(text) is { Success: true } match)
                return Regex.Replace(chinese, @"\{(\d)\}", part => match.Groups["v" + part.Groups[1].Value].Value);
        return text;
    }

    /// <summary>The warnings of a script file, which are joined with " | ".</summary>
    public static string ChineseList(string messages) => string.Join("；", (messages ?? "").Split(" | ", System.StringSplitOptions.RemoveEmptyEntries).Select(Chinese));

    private static readonly (Regex Pattern, string Chinese)[] Patterns = new (string English, string Chinese)[]
    {
        // Default values
        ("default value {0} is not supported; created without it", "不支持默认值 {0}，建表时没有加上"),
        ("SQLite default omitted; translate it manually", "没有带上 SQLite 默认值，请手动补上"),
        // Numbers
        ("values rounded because SQLite stores about 15 digits: {0}", "{0} 个数字超过 SQLite 能保存的位数（约 15 位），已近似保存"),
        // Indexes
        ("{0} indexes are not supported by SQLite", "SQLite 不支持 {0} 索引"),
        ("values are no longer unique after conversion; created as a non-unique index", "转换后的值有重复，已建成普通索引"),
        ("condition {0} is not supported; created without it as a non-unique index", "不支持条件 {0}，已去掉条件，建成普通索引"),
        ("condition {0} is not supported; created without it", "不支持条件 {0}，已去掉条件"),
        ("SQL Server needs a computed column for an index on an expression", "索引用到了表达式，在 SQL Server 中需要先建计算列"),
        ("SQL Server cannot index long texts or binary values", "SQL Server 不能给长文本或二进制列建索引"),
        ("SQL Server allows up to 32 columns in an index", "SQL Server 的索引最多 32 列"),
        ("triggers are written differently in SQLite; create it manually if it is still needed", "SQLite 的触发器写法不同，如果还需要，请手动创建"),
        // SQLite
        ("{0}no such table: {1}", "找不到表 {1}"),
        ("{0}no such column: {1}", "找不到列 {1}"),
        ("{0}no such function: {1}", "SQLite 没有函数 {1}"),
        ("{0}ambiguous column name: {1}", "列名 {1} 不明确，请加上表名"),
        ("{0}wrong number of arguments to function {1}", "函数 {1} 的参数个数不对"),
        ("{0}near \"{1}\": syntax error", "“{1}”附近的写法 SQLite 不支持"),
        ("{0}incomplete input", "SQL 语句不完整"),
        ("{0}unrecognized token: {1}", "无法识别 {1}"),
        // Views and queries
        ("Name conflicts with another table or view", "名称与其他表或视图重复"),
        ("View definition is unavailable (permissions or encryption)", "读取不到定义：没有权限，或视图已加密"),
        ("Unsupported view declaration", "不支持此视图的声明写法"),
        ("Expected CREATE VIEW or ALTER VIEW", "定义不是以 CREATE VIEW 或 ALTER VIEW 开头"),
        ("Expected VIEW declaration", "定义中缺少 VIEW"),
        ("Missing view name", "定义中缺少视图名称"),
        ("Invalid view column list", "视图的列清单无效"),
        ("View options such as SCHEMABINDING are not supported", "不支持 SCHEMABINDING 等视图选项"),
        ("Expected one view query", "视图中只能有一个查询"),
        ("Cannot tell whether + adds numbers or joins text: {0}", "无法判断 + 是相加还是连接文字，请手动改写：{0}"),
        ("Cannot tell how to write this value as text: {0}", "无法确定这个值转成文字后的写法：{0}"),
        ("Converting a date to text requires a style, such as 120: {0}", "日期转成文字时需要指定样式，例如 120：{0}"),
        ("Unsupported date style: {0}", "不支持日期样式 {0}"),
        ("Unsupported part of a date: {0}", "不支持日期部分 {0}"),
        ("Unsupported conversion to {0}: {1}", "不支持转换为 {0}：{1}"),
        ("Unsupported subtraction: {0}", "不支持这样相减：{0}"),
        ("Unsupported calculation: {0}", "不支持这样计算：{0}"),
        ("Unsupported calculation", "不支持这样的计算写法"),
        ("Unsupported BETWEEN condition", "不支持这样的 BETWEEN 条件"),
        ("Unsupported CASE expression", "不支持这样的 CASE 写法"),
        ("Unsupported OVER clause", "不支持这样的 OVER 写法"),
        ("Unbalanced function parentheses", "函数的括号不成对"),
        ("Numbers and text are mixed: {0}", "数字和文字混用：{0}"),
        ("Not a date in a supported form: {0}", "不是支持的日期写法：{0}"),
        ("A date is required instead of {0}", "这里需要日期，而不是 {0}"),
        ("TRY_CONVERT requires a typed date or an ISO date literal", "TRY_CONVERT 仅支持日期类型或 ISO 日期常量"),
        ("Conditional rollback requires manual conversion", "含条件分支的写入回滚需手动转换"),
        ("Execution blocked until skipped statements in this write procedure are corrected", "过程包含写入操作，已阻止执行。请先补全未转换的语句并清除相应的未转换标记"),
        ("Run outside an existing transaction; the procedure rolls back before throwing", "请在外部事务之外运行，过程会在抛出异常前回滚"),
        ("An integer is required instead of {0}", "这里需要整数，而不是 {0}"),
        ("A date cannot be stored in the column {0}: {1}", "列 {0} 不能保存日期：{1}"),
        ("The style of CONVERT must be a number", "CONVERT 的样式必须是数字"),
        ("ROUND requires a nonnegative number of decimals", "ROUND 的小数位数必须是不小于 0 的整数"),
        ("FORMAT is only supported for dates, with yyyy, MM, dd, HH, mm and ss", "FORMAT 只支持日期，格式只能用 yyyy、MM、dd、HH、mm 和 ss"),
        ("LOG is not supported", "不支持函数 LOG"),
        ("COLLATE is not supported", "不支持 COLLATE"),
        ("Unsupported LIKE condition", "不支持这样的 LIKE 条件"),
        ("LIKE with [ ] is not supported: {0}", "SQLite 的 LIKE 不支持方括号 [ ]，请手动改写：{0}"),
        ("REPLACE only finds texts with the same upper and lower case in SQLite", "SQLite 的 REPLACE 区分大小写，大小写不同的文字不会被替换"),
        // Only in scripts that were converted by earlier versions
        ("Explicit conversion is required for '+' or COLLATE", "不支持用 + 计算或连接文字，也不支持 COLLATE，请手动改写"),
        ("Explicit conversion is required for '+' or COLLATE inside function arguments", "函数参数中不支持 + 和 COLLATE，请手动改写"),
        ("Unmapped or cross-database reference: {0}", "引用了没有转换的对象或其他数据库：{0}"),
        ("Invalid {0} function arguments", "函数 {0} 的参数无效"),
        ("Subqueries inside converted scalar functions require explicit conversion", "不支持在函数中使用子查询，请手动改写"),
        ("Joined UPDATE requires a simple target table", "带 JOIN 的 UPDATE 只能更新一张普通表"),
        ("Only one INNER JOIN is supported for alias UPDATE", "使用别名的 UPDATE 只支持一个 INNER JOIN"),
        ("Only DELETE table [WHERE ...] can omit FROM", "省略 FROM 的 DELETE 只支持“DELETE 表名 WHERE 条件”"),
        ("Invalid DELETE target", "DELETE 的目标表无效"),
        ("DELETE aliases, joins, OUTPUT and cross-database targets require explicit conversion", "DELETE 不支持别名、JOIN、OUTPUT 和其他数据库的表，请手动改写"),
        ("TOP requires a nonnegative integer constant", "TOP 后面必须是不小于 0 的整数"),
        ("TOP expressions are not supported", "TOP 后面不支持表达式"),
        ("TOP PERCENT and WITH TIES require explicit conversion", "不支持 TOP PERCENT 和 WITH TIES，请手动改写"),
        ("TOP with a compound query or pagination requires explicit conversion", "TOP 不能与 UNION 等合并查询或分页一起使用，请手动改写"),
        ("Only a single SUM PIVOT over a table followed by outer SUM aggregation is supported", "PIVOT 只支持对一张表用 SUM，并在外层再用 SUM 汇总"),
        ("PIVOT conversion requires an outer GROUP BY without joins or compound queries", "使用 PIVOT 时外层需要 GROUP BY，且不能有 JOIN 或合并查询"),
        ("Reserved PIVOT conversion identifier", "使用了转换 PIVOT 时保留的名称"),
        ("Only SUM(ISNULL(pivotColumn, 0)) aggregates can be collapsed safely", "PIVOT 的列只支持 SUM(ISNULL(列, 0)) 汇总"),
        ("PIVOT columns must only occur inside SUM(ISNULL(column, 0)); filters and grouping must use source dimensions", "PIVOT 的列只能用在 SUM(ISNULL(列, 0)) 中，筛选和分组请使用原表的列"),
        ("PIVOT key and value columns are unavailable outside the pivot aggregate", "PIVOT 的分类列和数值列不能在汇总以外使用"),
        // Procedures
        ("Definition unavailable: permissions, encryption or CLR procedure", "读取不到定义：没有权限、过程已加密，或是 CLR 过程"),
        ("Control flow, declarations or assignments require manual conversion; remaining statements were skipped", "不支持这里的流程语句（例如循环、TRY 或事务），从此处到结尾都已跳过"),
        ("Unsupported statements were skipped", "有不支持的语句已跳过"),
        ("Procedure has no supported SQL statements", "没有可以执行的语句"),
        ("No executable statements remain", "没有可以执行的语句"),
        ("Unsupported procedure block", "不支持此 BEGIN … END 写法"),
        ("Only SELECT/INSERT/UPDATE/DELETE are supported; separate statements with semicolons", "只支持 SELECT、INSERT、UPDATE 和 DELETE，语句之间请用分号隔开"),
        ("SELECT INTO is not supported", "不支持 SELECT INTO"),
        ("Variable assignment or SET option is not supported", "不支持此变量赋值或 SET 选项"),
        ("Adding up the rows of a query in a variable is not supported", "不支持在变量中逐行累加查询结果"),
        ("Variable depends on unsupported SQL: {0}", "变量 {0} 的值来自已跳过的语句"),
        ("Undeclared or system variable: {0}", "变量 {0} 没有声明，或是系统变量"),
        ("Unsupported local initializer: {0}", "不支持变量的初始值 {0}"),
        ("Unsupported local initializer expression", "不支持变量的初始值表达式"),
        ("Initializer arithmetic requires a numeric type", "只有数字类型的变量可以加减"),
        ("Unsupported conditional comparison", "不支持此条件比较"),
        ("Unsupported procedure declaration", "不支持此过程的声明写法"),
        ("Expected CREATE or ALTER PROCEDURE", "定义不是以 CREATE PROCEDURE 或 ALTER PROCEDURE 开头"),
        ("Expected PROCEDURE", "定义中缺少 PROCEDURE"),
        ("Unsupported parameter list", "不支持此参数列表"),
        ("Unsupported parameter or procedure option: {0}", "不支持参数或过程选项 {0}"),
        ("Unsupported procedure option: {0}", "不支持过程选项 {0}"),
        ("Duplicate parameter", "参数名称重复"),
        ("Output parameter {0} is unavailable; statements using it are skipped", "不支持输出参数 {0}，用到它的语句已跳过"),
        ("Unsupported RETURN expression: {0}", "暂不支持此 RETURN 表达式：{0}"),
        ("Invalid or duplicate local variable: {0}", "变量 {0} 的名称无效或重复"),
        ("Initializer offsets must be integer constants", "变量只能加减整数"),
        ("Initializer offset overflow", "变量加减的数字太大"),
        ("Only GETDATE() and YEAR/MONTH/DAY(GETDATE()) initializers are supported", "日期初始值只支持 GETDATE() 和 YEAR/MONTH/DAY(GETDATE())"),
        ("Date initializers require date/datetime/datetime2; date parts require int/bigint", "GETDATE() 只能赋给 date、datetime 或 datetime2，年月日只能赋给 int 或 bigint"),
        ("Local initializer requires a previously declared numeric variable of the same type", "变量只能取前面已声明的、类型相同的数字变量的值"),
        ("Local initializers must be literals or supported date functions", "变量的初始值只支持固定值和 GETDATE() 等日期函数"),
        ("Only literal parameter defaults are supported", "参数的默认值只支持固定值"),
        ("Unsupported default value for {0}", "不支持参数 {0} 的默认值"),
        ("Unsupported initializer for {0}", "不支持变量 {0} 的初始值"),
        ("Unsupported parameter type specification", "不支持此参数类型的写法"),
        ("Invalid parameter type", "参数类型无效"),
        ("Unsupported local variable type", "不支持此变量类型的写法"),
        ("Invalid local variable type", "变量类型无效"),
        ("Unsupported parameter type: {0}", "不支持类型 {0}"),
        // SQL Server script from SQLite
        ("generated/hidden columns or virtual table require manual conversion", "含计算列、隐藏列，或是虚拟表，请手动转换"),
        ("numeric precision mapped to DECIMAL(38,10)", "数字精度已设为 DECIMAL(38,10)，执行前请检查"),
        ("CHECK constraints omitted", "没有带上 CHECK 约束，请手动补上"),
        ("primary key omitted; SQL Server cannot index long texts or binary values", "没有带上主键，SQL Server 不能给长文本或二进制列建索引"),
        ("foreign key to {0} requires manual conversion", "引用 {0} 的外键需要手动转换"),
        ("foreign key cascading actions omitted", "外键没有带上级联更新或删除，请手动补上"),
        ("manual SQL Server conversion required", "请手动改写为 SQL Server 写法"),
        ("ORDER BY omitted; SQL Server views have no order, so sort when you query the view", "已去掉 ORDER BY，SQL Server 视图不保证顺序，请在查询视图时排序"),
        ("dates are compared as dates, in SQLite as text; check conditions on whole days and texts used as dates", "日期按日期比较，SQLite 中按文字比较，请检查按整天筛选的条件和当作日期用的文字"),
        ("SQL Server cannot use the column names; name the columns with AS", "列名不能用于 SQL Server，请用 AS 为列命名"),
        ("the query mixes numbers, texts or dates", "查询混用了数字、文字或日期"),
        ("a decimal, date or binary value is used as text", "把小数、日期或二进制值当作文字使用"),
        ("the result of a decimal division depends on how SQLite stored the values; multiply one side by 1.0", "小数相除的结果取决于 SQLite 保存的格式，请先将一边乘以 1.0"),
        ("{0} is neither grouped nor aggregated", "{0} 既没有分组，也没有汇总"),
        ("{0} is not in the script", "用到的 {0} 不在脚本里"),
        ("{0} is not supported in views", "视图不支持这种写法：{0}"),
        ("Unsupported assignment", "不支持此变量赋值"),
        ("Failed or partial conversion metadata", "此过程转换失败，或只转换了一部分"),
        ("Empty procedure body", "过程没有内容"),
        ("Unsupported initializer", "不支持变量的初始值"),
        ("Unknown local source variable", "变量的值来自不存在的变量"),
        ("translated from current SQLite script; review SQL Server type, collation and NULL semantics", "已按当前 SQLite 脚本转换，执行前请检查类型、排序规则和空值的处理"),
        ("Invalid numeric default", "数字默认值无效"),
        ("Binary defaults require manual conversion", "二进制默认值需要手动转换"),
        ("SQLite concatenation requires explicit NULL-semantics review", "不支持用 || 连接文字：两种数据库对空值的处理不同，请手动改写"),
        ("Unclosed SQL literal or identifier", "文字或名称缺少结束引号"),
        ("Unbalanced function parentheses", "函数的括号不成对"),
        ("Invalid CAST", "CAST 写法无效"),
        ("Unsupported SQLite CAST: {0}", "不支持 CAST 为 {0}"),
        ("SUBSTR with dynamic/nonpositive start requires manual conversion", "SUBSTR 的起始位置必须是大于 0 的固定数字"),
        ("SUBSTR with dynamic/negative length requires manual conversion", "SUBSTR 的长度必须是不小于 0 的固定数字"),
        ("Unsupported strftime format: {0}", "不支持 strftime 格式 {0}"),
        ("Unsupported SQLite function: {0}", "不支持 SQLite 函数 {0}"),
        ("SQLite statement options, DDL or transaction commands require manual conversion", "不支持建表、事务等语句，请手动改写"),
        ("Parameter metadata missing for {0}", "缺少参数 {0} 的信息"),
        ("Only SELECT, INSERT, UPDATE, DELETE and WITH statements are supported", "只支持 SELECT、INSERT、UPDATE、DELETE 和 WITH 语句"),
        ("SQLite UPDATE FROM requires one distinct source table and a WHERE predicate", "UPDATE … FROM 需要一个与目标表不同的来源表和 WHERE 条件，复杂关联请手动改写"),
        ("UPDATE FROM; verify at most one source match per target row", "关联更新已转换，请确认每条目标记录最多匹配一条来源记录"),
        ("SQLite main schema qualification requires manual conversion", "不支持 main. 前缀，请手动去掉"),
        ("SQLite conflict handling requires manual conversion", "不支持 INSERT OR、UPDATE OR 等冲突处理，请手动改写"),
        ("Aliased SQLite UPDATE requires manual conversion", "不支持使用别名的 UPDATE，请手动改写"),
        // SQL Server object script
        ("column metadata unavailable", "读取不到列信息"),
        ("special table features (temporal, memory-optimized or FileTable)", "不支持时态表、内存优化表和 FileTable"),
        ("unsupported CLR/typed XML/encrypted/hidden/generated/FILESTREAM/column-set or bound-default column {0}", "列 {0} 使用了不支持的类型或功能，例如 CLR、加密、FILESTREAM 或绑定的默认值"),
        ("identity or default metadata unavailable", "读取不到自增列或默认值的信息"),
        ("primary key metadata is incomplete", "主键信息不完整"),
        ("column type unavailable: {0}", "读取不到列 {0} 的类型"),
        ("default constraint name unavailable: {0}", "读取不到列 {0} 的默认约束名称"),
        ("encrypted, inaccessible, CLR or natively compiled definition", "读取不到定义：没有权限、已加密，或是 CLR、本机编译的对象"),
        ("Unrecognized module declaration", "无法识别定义的开头"),
        ("Unexpected module type", "定义的类型与对象不符"),
        ("Module name missing", "定义中缺少名称"),
        ("Multipart or numbered modules are not supported", "不支持带数据库名或编号的名称"),
        ("depends on {0}, which is not included", "依赖 {0}，但脚本里没有，请先单独创建"),
        ("Cyclic dependencies; review the order of creation", "这些对象互相依赖，请检查创建顺序"),
        ("alias type {0} expanded to its base type", "自定义类型 {0} 已换成它的基本类型"),
        ("ANSI_PADDING OFF column is scripted with ANSI_PADDING ON", "有列使用 ANSI_PADDING OFF，脚本中改为 ON"),
        ("EXECUTE AS principals and/or signatures are not exported", "没有带上 EXECUTE AS 用户或签名，请检查权限")
    }.Select(entry => (new Regex("^" + Regex.Replace(Regex.Escape(entry.English), @"\\\{(\d)}", "(?<v$1>.*?)")
        // Microsoft.Data.Sqlite puts the message of SQLite in quotes. Elsewhere, a quote at the end belongs to the SQL that is shown.
        + (entry.English.StartsWith("{0}", System.StringComparison.Ordinal) ? "'?$" : "$"), RegexOptions.CultureInvariant), entry.Chinese)).ToArray();
}
