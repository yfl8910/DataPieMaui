using System;
using System.Collections.Generic;
using System.Linq;
using DBUtil;

namespace DataPieCore;

// Declaration guard only. SQL Server validates the complete body in the save transaction.
public static class DefinitionSqlValidator
{
    // Export only: normalize the declaration to CREATE and the current catalog name.
    // Do not apply the interactive editor's conservative body restrictions.
    internal static string PrepareCreateForExport(DefinitionObject target, string sql, bool quotedIdentifier)
    {
        var tokens = Scan(sql, quotedIdentifier);
        int position = 0;
        if (tokens.Count == 0 || !(tokens[0].Is("CREATE") || tokens[0].Is("ALTER"))) throw new ArgumentException("Unrecognized module declaration.");
        position++;
        var replacements = new List<(int Start, int Length, string Value)> { (tokens[0].Start, tokens[0].Length, "CREATE") };
        if (position < tokens.Count && tokens[position].Is("OR"))
        {
            if (!tokens[0].Is("CREATE") || position + 1 >= tokens.Count || !tokens[position + 1].Is("ALTER")) throw new ArgumentException("Unrecognized module declaration.");
            foreach (var token in tokens.Skip(position).Take(2)) replacements.Add((token.Start, token.Length, new string(' ', token.Length)));
            position += 2;
        }
        if (position >= tokens.Count || !(target.Kind == "View" ? tokens[position].Is("VIEW") : tokens[position].Is("PROC") || tokens[position].Is("PROCEDURE"))) throw new ArgumentException("Unexpected module type.");
        position++;
        if (position >= tokens.Count || !tokens[position].Identifier) throw new ArgumentException("Module name missing.");
        int firstName = position++;
        if (position < tokens.Count && tokens[position].Symbol("."))
        {
            position++;
            if (position >= tokens.Count || !tokens[position].Identifier) throw new ArgumentException("Module name missing.");
            position++;
        }
        if (position >= tokens.Count || tokens[position].Symbol(".") || tokens[position].Symbol(";")) throw new ArgumentException("Multipart or numbered modules are not supported.");
        replacements.Add((tokens[firstName].Start, tokens[position - 1].Start + tokens[position - 1].Length - tokens[firstName].Start,
            SqlQueryBuilder.QuoteIdentifier(target.Schema, DatabaseTypes.SqlServer) + "." + SqlQueryBuilder.QuoteIdentifier(target.Name, DatabaseTypes.SqlServer)));
        foreach (var change in replacements.OrderByDescending(c => c.Start)) sql = sql.Remove(change.Start, change.Length).Insert(change.Start, change.Value);
        return sql;
    }
    private sealed record Token(string Text, int Start, int Length, bool Word, bool Identifier)
    {
        public bool Is(string keyword) => Word && Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);
        public bool Symbol(string value) => !Word && !Identifier && Text == value;
    }

    internal static string? FirstWord(string sql, bool quotedIdentifier) => Scan(sql, quotedIdentifier).FirstOrDefault()?.Text;

    internal static bool Mentions(string sql, string name)
        => Scan(sql, quotedIdentifier: true).Any(t => t.Identifier && t.Text.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds where CREATE starts, where the name ends, and where the body starts: after the name of a procedure, or after AS of a view.</summary>
    internal static (int Start, int NameEnd, int BodyStart) FindParts(string kind, string sql, bool quotedIdentifier)
    {
        var tokens = Scan(sql, quotedIdentifier);
        static int End(Token token) => token.Start + token.Length;
        int name = tokens.FindIndex(t => kind == "View" ? t.Is("VIEW") : t.Is("PROC") || t.Is("PROCEDURE")) + 1;
        if (name > 0 && name + 1 < tokens.Count && tokens[name + 1].Symbol(".")) name += 2;
        int last = kind == "View" ? tokens.FindIndex(Math.Max(name, 0), t => t.Is("AS")) : name;
        if (name <= 0 || name >= tokens.Count || last < 0) throw new RefusedOperationException("This definition has an unusual form and cannot be copied.", "此定义的写法比较特殊，无法复制。");
        return (tokens[0].Start, End(tokens[name]), End(tokens[last]));
    }

    /// <summary>Whether the query ends with an ORDER BY that SQL Server refuses in a view, because nothing limits the rows.</summary>
    internal static bool OnlySorts(string query, bool quotedIdentifier)
    {
        int depth = 0;
        bool sorts = false, limits = false;
        foreach (var token in Scan(query, quotedIdentifier))
        {
            if (token.Symbol("(")) depth++;
            else if (token.Symbol(")")) depth--;
            else if (depth > 0) continue;
            else if (token.Is("ORDER")) sorts = true;
            else if (token.Is("TOP") || token.Is("OFFSET") || token.Is("FOR")) limits = true;
        }
        return sorts && !limits;
    }

    public static string PrepareAlter(DefinitionObject target, string sql, bool quotedIdentifier = true)
    {
        if (string.IsNullOrWhiteSpace(sql)) throw new InvalidInputException("Enter a definition.", "请输入定义。");
        var tokens = Scan(sql, quotedIdentifier);
        int position = 0;
        bool Take(string word)
        {
            if (position >= tokens.Count || !tokens[position].Is(word)) return false;
            position++; return true;
        }
        if (tokens.Count == 0) throw new InvalidInputException("Enter a definition.", "请输入定义。");
        var first = tokens[0];
        if (Take("CREATE"))
        {
            if (Take("OR") && !Take("ALTER")) throw new InvalidInputException("Expected CREATE OR ALTER.", "开头应为 CREATE OR ALTER。");
        }
        else if (!Take("ALTER")) throw new InvalidInputException("Start with CREATE, ALTER or CREATE OR ALTER.", "请以 CREATE、ALTER 或 CREATE OR ALTER 开头。");
        int declarationEnd = tokens[position - 1].Start + tokens[position - 1].Length;
        bool correctKind = target.Kind switch
        {
            "View" => Take("VIEW"),
            "Procedure" => Take("PROCEDURE") || Take("PROC"),
            _ => false
        };
        if (!correctKind) throw new InvalidInputException("Only a definition of the selected object type can be saved.", "只能保存与所选对象类型相同的定义。");
        bool Named(int index, string name) => index < tokens.Count && tokens[index].Identifier && tokens[index].Text == name;
        bool hasSchema = position + 1 < tokens.Count && tokens[position + 1].Symbol(".");
        if (!(hasSchema ? Named(position, target.Schema) && Named(position + 2, target.Name) : Named(position, target.Name)))
            throw new InvalidInputException($"The definition must target the selected object: {target.DisplayName}. Keep its schema and exact name.", $"定义必须针对所选对象：{target.DisplayName}。请保持架构名和名称完全一致。");
        // Without a schema the server would use the default schema of the login, perhaps another object. The words changed below come before the name.
        if (!hasSchema) sql = sql.Insert(tokens[position].Start, SqlQueryBuilder.QuoteIdentifier(target.Schema, DatabaseTypes.SqlServer) + ".");
        position += hasSchema ? 3 : 1;
        if (position >= tokens.Count || tokens[position].Symbol(".") || tokens[position].Symbol(";"))
            throw new InvalidInputException("Multipart or numbered module names are not supported; include a definition body.", "不支持多段名称或带编号的名称，并且需要写出定义内容。");
        if (tokens.Any(t => t.Is("GO"))) throw new InvalidInputException("Remove GO batch separators before saving.", "保存前请删除 GO 分隔符。");
        // Conservative: quoted identifiers and strings are exempt; bare option keywords
        // are excluded throughout the module, including unusual header forms.
        if (tokens.Skip(position).Any(t => t.Is("ENCRYPTION") || t.Is("NATIVE_COMPILATION") || t.Is("EXTERNAL")))
            throw new InvalidInputException("Encrypted, natively compiled and CLR definitions are not supported.", "不支持加密、本机编译或 CLR 的定义。");
        if (!tokens.Skip(position).Any(t => t.Is("AS"))) throw new InvalidInputException("Include AS and a definition body.", "请写出 AS 和定义内容。");
        if (target.Kind == "View") GuardView(tokens, position);
        // Procedure statements remain part of its body. Do not split or execute them.
        // Preserve comments, literals and body text; replace declaration keywords only.
        if (first.Is("ALTER")) return sql;
        if (declarationEnd == first.Start + first.Length)
            return sql.Remove(first.Start, first.Length).Insert(first.Start, "ALTER");
        // Keep comments between CREATE / OR / ALTER intact by blanking only words.
        foreach (var token in tokens.Take(3).Reverse())
            sql = sql.Remove(token.Start, token.Length).Insert(token.Start, token == first ? "ALTER" : new string(' ', token.Length));
        return sql;
    }

    private static void GuardView(List<Token> tokens, int start)
    {
        // Refuse extra commands with or without optional semicolons. This intentionally
        // accepts a conservative subset; it is not a replacement T-SQL grammar.
        string[] forbidden = { "INSERT", "UPDATE", "DELETE", "MERGE", "EXEC", "EXECUTE", "CREATE", "ALTER", "DROP", "TRUNCATE", "GRANT", "DENY", "REVOKE", "USE", "SET", "DBCC", "BACKUP", "RESTORE", "KILL", "RECONFIGURE", "SHUTDOWN", "WAITFOR", "PRINT", "RAISERROR", "THROW", "RETURN", "DECLARE", "BEGIN", "IF", "WHILE", "INTO", "COMMIT", "ROLLBACK", "SAVE", "BREAK", "CONTINUE", "GOTO", "OPEN", "CLOSE", "FETCH", "DEALLOCATE", "CHECKPOINT", "RECEIVE", "SEND" };
        int depth = 0;
        bool selectAtDepthZero = false;
        for (int i = start; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (forbidden.Any(token.Is)) throw new InvalidInputException("Views must contain only their SELECT query; additional commands are not supported.", "视图只能包含 SELECT 查询，不支持其他命令。");
            if (token.Symbol(";") && i != tokens.Count - 1)
                throw new InvalidInputException("Submit one view definition, with no additional statements.", "请只提交一个视图定义，不要包含其他语句。");
            if (token.Symbol("(")) depth++;
            if (token.Symbol(")") && --depth < 0) throw new InvalidInputException("Unbalanced parentheses.", "括号不匹配。");
            if (token.Is("SELECT") && depth == 0)
            {
                bool setOperator = i > 0 && (tokens[i - 1].Is("UNION") || tokens[i - 1].Is("INTERSECT") || tokens[i - 1].Is("EXCEPT") ||
                    i > 1 && tokens[i - 1].Is("ALL") && tokens[i - 2].Is("UNION"));
                if (selectAtDepthZero && !setOperator) throw new InvalidInputException("Additional SELECT statements are not supported.", "不支持多个 SELECT 语句。");
                selectAtDepthZero = true;
            }
        }
        if (depth != 0 || tokens[^1].Is("SELECT") || tokens[^1].Is("AS")) throw new InvalidInputException("Incomplete view definition.", "视图定义不完整。");
    }

    private static List<Token> Scan(string sql, bool quotedIdentifier)
    {
        var tokens = new List<Token>();
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (SqlText.StartsLineComment(sql, i))
            { while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r') i++; continue; }
            if (SqlText.StartsBlockComment(sql, i))
            {
                i = SqlText.BlockCommentEnd(sql, i, nested: true);
                if (i < 0) throw new InvalidInputException("Unterminated SQL comment.", "SQL 中有未结束的注释。");
                continue;
            }
            int start = i++;
            if (c is '[' or '"' or '\'')
            {
                i = SqlText.QuoteEnd(sql, start, bracketEscape: true);
                if (i < 0) throw new InvalidInputException("Unterminated SQL literal or identifier.", "SQL 中有未结束的引号或方括号。");
                bool identifier = c == '[' || c == '"' && quotedIdentifier;
                string value = sql[start..i];
                tokens.Add(new(identifier ? SqlText.Unquote(value, bracketEscape: true) : value, start, i - start, false, identifier));
            }
            else
            {
                bool word = char.IsLetter(c) || c is '_' or '@' or '#';
                if (word) while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '@' or '#' or '$')) i++;
                tokens.Add(new(sql.Substring(start, i - start), start, i - start, word, word));
            }
        }
        return tokens;
    }
}
