#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataPieCore;

public enum SqlRiskKind { UpdateAll, DeleteAll, Truncate, Drop }
public sealed record SqlWarning(SqlRiskKind Kind, string Target)
{
    public string English => Kind switch
    {
        SqlRiskKind.UpdateAll => $"UPDATE {Target} has no WHERE condition and changes every row.",
        SqlRiskKind.DeleteAll => $"DELETE {Target} has no WHERE condition and removes every row.",
        SqlRiskKind.Truncate => $"TRUNCATE {Target} removes every row.",
        _ => $"DROP {Target} permanently removes it."
    };
    public string Chinese => Kind switch
    {
        SqlRiskKind.UpdateAll => $"UPDATE {Target} 没有 WHERE 条件，会修改所有行。",
        SqlRiskKind.DeleteAll => $"DELETE {Target} 没有 WHERE 条件，会删除所有行。",
        SqlRiskKind.Truncate => $"TRUNCATE {Target} 会清空所有行。",
        _ => $"DROP {Target} 会永久删除该对象。"
    };
}

/// <summary>Finds statements that change data without a condition. This is a warning for mistakes, not a security boundary.</summary>
public static class SqlRisk
{
    private static HashSet<string> Words(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> StatementWords = Words("UPDATE DELETE INSERT TRUNCATE DROP CREATE ALTER EXEC EXECUTE DECLARE MERGE IF WHILE BEGIN PRINT RETURN COMMIT ROLLBACK GO SELECT");
    // Trigger events, foreign key actions, upserts and MERGE branches also use UPDATE and DELETE.
    private static readonly HashSet<string> NotStatementAfter = Words("ON FOR DO OF AFTER BEFORE THEN OR , GRANT DENY REVOKE");
    private static readonly HashSet<string> MinorObjects = Words("INDEX CONSTRAINT STATISTICS DEFAULT RULE SYNONYM NOT");
    private static readonly HashSet<string> WriteWords = Words("INSERT UPDATE DELETE MERGE TRUNCATE DROP CREATE ALTER EXEC EXECUTE INTO GRANT REVOKE DENY BACKUP RESTORE DBCC BULK "
        + "WRITETEXT UPDATETEXT KILL SHUTDOWN RECONFIGURE COMMIT OPENROWSET OPENQUERY OPENDATASOURCE");
    private static readonly HashSet<string> ReadStarts = Words("SELECT WITH DECLARE SET IF PRINT ( ;");

    // Transaction control is not listed as a change: it does not alter data by itself.
    private static readonly HashSet<string> SQLiteReads = Words("SELECT VALUES EXPLAIN ( BEGIN COMMIT END ROLLBACK SAVEPOINT RELEASE");

    private static bool Is(this SQLiteTableSql.Token token, HashSet<string> words) => !token.Quoted && words.Contains(token.Text);

    internal static bool StartsStatement(SQLiteTableSql.Token token) => token.Is(StatementWords);

    // A definition fills its batch, so what follows GO is checked separately.
    public static IReadOnlyList<SqlWarning> Analyze(string sql, string databaseType) => databaseType == DatabaseTypes.SqlServer
        ? SqlServerScript.Parts(sql ?? "").SelectMany(batch => AnalyzeBatch(batch.Text, sqlServer: true)).Distinct().ToArray()
        : AnalyzeBatch(sql, sqlServer: false);

    private static IReadOnlyList<SqlWarning> AnalyzeBatch(string sql, bool sqlServer)
    {
        List<SQLiteTableSql.Token> tokens;
        try { tokens = SQLiteTableSql.Tokenize(sql ?? "", sqlServer); }
        // The database rejects unterminated text.
        catch (FormatException) { return []; }
        var warnings = new List<SqlWarning>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (Variable(tokens, i)) continue;
            var token = tokens[i];
            if (token.Is("CREATE") || token.Is("ALTER"))
            {
                int kind = i + 1;
                while (kind < tokens.Count && (tokens[kind].Is("OR") || tokens[kind].Is("ALTER") || tokens[kind].Is("TEMP") || tokens[kind].Is("TEMPORARY"))) kind++;
                // Statements inside a definition do not run now.
                if (kind < tokens.Count && (tokens[kind].Is("PROC") || tokens[kind].Is("PROCEDURE") || tokens[kind].Is("TRIGGER") || tokens[kind].Is("FUNCTION")))
                {
                    if (sqlServer) break;
                    for (int cases = 0; i < tokens.Count; i++)
                    {
                        if (tokens[i].Is("CASE")) cases++;
                        else if (tokens[i].Is("END") && cases-- == 0) break;
                    }
                }
                continue;
            }
            bool update = token.Is("UPDATE"), delete = token.Is("DELETE");
            if (update || delete)
            {
                if (i > 0 && tokens[i - 1].Is(NotStatementAfter)) continue;
                int next = i + 1;
                if (next < tokens.Count && (tokens[next].Is("STATISTICS") || tokens[next].Text == "(")) continue;
                if (next + 1 < tokens.Count && tokens[next].Is("OR")) next += 2;
                if (next < tokens.Count && tokens[next].Is("TOP"))
                {
                    next++;
                    if (next < tokens.Count && tokens[next].Text == "(") next = SkipGroup(tokens, next); else next++;
                    if (next < tokens.Count && tokens[next].Is("PERCENT")) next++;
                }
                if (delete && next < tokens.Count && tokens[next].Is("FROM")) next++;
                string target = Name(tokens, ref next);
                if (!Temporary(target) && !HasCondition(tokens, next)) warnings.Add(new(update ? SqlRiskKind.UpdateAll : SqlRiskKind.DeleteAll, target));
            }
            else if (token.Is("TRUNCATE"))
            {
                int next = i + 1;
                if (next < tokens.Count && tokens[next].Is("TABLE")) next++;
                string target = Name(tokens, ref next);
                if (!Temporary(target)) warnings.Add(new(SqlRiskKind.Truncate, target));
            }
            else if (token.Is("DROP"))
            {
                int next = i + 1;
                if (next >= tokens.Count || tokens[next].Is(MinorObjects)) continue;
                string kind = tokens[next].Text.ToUpperInvariant();
                next++;
                if (next + 1 < tokens.Count && tokens[next].Is("IF") && tokens[next + 1].Is("EXISTS")) next += 2;
                // SQLite allows ALTER TABLE t DROP name.
                if (next >= tokens.Count || tokens[next].Text is ";" or ")") { warnings.Add(new(SqlRiskKind.Drop, tokens[i + 1].Text)); continue; }
                while (true)
                {
                    string target = Name(tokens, ref next);
                    if (!Temporary(target)) warnings.Add(new(SqlRiskKind.Drop, (kind + " " + target).Trim()));
                    if (next >= tokens.Count || tokens[next].Text != ",") break;
                    next++;
                }
            }
        }
        return warnings.Distinct().ToArray();
    }

