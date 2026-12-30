#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
namespace DataPieCore;

// A conservative display formatter: never rewrites identifiers, literals or SQL tokens.
public static class SqlDisplayFormatter
{
    private record Token(string Text, bool Protected, bool Line = false);
    public static string Format(string sql)
    {
        if (sql.Length > 2_000_000) throw new RefusedOperationException("SQL is too large to format.", "SQL 太长，无法格式化。");
        var tokens = Scan(sql);
        var output = new StringBuilder();
        int depth = 0;
        int parentheses = 0, cases = 0;
        string? statement = null;
        bool insertSelectSeen = false;
        bool fresh = true, blank = false;
        void NewLine() { if (!fresh) { output.AppendLine(); fresh = true; } }
        void BlankLine()
        {
            NewLine();
            if (output.Length > 0 && !blank) { output.AppendLine(); blank = true; }
        }
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            var upper = token.Text.ToUpperInvariant();
            var previous = index > 0 ? tokens[index - 1].Text.ToUpperInvariant() : "";
            bool command = !token.Protected && parentheses == 0 && cases == 0 && upper is "SELECT" or "UPDATE" or "INSERT" or "DELETE";
            if (command)
            {
                bool continuation = upper == "SELECT" && (previous is "UNION" or "ALL" or "EXCEPT" or "INTERSECT" || statement == "INSERT" && !insertSelectSeen);
                if (statement != null && !continuation && previous != "THEN") BlankLine();
                if (!continuation) { statement = upper; insertSelectSeen = false; }
                else if (statement == "INSERT") insertSelectSeen = true;
            }
            bool clause = !token.Protected && upper is "SELECT" or "FROM" or "WHERE" or "JOIN" or "LEFT" or "RIGHT" or "INNER" or "GROUP" or "ORDER" or "HAVING" or "UNION" or "WHEN" or "ELSE" or "BEGIN" or "END" or "UPDATE" or "INSERT" or "DELETE" or "SET" or "RETURN";
            bool blockEnd = !token.Protected && upper == "END" && cases == 0;
            if (!token.Protected && upper == "END")
            {
                if (cases > 0) cases--;
                else depth = Math.Max(0, depth - 1);
            }
            if (clause || token.Line) NewLine();
            if (fresh) { output.Append(' ', Math.Min(depth, 20) * 4); fresh = false; }
            else output.Append(' ');
            output.Append(token.Text);
            blank = false;
            if (!token.Protected && upper == "CASE") cases++;
            if (!token.Protected && token.Text == "(") parentheses++;
            if (!token.Protected && token.Text == ")") parentheses = Math.Max(0, parentheses - 1);
            if (!token.Protected && upper == "BEGIN") { depth++; statement = null; }
            if (token.Text == ";" || blockEnd && (index + 1 == tokens.Count || tokens[index + 1].Text != ";"))
            {
                BlankLine(); statement = null;
            }
            else if (token.Line || token.Text == "," || !token.Protected && upper == "BEGIN") NewLine();
        }
        var formatted = output.ToString().Trim();
        if (!tokens.Select(t => t.Text).SequenceEqual(Scan(formatted).Select(t => t.Text)))
            throw new RefusedOperationException("Formatting could not preserve all SQL tokens. Original text retained.", "格式化无法保证 SQL 内容不变，已保留原文。");
        return formatted;
    }
    private static List<Token> Scan(string sql)
    {
        var result = new List<Token>();
        for (int i = 0; i < sql.Length;)
        {
            if (char.IsWhiteSpace(sql[i])) { i++; continue; }
            int start = i;
            // Preserve standalone SQL Server batch separators and repeat counts.
            if (SqlServerScript.IsSeparator(sql, i, out int separatorEnd, out _))
            { result.Add(new Token(sql[i..separatorEnd].TrimEnd('\r', ' ', '\t'), true, true)); i = separatorEnd; continue; }
            if (SqlText.StartsLineComment(sql, i))
            {
                int end = SqlText.LineEnd(sql, i);
                result.Add(new Token(sql.Substring(i, end-i).TrimEnd('\r'), true, true)); i = end; continue;
            }
            if (SqlText.StartsBlockComment(sql, i))
            {
                i = SqlText.BlockCommentEnd(sql, i, nested: true);
                if (i < 0) throw new RefusedOperationException("Unclosed SQL comment. Original text retained.", "SQL 中有未结束的注释，已保留原文。");
                result.Add(new Token(sql.Substring(start,i-start),true)); continue;
            }
            if ((sql[i] is 'N' or 'n' or 'X' or 'x') && i+1 < sql.Length && sql[i+1]=='\'') i++;
            if (sql[i] is '\'' or '"' or '[' or '`')
            {
                i = SqlText.QuoteEnd(sql, i, bracketEscape: true);
                if (i < 0) throw new RefusedOperationException("Unclosed SQL string or identifier. Original text retained.", "SQL 中有未结束的引号或方括号，已保留原文。");
                result.Add(new Token(sql.Substring(start,i-start),true)); continue;
            }
            if (sql[i] is '(' or ')' or ',' or ';') i++;
            else
            {
                while (i < sql.Length && !char.IsWhiteSpace(sql[i]) && sql[i] is not ('\'' or '"' or '[' or '`' or '(' or ')' or ',' or ';'))
                {
                    if (SqlText.StartsLineComment(sql, i) || SqlText.StartsBlockComment(sql, i)) break;
                    i++;
                }
                if (i == start) i++;
            }
            result.Add(new Token(sql.Substring(start,i-start),false));
        }
        return result;
    }
}
