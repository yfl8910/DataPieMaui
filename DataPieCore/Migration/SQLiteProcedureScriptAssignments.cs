// Not checked for null yet; the signatures are annotated.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>
/// Converts SET @name = value. SQLite has no variables, so all values are computed before the script runs.
/// A variable that gets another value after it was used is stored under a second name, for example @name_2.
/// </summary>
internal static partial class SQLiteProcedureScripts
{
    private const string UnsupportedAssignment = "Variable assignment or SET option is not supported.";

    /// <summary>Reads the declarations and assignments before the first query. They often have no semicolons.</summary>
    private static List<string> ReadLeadingAssignments(List<string> body, Variables variables)
    {
        int count;
        do
        {
            count = body.Count;
            body = ReadLeadingLocals(body, variables);
            RemoveNoCount(body);
            while (ReadLeadingSet(body, variables)) { }
            ReadConditionalAssignments(body, variables);
        } while (body.Count < count);
        return body;
    }

    // If one of the declarations is not supported, they stay in the body and are read one by one.
    private static List<string> ReadLeadingLocals(List<string> body, Variables variables)
    {
        var rest = new List<string>(body);
        int declared = variables.Metadata.Locals.Count;
        try
        {
            ReadLocals(rest, variables);
            if (rest.Count > 0 && rest[0] is "+" or "-" or "*" or "/" or "%")
                throw new NotSupportedException("Unsupported local initializer expression.");
            return rest;
        }
        catch (NotSupportedException)
        {
            variables.Metadata.Locals.RemoveRange(declared, variables.Metadata.Locals.Count - declared);
            return body;
        }
    }

    private static bool ReadLeadingSet(List<string> body, Variables variables)
    {
        while (body.FirstOrDefault() == ";") body.RemoveAt(0);
        if (body.Count < 2 || !body[0].Equals("SET", StringComparison.OrdinalIgnoreCase) || !IsVariable(body[1])) return false;
        try
        {
            var reader = new TokenReader(body, "Incomplete SET.");
            var (name, local) = ReadAssignedValue(reader, variables);
            if (!reader.AtEnd && !reader.At(";") && !reader.At("SET") && !reader.At("DECLARE") && !reader.At("IF") && !Queries.Any(reader.At)) return false;
            variables.Assign(name, local);
            body.RemoveRange(0, reader.Position);
            return true;
        }
        catch (NotSupportedException) { return false; }
    }

    private static void ReadSet(List<string> statement, Variables variables)
    {
        if (IsNoCount(statement) && statement.Count == 3) return;
        try
        {
            var reader = new TokenReader(statement, "Incomplete SET.");
            var (name, local) = ReadAssignedValue(reader, variables);
            if (!reader.AtEnd) throw new NotSupportedException("Unsupported expression.");
            variables.Assign(name, local);
        }
        catch (NotSupportedException ex) { throw new NotSupportedException(UnsupportedAssignment, ex); }
    }

    private static (string Name, Parameter Value) ReadAssignedValue(TokenReader reader, Variables variables)
    {
        reader.Take("SET");
        string name = reader.Next();
        var target = variables.Find(name);
        if (target == null || !reader.Take("=")) throw new NotSupportedException("Unsupported assignment.");
        var value = new Parameter { Name = target.Name, Type = target.Type, SqlType = target.SqlType, Size = target.Size, HasDefault = true };
        ReadValue(reader, value, variables);
        return (name, value);
    }

    // The number of changed rows is not reported by SQLite scripts, so this option has no effect.
    private static void RemoveNoCount(List<string> body)
    {
        while (IsNoCount(body))
        {
            body.RemoveRange(0, 3);
            if (body.FirstOrDefault() == ";") body.RemoveAt(0);
        }
    }

    private static bool IsNoCount(List<string> tokens) => tokens.Count >= 3 &&
        string.Join(" ", tokens.Take(3)).ToUpperInvariant() is "SET NOCOUNT ON" or "SET NOCOUNT OFF";

    private static void ReadConditionalAssignments(List<string> body, Variables variables)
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
            var tokens = SQLiteViewMigration.Tokenize(match.Value);
            if (tokens.Where(IsVariable).Any(name => variables.Find(name)?.Type != DbType.Int64) ||
                !variables.Metadata.Locals.Contains(variables.Find(match.Groups["target"].Value))) return;
            string Text(string group) => string.Join(" ", SQLiteViewMigration.Tokenize(match.Groups[group].Value)
                .Select(token => IsVariable(token) ? variables.Find(token).Name : token));
            consumed += tokens.Count;
            assignments.Add(new ConditionalAssignment
                { Left = Text("left"), Operator = Text("op"), Right = Text("right"), Target = Text("target"), Expression = Text("value") });
        }
        // Do not detach an ELSE, block or unsupported expression from its original condition.
        if (assignments.Count == 0 || (consumed < body.Count && !Queries.Contains(body[consumed]) &&
            !body[consumed].Equals("SET", StringComparison.OrdinalIgnoreCase) && !body[consumed].Equals("DECLARE", StringComparison.OrdinalIgnoreCase))) return;
        variables.Metadata.Assignments.AddRange(assignments);
        body.RemoveRange(0, consumed);
    }

    /// <summary>The variables of a procedure while it is converted.</summary>
    private sealed class Variables(Metadata metadata, IEnumerable<string> body)
    {
        private readonly Dictionary<string, string> current = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> names = new(body.Where(IsVariable), StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);

        public Metadata Metadata => metadata;
        public IEnumerable<Parameter> All => metadata.Parameters.Concat(metadata.Locals);
        /// <summary>Variables that a skipped statement would have set.</summary>
        public HashSet<string> Unavailable { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The variable that holds the current value, or null if it was not declared.</summary>
        public Parameter? Find(string name) => SQLiteProcedureScripts.Find(All, current.GetValueOrDefault(name, name));

        public Parameter? FindAvailable(string name) => Unavailable.Contains(name)
            ? throw new NotSupportedException($"Variable depends on unsupported SQL: {name}") : Find(name);

        /// <summary>Returns the name to write into a statement.</summary>
        public string Use(string name)
        {
            var variable = FindAvailable(name) ?? throw new NotSupportedException($"Undeclared or system variable: {name}");
            used.Add(variable.Name);
            return variable.Name;
        }

        public void Assign(string name, Parameter value)
        {
            var previous = Find(name);
            bool needed = metadata.Parameters.Contains(previous) || used.Contains(previous.Name) ||
                metadata.Locals.Append(value).Any(local => previous.Name.Equals(local.SourceVariable, StringComparison.OrdinalIgnoreCase)) ||
                metadata.Assignments.Any(assignment => new[] { assignment.Left, assignment.Right, assignment.Target, assignment.Expression }
                    .SelectMany(SQLiteViewMigration.Tokenize).Contains(previous.Name, StringComparer.OrdinalIgnoreCase));
            if (needed)
            {
                int number = 2;
                while (!names.Add(name + "_" + number)) number++;
                current[name] = value.Name = name + "_" + number;
            }
            else metadata.Locals.Remove(previous);
            Add(value);
            Unavailable.Remove(name);
        }

        public void Add(Parameter local)
        {
            local.After = metadata.Assignments.Count;
            metadata.Locals.Add(local);
        }
    }
}
