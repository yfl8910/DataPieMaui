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
        body = ReadLeadingLocals(body, metadata);
        ReadConditionalAssignments(body, metadata);
        body = SeparateStatements(body);
        metadata.ReadOnly = true;

        var result = new List<string>();
        // Variables that a skipped statement would have set.
        var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            bool assignment = verb == "SET" || AssignsVariable(statement);
            try
            {
                if (verb == "DECLARE") ReadDeclare(statement, metadata);
                else if (assignment) throw new NotSupportedException("Variable assignment or SET option is not supported.");
                else result.Add(ConvertStatement(statement, metadata, unavailable, objects, schema));
            }
            catch (NotSupportedException ex)
            {
                if (verb == "DECLARE" || assignment)
                    foreach (string variable in statement.Where(IsVariable))
                        unavailable.Add(variable);
                metadata.Warnings.Add(ex.Message);
                result.Add(CommentSkipped(original, ex.Message));
            }
            statement = new List<string>();
        }
        if (result.Count == 0) throw new NotSupportedException("Procedure has no supported SQL statements.");
        return result;
    }

    // Reads the declarations at the start as one block first, because they may have no semicolons.
    // If one of them is not supported, they stay in the body and are read one by one.
    private static List<string> ReadLeadingLocals(List<string> body, Metadata metadata)
    {
        var rest = new List<string>(body);
        try
        {
            ReadLocals(rest, metadata);
            if (rest.Count > 0 && rest[0] is "+" or "-" or "*" or "/" or "%")
                throw new NotSupportedException("Unsupported local initializer expression.");
            return rest;
        }
        catch (NotSupportedException)
        {
            metadata.Locals.Clear();
            return body;
        }
    }

    /// <summary>Removes the outer BEGIN and END, a leading SET NOCOUNT ON and trailing semicolons.</summary>
    private static List<string> ReadBody(List<string> body)
    {
        while (body.LastOrDefault() == ";") body.RemoveAt(body.Count - 1);
        if (body.FirstOrDefault()?.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (!body.Last().Equals("END", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Unsupported procedure block.");
            body.RemoveAt(body.Count - 1);
            body.RemoveAt(0);
        }
        if (body.Count >= 3 && string.Join(" ", body.Take(3)).Equals("SET NOCOUNT ON", StringComparison.OrdinalIgnoreCase))
        {
            body.RemoveRange(0, 3);
            if (body.FirstOrDefault() == ";") body.RemoveAt(0);
        }
        return body;
    }

    // SELECT @name = value, before FROM or WHERE.
    private static bool AssignsVariable(List<string> statement)
        => statement[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase) && statement.Select((item, index) => (item, index))
            .TakeWhile(pair => !pair.item.Equals("FROM", StringComparison.OrdinalIgnoreCase) &&
                !pair.item.Equals("WHERE", StringComparison.OrdinalIgnoreCase))
            .Any(pair => IsVariable(pair.item) && pair.index + 1 < statement.Count && statement[pair.index + 1] == "=");

    private static string ConvertStatement(List<string> statement, Metadata metadata, HashSet<string> unavailable, HashSet<string> objects, DbSchema schema)
    {
        string verb = statement[0].ToUpperInvariant();
        if (!Queries.Contains(verb))
            throw new NotSupportedException("Only SELECT/INSERT/UPDATE/DELETE are supported; separate statements with semicolons.");
        if (verb == "SELECT" && statement.Any(item => item.Equals("INTO", StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException("SELECT INTO is not supported.");
        var variables = metadata.Parameters.Concat(metadata.Locals).ToList();
        for (int i = 0; i < statement.Count; i++)
        {
            if (!IsVariable(statement[i])) continue;
            if (unavailable.Contains(statement[i]))
                throw new NotSupportedException($"Variable depends on unsupported SQL: {statement[i]}");
            var parameter = Find(variables, statement[i]);
            if (parameter == null) throw new NotSupportedException($"Undeclared or system variable: {statement[i]}");
            statement[i] = parameter.Name;
        }
        var numericVariables = new HashSet<string>(variables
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

    private static void ReadConditionalAssignments(List<string> body, Metadata metadata)
    {
        const string atom = @"(?:@[\p{L}_][\p{L}\p{N}_]*|[+-]?\s*\d+)";
        var pattern = new Regex(@"\AIF\s+(?<left>" + atom + @")\s*(?<op><>|!=|<=|>=|=|<|>)\s*(?<right>" + atom +
            @")\s+SET\s+(?<target>@[\p{L}_][\p{L}\p{N}_]*)\s*=\s*(?<value>" + atom + @"(?:\s*[+-]\s*" + atom + @")*)",
            RegexOptions.IgnoreCase);
        int consumed = 0;
        var assignments = new List<ConditionalAssignment>();
        while (consumed < body.Count)
        {
            while (consumed < body.Count && body[consumed] == ";") consumed++;
            if (consumed == body.Count || !body[consumed].Equals("IF", StringComparison.OrdinalIgnoreCase)) break;
            var match = pattern.Match(string.Join(" ", body.Skip(consumed)));
            if (!match.Success) return;
            var assignment = new ConditionalAssignment
            {
                Left = match.Groups["left"].Value, Operator = match.Groups["op"].Value,
                Right = match.Groups["right"].Value, Target = match.Groups["target"].Value,
                Expression = match.Groups["value"].Value
            };
            if (!metadata.Locals.Any(local => local.Type == DbType.Int64 && local.Name.Equals(assignment.Target, StringComparison.OrdinalIgnoreCase))) return;
            var variables = SQLiteViewMigration.Tokenize(match.Value).Where(IsVariable);
            if (variables.Any(variable => !metadata.Parameters.Concat(metadata.Locals)
                .Any(parameter => parameter.Type == DbType.Int64 && parameter.Name.Equals(variable, StringComparison.OrdinalIgnoreCase)))) return;
            consumed += SQLiteViewMigration.Tokenize(match.Value).Count;
            assignments.Add(assignment);
        }
        // Do not detach an ELSE, block or unsupported expression from its original condition.
        if (assignments.Count == 0 || (consumed < body.Count && !Queries.Contains(body[consumed]))) return;
        metadata.Assignments.AddRange(assignments);
        body.RemoveRange(0, consumed);
    }

    private static List<string> SeparateStatements(List<string> tokens)
    {
        var result = new List<string>();
        string verb = null;
        int depth = 0;
        bool insertSelect = false;
        bool controlFlow = false;
        foreach (string token in tokens)
        {
            string keyword = token.ToUpperInvariant();
            if (depth == 0 && ControlFlow.Contains(keyword))
                controlFlow = true;
            bool start = Queries.Contains(keyword) || keyword is "DECLARE" or "EXEC" or "EXECUTE";
            bool compound = result.LastOrDefault()?.ToUpperInvariant() is "UNION" or "ALL" or "EXCEPT" or "INTERSECT";
            bool selectSource = keyword == "SELECT" && verb == "INSERT" && !insertSelect;
            if (!controlFlow && depth == 0 && start && verb != null && !compound && !selectSource)
            {
                result.Add(";");
                verb = null;
            }
            if (token == ";") { verb = null; insertSelect = false; }
            else if (verb == null) { verb = keyword; insertSelect = false; }
            else if (selectSource) insertSelect = true;
            result.Add(token);
            if (token == "(") depth++;
            if (token == ")") depth--;
        }
        return result;
    }

    private static bool IsVariable(string token) => token.StartsWith("@", StringComparison.Ordinal);
}
