using static DataPie.SQLite.Procedures.ProcedureRuntime;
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
    private static readonly HashSet<string> Queries = new(StringComparer.OrdinalIgnoreCase) { "SELECT", "INSERT", "UPDATE", "DELETE" };

    private static List<string> ConvertProcedure(string? definition, Metadata metadata, HashSet<string> objects, DbSchema schema)
    {
        if (string.IsNullOrWhiteSpace(definition))
            throw new NotSupportedException("Definition unavailable: permissions, encryption or CLR procedure.");
        var body = ReadBody(ReadDeclaration(SQLiteViewMigration.Tokenize(definition), metadata));
        var variables = new Variables(metadata, body);
        // An OUTPUT assignment must update the original slot, never a renamed local.
        var leading = metadata.Parameters.Any(p => p.IsOutput) ? ReadLeadingLocals(body, variables) : ReadLeadingAssignments(body, variables);
        var result = new BodyConverter(SplitStatements(leading), variables, objects, schema).Convert();
        if (result.All(IsControlOnly)) throw new NotSupportedException("Procedure has no supported SQL statements.");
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
        return SQLiteViewMigration.ConvertQuery(statement, objects, allowWrites: true, schema,
            variables.All.Select(AsColumn), variables.Metadata.Notes);
    }

    // For char and nchar, the length is the number of characters that the variable always has.
    private static Column AsColumn(Parameter variable) => new()
    {
        Name = variable.Name, Type = variable.SqlType!,
        MaxLength = variable.SqlType?.ToLowerInvariant() is not ("char" or "nchar") ? 0 : int.TryParse(variable.Size?.Trim('(', ')') ?? "1", out int length) ? length : 0
    };
}
