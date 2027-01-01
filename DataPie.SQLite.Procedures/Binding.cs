using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;

namespace DataPie.SQLite.Procedures;

/// <summary>Computes the values of the parameters and local variables before a converted procedure runs.</summary>
internal static partial class ProcedureRuntime
{
    internal static IDbDataParameter[] Bind(Script script, IDataParameter[] supplied, Func<IDbDataParameter> create, DateTime? executionTime = null)
    {
        // All date-derived locals share one snapshot per invocation, including across result sets.
        DateTime now = executionTime ?? DateTime.Now;
        var values = SuppliedValues(script.Metadata, supplied);
        var bound = new List<IDbDataParameter>();
        var variables = new Dictionary<string, IDbDataParameter>(StringComparer.OrdinalIgnoreCase);
        void Add(Parameter variable, object value)
        {
            var parameter = create();
            parameter.ParameterName = variable.Name;
            parameter.DbType = variable.Type;
            parameter.Value = Fit(value, variable);
            bound.Add(parameter);
            variables.Add(variable.Name, parameter);
        }
        foreach (var parameter in script.Metadata.Parameters)
        {
            if (!values.TryGetValue(parameter.Name, out var value))
                value = parameter.HasDefault ? DefaultValue(parameter) : parameter.IsOutput ? DBNull.Value :
                    throw new InvalidInputException($"Required parameter: {parameter.Name}", $"请填写参数 {parameter.Name}。") { Code = "DP2001" };
            Add(parameter, value);
        }
        foreach (object step in Steps(script.Metadata))
            if (step is Parameter local)
                Add(local, AddOffset(local, local.SourceVariable != null ? variables[local.SourceVariable].Value : InitialValue(local, now)) ?? DBNull.Value);
            else if (step is ConditionalAssignment assignment && IsMet(assignment, variables))
                variables[assignment.Target!].Value = (object?)Evaluate(assignment.Expression!, variables) ?? DBNull.Value;
        return bound.ToArray();
    }

    /// <summary>The local variables and conditional assignments in the order in which they are computed.</summary>
    internal static IEnumerable<object> Steps(Metadata metadata)
    {
        int done = 0;
        foreach (var local in metadata.Locals)
        {
            for (; done < Math.Min(local.After, metadata.Assignments.Count); done++) yield return metadata.Assignments[done];
            yield return local;
        }
        for (; done < metadata.Assignments.Count; done++) yield return metadata.Assignments[done];
    }

