using System.Collections.ObjectModel;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Data;

namespace DataPie.SQLite.Procedures;

/// <summary>One successful execution. Output keys omit @ and ignore case. SQL NULL becomes null.</summary>
public sealed record SQLiteProcedureResult(int RowsAffected, int ReturnCode,
    IReadOnlyDictionary<string, object?> OutputParameters, int ResultSetCount, TimeSpan Elapsed)
{
    /// <summary>True only when RETURN with an explicit integer was reached.</summary>
    public bool HasReturnCode { get; init; }
}

internal sealed class ExecutionOutput
{
    internal int? ReturnCode;
    internal Dictionary<string, object?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed partial class SQLiteProcedure
{
    // Keep metadata only, never the object's values or a database connection.
    private static readonly ConditionalWeakTable<Type, PropertyInfo[]> Properties = new();
    private static IReadOnlyDictionary<string, object?>? Arguments(object? parameters)
    {
        if (parameters is null) return null;
        if (parameters is IReadOnlyDictionary<string, object?> map) return map;
        if (parameters is System.Collections.IDictionary dictionary)
            return dictionary.Keys.Cast<string>().ToDictionary(key => key, key => dictionary[key]);
        var properties = Properties.GetValue(parameters.GetType(), static type =>
            type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.GetMethod?.IsPublic == true && p.GetIndexParameters().Length == 0).ToArray());
        var values = new Dictionary<string, object?>(properties.Length);
        foreach (var property in properties) values.Add(property.Name, property.GetValue(parameters));
        return values;
    }

    /// <summary>Runs all statements up to RETURN. Accepts a dictionary or an object with named properties.</summary>
    public SQLiteProcedureResult ExecuteResult(DbConnection connection, object? parameters = null,
        Action<DbDataReader>? read = null, DbTransaction? transaction = null, CancellationToken cancellation = default, Action? interrupt = null)
    {
        long start = Stopwatch.GetTimestamp();
        var output = new ExecutionOutput();
        int sets = 0;
        int rows = ExecuteCore(connection, Arguments(parameters), reader =>
        {
            sets++;
            read?.Invoke(reader);
        }, transaction, cancellation, interrupt, output);
        return new(rows, output.ReturnCode ?? 0, new ReadOnlyDictionary<string, object?>(output.Values), sets, Stopwatch.GetElapsedTime(start))
            { HasReturnCode = output.ReturnCode.HasValue };
    }

    /// <summary>First column of the first row of the first result set, or default for NULL or no row.
    /// Later statements still run. Conversion errors undo the procedure.</summary>
    public T? ExecuteScalar<T>(DbConnection connection, object? parameters = null, DbTransaction? transaction = null,
        CancellationToken cancellation = default, Action? interrupt = null)
    {
        T? result = default;
        bool seen = false;
        Execute(connection, Arguments(parameters), reader =>
        {
            if (seen) return;
            seen = true;
            if (!reader.Read() || reader.IsDBNull(0)) return;
            var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            try
            {
                object value = type == typeof(object) ? reader.GetValue(0) : ProcedureRuntime.StoredValue(reader, 0);
                DbType? target = type == typeof(Guid) ? DbType.Guid :
                    type == typeof(DateTime) || type == typeof(DateOnly) ? DbType.DateTime :
                    type == typeof(decimal) ? DbType.Decimal :
                    type == typeof(double) || type == typeof(float) ? DbType.Double :
                    Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.UInt32 || type == typeof(long) ? DbType.Int64 : null;
                if (target != null && !(target == DbType.Int64 && value is long) && !(target == DbType.Decimal && value is decimal))
                    value = ProcedureRuntime.ToDeclared(value, new() { Name = "scalar", Type = target.Value });
                if (type == typeof(DateOnly)) value = DateOnly.FromDateTime((DateTime)value);
                result = value is T typed ? typed : (T)Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
                if (result is float f && !float.IsFinite(f)) throw new OverflowException();
            }
            catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
            {
                throw new InvalidInputException($"Cannot convert the scalar result to {type.Name}.",
                    $"无法将首列值转换为 {type.Name}。", e) { Code = "DP2002" };
            }
        }, transaction, cancellation, interrupt);
        return result;
    }
}

public static partial class SQLiteProcedures
{
    /// <summary>Load and execute a saved procedure in the supplied transaction.</summary>
    public static SQLiteProcedureResult Execute(DbConnection connection, string name, object? parameters = null,
        Action<DbDataReader>? read = null, DbTransaction? transaction = null, CancellationToken cancellation = default, Action? interrupt = null)
    {
        cancellation.ThrowIfCancellationRequested();
        return Load(connection, name, transaction).ExecuteResult(connection, parameters, read, transaction, cancellation, interrupt);
    }

    /// <summary>Load a saved procedure and return its first scalar value.</summary>
    public static T? ExecuteScalar<T>(DbConnection connection, string name, object? parameters = null,
        DbTransaction? transaction = null, CancellationToken cancellation = default, Action? interrupt = null)
    {
        cancellation.ThrowIfCancellationRequested();
        return Load(connection, name, transaction).ExecuteScalar<T>(connection, parameters, transaction, cancellation, interrupt);
    }

    /// <summary>Rename only if the definition has not changed since it was loaded.</summary>
    public static void RenameIfUnchanged(DbConnection connection, string name, string newName, string expected, DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ProcedureStorage.Rename(connection, name, newName, transaction, expected);
    }
}
