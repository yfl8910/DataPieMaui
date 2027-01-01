using static DataPie.SQLite.Procedures.ProcedureRuntime;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
namespace DataPieCore;

internal static partial class SQLiteProcedureScripts
{
    private const string RollbackPrefix = "IF @@TRANCOUNT <> 0 THROW 50002, N'Run outside an existing transaction.', 1;\nBEGIN TRY";
    private const string RollbackSuffix = "END TRY\nBEGIN CATCH\nIF XACT_STATE() <> 0 ROLLBACK TRANSACTION;\nTHROW;\nEND CATCH";
    internal static List<string> SqlServerDefinitions(DbConnection db, List<MigrationIssue> issues)
    {
        var result = new List<string>();
        foreach (var stored in ReadAll(db))
        {
            string name = stored.Name;
            try
            {
                var script = Parse(DataPie.SQLite.Procedures.ProcedureStorage.Known(stored).Definition); var metadata = script.Metadata;
                if (stored.Note != null || metadata.Warnings.Count > 0) throw new NotSupportedException("Failed or partial conversion metadata.");
                var variables = metadata.Parameters.Concat(metadata.Locals).ToList();
                var names = variables.Select(p => p.Name).ToArray();
                var assignments = LeadingAssignments(script, names, out int first);
                var reasons = new List<string> { "translated from current SQLite script; review SQL Server type, collation and NULL semantics." };
                bool rollback = script.Steps.Any(s => s.Writes) && script.Steps.Any(s => s.Kind == StepKind.Raise);
                if (rollback && (first != 0 || script.Steps[^1].Kind != StepKind.Raise ||
                    script.Steps.SkipLast(1).Any(s => s.Kind != StepKind.Sql)))
                    throw new NotSupportedException("Conditional rollback requires manual conversion.");
                string body = string.Join("\n", script.Steps.Skip(first).Select(step =>
                {
                    try
                    {
                        var sql = StatementText(db, step, names, () => reasons.Add($"Line {script.LineOf(step)}: UPDATE FROM; verify at most one source match per target row."));
                        return rollback && step.Kind == StepKind.Raise ? "ROLLBACK TRANSACTION;\n" + sql : sql;
                    }
                    catch (NotSupportedException ex)
                    {
                        throw new NotSupportedException($"Line {script.LineOf(step)}: {ex.Message}", ex);
                    }
                }));
                if (rollback)
                {
                    body = RollbackPrefix + "\nBEGIN TRANSACTION;\n" + body + "\n" + RollbackSuffix;
                    reasons.Add("Run outside an existing transaction; the procedure rolls back before throwing.");
                }
                if (assignments.Count == 0 && string.IsNullOrWhiteSpace(body)) throw new NotSupportedException("Empty procedure body.");
                var declarations = new List<string>();
                string clock = "@__DataPieNow";
                while (variables.Any(v => v.Name.Equals(clock, StringComparison.OrdinalIgnoreCase))) clock += "_";
                if (metadata.Locals.Any(p => p.Initializer != null)) declarations.Add("DECLARE " + clock + " DATETIME2 = GETDATE();");
                foreach (var local in metadata.Locals)
                {
                    string initial = local.SourceVariable ?? (local.Initializer switch { null => DefaultLiteral(local), "GETDATE" => clock, "YEAR" => "YEAR(" + clock + ")", "MONTH" => "MONTH(" + clock + ")", "DAY" => "DAY(" + clock + ")", _ => throw new NotSupportedException("Unsupported initializer.") });
                    if (local.SourceVariable != null && !variables.Any(v => v.Name.Equals(local.SourceVariable, StringComparison.OrdinalIgnoreCase))) throw new NotSupportedException("Unknown local source variable.");
                    if (local.Offset != 0) initial = "(" + initial + ") + (" + local.Offset.ToString(CultureInfo.InvariantCulture) + ")";
                    declarations.Add("DECLARE " + local.Name + " " + ReverseType(local.Type) + " = " + initial + ";");
                }
                string parameters = string.Join(",\n", metadata.Parameters.Select(p => p.Name + " " + ReverseType(p.Type)
                    + (p.HasDefault ? " = " + DefaultLiteral(p) : "") + (p.IsOutput ? " OUTPUT" : "")));
                result.Add("CREATE OR ALTER PROCEDURE [dbo]." + SqlQueryBuilder.SqlServerName(name) + "\n" + parameters + "\nAS\nBEGIN\nSET NOCOUNT ON;\n" + string.Join("\n", declarations.Concat(assignments)) + "\n" + body + ";\nEND;");
                issues.Add(new(MigrationKind.Procedure, name, MigrationOutcome.Review, reasons));
            }
            catch (Exception ex) when (ex is NotSupportedException or FormatException or InvalidOperationException or InvalidInputException)
            { issues.Add(new(MigrationKind.Procedure, name, MigrationOutcome.Skipped, ex.Message)); }
        }
        return result;
    }

