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

    public static string Prepare(DefinitionObject target, string sql)
    {
        var statements = Statements(sql);
        if (target.Kind == "Procedure")
        {
            foreach (var (statement, step) in statements.Zip(SQLiteProcedureScripts.ReadSteps(sql)))
                if (step.Kind == SQLiteProcedureScripts.StepKind.Sql && !new[] { "SELECT", "INSERT", "UPDATE", "DELETE", "REPLACE", "WITH" }.Contains(statement[0].ToUpperInvariant()))
                    throw new InvalidInputException("Scripts support SELECT, INSERT, UPDATE, DELETE and WITH statements, and SET, IF, ELSE, END IF and RETURN as written by the conversion. Schema, transaction and connection commands are not allowed.", "脚本只支持 SELECT、INSERT、UPDATE、DELETE 和 WITH 语句，以及转换时写入的 SET、IF、ELSE、END IF 和 RETURN，不能包含修改结构、事务或连接的命令。");
            return sql;
        }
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
