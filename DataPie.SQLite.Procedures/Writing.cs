using System.Data;
using System.Globalization;
using System.Text;

namespace DataPie.SQLite.Procedures;

internal static partial class ProcedureRuntime
{
    /// <summary>Writes the complete text of a procedure that was converted: its parameters and variables, and the statements. <see cref="ParseText"/> reads it.</summary>
    internal static string WriteText(Metadata metadata, string sql)
    {
        var text = new StringBuilder(string.Join(",\n", metadata.Parameters.Select(p => "    " + p.Name + " " + TypeText(p)
            + (p.HasDefault ? " = " + LiteralText(p) : "") + (p.IsOutput ? " OUTPUT" : ""))));
        if (text.Length > 0) text.Append('\n');
        text.Append("AS\n");
        var later = new StringBuilder();
        foreach (object step in Steps(metadata))
        {
            if (step is ConditionalAssignment assignment)
            {
                later.Append($"IF {assignment.Left} {assignment.Operator} {assignment.Right};\n    SET {assignment.Target} = {assignment.Expression};\nEND IF;\n");
                continue;
            }
            var local = (Parameter)step;
            string value = local.SourceVariable ?? local.Initializer switch { null => LiteralText(local), "GETDATE" => "GETDATE()", var part => part + "(GETDATE())" };
            if (local.Offset != 0 && value != "NULL") value += (local.Offset < 0 ? " - " : " + ") + local.Offset.ToString(CultureInfo.InvariantCulture).TrimStart('-');
            // After a conditional assignment, another variable may have a new value. All DECLAREs come first.
            bool computed = later.Length > 0 && local.SourceVariable != null;
            text.Append($"DECLARE {local.Name} {TypeText(local)}{(computed || value == "NULL" ? "" : " = " + value)};\n");
            if (computed) later.Append($"SET {local.Name} = {value};\n");
        }
        return text.Append(later).Append(sql).ToString();
    }

    private static string TypeText(Parameter variable) => variable.Declared?.ToUpperInvariant() ?? (variable.MaxBytes > 0 ? $"VARCHAR({variable.MaxBytes})" : variable.Type switch
    {
        DbType.Int64 => "INTEGER", DbType.Decimal => "DECIMAL", DbType.Double => "REAL", DbType.Boolean => "BIT",
        DbType.DateTime => "DATETIME", DbType.Guid => "UNIQUEIDENTIFIER", DbType.Binary => "BLOB", _ => "TEXT"
    });

    private static string LiteralText(Parameter variable) => variable.DefaultValue is not { } value ? "NULL"
        : IsNumeric(variable.Type) || variable.Type == DbType.Boolean ? value : "'" + value.Replace("'", "''") + "'";
}
