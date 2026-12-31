using DataPie.SQLite.Procedures;
using System;
using System.Linq;
using System.Text.RegularExpressions;
using DBUtil;

namespace DataPieCore;

/// <summary>The parts of an existing definition that a copy keeps.</summary>
/// <param name="Body">What the user edits: the query of a view, or everything after the name of a procedure.</param>
/// <param name="Clause">What a view has between its name and AS, such as column names or WITH SCHEMABINDING.</param>
public sealed record CopiedDefinition(string Body, string Clause = "", bool QuotedIdentifier = true, bool AnsiNulls = true);

/// <summary>Writes the CREATE statement of a new view or procedure. The user only enters what follows the name.</summary>
public static class NewDefinition
{
    /// <summary>The first line of the statement, such as CREATE VIEW [dbo].[Report] AS.</summary>
    public static string Header(DefinitionObject target, string databaseType, string clause = "")
    {
        string name = databaseType == DatabaseTypes.SqlServer
            ? SqlQueryBuilder.SqlServerName(target.Schema) + "." + SqlQueryBuilder.SqlServerName(target.Name) : SqlQueryBuilder.SQLiteName(target.Name);
        if (target.Kind != "View") return "CREATE PROCEDURE " + name;
        // A comment at the end of a line must not hide AS.
        return $"CREATE VIEW {name}{(clause.Length > 0 ? " " + clause : "")}{(clause.Contains("--") ? "\n" : " ")}AS";
    }

    /// <summary>Takes a definition apart for a copy with another name.</summary>
    public static CopiedDefinition Copy(DefinitionObject source, string databaseType, ObjectDefinition definition)
    {
        string sql = definition.Sql;
        if (databaseType == DatabaseTypes.SQLite && source.Kind == "Procedure") return new(sql);
        var (start, nameEnd, bodyStart) = databaseType == DatabaseTypes.SqlServer
            ? DefinitionSqlValidator.FindParts(source.Kind, sql, definition.QuotedIdentifier) : SQLiteDefinitionValidator.FindViewParts(sql);
        // Comments before CREATE often describe the object. They move into the text.
        string before = sql[..start].Trim();
        string body = Regex.Replace(sql[bodyStart..].TrimEnd(), @"^(?:\s*\n|[ \t]+)", "");
        string clause = source.Kind == "View" ? sql[nameEnd..(bodyStart - 2)].Trim() : "";
        return new((before.Length > 0 ? before + "\n" : "") + body, clause, definition.QuotedIdentifier, definition.AnsiNulls);
    }

    /// <summary>Whether SQL Server text uses the name outside comments and strings. A copied procedure may still call the original.</summary>
    public static bool Mentions(string body, string name)
    {
        try { return DefinitionSqlValidator.Mentions(body, name); }
        catch (InvalidInputException) { return false; }
    }

    /// <summary>Checks the name and the text and returns the complete statement. The database checks the rest when it runs.</summary>
    /// <param name="copied">The definition that this one started from, or null.</param>
    public static string Prepare(DefinitionObject target, string databaseType, string body, CopiedDefinition? copied = null)
    {
        if (string.IsNullOrWhiteSpace(target.Name)) throw new InvalidInputException("Enter a name.", "请输入名称。");
        if (target.Name.Length > 128) throw new InvalidInputException("The name can have up to 128 characters.", "名称最多 128 个字符。");
        if (target.Name.Any(char.IsControl)) throw new InvalidInputException("The name contains a line break or another control character.", "名称中有换行等控制字符。");
        if (target.Kind == "Procedure" && target.Name[0] == '#') throw new InvalidInputException("Temporary procedures disappear at once. Choose a name without #.", "临时存储过程会立即消失，名称请不要以 # 开头。");
        if (string.IsNullOrWhiteSpace(body)) throw target.Kind == "View"
            ? new InvalidInputException("Enter the SELECT query of the view.", "请输入视图的 SELECT 查询。") : new InvalidInputException("Enter the parameters and statements of the procedure.", "请输入存储过程的参数和语句。");
        string sql = Header(target, databaseType, copied?.Clause ?? "") + "\n" + body.Trim();
        if (databaseType == DatabaseTypes.SqlServer)
        {
            bool quoted = copied?.QuotedIdentifier ?? true;
            CheckStart(target.Kind, DefinitionSqlValidator.FirstWord(body, quoted));
            // The same rules as for editing. Its result, an ALTER statement, is not needed.
            DefinitionSqlValidator.PrepareAlter(target, sql, quoted);
            if (target.Kind == "View" && DefinitionSqlValidator.OnlySorts(body, quoted)) throw new InvalidInputException(
                "SQL Server does not allow ORDER BY in a view. Remove it, and sort when you query the view.", "SQL Server 的视图中不能使用 ORDER BY。请删除它，在查询视图时再排序。");
            return sql;
        }
        if (target.Kind == "Procedure")
        {
            SQLiteProcedureScripts.CheckName(target.Name);
            CheckStart(target.Kind, ProcedureRuntime.Statements(body)[0][0]);
            SQLiteProcedureScripts.Parse(body, "");
            return sql;
        }
        var statements = ProcedureRuntime.Statements(body);
        CheckStart(target.Kind, statements[0][0]);
        if (statements.Count > 1) throw new InvalidInputException("A view contains exactly one query. Remove the other statements.", "视图只能包含一个查询，请删除其他语句。");
        return sql;
    }

    private static void CheckStart(string kind, string? word)
    {
        bool Is(params string[] words) => word != null && words.Contains(word, StringComparer.OrdinalIgnoreCase);
        if (Is("CREATE", "ALTER")) throw kind == "View"
            ? new InvalidInputException("Enter only the query that follows AS. The first line is added for you.", "只需输入 AS 后面的查询，CREATE VIEW 会自动加上。")
            : new InvalidInputException("Enter only what follows the name. The first line is added for you.", "只需输入名称后面的内容，CREATE PROCEDURE 会自动加上。");
        if (kind == "View" && !Is("SELECT", "WITH", "VALUES", "(")) throw new InvalidInputException("A view must be a query that starts with SELECT or WITH.", "视图必须是以 SELECT 或 WITH 开头的查询。");
    }
}