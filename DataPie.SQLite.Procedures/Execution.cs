using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace DataPie.SQLite.Procedures;

/// <summary>
/// Runs converted procedures. SQLite has no variables and no IF, so DataPie carries out these statements itself:
/// SET @name = value; SET (@a, @b) = SELECT …; IF condition; … ELSE; … END IF; RAISE message; RETURN;
/// </summary>
internal static partial class ProcedureRuntime
{
    internal enum StepKind { Sql, Set, Read, If, Else, EndIf, Raise, Return }

    /// <summary>One statement. Next is the step after a condition that is not met, or after the first part of an IF.</summary>
    internal sealed record Step(StepKind Kind, string? Sql, string[] Targets)
    {
        public int Next { get; set; }
        /// <summary>Where its first word is in the script, and where it ends.</summary>
        public int Start { get; set; }
        public int End { get; set; }
        public bool Writes { get; init; }
    }

    internal static List<Step> ReadSteps(string script, Metadata? declarations = null)
    {
        var steps = new List<Step>();
        var open = new Stack<Step>();
        var statements = Statements(script, out var ranges, out var offsets);
        if (declarations != null) CheckProcedureStatements(statements);
        for (int i = 0; i < statements.Count; i++)
        {
            var tokens = statements[i];
            var (start, end) = ranges[i];
            string Rest(int token) => token < tokens.Count ? script[offsets[i][token]..end] : throw Invalid(tokens);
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
                case "RAISE": step = new(StepKind.Raise, "SELECT " + Rest(1), []); break;
                case "RETURN":
                    step = new(StepKind.Return, tokens.Count == 1 ? null : "SELECT (" + Rest(1) + "\n)", []);
                    break;
                default:
                    if (declarations != null) CheckSqlStatement(tokens);
                    step = new(StepKind.Sql, script[start..end], []) { Writes = !Script.IsQuery(tokens) };
                    break;
            }
            (step.Start, step.End) = (offsets[i][0], end);
            steps.Add(step);
        }
        if (open.Count > 0) throw new InvalidInputException("IF without END IF; in the script.", "脚本中的 IF 缺少 END IF;。");
        if (declarations != null) declarations.UnknownVariable = UnknownVariable(declarations, statements);
        return steps;
    }

    /// <summary>The error with the line and the start of the statement that failed.</summary>
    internal static Exception At(Script script, Step step, Exception error)
    {
        int line = script.LineOf(step);
        string statement = Regex.Replace(script.Sql[step.Start..step.End].Trim(), @"\s+", " ");
        if (statement.Length > 60) statement = statement[..60] + "…";
        int index = script.Steps.IndexOf(step) + 1;
        if (error is InvalidInputException input)
            return new InvalidInputException($"Line {line} ({statement}): {input.Message}", $"第 {line} 行（{statement}）：{input.ChineseMessage}", input)
                { Code = input.Code, LineNumber = line, StatementIndex = index };
        return new ProcedureStatementException(line, statement, (DbException)error) { StatementIndex = index };
    }

    /// <summary>Runs an action that is undone as a whole when it fails, also inside a transaction of the caller.
    /// An action that only reads does not reserve the database for writing, so it does not wait for others who write.</summary>
    internal static T Undoable<T>(DbConnection connection, DbTransaction? transaction, bool onlyReads, Func<DbTransaction?, T> action)
    {
        T result;
        if (transaction == null && !onlyReads)
        {
            using var owned = connection.BeginTransaction();
            result = action(owned);
            owned.Commit();
            return result;
        }
        // Without a transaction, SQLite starts one here that only locks what is used, and RELEASE commits it.
        void Mark(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql + " datapie_procedure";
            command.Transaction = transaction;
            command.ExecuteNonQuery();
        }
        Mark("SAVEPOINT");
        try
        {
            result = action(transaction);
            Mark("RELEASE");
            return result;
        }
        catch
        {
            try { Mark("ROLLBACK TO"); Mark("RELEASE"); }
            // After some errors, such as a full disk, SQLite has already undone the whole transaction. The first error is the one to report.
            catch (Exception ex) when (ex is DbException or InvalidOperationException) { Trace.TraceWarning("The procedure was not undone separately: {0}", ex.Message); }
            throw;
        }
    }

    private static InvalidInputException Invalid(List<string> tokens)
    {
        string text = string.Join(" ", tokens.Take(6));
        return new($"This statement is incomplete or in the wrong place: {text}", $"这条语句不完整，或位置不对：{text}");
    }

    /// <summary>Runs the script in the transaction and returns the number of changed rows. <paramref name="read"/> gets the rows of its queries.</summary>
    internal static int Run(DbConnection connection, DbTransaction? transaction, Script script, IEnumerable<IDbDataParameter> bound,
        CancellationToken cancellation, Action<DbDataReader>? read,
        Func<DbCommand, CancellationToken, IDisposable>? interrupt = null,
        Func<DbDataReader, int, object>? storedValue = null, ExecutionOutput? output = null)
    {
        var steps = script.Steps;
        if (script.Metadata.Warnings.Count != 0 && !script.OnlyReads)
            throw new InvalidInputException("Writes blocked in a partially converted procedure. Correct the skipped statements before running it.",
                "部分转换的过程包含写入操作，已阻止执行。请先补全未转换的语句并清除相应的未转换标记。");
        var variables = bound.ToDictionary(variable => variable.ParameterName,
            variable => (variable.DbType, variable.Value), StringComparer.OrdinalIgnoreCase);
        var declared = script.Metadata.Parameters.Concat(script.Metadata.Locals).ToDictionary(variable => variable.Name, StringComparer.OrdinalIgnoreCase);
        var days = declared.Values.Where(IsDay).ToArray();
        bool daysHaveTime = days.Length > 0 && DaysHaveTime(connection, transaction);
        foreach (var day in days)
            if (variables[day.Name].Value is DateTime date) variables[day.Name] = (DbType.String, Day(date, daysHaveTime));
        IDisposable Interrupt(DbCommand command) => interrupt?.Invoke(command, cancellation)
            ?? new Interrupter(command.Cancel, cancellation);

        DbCommand Command(string sql)
        {
            var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = transaction;
            command.CommandTimeout = 600;
            foreach (var (name, variable) in variables)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                if (variable.Value is not decimal) parameter.DbType = variable.DbType;
                parameter.Value = WithNumber(variable.Value);
                StoreGuidAsBytes(parameter);
                command.Parameters.Add(parameter);
            }
            return command;
        }
        int Execute(string sql)
        {
            using var command = Command(sql);
            cancellation.ThrowIfCancellationRequested();
            using var registration = Interrupt(command);
            try
            {
                int rows;
                if (read == null) rows = command.ExecuteNonQuery();
                else
                {
                    using var reader = command.ExecuteReader();
                    do
                    {
                        if (reader.FieldCount > 0) read(reader);
                        cancellation.ThrowIfCancellationRequested();
                    } while (reader.NextResult());
                    rows = reader.RecordsAffected;
                }
                cancellation.ThrowIfCancellationRequested();
                return rows;
            }
            catch (DbException ex) when (cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException("SQL execution canceled.", ex, cancellation);
            }
        }
        // The last row counts, as in SQL Server. Null if there is none.
        object[]? LastRow(string sql, int columns)
        {
            using var command = Command(sql);
            cancellation.ThrowIfCancellationRequested();
            using var interrupter = Interrupt(command);
            try
            {
                using var reader = command.ExecuteReader();
                if (reader.FieldCount != columns) throw new InvalidInputException("The query must return one column for each variable: " + sql, "查询返回的列数必须与变量个数一致：" + sql);
                object[]? row = null;
                while (reader.Read())
                {
                    cancellation.ThrowIfCancellationRequested();
                    row = Enumerable.Range(0, columns).Select(column => storedValue?.Invoke(reader, column) ?? reader.GetValue(column)).ToArray();
                }
                cancellation.ThrowIfCancellationRequested();
                return row;
            }
            catch (DbException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("SQL execution canceled.", ex, cancellation); }
        }

        // As from the driver, -1 means that no statement can change rows.
        int changed = script.OnlyReads ? -1 : 0;
        for (int i = 0; i < steps.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var step = steps[i];
            try
            {
                switch (step.Kind)
                {
                    case StepKind.Return:
                        if (step.Sql != null)
                        {
                            object code = LastRow(step.Sql, 1)![0];
                            if (code is not long and not int || Convert.ToInt64(code) is < int.MinValue or > int.MaxValue)
                                throw new InvalidInputException("RETURN requires a 32-bit integer.", "RETURN 需要 32 位整数。") { Code = "DP2002" };
                            if (output != null) output.ReturnCode = Convert.ToInt32(code);
                        }
                        goto Completed;
                    case StepKind.Raise: throw new ProcedureRaisedException(LastRow(step.Sql!, 1)![0])
                        { LineNumber = script.LineOf(step), StatementIndex = i + 1 };
                    case StepKind.Else: i = step.Next - 1; break;
                    case StepKind.If: if (Convert.ToInt64(LastRow(step.Sql!, 1)![0], CultureInfo.InvariantCulture) == 0) i = step.Next - 1; break;
                    case StepKind.Set or StepKind.Read:
                        var row = LastRow(step.Sql!, step.Targets.Length);
                        if (row == null) break;
                        for (int target = 0; target < row.Length; target++)
                        {
                            var variable = declared[step.Targets[target]];
                            object value = Fit(ToVariable(row[target], variable), variable);
                            variables[variable.Name] = (DbType.Object, IsDay(variable) ? Day(value, daysHaveTime) : value);
                        }
                        break;
                    case StepKind.Sql: changed += Math.Max(Execute(step.Sql!), 0); break;
                }
            }
            catch (Exception ex) when (ex is DbException or InvalidInputException) { throw At(script, step, ex); }
        }
        Completed:
        if (output != null)
            foreach (var parameter in script.Metadata.Parameters.Where(p => p.IsOutput))
            {
                var value = variables[parameter.Name].Value;
                output.Values.Add(parameter.Name[1..], value is DBNull ? null : value);
            }
        return changed;
    }

    // A decimal would be passed as text, and SQLite sorts every text after all numbers. Only long whole numbers need to be exact integers.
    private static object WithNumber(object? value)
    {
        if (value is not decimal number) return value ?? DBNull.Value;
        if (Math.Abs(number) is > (1L << 53) and <= long.MaxValue && number == decimal.Truncate(number)) return (long)number;
        return (double)number;
    }

    private static object FitBytes(object value, int most)
    {
        if (value is not string text || most <= 0) return value;
        int bytes = 0, length = 0;
        while (length < text.Length && (bytes += char.IsAscii(text[length]) ? 1 : 2) <= most) length++;
        return text[..length];
    }

}