    /// <summary>Whether running the SQL may change the database. Unknown statements count as changes; SQL that cannot run does not.</summary>
    public static bool MayChange(string sql, string databaseType)
    {
        bool sqlServer = databaseType == DatabaseTypes.SqlServer;
        List<SQLiteTableSql.Token> tokens;
        try { tokens = SQLiteTableSql.Tokenize(sql ?? "", sqlServer); }
        catch (FormatException) { return false; }
        if (sqlServer) return !ReadsOnly(sql ?? "");
        for (int start = 0; start < tokens.Count;)
        {
            int end = tokens.FindIndex(start, t => t.Text == ";");
            if (end < 0) end = tokens.Count;
            if (end > start && !tokens[start].Is(SQLiteReads))
            {
                var statement = tokens.GetRange(start, end - start);
                bool reads = statement[0].Is("PRAGMA") && statement.All(t => t.Text != "=")
                    || statement[0].Is("WITH") && !statement.Where((t, i) => t.Is("INSERT") || t.Is("UPDATE") || t.Is("DELETE")
                        || t.Is("REPLACE") && i + 1 < statement.Count && statement[i + 1].Is("INTO")).Any();
                if (!reads) return true;
            }
            start = end + 1;
        }
        return false;
    }

    /// <summary>Whether the SQL may add, change or remove tables, views or procedures. Temporary SQL Server tables do not count.</summary>
    public static bool MayChangeSchema(string sql, string databaseType)
    {
        bool sqlServer = databaseType == DatabaseTypes.SqlServer;
        List<SQLiteTableSql.Token> tokens;
        try { tokens = SQLiteTableSql.Tokenize(sql ?? "", sqlServer); }
        catch (FormatException) { return false; }
        for (int i = 0; i < tokens.Count; i++)
        {
            if (Variable(tokens, i)) continue;
            bool definition = tokens[i].Is("CREATE") || tokens[i].Is("ALTER") || tokens[i].Is("DROP") || sqlServer && tokens[i].Text.Equals("sp_rename", StringComparison.OrdinalIgnoreCase);
            bool into = sqlServer && tokens[i].Is("INTO") && i > 0 && !tokens[i - 1].Is("INSERT") && !tokens[i - 1].Is("MERGE");
            if (!definition && !into) continue;
            // The name follows TABLE, or TABLE IF EXISTS.
            if (sqlServer && tokens.Skip(i + 1).Take(into ? 1 : 4).TakeWhile(t => t.Text != "(").Any(t => t.Text.StartsWith('#'))) continue;
            return true;
        }
        return false;
    }

