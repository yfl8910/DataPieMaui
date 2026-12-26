using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using DBUtil;

namespace DataPieCore;

/// <summary>Converts the statements of a SQL Server procedure to SQLite.</summary>
internal static partial class SQLiteProcedureScripts
{
    private static readonly HashSet<string> ControlFlow = new(StringComparer.OrdinalIgnoreCase)
        { "IF", "WHILE", "ELSE", "BEGIN", "END", "RETURN", "GOTO", "THROW", "RAISERROR" };
    private static readonly HashSet<string> Queries = new(StringComparer.OrdinalIgnoreCase) { "SELECT", "INSERT", "UPDATE", "DELETE" };

    private static List<string> ConvertProcedure(string definition, Metadata metadata, HashSet<string> objects, DbSchema schema)
    {
        if (string.IsNullOrWhiteSpace(definition))
            throw new NotSupportedException("Definition unavailable: permissions, encryption or CLR procedure.");
        var body = ReadBody(ReadDeclaration(SQLiteViewMigration.Tokenize(definition), metadata));
        var variables = new Variables(metadata, body);
        body = SeparateStatements(ReadLeadingAssignments(body, variables));
        metadata.ReadOnly = true;

        var result = new List<string>();
        var statement = new List<string>();
        for (int tokenIndex = 0; tokenIndex <= body.Count; tokenIndex++)
        {
            string token = tokenIndex == body.Count ? ";" : body[tokenIndex];
            if (token != ";") { statement.Add(token); continue; }
            if (statement.Count == 0) continue;
            string original = string.Join(" ", statement);
            string verb = statement[0].ToUpperInvariant();
            if (ControlFlow.Contains(verb))
            {
                string reason = "Control flow, declarations or assignments require manual conversion; remaining statements were skipped.";
                metadata.Warnings.Add(reason);
                result.Add(CommentSkipped(original + "; " + string.Join(" ", body.Skip(tokenIndex + 1)), reason));
                break;
            }
            try
            {
                if (verb == "DECLARE") ReadDeclare(statement, variables);
                else if (verb == "SET") ReadSet(statement, variables);
                else if (AssignsVariable(statement)) throw new NotSupportedException(UnsupportedAssignment);
                else result.Add(ConvertStatement(statement, variables, objects, schema));
            }
            catch (NotSupportedException ex)
            {
                // Statements that use a variable which this one would have set are skipped, too.
                if (verb == "SET") variables.Unavailable.UnionWith(statement.Skip(1).Take(1).Where(IsVariable));
                else if (verb == "DECLARE" || AssignsVariable(statement)) variables.Unavailable.UnionWith(statement.Where(IsVariable));
                metadata.Warnings.Add(ex.Message);
                result.Add(CommentSkipped(original, ex.Message));
            }
            statement = new List<string>();
        }
        if (result.Count == 0) throw new NotSupportedException("Procedure has no supported SQL statements.");
        return result;
    }

