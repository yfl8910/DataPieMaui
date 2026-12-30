using System;
using System.Collections.Generic;
using System.Linq;
using DBUtil;

namespace DataPieCore;

// Delimit statements without interpreting semicolons inside literals, identifiers or comments.
public static class SQLiteDefinitionValidator
{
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

    internal static bool Mentions(string sql, string name)
        => Statements(sql).Any(words => words.Any(word => word[0] != '\'' && SQLiteTableSql.Unquote(word).Equals(name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Finds where CREATE starts, where the name of the view ends, and where its query starts.</summary>
    internal static (int Start, int NameEnd, int BodyStart) FindViewParts(string sql)
    {
        var words = Statements(sql, out _, out var offsets)[0];
        int End(int index) => offsets[0][index] + words[index].Length;
        int name = words.FindIndex(word => word.Equals("VIEW", StringComparison.OrdinalIgnoreCase)) + 1;
        if (name > 0 && name + 1 < words.Count && words[name + 1] == ".") name += 2;
        int start = name <= 0 || name >= words.Count ? -1 : words.FindIndex(name + 1, word => word.Equals("AS", StringComparison.OrdinalIgnoreCase));
        if (start < 0) throw new RefusedOperationException("This definition has an unusual form and cannot be copied.", "此定义的写法比较特殊，无法复制。");
        return (offsets[0][0], End(name), End(start));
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
        foreach (var (statement, step) in statements.Zip(SQLiteProcedureScripts.ReadSteps(sql)))
        {
            if (step.Kind != SQLiteProcedureScripts.StepKind.Sql) continue;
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

    public static string Prepare(DefinitionObject target, string sql)
    {
        if (target.Kind == "Procedure")
        {
            if (SQLiteProcedureScripts.HasDeclaration(sql)) SQLiteProcedureScripts.Parse(sql, "");
            else CheckProcedureStatements(sql);
            return sql;
        }
        var statements = Statements(sql);
        if (target.Kind != "View" || target.Schema != "main" || statements.Count != 1)
            throw new InvalidInputException("Provide one CREATE VIEW statement for the selected main view.", "请为所选视图提供一个 CREATE VIEW 语句。");
        var t = statements[0];
        if (t.Count < 5 || !t[0].Equals("CREATE", StringComparison.OrdinalIgnoreCase) || !t[1].Equals("VIEW", StringComparison.OrdinalIgnoreCase))
            throw new InvalidInputException("Provide CREATE VIEW without TEMP or IF NOT EXISTS.", "请使用 CREATE VIEW，不要加 TEMP 或 IF NOT EXISTS。");
        int nameIndex = 2;
        if (t.Count > 4 && t[3] == ".")
        {
            if (!SQLiteTableSql.Unquote(t[2]).Equals("main", StringComparison.OrdinalIgnoreCase)) throw new InvalidInputException("Only main views can be edited.", "只能编辑主数据库中的视图。");
            nameIndex = 4;
        }
        if (!SQLiteTableSql.Unquote(t[nameIndex]).Equals(target.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidInputException("The view name must match the selected object.", "视图名称必须与所选对象一致。");
        return sql;
    }
}