    private static string StatementText(DbConnection db, Step step, string[] names, Action joinedUpdate)
    {
        string Expression() => SQLiteToTSql.Body(step.Sql!, names)["SELECT ".Length..];
        return step.Kind switch
        {
            StepKind.Sql => SQLiteToTSql.Body(step.Sql!, names, joinedUpdate, db) + ";",
            StepKind.Return => step.Sql == null ? "RETURN;" : "RETURN " + Expression() + ";",
            StepKind.Set => "SET " + step.Targets[0] + " = " + Expression() + ";",
            StepKind.If => "IF (" + Expression() + ") = 1 BEGIN",
            StepKind.Else => "END ELSE BEGIN",
            StepKind.EndIf => "END",
            StepKind.Raise when Tokenize(step.Sql!) is ["SELECT", var message] &&
                IsLiteralThrow(["THROW", "50001", ",", message, ",", "1"]) =>
                "THROW 50001, N" + message + ", 1;",
            _ => throw new NotSupportedException($"Manual conversion required for {step.Kind}.")
        };
    }

    // IF …; SET @name = …; END IF; before the first SQL statement. Conversions from SQL Server write these for a value that depends on a condition.
    private static List<string> LeadingAssignments(Script script, string[] names, out int first)
    {
        string Text(string select, string start, string end)
        {
            SQLiteToTSql.Body(select, names);
            return SQLiteToTSql.Expression(select[start.Length..^end.Length]);
        }
        string Set(Step step) => "SET " + step.Targets[0] + " = " + Text(step.Sql!, "SELECT ", "") + ";";
        var result = new List<string>(); var steps = script.Steps;
        for (first = 0; first < steps.Count;)
        {
            if (steps[first].Kind == StepKind.Set) { result.Add(Set(steps[first])); first++; }
            else if (first + 2 < steps.Count && steps[first].Kind == StepKind.If && steps[first + 1].Kind == StepKind.Set && steps[first + 2].Kind == StepKind.EndIf)
            {
                result.Add("IF " + Text(steps[first].Sql!, "SELECT CASE WHEN ", "\nTHEN 1 ELSE 0 END") + " " + Set(steps[first + 1]));
                first += 3;
            }
            else break;
        }
        return result;
    }
    private static string ReverseType(DbType type) => type switch
    {
        DbType.Int64 => "BIGINT",
        DbType.Decimal => "DECIMAL(38,10)",
        DbType.Double => "FLOAT",
        DbType.Boolean => "BIT",
        DbType.DateTime => "DATETIME2",
        DbType.Guid => "UNIQUEIDENTIFIER",
        DbType.String => "NVARCHAR(MAX)",
        DbType.Binary => "VARBINARY(MAX)",
        _ => throw new NotSupportedException("Unsupported parameter type: " + type)
    };
    private static string DefaultLiteral(Parameter p)
    {
        if (p.DefaultValue == null) return "NULL";
        if (p.Type is DbType.Int64 or DbType.Decimal or DbType.Double or DbType.Boolean)
        {
            if (!decimal.TryParse(p.DefaultValue, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) throw new NotSupportedException("Invalid numeric default.");
            return p.DefaultValue;
        }
        if (p.Type == DbType.Binary) throw new NotSupportedException("Binary defaults require manual conversion.");
        return "N" + SqlQueryBuilder.TextValue(p.DefaultValue);
    }
}
