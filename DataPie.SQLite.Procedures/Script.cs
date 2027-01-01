using System.Data;

namespace DataPie.SQLite.Procedures;

/// <summary>A procedure after its text was read.</summary>
internal static partial class ProcedureRuntime
{
    internal sealed class Parameter
    {
        public string Name { get; set; } = null!;
        public DbType Type { get; set; }
        public bool HasDefault { get; set; }
        public bool IsOutput { get; set; }
        public string? DefaultValue { get; set; }
        public string? Initializer { get; set; }
        public string? SourceVariable { get; set; }
        public long Offset { get; set; }
        /// <summary>For a local variable, the number of conditional assignments that run before it gets its value.</summary>
        public int After { get; set; }
        /// <summary>The size of a varchar that gets its value while the script runs. Chinese characters take two bytes.</summary>
        public int MaxBytes { get; set; }
        /// <summary>The type, if values have to be cut, rounded or filled with spaces for it, for example varchar(20).</summary>
        public string? Declared { get; set; }
        /// <summary>The type as it is written.</summary>
        public string? SqlType { get; set; }
        /// <summary>The size of the type, for example (50). Null if there is none.</summary>
        public string? Size { get; set; }
    }

    internal sealed class Metadata
    {
        internal string? UnknownVariable { get; set; }
        /// <summary>The number of statements that were left out. Only known during the conversion.</summary>
        public int SkippedParts { get; set; }
        public List<string> Warnings { get; } = [];
        /// <summary>What was converted, but can return other values. Only known during the conversion.</summary>
        public List<string> Notes { get; } = [];
        public List<Parameter> Parameters { get; } = [];
        public List<Parameter> Locals { get; } = [];
        public List<ConditionalAssignment> Assignments { get; } = [];
    }

    internal sealed class ConditionalAssignment
    {
        public string Left { get; set; } = null!;
        public string Operator { get; set; } = null!;
        public string? Right { get; set; }
        public string? Target { get; set; }
        public string? Expression { get; set; }
    }

    /// <summary>The parameters and variables of a procedure, and the statements that follow them.</summary>
    internal sealed class Script(Metadata metadata, string sql, int firstLine = 1)
    {
        public Metadata Metadata => metadata;
        public string Sql => sql;
        public List<Step> Steps { get; } = ReadSteps(sql, metadata);
        public int MinimumFormat => Metadata.Parameters.Any(p => p.IsOutput) ||
            Steps.Any(s => s.Kind == StepKind.Return && s.Sql != null) ? 2 : 1;
        /// <summary>The line of the definition on which a statement starts.</summary>
        public int LineOf(Step step) => firstLine + sql.AsSpan(0, step.Start).Count('\n');
        public bool OnlyReads => Steps.All(step => !step.Writes);

        // WITH can also start a change. Its own queries are in parentheses.
        internal static bool IsQuery(List<string> words)
        {
            int depth = 0;
            foreach (string word in words)
            {
                if (word == "(") depth++;
                else if (word == ")") depth--;
                else if (depth == 0 && word.ToUpperInvariant() is "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "REPLACE") return word.Equals("SELECT", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }
    }
}
