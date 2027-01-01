using System.Text.RegularExpressions;

namespace DataPie.SQLite.Procedures;

internal static partial class ProcedureRuntime
{
    private static readonly Regex Tokens = new Regex(
        @"--[^\r\n]*|/\*[\s\S]*?\*/|[Nn]?'(?:''|[^'])*'|\[(?:\]\]|[^\]])*\]|""(?:""""|[^""])*""|[\p{L}_#@][\p{L}\p{N}_$#@]*|\d+(?:\.\d+)?|<>|!=|<=|>=|\S",
        RegexOptions.Compiled);
    internal static List<string> Tokenize(string sql)
        => Tokens.Matches(sql).Cast<Match>().Select(match => match.Value)
            .Where(token => !token.StartsWith("--") && !token.StartsWith("/*"))
            .Select(token => token.StartsWith("N'", StringComparison.OrdinalIgnoreCase) ? token.Substring(1) : token)
            .ToList();
    internal static List<List<string>> Statements(string sql)
        => Statements(sql, out _, out _);

    /// <summary>Also returns where each statement and its words start. A statement ends before its semicolon.</summary>
    internal static List<List<string>> Statements(string sql, out List<(int Start, int End)> ranges, out List<List<int>> offsets)
    {
        offsets = new();
        var positions = new List<int>();
        ranges = new();
        int statementStart = 0;
        var result = new List<List<string>>();
        var tokens = new List<string>();
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (SqlText.StartsLineComment(sql, i)) { i = SqlText.LineEnd(sql, i); continue; }
            if (SqlText.StartsBlockComment(sql, i))
            {
                i = SqlText.BlockCommentEnd(sql, i, nested: false);
                if (i < 0) throw new InvalidInputException("Unterminated SQL comment.", "SQL 中有未结束的注释。");
                continue;
            }
            if (c == ';') { if (tokens.Count > 0) { result.Add(tokens); offsets.Add(positions); ranges.Add((statementStart, i)); } tokens = new(); positions = new(); statementStart = ++i; continue; }
            int start = i++;
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SqlText.QuoteEnd(sql, start, bracketEscape: false);
                if (i < 0) throw new InvalidInputException("Unterminated SQL literal or identifier.", "SQL 中有未结束的引号或方括号。");
            }
            else if (char.IsLetterOrDigit(c) || c is '_' or '@' or ':' or '$' or '?')
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
            else if (i < sql.Length && new[] { "||", "<=", ">=", "!=", "<>", "==", "<<", ">>" }.Contains(sql.Substring(start, 2))) i++;
            tokens.Add(sql.Substring(start, i - start)); positions.Add(start);
        }
        if (tokens.Count > 0) { result.Add(tokens); offsets.Add(positions); ranges.Add((statementStart, sql.Length)); }
        if (result.Count == 0) throw new InvalidInputException("SQL cannot be empty.", "SQL 不能为空。");
        return result;
    }

    /// <summary>Allows only the statements that a script can contain.</summary>
    private static void CheckProcedureStatements(List<List<string>> statements)
    {
        // Before the steps are read, because these words would cause a less helpful message.
        foreach (string word in statements.Select(statement => statement[0].ToUpperInvariant()))
        {
            if (word == "DECLARE") throw new InvalidInputException("Put all DECLARE statements directly after AS.", "请把 DECLARE 语句都放在 AS 后面、其他语句之前。");
            if (word == "BEGIN") throw new InvalidInputException("BEGIN and END are not needed. Write IF condition; … ELSE; … END IF; instead.", "不需要 BEGIN 和 END。条件请写成 IF 条件; … ELSE; … END IF;。");
        }
    }

    private static void CheckSqlStatement(List<string> statement)
    {
            if (AssignedVariables(statement) is { Count: > 0 } names)
            {
                string list = string.Join(", ", names);
                throw new InvalidInputException($"SELECT {names[0]} = … only compares values in SQLite. To set the variable, write SET ({list}) = SELECT …;", $"SQLite 会把 SELECT {names[0]} = … 当成比较，不会赋值。请改写为 SET ({list}) = SELECT …;");
            }
            if (statement[0].ToUpperInvariant() is not ("SELECT" or "INSERT" or "UPDATE" or "DELETE" or "REPLACE" or "WITH"))
                throw new InvalidInputException("Scripts support SELECT, INSERT, UPDATE, DELETE and WITH statements, and SET, IF, ELSE, END IF, RAISE and RETURN. Schema, transaction and connection commands are not allowed.", "脚本只支持 SELECT、INSERT、UPDATE、DELETE 和 WITH 语句，以及 SET、IF、ELSE、END IF、RAISE 和 RETURN，不能包含修改结构、事务或连接的命令。");
    }

    /// <summary>The variables that a query would set in SQL Server: SELECT @a = …, @b = …. A comparison can be written in parentheses.</summary>
    private static List<string> AssignedVariables(List<string> words)
    {
        var names = new List<string>();
        if (!words[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase) && !words[0].Equals("WITH", StringComparison.OrdinalIgnoreCase)) return names;
        int depth = 0;
        bool list = false;
        for (int i = 0; i < words.Count; i++)
        {
            if (words[i] == "(") depth++;
            else if (words[i] == ")") depth--;
            if (depth != 0) continue;
            bool select = words[i].Equals("SELECT", StringComparison.OrdinalIgnoreCase);
            if (select) list = true;
            else if (words[i].Equals("FROM", StringComparison.OrdinalIgnoreCase)) list = false;
            if (!list || !select && words[i] != ",") continue;
            int item = i + 1;
            if (select && item < words.Count && words[item].ToUpperInvariant() is "DISTINCT" or "ALL") item++;
            if (item + 1 < words.Count && words[item][0] == '@' && words[item + 1] == "=") names.Add(words[item]);
            else if (select) return names;
        }
        return names;
    }


    // Review may show an incomplete draft. Check the cached finding when saving or loading it.
    private static string? UnknownVariable(Metadata metadata, List<List<string>> statements)
    {
        var parameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in metadata.Parameters) parameters.Add(p.Name);
        foreach (var p in metadata.Locals) parameters.Add(p.Name);
        foreach (var statement in statements)
        foreach (var token in statement)
            if (token[0] is '@' or ':' or '$' or '?' && (!parameters.Contains(token) || token[0] != '@'))
                return token;
        return null;
    }

    internal static void CheckVariables(Script script)
    {
        if (script.Metadata.UnknownVariable is { } token)
            throw new InvalidInputException("Unknown parameter or variable: " + token + ". Add it before AS, or with DECLARE after AS.", "没有参数或变量 " + token + "。请在 AS 前面添加参数，或在 AS 后面用 DECLARE 声明变量。") { Code = "DP1002" };
    }
}
