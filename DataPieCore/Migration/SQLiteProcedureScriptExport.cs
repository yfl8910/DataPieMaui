using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using DBUtil;

namespace DataPieCore;

/// <summary>Writes the converted procedures and their index next to the new database.</summary>
internal static partial class SQLiteProcedureScripts
{
    private const string Unsupported = "-- UNSUPPORTED: ";
    private const string NothingLeft = "No executable statements remain.";

    /// <summary>Converts all procedures of the schema. Returns what could not be converted, or only in part.</summary>
    internal static List<MigrationIssue> Export(DbConnection connection, string sqlitePath, DbSchema schema)
    {
        string folder = Folder(sqlitePath);
        Directory.CreateDirectory(folder);
        var issues = new List<MigrationIssue>();
        var procedures = schema.Procedures ?? new List<Proc>();
        var counts = procedures.GroupBy(proc => proc.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var objects = new HashSet<string>(schema.Tables.Select(table => table.TableSchemaName + "." + table.Name)
            .Concat(schema.ViewDefinitions.Select(view => view.SchemaName + "." + view.ViewName)), StringComparer.OrdinalIgnoreCase);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = new ProcedureExportIndex { DatabaseFile = Path.GetFileName(sqlitePath), GeneratedUtc = DateTime.UtcNow };
        foreach (var proc in procedures)
        {
            var metadata = new Metadata { DatabaseFile = Path.GetFileName(sqlitePath), Source = proc.SchemaName + "." + proc.Name };
            string name = UniqueFileName(counts[proc.Name] == 1 ? proc.Name : metadata.Source, metadata.Source, usedNames);
            string sql;
            try
            {
                sql = ConvertScript(connection, proc.CreateSql, metadata, objects, schema);
                if (metadata.Warnings.Count > 0)
                    issues.Add(new(MigrationKind.Procedure, metadata.Source, MigrationOutcome.Partial, metadata.Warnings.ToArray(), metadata.SkippedParts));
                if (metadata.Notes.Count > 0)
                    issues.Add(new(MigrationKind.Procedure, metadata.Source, MigrationOutcome.Review, metadata.Notes));
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is DbException)
            {
                metadata.Error = ex.Message;
                issues.Add(new(MigrationKind.Procedure, metadata.Source, MigrationOutcome.Skipped,
                    ex.Message.StartsWith(NothingLeft, StringComparison.Ordinal) ? [NothingLeft, .. metadata.Warnings] : [ex.Message]));
                sql = Unsupported + OnOneLine(ex.Message);
            }
            WriteText(Path.Combine(folder, name + ".txt"),
                Header + JsonSerializer.Serialize(metadata, ReadableMetadataJson) + Environment.NewLine + sql);
            index.Procedures.Add(IndexEntry(proc, name, metadata));
        }
        index.Procedures = index.Procedures.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
        WriteText(IndexPath(sqlitePath), JsonSerializer.Serialize(index, new JsonSerializerOptions(ReadableMetadataJson) { WriteIndented = true }));
        return issues;
    }

    private static string UniqueFileName(string name, string source, HashSet<string> usedNames)
    {
        string fileName = SafeName(name);
        if (usedNames.Add(fileName)) return fileName;
        fileName += "_" + Hash(source);
        if (!usedNames.Add(fileName)) throw new InvalidOperationException("Duplicate procedure identity.");
        return fileName;
    }

    private static ProcedureExportEntry IndexEntry(Proc proc, string name, Metadata metadata)
    {
        string status = metadata.Error != null ? "Failed" : metadata.Warnings.Count > 0 ? "Partial" : "Success";
        return new ProcedureExportEntry
        {
            Name = name, ScriptFile = name + ".txt", Source = metadata.Source, Status = status, Success = status == "Success",
            Warnings = new List<string>(metadata.Warnings), Error = metadata.Error, SourceSchema = proc.SchemaName, SourceName = proc.Name
        };
    }

    private static void WriteText(string path, string text) => File.WriteAllText(path, text, new UTF8Encoding(false));

    /// <summary>Converts one procedure and fills in its metadata. Statements that are not supported stay as comments.</summary>
    private static string ConvertScript(DbConnection connection, string definition, Metadata metadata, HashSet<string> objects, DbSchema schema)
    {
        var statements = ConvertProcedure(definition, metadata, objects, schema);
        SkipStatementsThatDoNotCompile(connection, statements, metadata);
        var executable = statements.Where(statement => !IsSkipped(statement)).ToList();
        if (executable.All(IsFlow)) throw new NotSupportedException(NothingLeft + " " + string.Join(" ", metadata.Warnings));
        metadata.SkippedParts = statements.Count - executable.Count;
        RemoveUnusedVariables(executable, metadata);
        foreach (var variable in metadata.Parameters.Concat(metadata.Locals)) variable.Declared = DeclaredType(variable);
        metadata.ReadOnly = executable.All(statement => IsFlow(statement) || statement.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase));
        string sql = string.Join(Environment.NewLine, Indent(statements));
        return metadata.Warnings.Count == 0 ? sql
            : "-- PARTIAL: unsupported statements were skipped; review before relying on the results." + Environment.NewLine + sql;
    }

