using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SQLite;
using System.Globalization;
using System.Linq;
using System.Threading;
using DBUtil;

namespace DataPieCore;

/// <summary>
/// Runs converted procedures. SQLite has no variables and no IF, so DataPie carries out these statements itself:
/// SET @name = value; SET (@a, @b) = SELECT …; IF condition; … ELSE; … END IF; RETURN;
/// </summary>
internal static partial class SQLiteProcedureScripts
{
    internal enum StepKind { Sql, Set, Read, If, Else, EndIf, Return }

    /// <summary>One statement. Next is the step after a condition that is not met, or after the first part of an IF.</summary>
    internal sealed record Step(StepKind Kind, string? Sql, string[] Targets) { public int Next { get; set; } }

    internal static List<Step> ReadSteps(string script)
    {
        var steps = new List<Step>();
        var open = new Stack<Step>();
        var statements = SQLiteDefinitionValidator.Statements(script, out var texts, out var offsets);
        for (int i = 0; i < statements.Count; i++)
        {
            var tokens = statements[i];
            string text = texts[i];
            string Rest(int token) => token < tokens.Count ? text[offsets[i][token]..] : throw Invalid(tokens);
            bool Is(int token, string word) => token < tokens.Count && tokens[token].Equals(word, StringComparison.OrdinalIgnoreCase);
            Step step;
            switch (tokens[0].ToUpperInvariant())
            {
                case "SET" when Is(1, "("):
                    int close = tokens.IndexOf(")");
                    string[] targets = tokens.Take(Math.Max(close, 0)).Skip(2).Where((_, position) => position % 2 == 0).ToArray();
                    if (close != targets.Length * 2 + 1 || !targets.All(IsVariable) || !Is(close + 1, "=") || !Is(close + 2, "SELECT") && !Is(close + 2, "WITH")) throw Invalid(tokens);
                    step = new(StepKind.Read, Rest(close + 2), targets);
                    break;
                case "SET":
                    if (tokens.Count < 4 || !IsVariable(tokens[1]) || tokens[2] != "=") throw Invalid(tokens);
                    step = new(StepKind.Set, "SELECT " + Rest(3), [tokens[1]]);
                    break;
                // A comment at the end of the condition must not hide what follows.
                case "IF": open.Push(step = new(StepKind.If, "SELECT CASE WHEN " + Rest(1) + "\nTHEN 1 ELSE 0 END", [])); break;
                case "ELSE":
                    if (tokens.Count > 1 || open.Count == 0 || open.Peek().Kind != StepKind.If) throw Invalid(tokens);
                    open.Pop().Next = steps.Count + 1;
                    open.Push(step = new(StepKind.Else, null, []));
                    break;
                case "END":
                    if (tokens.Count != 2 || !Is(1, "IF") || open.Count == 0) throw Invalid(tokens);
                    open.Pop().Next = steps.Count;
                    step = new(StepKind.EndIf, null, []);
                    break;
                case "RETURN":
                    if (tokens.Count > 1) throw Invalid(tokens);
                    step = new(StepKind.Return, null, []);
                    break;
                default: step = new(StepKind.Sql, text, []); break;
            }
            steps.Add(step);
        }
        if (open.Count > 0) throw new InvalidInputException("IF without END IF; in the script.", "脚本中的 IF 缺少 END IF;。");
        return steps;
    }

    private static InvalidInputException Invalid(List<string> tokens)
    {
        string text = string.Join(" ", tokens.Take(6));
        return new($"This statement is incomplete or in the wrong place: {text}", $"这条语句不完整，或位置不对：{text}");
    }

