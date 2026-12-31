using System.Text.RegularExpressions;
using DataPieCore;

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

    /// <summary>Also returns the text of each statement and where its words start in that text.</summary>
    internal static List<List<string>> Statements(string sql, out List<string> text, out List<List<int>> offsets)
    {
        offsets = new();
        var positions = new List<int>();
        text = new();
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
            if (c == ';') { if (tokens.Count > 0) { result.Add(tokens); offsets.Add(positions); text.Add(sql.Substring(statementStart, i - statementStart)); } tokens = new(); positions = new(); statementStart = ++i; continue; }
            int start = i++;
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SqlText.QuoteEnd(sql, start, bracketEscape: false);
                if (i < 0) throw new InvalidInputException("Unterminated SQL literal or identifier.", "SQL 中有未结束的引号或方括号。");
            }
            else if (char.IsLetterOrDigit(c) || c is '_' or '@' or ':' or '$' or '?')
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
            else if (i < sql.Length && new[] { "||", "<=", ">=", "!=", "<>", "==", "<<", ">>" }.Contains(sql.Substring(start, 2))) i++;
            tokens.Add(sql.Substring(start, i - start)); positions.Add(start - statementStart);
        }
        if (tokens.Count > 0) { result.Add(tokens); offsets.Add(positions); text.Add(sql.Substring(statementStart)); }
        if (result.Count == 0) throw new InvalidInputException("SQL cannot be empty.", "SQL 不能为空。");
        return result;
    }

    /// <summary>Allows only the statements that a script can contain.</summary>
    internal static void CheckProcedureStatements(string sql)
    {
        var statements = Statements(sql);
        // Before the steps are read, because these words would cause a less helpful message.
        foreach (string word in statements.Select(statement => statement[0].ToUpperInvariant()))
        {
            if (word == "DECLARE") throw new InvalidInputException("Put all DECLARE statements directly after AS.", "请把 DECLARE 语句都放在 AS 后面、其他语句之前。");
            if (word == "BEGIN") throw new InvalidInputException("BEGIN and END are not needed. Write IF condition; … ELSE; … END IF; instead.", "不需要 BEGIN 和 END。条件请写成 IF 条件; … ELSE; … END IF;。");
        }
        foreach (var (statement, step) in statements.Zip(ReadSteps(sql)))
        {
            if (step.Kind != StepKind.Sql) continue;
            if (AssignedVariables(statement) is { Count: > 0 } names)
            {
                string list = string.Join(", ", names);
                throw new InvalidInputException($"SELECT {names[0]} = … only compares values in SQLite. To set the variable, write SET ({list}) = SELECT …;", $"SQLite 会把 SELECT {names[0]} = … 当成比较，不会赋值。请改写为 SET ({list}) = SELECT …;");
            }
            if (statement[0].ToUpperInvariant() is not ("SELECT" or "INSERT" or "UPDATE" or "DELETE" or "REPLACE" or "WITH"))
                throw new InvalidInputException("Scripts support SELECT, INSERT, UPDATE, DELETE and WITH statements, and SET, IF, ELSE, END IF and RETURN as written by the conversion. Schema, transaction and connection commands are not allowed.", "脚本只支持 SELECT、INSERT、UPDATE、DELETE 和 WITH 语句，以及 SET、IF、ELSE、END IF 和 RETURN，不能包含修改结构、事务或连接的命令。");
        }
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


    internal static HashSet<string> CheckVariables(Script script)
    {
        var parameters = script.Metadata.Parameters.Concat(script.Metadata.Locals).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var token in Statements(script.Sql).SelectMany(s => s))
            if (token[0] is '@' or ':' or '$' or '?' && (!parameters.Contains(token) || token[0] != '@'))
                throw script.Metadata.Declaration != null
                    ? new InvalidInputException("Unknown parameter or variable: " + token + ". Add it before AS, or with DECLARE after AS.", "没有参数或变量 " + token + "。请在 AS 前面添加参数，或在 AS 后面用 DECLARE 声明变量。")
                    : new InvalidInputException("Unknown parameter or local variable: " + token + ". Edit only the SQL body using existing @parameters.", "没有参数或变量 " + token + "。只能修改 SQL 语句，并使用已有的 @参数。");
        return parameters;
    }
}