    // EXPLAIN compiles each statement without executing INSERT/UPDATE/DELETE.
    private static void SkipStatementsThatDoNotCompile(DbConnection connection, List<string> statements, Metadata metadata)
    {
        for (int i = 0; i < statements.Count; i++)
        {
            if (IsSkipped(statements[i])) continue;
            if (statements[i] is "ELSE" or "END IF" or "RETURN") continue;
            string sql = !IsFlow(statements[i]) ? null : ReadSteps(statements[i] + (statements[i].StartsWith("IF ", StringComparison.Ordinal) ? "; END IF" : ""))[0].Sql;
            try
            {
                using var command = SQLiteConnections.Command("EXPLAIN " + (sql ?? statements[i]), connection);
                foreach (var parameter in metadata.Parameters.Concat(metadata.Locals))
                    SQLiteConnections.AddParameters(command, new[] { new SQLiteParameter(parameter.Name, parameter.Type) { Value = DBNull.Value } });
                using var reader = command.ExecuteReader();
                while (reader.Read()) { }
            }
            catch (DbException ex)
            {
                // Without a condition or value, the other statements could do something else.
                if (IsFlow(statements[i])) throw;
                metadata.Warnings.Add(ex.Message);
                statements[i] = CommentSkipped(statements[i], ex.Message);
            }
        }
    }

    // Keeps the variables that the statements use, and those that these are set from.
    private static void RemoveUnusedVariables(List<string> executable, Metadata metadata)
    {
        var used = new HashSet<string>(executable.SelectMany(SQLiteViewMigration.Tokenize).Where(IsVariable), StringComparer.OrdinalIgnoreCase);
        foreach (var assignment in metadata.Assignments)
            used.UnionWith(SQLiteViewMigration.Tokenize(assignment.Left + " " + assignment.Right + " " + assignment.Target + " " + assignment.Expression)
                .Where(IsVariable));
        // A variable can only be set from an earlier one.
        for (int i = metadata.Locals.Count - 1; i >= 0; i--)
            if (used.Contains(metadata.Locals[i].Name) && metadata.Locals[i].SourceVariable != null)
                used.Add(metadata.Locals[i].SourceVariable);
        metadata.Parameters.RemoveAll(parameter => !used.Contains(parameter.Name));
        metadata.Locals.RemoveAll(local => !used.Contains(local.Name));
    }

    /// <summary>Whether DataPie carries out this statement itself, see <see cref="ReadSteps"/>.</summary>
    private static bool IsFlow(string statement) => statement is "ELSE" or "END IF" or "RETURN" ||
        statement.StartsWith("IF ", StringComparison.Ordinal) || statement.StartsWith("SET ", StringComparison.Ordinal);

    private static IEnumerable<string> Indent(List<string> statements)
    {
        int depth = 0;
        foreach (string statement in statements)
        {
            if (statement is "ELSE" or "END IF") depth--;
            yield return new string(' ', depth * 4) + statement + (IsSkipped(statement) ? "" : ";");
            if (statement == "ELSE" || statement.StartsWith("IF ", StringComparison.Ordinal)) depth++;
        }
    }

    private static bool IsSkipped(string statement) => statement.StartsWith(Unsupported, StringComparison.Ordinal);

    private static string CommentSkipped(string sql, string reason)
        => Unsupported + OnOneLine(reason) + Environment.NewLine +
            string.Join(Environment.NewLine, sql.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(line => "-- " + line));

    private static string OnOneLine(string message) => message.Replace("\r", " ").Replace("\n", " ");
}