    /// <summary>Removes the outer BEGIN and END and trailing semicolons. SET NOCOUNT ON may precede them.</summary>
    private static List<string> ReadBody(List<string> body)
    {
        while (body.LastOrDefault() == ";") body.RemoveAt(body.Count - 1);
        RemoveNoCount(body);
        if (body.FirstOrDefault()?.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (!body.Last().Equals("END", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Unsupported procedure block.");
            body.RemoveAt(body.Count - 1);
            body.RemoveAt(0);
        }
        RemoveNoCount(body);
        return body;
    }

    // SELECT @name = value, before FROM or WHERE.
    private static bool AssignsVariable(List<string> statement)
        => statement[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase) && statement.Select((item, index) => (item, index))
            .TakeWhile(pair => !pair.item.Equals("FROM", StringComparison.OrdinalIgnoreCase) &&
                !pair.item.Equals("WHERE", StringComparison.OrdinalIgnoreCase))
            .Any(pair => IsVariable(pair.item) && pair.index + 1 < statement.Count && statement[pair.index + 1] == "=");

    private static string ConvertStatement(List<string> statement, Variables variables, HashSet<string> objects, DbSchema schema)
    {
        string verb = statement[0].ToUpperInvariant();
        if (!Queries.Contains(verb))
            throw new NotSupportedException("Only SELECT/INSERT/UPDATE/DELETE are supported; separate statements with semicolons.");
        if (verb == "SELECT" && statement.Any(item => item.Equals("INTO", StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException("SELECT INTO is not supported.");
        for (int i = 0; i < statement.Count; i++)
            if (IsVariable(statement[i])) statement[i] = variables.Use(statement[i]);
        var numericVariables = new HashSet<string>(variables.All
            .Where(parameter => IsNumeric(parameter.Type))
            .Select(parameter => parameter.Name), StringComparer.OrdinalIgnoreCase);
        AddNumericUpdateColumns(statement, schema, numericVariables);
        return SQLiteViewMigration.ConvertQuery(statement, objects, allowWrites: true, numericVariables);
    }

    private static void AddNumericUpdateColumns(List<string> statement, DbSchema schema, HashSet<string> numeric)
    {
        if (statement.Count < 4 || !statement[0].Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
            statement.Any(token => new[] { "FROM", "JOIN", "SELECT" }.Contains(token, StringComparer.OrdinalIgnoreCase))) return;
        bool qualified = statement.Count > 4 && statement[2] == ".";
        int end = qualified ? 4 : 2;
        if (!statement[end].Equals("SET", StringComparison.OrdinalIgnoreCase)) return;
        string tableName = SqlText.Name(statement[qualified ? 3 : 1]);
        var tables = schema.Tables.Where(table => table.Name.Equals(tableName, StringComparison.OrdinalIgnoreCase) &&
            (!qualified || table.TableSchemaName.Equals(SqlText.Name(statement[1]), StringComparison.OrdinalIgnoreCase))).ToList();
        if (tables.Count != 1) return;
        var columns = new HashSet<string>(tables[0].Columns.Where(column => new[]
            { "tinyint", "smallint", "int", "bigint", "decimal", "numeric", "money", "smallmoney", "float", "real" }
            .Contains(column.Type?.Split('(')[0].Trim(), StringComparer.OrdinalIgnoreCase)).Select(column => column.Name), StringComparer.OrdinalIgnoreCase);
        for (int i = end + 1; i < statement.Count; i++)
            if (!IsVariable(statement[i]) && !statement[i].StartsWith("'") &&
                (i == 0 || statement[i - 1] != ".") && (i + 1 == statement.Count || statement[i + 1] != ".") && columns.Contains(SqlText.Name(statement[i])))
                numeric.Add(statement[i]);
    }

    private static List<string> SeparateStatements(List<string> tokens)
    {
        var result = new List<string>();
        string verb = null;
        int depth = 0;
        bool insertSelect = false;
        bool updateSet = false;
        bool controlFlow = false;
        int cases = 0;
        foreach (string token in tokens)
        {
            string keyword = token.ToUpperInvariant();
            // ELSE and END also belong to CASE expressions.
            if (depth == 0 && cases == 0 && !controlFlow && ControlFlow.Contains(keyword))
            {
                controlFlow = true;
                if (verb != null) { result.Add(";"); verb = null; }
            }
            if (keyword == "CASE") cases++;
            else if (keyword == "END" && cases > 0) cases--;
            bool start = Queries.Contains(keyword) || keyword is "DECLARE" or "EXEC" or "EXECUTE";
            bool compound = result.LastOrDefault()?.ToUpperInvariant() is "UNION" or "ALL" or "EXCEPT" or "INTERSECT";
            bool selectSource = keyword == "SELECT" && verb == "INSERT" && !insertSelect;
            // The first SET of an UPDATE belongs to it.
            if (keyword == "SET" && depth == 0 && verb == "UPDATE" && !updateSet) updateSet = true;
            else if (keyword == "SET") start = true;
            if (!controlFlow && depth == 0 && start && verb != null && !compound && !selectSource)
            {
                result.Add(";");
                verb = null;
            }
            if (token == ";") verb = null;
            else if (verb == null) { verb = keyword; insertSelect = updateSet = false; }
            else if (selectSource) insertSelect = true;
            result.Add(token);
            if (token == "(") depth++;
            if (token == ")") depth--;
        }
        return result;
    }

    private static bool IsVariable(string token) => token.StartsWith("@", StringComparison.Ordinal);
}
