using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using DataPieCore;

namespace DataPie.SQLite.Procedures;

/// <summary>
/// Procedures that the user writes for SQLite. Their text starts with the parameters, AS and DECLARE, as in SQL Server;
/// the statements after that are SQLite SQL and what <see cref="ReadSteps"/> describes.
/// </summary>
internal static partial class ProcedureRuntime
{
    internal static bool IsVariable(string token) => token.StartsWith("@", StringComparison.Ordinal);

    /// <summary>Whether the text starts with parameters or AS. Converted scripts only contain the statements.</summary>
    internal static bool HasDeclaration(string text)
        => Statements(text)[0][0] is var first && (first[0] is '@' or '(' || first.Equals("AS", StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads the parameters and variables of the text, and keeps the statements as they are.</summary>
    internal static Script ParseText(string text, string databaseFile, Func<string, string>? translate = null)
    {
        var statements = Statements(text, out var texts, out var offsets);
        // AS may also stand between a parameter and its type.
        int before = statements[0].FindIndex(word => word.Equals("AS", StringComparison.OrdinalIgnoreCase));
        while (before > 0 && IsVariable(statements[0][before - 1]))
            before = statements[0].FindIndex(before + 1, word => word.Equals("AS", StringComparison.OrdinalIgnoreCase));
        if (before < 0) throw new InvalidInputException("Write AS after the parameters, or first if there are none. The statements follow it.", "请在参数后面写 AS，没有参数时以 AS 开头，然后再写语句。");
        var metadata = new Metadata { DatabaseFile = databaseFile, Source = "" };
        int statementStart = text.IndexOf(texts[0], StringComparison.Ordinal);
        int bodyStart = statementStart + offsets[0][before] + 2;
        try
        {
            ReadParameters(Tokenize(text[..(bodyStart - 2)].TrimStart(';', ' ', '\r', '\n')), metadata);
            var variables = new Variables(metadata, []);
            for (int i = 0; i < statements.Count; i++)
            {
                if (i > 0) statementStart = text.IndexOf(texts[i], statementStart, StringComparison.Ordinal);
                int first = i == 0 ? before + 1 : 0, end = statementStart + texts[i].Length;
                if (first < statements[i].Count)
                {
                    if (!statements[i][first].Equals("DECLARE", StringComparison.OrdinalIgnoreCase)) break;
                    var declaration = Tokenize(texts[i][offsets[i][first]..]);
                    ReadLocals(declaration, variables);
                    if (declaration.Count > 0) throw new InvalidInputException($"End DECLARE with a semicolon. Unexpected: {declaration[0]}", $"DECLARE 语句要以分号结尾，“{declaration[0]}”的位置不对。");
                }
                statementStart = bodyStart = Math.Min(end + 1, text.Length);
            }
        }
        catch (NotSupportedException ex) { throw new InvalidInputException("Parameters or variables: " + ex.Message, "参数或变量的写法有误：" + (translate?.Invoke(ex.Message) ?? ex.Message) + "。", ex); }
        foreach (var variable in metadata.Parameters.Concat(metadata.Locals))
        {
            // SQLite does not limit values. SQL Server would cut text to one character here, and round decimals.
            bool unlimited = variable.Size == null && variable.SqlType!.ToLowerInvariant() is "char" or "varchar" or "nchar" or "nvarchar" or "decimal" or "numeric";
            variable.Declared = unlimited ? null : DeclaredType(variable);
        }
        string body = text[bodyStart..];
        // A copy of a partly converted procedure stays marked.
        if (body.Contains("-- UNSUPPORTED: ", StringComparison.Ordinal)) metadata.Warnings.Add("Unsupported statements were skipped");
        CheckProcedureStatements(body);
        metadata.Declaration = text[..bodyStart];
        metadata.ReadOnly = Statements(body).Zip(ReadSteps(body)).All(item => item.Second.Kind != StepKind.Sql || item.First[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase));
        return new Script { Metadata = metadata, Sql = body };
    }

    private static void ReadParameters(List<string> tokens, Metadata metadata)
    {
        var reader = new TokenReader(tokens, "Incomplete procedure definition.");
        bool enclosed = reader.Take("(");
        while (reader.AtVariable)
        {
            ReadParameter(reader, metadata);
            if (!reader.Take(",")) break;
        }
        if (enclosed && !reader.Take(")")) throw new NotSupportedException("Unsupported parameter list.");
        if (!reader.AtEnd) throw new NotSupportedException("Unsupported parameter or procedure option: " + reader.Next());
        if (metadata.Warnings.Count > 0) throw new InvalidInputException("SQLite procedures have no output parameters. Return the value with SELECT.", "SQLite 存储过程没有输出参数，请用 SELECT 返回结果。");
        if (metadata.Parameters.Find(p => !Regex.IsMatch(p.Name, @"^@[\p{L}_][\p{L}\p{N}_]*$")) is { } invalid) throw new InvalidInputException("Invalid parameter name: " + invalid.Name, "参数名称无效：" + invalid.Name);
    }

    /// <summary>The variables of a procedure while it is converted.</summary>
    internal sealed class Variables(Metadata metadata, IEnumerable<string> body)
    {
        private readonly Dictionary<string, string> current = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> names = new(body.Where(IsVariable), StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);

        public Metadata Metadata => metadata;
        public IEnumerable<Parameter> All => metadata.Parameters.Concat(metadata.Locals);
        /// <summary>Variables that a skipped statement would have set.</summary>
        public HashSet<string> Unavailable { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The variable that holds the current value, or null if it was not declared.</summary>
        public Parameter? Find(string name) => ProcedureRuntime.Find(All, current.GetValueOrDefault(name, name));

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
            var previous = Find(name)!;
            bool needed = metadata.Parameters.Contains(previous) || used.Contains(previous.Name) ||
                metadata.Locals.Append(value).Any(local => previous.Name.Equals(local.SourceVariable, StringComparison.OrdinalIgnoreCase)) ||
                metadata.Assignments.Any(assignment => new[] { assignment.Left, assignment.Right, assignment.Target, assignment.Expression }
                    .OfType<string>().SelectMany(Tokenize).Contains(previous.Name, StringComparer.OrdinalIgnoreCase));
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
