using System.Data;
using System.Data.Common;
using static DataPie.SQLite.Procedures.ProcedureRuntime;

namespace DataPie.SQLite.Procedures;

/// <summary>A reusable DataPie procedure. Only load definitions and files you trust.</summary>
public sealed class SQLiteProcedure
{
    private readonly Script script;

    private SQLiteProcedure(Script script)
    {
        CheckVariables(script);
        this.script = script;
        Parameters = script.Metadata.Parameters.ConvertAll(p =>
            new Input(p.Name, p.Type, p.HasDefault, p.DefaultValue)).AsReadOnly();
    }

    public sealed record Input(string Name, DbType Type, bool HasDefault, string? DefaultValue);

    public IReadOnlyList<Input> Parameters { get; }

    /// <summary>Parse a definition with an optional parameter list followed by AS and the body.</summary>
    public static SQLiteProcedure Parse(string definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition);
        return new(ParseText(definition, ""));
    }

    /// <summary>Load a snapshot from the DataPie procedure directory next to a database file.</summary>
    public static SQLiteProcedure Load(string databasePath, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var loaded = LoadFile(Path.GetFullPath(databasePath), name);
        CheckProcedureStatements(loaded.Sql);
        return new(loaded);
    }

    /// <summary>Run on an open SQLite connection. Consume each result inside the callback.
    /// The caller owns any supplied transaction, including rollback on failure.</summary>
    public int Execute(DbConnection connection, IReadOnlyDictionary<string, object?>? parameters = null,
        Action<DbDataReader>? read = null, DbTransaction? transaction = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellation.ThrowIfCancellationRequested();
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("Open the SQLite connection before running a procedure.");
        if (transaction != null && transaction.Connection != connection)
            throw new ArgumentException("The transaction must belong to this connection.", nameof(transaction));

        using var factory = connection.CreateCommand();
        var supplied = parameters?.Select(pair =>
        {
            var parameter = factory.CreateParameter();
            parameter.ParameterName = pair.Key;
            parameter.Value = pair.Value ?? DBNull.Value;
            return (IDataParameter)parameter;
        }).ToArray() ?? [];
        var bound = Bind(script, supplied, factory.CreateParameter);
        using var owned = transaction == null ? connection.BeginTransaction() : null;
        int rows = Run(connection, transaction ?? owned!, script, bound, cancellation, read);
        cancellation.ThrowIfCancellationRequested();
        owned?.Commit();
        return rows;
    }
}