    /// <summary>Whether a SQL Server script contains only statements that read. Unknown statements count as changes.</summary>
    internal static bool ReadsOnly(string sql) => SqlServerScript.Parts(sql ?? "").All(batch => BatchReadsOnly(batch.Text));

    private static bool BatchReadsOnly(string sql)
    {
        List<SQLiteTableSql.Token> tokens;
        try { tokens = SQLiteTableSql.Tokenize(sql ?? "", sqlServer: true); }
        catch (FormatException) { return false; }
        // A batch may start with a procedure name instead of EXEC.
        if (tokens.Count > 0 && !tokens[0].Is(ReadStarts)) return false;
        for (int i = 0; i < tokens.Count; i++)
            if (!Variable(tokens, i) && (tokens[i].Is(WriteWords)
                || (tokens[i].Is("ENABLE") || tokens[i].Is("DISABLE")) && i + 1 < tokens.Count && tokens[i + 1].Is("TRIGGER")
                || tokens[i].Is("NEXT") && i + 1 < tokens.Count && tokens[i + 1].Is("VALUE"))) return false;
        return true;
    }

    private static bool Variable(List<SQLiteTableSql.Token> tokens, int i) => i > 0 && tokens[i - 1].Text is "@" or "#" && tokens[i - 1].End == tokens[i].Start;
    private static bool Temporary(string name) => name.StartsWith('#') || name.StartsWith('@');

    private static string Name(List<SQLiteTableSql.Token> tokens, ref int i)
    {
        if (i >= tokens.Count) return "";
        string name = tokens[i++].Text;
        while (i < tokens.Count && tokens[i].Start == tokens[i - 1].End && (name[^1] is '.' or '#' or '@' || tokens[i].Text[0] == '.')) name += tokens[i++].Text;
        return name;
    }

    private static int SkipGroup(List<SQLiteTableSql.Token> tokens, int open)
    {
        for (int depth = 0; open < tokens.Count; open++)
        {
            if (tokens[open].Text == "(") depth++;
            else if (tokens[open].Text == ")" && --depth == 0) return open + 1;
        }
        return open;
    }

    private static bool HasCondition(List<SQLiteTableSql.Token> tokens, int i)
    {
        int where = -1, cases = 0;
        for (; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Text == "(") { i = SkipGroup(tokens, i) - 1; continue; }
            if (token.Text is ";" or ")") break;
            if (Variable(tokens, i)) continue;
            if (token.Is("CASE")) cases++;
            else if (token.Is("END") && cases > 0) cases--;
            else if (token.Is("WHERE") && where < 0) where = i;
            // T-SQL statements may follow one another without a semicolon.
            else if (token.Is(StatementWords) || cases == 0 && (token.Is("END") || token.Is("ELSE"))) break;
        }
        if (where < 0) return false;
        var condition = tokens.GetRange(where + 1, i - where - 1);
        bool Literal(int n) => char.IsDigit(condition[n].Text[0]) || condition[n].Text[0] == '\'';
        // WHERE 1=1 is no condition.
        return !(condition.Count == 1 && (condition[0].Is("TRUE") || Literal(0) && condition[0].Text != "0")
            || condition.Count == 3 && condition[1].Text == "=" && Literal(0) && condition[0].Text == condition[2].Text);
    }
}
