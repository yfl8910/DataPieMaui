using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;

namespace DBUtil;

/// <summary>Short forms for running one command on a connection.</summary>
internal static class DbCommands
{
    public static void EnsureOpen(this IDbConnection connection)
    {
        if (connection.State != ConnectionState.Open) connection.Open();
    }

    public static DbCommand Command(this IDbConnection connection, string sql, IDbTransaction? transaction = null, params (string Name, object Value)[] parameters)
    {
        var command = (DbCommand)connection.CreateCommand();
        command.CommandText = sql;
        // The provider of encrypted files sets the current transaction itself.
        if (transaction != null) command.Transaction = (DbTransaction)transaction;
        foreach (var (name, value) in parameters) command.AddParameter(name, value);
        return command;
    }

    public static IDbDataParameter AddParameter(this IDbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
        return parameter;
    }

    public static int Execute(this IDbConnection connection, string sql, IDbTransaction? transaction = null, params (string Name, object Value)[] parameters)
    {
        using var command = connection.Command(sql, transaction, parameters);
        return command.ExecuteNonQuery();
    }

    public static object? Scalar(this IDbConnection connection, string sql, IDbTransaction? transaction = null, params (string Name, object Value)[] parameters)
    {
        using var command = connection.Command(sql, transaction, parameters);
        return command.ExecuteScalar();
    }

    /// <summary>Reads all rows of a small result.</summary>
    public static List<T> Rows<T>(this IDbConnection connection, string sql, Func<IDataRecord, T> row, IDbTransaction? transaction = null, params (string Name, object Value)[] parameters)
    {
        using var command = connection.Command(sql, transaction, parameters);
        using var reader = command.ExecuteReader();
        return reader.ReadAll(row);
    }

    /// <summary>Reads the remaining rows of the current result.</summary>
    public static List<T> ReadAll<T>(this IDataReader reader, Func<IDataRecord, T> row)
    {
        var rows = new List<T>();
        while (reader.Read()) rows.Add(row(reader));
        return rows;
    }

    public static string? TextOrNull(this IDataRecord row, int column) => row.IsDBNull(column) ? null : row.GetString(column);
}