    /// <summary>Runs the script in the transaction and returns the number of changed rows. <paramref name="read"/> gets the rows of its queries.</summary>
    internal static int Run(DbConnection connection, DbTransaction transaction, Script script, IEnumerable<IDbDataParameter> bound,
        CancellationToken cancellation, Action<DbDataReader>? read = null)
    {
        var steps = ReadSteps(script.Sql);
        bool simple = steps.All(step => step.Kind == StepKind.Sql);
        var variables = bound.ToDictionary(variable => variable.ParameterName, WithNumber, StringComparer.OrdinalIgnoreCase);
        DbCommand Command(string sql)
        {
            var command = connection.Command(sql);
            command.Transaction = transaction;
            command.CommandTimeout = 600;
            SQLiteConnections.AddParameters(command, variables.Values);
            return command;
        }
        int Execute(string sql)
        {
            using var command = Command(sql);
            return read == null ? DbCommandCancellation.ExecuteNonQuery(command, cancellation)
                : DbCommandCancellation.ExecuteReader(command, CommandBehavior.Default, reader =>
                {
                    do if (reader.FieldCount > 0) read((DbDataReader)reader); while (reader.NextResult());
                }, cancellation);
        }
        // The last row counts, as in SQL Server. Null if there is none.
        object[]? LastRow(string sql, int columns)
        {
            using var command = Command(sql);
            cancellation.ThrowIfCancellationRequested();
            using var interrupter = new DbCommandCancellation.Interrupter(command, cancellation);
            try
            {
                using var reader = command.ExecuteReader();
                if (reader.FieldCount != columns) throw new InvalidInputException("The query must return one column for each variable: " + sql, "查询返回的列数必须与变量个数一致：" + sql);
                object[]? row = null;
                while (reader.Read()) row = Enumerable.Range(0, columns).Select(column => StoredValue(reader, column)).ToArray();
                return row;
            }
            catch (DbException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("SQL execution canceled.", ex, cancellation); }
        }

        if (simple) return Execute(script.Sql);
        int changed = 0;
        for (int i = 0; i < steps.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var step = steps[i];
            switch (step.Kind)
            {
                case StepKind.Return: return changed;
                case StepKind.Else: i = step.Next - 1; break;
                case StepKind.If: if (Convert.ToInt64(LastRow(step.Sql!, 1)![0], CultureInfo.InvariantCulture) == 0) i = step.Next - 1; break;
                case StepKind.Set or StepKind.Read:
                    var row = LastRow(step.Sql!, step.Targets.Length);
                    if (row == null) break;
                    for (int target = 0; target < row.Length; target++)
                        variables[step.Targets[target]] = new SQLiteParameter(step.Targets[target], DbType.Object) { Value = Fit(row[target], Find(script.Metadata.Parameters.Concat(script.Metadata.Locals), step.Targets[target])!) };
                    break;
                case StepKind.Sql: changed += Math.Max(Execute(step.Sql!), 0); break;
            }
        }
        return changed;
    }

    // A decimal would be passed as text, and SQLite sorts every text after all numbers. Only long whole numbers need to be exact integers.
    private static IDbDataParameter WithNumber(IDbDataParameter variable) => variable.Value is not decimal number ? variable
        : Math.Abs(number) is > (1L << 53) and <= long.MaxValue && number == decimal.Truncate(number) ? new SQLiteParameter(variable.ParameterName, DbType.Int64) { Value = (long)number }
        : new SQLiteParameter(variable.ParameterName, DbType.Double) { Value = (double)number };

    private static object FitBytes(object value, int most)
    {
        if (value is not string text || most <= 0) return value;
        int bytes = 0, length = 0;
        while (length < text.Length && (bytes += char.IsAscii(text[length]) ? 1 : 2) <= most) length++;
        return text[..length];
    }

    // The value as SQLite stores it. A date column would otherwise return a date and not its text.
    private static object StoredValue(DbDataReader reader, int column) => reader is not SQLiteDataReader plain ? reader.GetValue(column)
        : plain.GetFieldAffinity(column) switch
        {
            TypeAffinity.Int64 => plain.GetInt64(column),
            TypeAffinity.Double => plain.GetDouble(column),
            TypeAffinity.Text => plain.GetString(column),
            TypeAffinity.Null => DBNull.Value,
            _ => plain.GetValue(column)
        };
}
