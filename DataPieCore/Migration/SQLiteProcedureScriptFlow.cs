using static DataPie.SQLite.Procedures.ProcedureRuntime;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using DBUtil;

namespace DataPieCore;

/// <summary>Converts the statements of a procedure body, with IF, RETURN and values that are read while the script runs.</summary>
internal static partial class SQLiteProcedureScripts
{
    private const string UnsupportedFlow = "Control flow, declarations or assignments require manual conversion; remaining statements were skipped.";
    // These start a new statement, even without a semicolon before them.
    private static readonly HashSet<string> Starts = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "INSERT", "UPDATE", "DELETE", "DECLARE", "EXEC", "EXECUTE", "IF", "WHILE", "RETURN", "GOTO", "THROW", "RAISERROR", "PRINT",
          "TRUNCATE", "CREATE", "ALTER", "DROP", "COMMIT", "ROLLBACK", "BREAK", "CONTINUE", "WAITFOR", "OPEN", "CLOSE", "DEALLOCATE" };

    /// <summary>Control flow that cannot be converted. The statement around it and all that follow are skipped.</summary>
    private sealed class UnsupportedFlowException(Exception? inner = null) : NotSupportedException(UnsupportedFlow, inner);

    /// <summary>Splits the body into statements. BEGIN, END, ELSE and IF with its condition are statements of their own.</summary>
    private static List<List<string>> SplitStatements(List<string> tokens)
    {
        var result = new List<List<string>>();
        List<string>? current = null;
        int depth = 0, cases = 0;
        bool insertSelect = false, updateSet = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            string? token = tokens[i], keyword = token.ToUpperInvariant(), verb = current?[0].ToUpperInvariant();
            if (token == ";") { current = null; continue; }
            // ELSE and END also belong to CASE expressions.
            if (depth == 0 && cases == 0 && keyword is "BEGIN" or "ELSE" or "END")
            {
                result.Add([token]);
                // BEGIN TRY and BEGIN TRANSACTION are not blocks.
                bool block = keyword == "ELSE" || i + 1 == tokens.Count || tokens[i + 1].ToUpperInvariant() is not ("TRY" or "CATCH" or "TRAN" or "TRANSACTION" or "DISTRIBUTED" or "CONVERSATION");
                current = block ? null : result[^1];
                continue;
            }
            bool compound = current?[^1].ToUpperInvariant() is "UNION" or "ALL" or "EXCEPT" or "INTERSECT";
            bool selectSource = keyword == "SELECT" && verb == "INSERT" && !insertSelect;
            // The first SET of an UPDATE belongs to it.
            bool ownSet = keyword == "SET" && verb == "UPDATE" && !updateSet;
            bool start = depth == 0 && cases == 0 && (Starts.Contains(keyword) || keyword == "SET") && !compound && !selectSource && !ownSet;
            if (current == null || start) { result.Add(current = []); insertSelect = updateSet = false; }
            else if (depth == 0) { insertSelect |= selectSource || keyword == "VALUES"; updateSet |= ownSet; }
            current.Add(token);
            if (keyword == "CASE") cases++;
            else if (keyword == "END" && cases > 0) cases--;
            if (token == "(") depth++;
            if (token == ")") depth--;
        }
        return result;
    }

    private sealed class BodyConverter(List<List<string>> statements, Variables variables, HashSet<string> objects, DbSchema schema, bool allowRaise)
    {
        private readonly List<string> result = new();
        private int at, depth;
        // Once a value depends on what the script does, later values are also computed while it runs.
        private bool running = variables.Metadata.Parameters.Any(p => p.IsOutput), ended;

        private List<string> Warnings => variables.Metadata.Warnings;
        private string Verb => at < statements.Count ? statements[at][0].ToUpperInvariant() : "";

        public List<string> Convert()
        {
            while (at < statements.Count && !ended)
            {
                int start = at, converted = result.Count, warnings = Warnings.Count;
                try { ConvertNext(); }
                catch (UnsupportedFlowException ex)
                {
                    result.RemoveRange(converted, result.Count - converted);
                    Warnings.RemoveRange(warnings, Warnings.Count - warnings);
                    if (ex.InnerException != null) Warnings.Add(ex.InnerException.Message);
                    Warnings.Add(UnsupportedFlow);
                    result.Add(CommentSkipped(string.Join("; ", statements.Skip(start).Select(statement => string.Join(" ", statement))), UnsupportedFlow));
                    break;
                }
            }
            return result;
        }

        private void ConvertNext()
        {
            var statement = statements[at];
            switch (Verb)
            {
                case "IF": ConvertIf(); return;
                case "BEGIN" when statement.Count == 1:
                    at++;
                    while (Verb != "END")
                    {
                        if (at >= statements.Count) throw new UnsupportedFlowException();
                        ConvertNext();
                    }
                    if (statements[at].Count > 1) throw new UnsupportedFlowException();
                    at++;
                    return;
                case "RETURN":
                    at++;
                    if (statement.Count == 1) result.Add("RETURN");
                    else
                    {
                        var value = statement.Skip(1).ToList();
                        while (value.Count >= 3 && value[0] == "(" && value[^1] == ")")
                            value = value.GetRange(1, value.Count - 2);
                        if (value.Count == 1 && variables.FindAvailable(value[0])?.Type == DbType.Int64)
                            result.Add("RETURN " + variables.Use(value[0]));
                        else if ((value.Count == 1 || value.Count == 2 && value[0] is "+" or "-") &&
                            int.TryParse(string.Concat(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
                            result.Add("RETURN " + code.ToString(CultureInfo.InvariantCulture));
                        else throw new NotSupportedException("Unsupported RETURN expression: " + string.Join(" ", value));
                    }
                    if (depth == 0) ended = true;
                    return;
                // Messages are not shown for SQLite scripts.
                case "PRINT": at++; return;
                case "THROW" when allowRaise && IsLiteralThrow(statement):
                    result.Add("RAISE " + statement[3]);
                    at++;
                    return;
                case "BEGIN" or "END" or "ELSE" or "WHILE" or "GOTO" or "THROW" or "RAISERROR": throw new UnsupportedFlowException();
            }
            at++;
            string original = string.Join(" ", statement), verb = statement[0].ToUpperInvariant();
            int written = result.Count;
            try
            {
                if (verb == "DECLARE") ConvertDeclare(statement);
                else if (verb == "SET") ConvertSet(statement);
                else if (AssignsVariable(statement)) ConvertSelect(statement);
                else result.Add(ConvertStatement(statement, variables, objects, schema));
            }
            catch (NotSupportedException ex)
            {
                result.RemoveRange(written, result.Count - written);
                // Statements that use a variable which this one would have set are skipped, too.
                if (verb == "SET") variables.Unavailable.UnionWith(statement.Skip(1).Take(1).Where(IsVariable));
                else if (verb == "DECLARE" || AssignsVariable(statement)) variables.Unavailable.UnionWith(statement.Where(IsVariable));
                Warnings.Add(ex.Message);
                result.Add(CommentSkipped(original, ex.Message));
            }
        }

        private void ConvertIf()
        {
            var condition = statements[at++].Skip(1).ToList();
            if (condition.Count == 0) throw new UnsupportedFlowException();
            running = true;
            result.Add("IF " + ConvertCondition(condition));
            depth++;
            ConvertBranch();
            if (Verb == "ELSE")
            {
                at++;
                result.Add("ELSE");
                ConvertBranch();
            }
            depth--;
            result.Add("END IF");
        }

        private void ConvertBranch()
        {
            if (at >= statements.Count) throw new UnsupportedFlowException();
            ConvertNext();
        }

        private string ConvertCondition(List<string> condition)
        {
            const string before = "SELECT CASE WHEN ", after = " THEN 1 ELSE 0 END";
            string sql;
            try { sql = ConvertStatement(["SELECT", "CASE", "WHEN", .. condition, "THEN", "1", "ELSE", "0", "END"], variables, objects, schema); }
            catch (NotSupportedException ex) { throw new UnsupportedFlowException(ex); }
            return sql.StartsWith(before, StringComparison.Ordinal) && sql.EndsWith(after, StringComparison.Ordinal)
                ? sql[before.Length..^after.Length] : throw new UnsupportedFlowException();
        }

        private void ConvertSet(List<string> statement)
        {
            if (IsNoCount(statement) && statement.Count == 3) return;
            if (!running)
                try { ReadSet(statement, variables); return; }
                catch (NotSupportedException) { }
            if (statement.Count < 4 || !IsVariable(statement[1])) throw new NotSupportedException(UnsupportedAssignment);
            // SET @a += 1
            if (statement[2] is "+" or "-" or "*" or "/" or "%" && statement[3] == "=" && statement.Count > 4)
                Assign(statement[1], [statement[1], statement[2], "(", .. statement.Skip(4), ")"]);
            else if (statement[2] == "=") Assign(statement[1], statement.Skip(3));
            else throw new NotSupportedException(UnsupportedAssignment);
        }

        /// <summary>Adds SET @name = expression, which is computed when the script gets there.</summary>
        private void Assign(string name, IEnumerable<string> expression)
        {
            const string before = "SELECT ";
            string sql = ConvertStatement(["SELECT", .. AsTypeOf(name, expression)], variables, objects, schema);
            if (!sql.StartsWith(before, StringComparison.Ordinal)) throw new NotSupportedException(UnsupportedAssignment);
            result.Add($"SET {Target(name)} = {sql[before.Length..]}");
        }

        // Without its type, 1.5 would stay 1.5 in an integer variable.
        private IEnumerable<string> AsTypeOf(string name, IEnumerable<string> expression)
        {
            var variable = variables.Find(name) ?? throw new NotSupportedException(UnsupportedAssignment);
            string type = variable.SqlType!;
            var value = expression.ToList();
            // An integer or a variable of the same type stays as it is.
            if (value.Count == 1 && (variable.Type == DbType.Int64 && long.TryParse(value[0], out _) ||
                IsVariable(value[0]) && variables.Find(value[0]) is { } same && type.Equals(same.SqlType, StringComparison.OrdinalIgnoreCase) && same.Size == variable.Size)) return value;
            // A type without a size holds one character in a variable, but 30 in CAST.
            string size = variable.Size ?? (type.ToLowerInvariant() is "char" or "varchar" or "nchar" or "nvarchar" ? "(1)" : "");
            if (type.Equals("varchar", StringComparison.OrdinalIgnoreCase) && int.TryParse(size.Trim('(', ')'), out int bytes))
            {
                // varchar counts bytes, and SQLite only characters: the text is cut when it is stored in the variable.
                variable.MaxBytes = bytes;
                type = "nvarchar";
            }
            return ["CAST", "(", .. value, "AS", type, .. SQLiteViewMigration.Tokenize(size), ")"];
        }

        private string Target(string name)
        {
            running = true;
            if (depth == 0) variables.Unavailable.Remove(name);
            return variables.Use(name);
        }

        private void ConvertDeclare(List<string> statement)
        {
            if (!running)
                try { ReadDeclare(statement, variables); return; }
                catch (NotSupportedException) { }
            foreach (var declaration in SplitList(statement.Skip(1)))
            {
                int value = declaration.IndexOf("=");
                List<string> variable = ["DECLARE", .. value < 0 ? declaration : declaration.Take(value)];
                ReadDeclare(variable, variables);
                if (value > 0) Assign(declaration[0], declaration.Skip(value + 1));
            }
        }

        // SELECT @a = Price, @b = Name FROM T. The variables keep their values if there is no row.
        private void ConvertSelect(List<string> statement)
        {
            int start = 1;
            if (statement[start].ToUpperInvariant() is "DISTINCT" or "ALL") start++;
            if (statement[start].Equals("TOP", StringComparison.OrdinalIgnoreCase))
                start += statement[start + 1] == "(" ? statement.IndexOf(")", start) - start + 1 : 2;
            int end = start;
            for (int level = 0; end < statement.Count; end++)
            {
                if (statement[end] == "(") level++;
                else if (statement[end] == ")") level--;
                else if (level == 0 && statement[end].ToUpperInvariant() is "FROM" or "WHERE" or "ORDER" or "GROUP" or "HAVING" or "UNION" or "EXCEPT" or "INTERSECT") break;
            }
            var items = SplitList(statement.Take(end).Skip(start));
            if (items.Any(item => item.Count < 3 || !IsVariable(item[0]) || item[1] != "=")) throw new NotSupportedException(UnsupportedAssignment);
            if (end == statement.Count && start == 1)
            {
                foreach (var item in items) Assign(item[0], item.Skip(2));
                return;
            }
            // SQL Server would use the new value of each row here.
            if (items.Any(item => items.Any(other => other.Skip(2).Contains(item[0], StringComparer.OrdinalIgnoreCase))) ||
                items.Select(item => item[0]).Distinct(StringComparer.OrdinalIgnoreCase).Count() < items.Count)
                throw new NotSupportedException("Adding up the rows of a query in a variable is not supported.");
            var query = statement.Take(start).ToList();
            foreach (var item in items)
            {
                if (query.Count > start) query.Add(",");
                query.AddRange(AsTypeOf(item[0], item.Skip(2)));
            }
            query.AddRange(statement.Skip(end));
            string sql = ConvertStatement(query, variables, objects, schema);
            result.Add($"SET ({string.Join(", ", items.Select(item => Target(item[0])))}) = {sql}");
        }

        private static List<List<string>> SplitList(IEnumerable<string> tokens)
        {
            var items = new List<List<string>> { new() };
            int level = 0;
            foreach (string token in tokens)
            {
                if (token == "(") level++;
                else if (token == ")") level--;
                if (token == "," && level == 0) items.Add(new());
                else items[^1].Add(token);
            }
            return items.All(item => item.Count > 0) ? items : throw new NotSupportedException(UnsupportedAssignment);
        }
    }
}