    private static Dictionary<string, object> SuppliedValues(Metadata metadata, IDataParameter[] supplied)
    {
        var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in supplied ?? Array.Empty<IDataParameter>())
        {
            string name = "@" + parameter.ParameterName.TrimStart('@');
            if (parameter.Direction != ParameterDirection.Input || Find(metadata.Parameters, name) == null)
                throw new InvalidInputException($"Unknown or non-input parameter: {name}", $"未知参数或非输入参数：{name}") { Code = "DP2004" };
            if (!values.TryAdd(name, parameter.Value ?? DBNull.Value))
                throw new InvalidInputException($"Duplicate parameter: {name}", $"重复参数：{name}") { Code = "DP1003" };
        }
        return values;
    }

    /// <summary>The type if it limits the values. Without a size, texts have one character and decimals no decimals.</summary>
    internal static string? DeclaredType(Parameter variable)
    {
        string? type = variable.SqlType?.ToLowerInvariant();
        return type switch
        {
            "char" or "varchar" or "nchar" or "nvarchar" => variable.Size?.Contains("max", StringComparison.OrdinalIgnoreCase) == true ? null : type + (variable.Size ?? "(1)"),
            "decimal" or "numeric" => type + (variable.Size ?? "(18)"),
            "money" or "smallmoney" or "date" => type,
            _ => null
        };
    }

    /// <summary>The value as a variable of its type holds it.</summary>
    private static object Fit(object value, Parameter variable)
    {
        if (variable?.Declared is not { } declared) return FitBytes(value, variable?.MaxBytes ?? 0);
        string type = declared.Split('(')[0];
        int[] sizes = declared.Length == type.Length ? [] : declared[(type.Length + 1)..^1].Split(',').Select(size => int.Parse(size, CultureInfo.InvariantCulture)).ToArray();
        switch (type)
        {
            case "date": return value is DateTime date ? date.Date : value;
            case "decimal" or "numeric" or "money" or "smallmoney":
                int scale = type.EndsWith("money", StringComparison.Ordinal) ? 4 : sizes.Length > 1 ? sizes[1] : 0;
                if (value is DBNull) return value;
                try
                {
                    decimal exact = value is double d ? ToDecimal(d) : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    decimal rounded = Math.Round(exact, Math.Min(scale, 28), MidpointRounding.AwayFromZero);
                    // Check after rounding: 999.995 overflows DECIMAL(5,2).
                    if (sizes.Length > 0 && sizes[0] - scale <= 28)
                    {
                        decimal limit = 1;
                        for (int i = 0; i < sizes[0] - scale; i++) limit *= 10;
                        if (Math.Abs(rounded) >= limit) throw new OverflowException();
                    }
                    return rounded;
                }
                catch (OverflowException ex)
                {
                    throw new InvalidInputException($"{variable.Name} exceeds {declared}.", $"{variable.Name} 超出 {declared} 范围。", ex) { Code = "DP2003" };
                }
        }
        if (value is not string text) return value;
        // Chinese characters take two bytes in char and varchar.
        bool unicode = type[0] == 'n';
        text = unicode ? text[..Math.Min(text.Length, sizes[0])] : (string)FitBytes(text, sizes[0]);
        return type is "char" or "nchar" ? Fill(text, sizes[0], !unicode) : text;
    }

    private static object InitialValue(Parameter local, DateTime now) => local.Initializer switch
    {
        null => DefaultValue(local),
        "GETDATE" => now,
        "YEAR" => (long)now.Year,
        "MONTH" => (long)now.Month,
        "DAY" => (long)now.Day,
        _ => throw new NotSupportedException($"Unsupported local initializer: {local.Initializer}")
    };

    private static object? AddOffset(Parameter local, object? value)
    {
        if (value == DBNull.Value || value == null || local.Offset == 0) return value;
        return local.Type switch
        {
            DbType.Int64 => (object)checked(Convert.ToInt64(value, CultureInfo.InvariantCulture) + local.Offset),
            DbType.Decimal => checked((value is double number ? ToDecimal(number) : Convert.ToDecimal(value, CultureInfo.InvariantCulture)) + local.Offset),
            DbType.Double => Convert.ToDouble(value, CultureInfo.InvariantCulture) + local.Offset,
            _ => throw new NotSupportedException("Initializer arithmetic requires a numeric type.")
        };
    }

    // As in SQL Server, a comparison with NULL is not met.
    private static bool IsMet(ConditionalAssignment assignment, Dictionary<string, IDbDataParameter> variables)
    {
        long? left = Evaluate(assignment.Left, variables), right = Evaluate(assignment.Right!, variables);
        if (!left.HasValue || !right.HasValue) return false;
        return assignment.Operator switch
        {
            "=" => left == right, "<>" or "!=" => left != right,
            "<" => left < right, ">" => left > right, "<=" => left <= right, ">=" => left >= right,
            _ => throw new NotSupportedException("Unsupported conditional comparison.")
        };
    }

    // Adds and subtracts integers and variables. NULL if one of the variables is NULL.
    private static long? Evaluate(string expression, Dictionary<string, IDbDataParameter> variables)
    {
        long total = 0;
        int sign = 1;
        foreach (string token in Tokenize(expression))
        {
            if (token == "+") continue;
            if (token == "-") { sign = -sign; continue; }
            object? value = IsVariable(token) ? variables[token].Value : token;
            if (value == null || value == DBNull.Value) return null;
            total = checked(total + checked(sign * Convert.ToInt64(value, CultureInfo.InvariantCulture)));
            sign = 1;
        }
        return total;
    }

    internal static decimal ToDecimal(double number)
        => decimal.TryParse(number.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact) ? exact : (decimal)number;

    internal static string Fill(string text, int length, bool inBytes)
        => text + new string(' ', Math.Max(0, length - (inBytes ? text.Sum(letter => char.IsAscii(letter) ? 1 : 2) : text.Length)));
}
