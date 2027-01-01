using static DataPieCore.SqlQueryBuilder;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
namespace DataPieCore;

// Explicit supported-subset translation; unknown SQLite constructs are rejected, never guessed.
internal static class SQLiteToTSql
{
    private static readonly Regex Lexer = new(@"--[^\r\n]*|/\*[\s\S]*?\*/|'(?:''|[^'])*'|\[(?:\]\]|[^\]])*\]|""(?:""""|[^""])*""|`(?:``|[^`])*`|[\p{L}_@][\p{L}\p{N}_$@]*|\d+(?:\.\d+)?|\|\||<>|!=|<=|>=|\S");
    private static readonly HashSet<string> SqlConstructs = new(StringComparer.OrdinalIgnoreCase)
    { "IN", "EXISTS", "OVER", "VALUES", "AS", "SELECT", "FROM", "WHERE", "ON", "AND", "OR", "NOT" };
    private static readonly HashSet<string> CommonFunctions = new(StringComparer.OrdinalIgnoreCase)
    { "COALESCE", "NULLIF", "ABS", "UPPER", "LOWER", "REPLACE", "ROUND", "COUNT", "SUM", "AVG", "MIN", "MAX", "ROW_NUMBER", "RANK", "DENSE_RANK", "LAG", "LEAD" };
    private static readonly HashSet<string> ForbiddenTokens = new(StringComparer.OrdinalIgnoreCase)
    { "PRAGMA", "ATTACH", "DETACH", "VACUUM", "RETURNING", "LIMIT", "CONFLICT", "RAISE", "CREATE", "ALTER", "DROP", "BEGIN", "COMMIT", "ROLLBACK", "GO", "GLOB", "MATCH", "REGEXP", "COLLATE", "ISNULL", "NOTNULL" };

    private static string Name(string token) => SqlText.Name(token);
    private static string QuoteToken(string token) => token.StartsWith("\"") || token.StartsWith("`") ? SqlServerName(Name(token)) : token.StartsWith("'") ? "N" + token : token;
    private static List<string> Tokens(string sql) => Lexer.Matches(sql).Cast<Match>().Select(m => m.Value).Where(t => !t.StartsWith("--") && !t.StartsWith("/*")).ToList();
    private static string Unwrap(string text)
    {
        var tokens = Tokens(text);
        while (tokens.Count > 1 && tokens[0] == "(" && tokens[^1] == ")")
        {
            int d = 0; bool whole = true;
            for (int i = 0; i < tokens.Count - 1; i++) { if (tokens[i] == "(") d++; else if (tokens[i] == ")") d--; if (d == 0) { whole = false; break; } }
            if (!whole) break; tokens.RemoveAt(tokens.Count - 1); tokens.RemoveAt(0);
        }
        return string.Join(" ", tokens);
    }
    internal static string Expression(string sql) => Rewrite(Tokens(sql));
    private static string Rewrite(List<string> tokens)
    {
        var result = new List<string>();
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token == "||") throw new NotSupportedException("SQLite concatenation requires explicit NULL-semantics review.");
            if (token is "'" or "\"" or "`") throw new NotSupportedException("Unclosed SQL literal or identifier.");
            if (i + 1 >= tokens.Count || tokens[i + 1] != "(" || token.StartsWith("[") || token.StartsWith("\"") || token.StartsWith("`") || token.StartsWith("'") || !Regex.IsMatch(token, @"^[\p{L}_][\p{L}\p{N}_]*$") || SqlConstructs.Contains(token) || i > 0 && tokens[i - 1].Equals("INTO", StringComparison.OrdinalIgnoreCase))
            { result.Add(QuoteToken(token)); continue; }
            string upper = token.ToUpperInvariant();
            int end = i + 2, depth = 1; var args = new List<List<string>> { new() };
            for (; end < tokens.Count; end++)
            {
                if (tokens[end] == "(") depth++;
                if (tokens[end] == ")" && --depth == 0) break;
                if (tokens[end] == "," && depth == 1) args.Add(new()); else args[^1].Add(tokens[end]);
            }
            if (end == tokens.Count) throw new NotSupportedException("Unbalanced function parentheses.");
            var a = args.Select(Rewrite).ToArray(); string expression;
            if (upper == "CAST")
            {
                var raw = args[0]; int nest = 0, at = -1;
                for (int j = 0; j < raw.Count; j++) { if (raw[j] == "(") nest++; if (raw[j] == ")") nest--; if (nest == 0 && raw[j].Equals("AS", StringComparison.OrdinalIgnoreCase)) at = j; }
                if (at < 0) throw new NotSupportedException("Invalid CAST.");
                string type = string.Join(" ", raw.Skip(at + 1)).ToUpperInvariant();
                type = type switch { "INTEGER" or "INT" => "BIGINT", "REAL" => "FLOAT", "TEXT" => "NVARCHAR(MAX)", "NUMERIC" => "DECIMAL(38,10)", "FLOAT" or "BIGINT" => type, _ => throw new NotSupportedException("Unsupported SQLite CAST: " + type) };
                expression = "CAST(" + Rewrite(raw.Take(at).ToList()) + " AS " + type + ")";
            }
            else if (upper == "IFNULL" && a.Length == 2) expression = "ISNULL(" + string.Join(", ", a) + ")";
            else if ((upper == "RTRIM" || upper == "LTRIM" || upper == "TRIM") && (a.Length == 1 || a.Length == 2 && Unwrap(args[1].SingleOrDefault() ?? "") == "' '")) expression = upper + "(" + a[0] + ")";
            else if (upper == "DATETIME" && a.Length == 2 && string.Join(",", args.Select(x => string.Join("", x))) == "'now','localtime'") expression = "GETDATE()";
            else if (upper == "LENGTH" && a.Length == 1) expression = "(CASE WHEN " + a[0] + " IS NULL THEN NULL ELSE LEN(CONCAT(CAST(" + a[0] + " AS NVARCHAR(MAX)), N'#')) - 1 END)";
            else if ((upper == "SUBSTR" || upper == "SUBSTRING") && (a.Length == 2 || a.Length == 3))
            {
                string start = Unwrap(string.Join(" ", args[1]));
                if (!int.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1) throw new NotSupportedException("SUBSTR with dynamic/nonpositive start requires manual conversion.");
                if (a.Length == 3 && (!int.TryParse(Unwrap(string.Join(" ", args[2])), out int length) || length < 0)) throw new NotSupportedException("SUBSTR with dynamic/negative length requires manual conversion.");
                expression = "SUBSTRING(" + a[0] + ", " + n + ", " + (a.Length == 3 ? a[2] : "2147483647") + ")";
            }
            else if (upper == "STRFTIME" && a.Length == 2)
            {
                string format = string.Join("", args[0]); string date = "TRY_CONVERT(DATETIME2, " + a[1] + ")";
                expression = format switch
                {
                    "'%Y'" => "CONVERT(NVARCHAR(4), DATEPART(YEAR, " + date + "))",
                    "'%m'" => "RIGHT(N'0' + CONVERT(NVARCHAR(2), DATEPART(MONTH, " + date + ")), 2)",
                    "'%d'" => "RIGHT(N'0' + CONVERT(NVARCHAR(2), DATEPART(DAY, " + date + ")), 2)",
                    "'%Y-%m-%d'" => "CONVERT(NVARCHAR(10), " + date + ", 23)",
                    _ => throw new NotSupportedException("Unsupported strftime format: " + format)
                };
            }
            else if ((upper == "MAX" || upper == "MIN") && a.Length > 1)
                expression = "(CASE WHEN " + string.Join(" OR ", a.Select(x => x + " IS NULL")) + " THEN NULL ELSE (SELECT " + upper + "(v) FROM (VALUES " + string.Join(", ", a.Select(x => "(" + x + ")")) + ") AS _values(v)) END)";
            else if (upper == "AVG" && a.Length == 1)
            {
                // SQL Server cuts the decimals off the average of integers.
                bool distinct = args[0].Count > 0 && args[0][0].Equals("DISTINCT", StringComparison.OrdinalIgnoreCase);
                expression = "AVG(" + (distinct ? "DISTINCT " : "") + "CAST(" + Rewrite(args[0].Skip(distinct ? 1 : 0).ToList()) + " AS FLOAT))";
            }
            else if (CommonFunctions.Contains(upper)) expression = upper + "(" + string.Join(", ", a) + ")";
            else throw new NotSupportedException("Unsupported SQLite function: " + token);
            result.Add(expression); i = end;
        }
        return string.Join(" ", result);
    }
    // SQLite omits the target from FROM. Bind it explicitly in T-SQL and keep the
    // entire predicate together, including any AND/OR filters on the target.
    private static bool PrepareUpdate(List<string> tokens, int start)
    {
        int depth = 0, from = -1, where = -1;
        for (int i = start + 1; i < tokens.Count && tokens[i] != ";"; i++)
        {
            if (tokens[i] == "(") depth++;
            else if (tokens[i] == ")") depth--;
            else if (depth == 0 && tokens[i].Equals("FROM", StringComparison.OrdinalIgnoreCase)) from = i;
            else if (depth == 0 && tokens[i].Equals("WHERE", StringComparison.OrdinalIgnoreCase)) { where = i; break; }
        }
        if (from < 0) return false;
        static bool Identifier(string text) => text[0] is '[' or '"' or '`' ||
            Regex.IsMatch(text, @"^[\p{L}_][\p{L}\p{N}_$]*$");
        static NotSupportedException Unsupported() => new("SQLite UPDATE FROM requires one distinct source table and a WHERE predicate.");
        if (from < start + 4) throw Unsupported();
        bool alias = tokens[start + 2].Equals("AS", StringComparison.OrdinalIgnoreCase);
        int set = start + (alias ? 4 : 2);
        if (from <= set || !tokens[set].Equals("SET", StringComparison.OrdinalIgnoreCase)
            || !Identifier(tokens[start + 1]) || (alias && !Identifier(tokens[start + 3]))
            || where - from is < 2 or > 4 || !Identifier(tokens[from + 1])
            || (where - from == 4 && !tokens[from + 2].Equals("AS", StringComparison.OrdinalIgnoreCase))
            || !Identifier(tokens[where - 1])) throw Unsupported();

        var target = tokens.GetRange(start + 1, set - start - 1);
        if (Name(target[0]).Equals(Name(tokens[from + 1]), StringComparison.OrdinalIgnoreCase)
            || Name(target[^1]).Equals(Name(tokens[where - 1]), StringComparison.OrdinalIgnoreCase))
            throw Unsupported();
        tokens[where] = "ON";
        tokens.InsertRange(from + 1, target.Concat(new[] { "INNER", "JOIN" }));
        if (alias) tokens.RemoveRange(start + 1, 2);
        return true;
    }

    private static void ConvertLimit(List<string> tokens)
    {
        int end = tokens.Count - 2;
        if (end < 5 || !tokens[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
            !tokens[end].Equals("LIMIT", StringComparison.OrdinalIgnoreCase) ||
            !long.TryParse(tokens[^1], NumberStyles.None, CultureInfo.InvariantCulture, out _)) return;
        bool ordered = false;
        int depth = 0;
        for (int i = 1; i < end; i++)
        {
            if (tokens[i] == "(") depth++;
            if (tokens[i] == ")") depth--;
            if (depth != 0) continue;
            string word = tokens[i].ToUpperInvariant();
            if (word is "UNION" or "INTERSECT" or "EXCEPT" or "OFFSET" or ";") return;
            if (word == "ORDER" && tokens[i + 1].Equals("BY", StringComparison.OrdinalIgnoreCase)) ordered = true;
        }
        if (!ordered || depth != 0) return;
        string count = tokens[^1];
        tokens.RemoveRange(end, 2);
        tokens.Insert(tokens[1].ToUpperInvariant() is "DISTINCT" or "ALL" ? 2 : 1, $"TOP ({count})");
    }

    // Restrict + to a single projection of known text operands. Do not change
    // precedence in arithmetic or use CONCAT, which treats NULL as an empty string.
    private static void ConvertTextProjection(DbConnection db, List<string> tokens)
    {
        if (!tokens[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase)) return;
        int from = tokens.FindIndex(t => t.Equals("FROM", StringComparison.OrdinalIgnoreCase));
        if (from < 4 || from + 1 >= tokens.Count || tokens.Skip(from + 2).Any(t =>
            t.ToUpperInvariant() is "JOIN" or "FROM" or "," or "UNION" or "EXCEPT" or "INTERSECT" or "||")) return;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name, type FROM pragma_table_info(@table)";
        var table = cmd.CreateParameter();
        table.ParameterName = "@table"; table.Value = Name(tokens[from + 1]); cmd.Parameters.Add(table);
        using var reader = cmd.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            if (Regex.IsMatch(reader.GetString(1), @"^(?:TEXT|N?VARCHAR|N?CHAR)(?:\s*\(\d+\))?$", RegexOptions.IgnoreCase))
                columns.Add(reader.GetString(0));
        bool Text(string token) => token.StartsWith("'") || columns.Contains(Name(token));
        var parts = new List<string>();
        for (int i = 1; i < from;)
        {
            int start = i;
            if (i + 5 < from && tokens[i].Equals("COALESCE", StringComparison.OrdinalIgnoreCase) &&
                tokens[i+1] == "(" && Text(tokens[i+2]) && tokens[i+3] == "," && Text(tokens[i+4]) && tokens[i+5] == ")")
                i += 6;
            else if (Text(tokens[i])) i++;
            else return;
            parts.Add("CAST(" + Rewrite(tokens.GetRange(start, i - start)) + " AS NVARCHAR(MAX))");
            if (i < from && (tokens[i++] != "||" || i == from)) return;
        }
        tokens.RemoveRange(1, from - 1);
        tokens.Insert(1, string.Join(" + ", parts));
    }

    internal static string Body(string sql, IReadOnlyCollection<string> parameters, Action? joinedUpdate = null, DbConnection? db = null)
    {
        var tokens = Tokens(sql);
        // SQL Server usually ignores the case anyway.
        for (int i = tokens.Count - 2; i >= 0; i--) if (tokens[i].Equals("COLLATE", StringComparison.OrdinalIgnoreCase) && tokens[i + 1].Equals("NOCASE", StringComparison.OrdinalIgnoreCase)) tokens.RemoveRange(i, 2);
        // Bytes, such as a unique identifier.
        for (int i = tokens.Count - 2; i >= 0; i--) if (tokens[i].Equals("X", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(tokens[i + 1], "^'[0-9A-Fa-f]*'$")) { tokens[i] = "0x" + tokens[i + 1].Trim('\''); tokens.RemoveAt(i + 1); }
        if (tokens.Contains("LIMIT", StringComparer.OrdinalIgnoreCase)) ConvertLimit(tokens);
        if (tokens.Any(ForbiddenTokens.Contains)) throw new NotSupportedException("SQLite statement options, DDL or transaction commands require manual conversion.");
        foreach (var token in tokens.Where(t => t.StartsWith("@"))) if (!parameters.Contains(token, StringComparer.OrdinalIgnoreCase)) throw new NotSupportedException("Parameter metadata missing for " + token);
        string? statement = null;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] == ";") { statement = null; continue; }
            if (statement == null)
            {
                statement = tokens[i].ToUpperInvariant();
                if (statement == "UPDATE" && PrepareUpdate(tokens, i)) joinedUpdate?.Invoke();
                if (statement is not ("SELECT" or "UPDATE" or "DELETE" or "INSERT" or "WITH"))
                    throw new NotSupportedException("Only SELECT, INSERT, UPDATE, DELETE and WITH statements are supported.");
            }
            if (tokens[i].Equals("main", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count && tokens[i + 1] == ".") throw new NotSupportedException("SQLite main schema qualification requires manual conversion.");
            if ((tokens[i].Equals("INSERT", StringComparison.OrdinalIgnoreCase) || tokens[i].Equals("UPDATE", StringComparison.OrdinalIgnoreCase)) && i + 1 < tokens.Count && tokens[i + 1].Equals("OR", StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException("SQLite conflict handling requires manual conversion.");
            if (tokens[i].Equals("UPDATE", StringComparison.OrdinalIgnoreCase) && i + 3 < tokens.Count && tokens[i + 2].Equals("AS", StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException("Aliased SQLite UPDATE requires manual conversion.");
        }
        if (db != null && tokens.Contains("||")) ConvertTextProjection(db, tokens);
        return Rewrite(tokens);
    }
}
