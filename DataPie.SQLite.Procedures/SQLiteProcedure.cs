using System.Data;
using System.Data.Common;
using static DataPie.SQLite.Procedures.ProcedureRuntime;

namespace DataPie.SQLite.Procedures;

/// <summary>A reusable DataPie procedure. Only run definitions you trust.</summary>
public sealed partial class SQLiteProcedure
{
    private readonly Script script;

    private readonly string? name;

    private readonly DateTime? executionTime;

    internal SQLiteProcedure(string definition, string? name = null, DateTime? executionTime = null)
    {
        this.name = name;
        this.executionTime = executionTime;
        script = ParseText(definition);
        CheckVariables(script);
        Definition = definition;
        Parameters = script.Metadata.Parameters.ConvertAll(p =>
            new Input(p.Name, p.Type, p.HasDefault, p.DefaultValue) { IsOutput = p.IsOutput }).AsReadOnly();
    }

    /// <summary>Declared parameter with its original @ name and optional literal default.</summary>
    public sealed record Input(string Name, DbType Type, bool HasDefault, string? DefaultValue)
    {
        /// <summary>True for OUTPUT and OUT parameters.</summary>
        public bool IsOutput { get; init; }
    }

    /// <summary>Inputs and outputs in declaration order.</summary>
    public IReadOnlyList<Input> Parameters { get; }

    /// <summary>The complete text: parameters, AS, DECLARE and the statements.</summary>
    public string Definition { get; }

    /// <summary>Parse a definition with an optional parameter list followed by AS and the body.</summary>
    public static SQLiteProcedure Parse(string definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition);
        return new(definition);
    }

    /// <summary>The names of the procedures that DataPie 3.1 wrote to files beside the database, see <see cref="SQLiteProcedures.ImportFiles"/>.</summary>
    public static IReadOnlyList<string> List(string databasePath) => ProcedureFiles.Read(databasePath).Found.ConvertAll(stored => stored.Name).AsReadOnly();

    /// <summary>Loads a procedure from the files of DataPie 3.1. For those in the database, use <see cref="SQLiteProcedures.Load"/>.</summary>
    public static SQLiteProcedure Load(string databasePath, string name) => new(ProcedureFiles.Read(databasePath).Found
        .Find(stored => stored.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Definition ?? throw new ProcedureNotFoundException(name), name);

    /// <summary>Run on an open SQLite connection. Consume each result inside the callback.
    /// When it fails, its own changes are undone. The caller commits or rolls back a supplied transaction.</summary>
    /// <param name="connection">Open SQLite connection.</param>
    /// <param name="transaction">Optional caller-owned transaction.</param>
    /// <param name="read">Consumes a result set before the reader advances.</param>
    /// <param name="cancellation">Requests cancellation and rollback.</param>
    /// <param name="parameters">The values by name. They are converted to the declared types; a value that does not fit is refused.</param>
    /// <param name="interrupt">Stops the SQL that is running on the connection. Without it, a long statement may run to its end after a cancellation.
    /// It is called from another thread, and again until the statement has stopped.</param>
    public int Execute(DbConnection connection, IReadOnlyDictionary<string, object?>? parameters = null,
        Action<DbDataReader>? read = null, DbTransaction? transaction = null, CancellationToken cancellation = default, Action? interrupt = null)
        => ExecuteCore(connection, parameters, read, transaction, cancellation, interrupt, null);

    private int ExecuteCore(DbConnection connection, IReadOnlyDictionary<string, object?>? parameters,
        Action<DbDataReader>? read, DbTransaction? transaction, CancellationToken cancellation, Action? interrupt, ExecutionOutput? output)
    {
        try { return RunCore(connection, parameters, read, transaction, cancellation, interrupt, output); }
        catch (InvalidInputException e) { e.ProcedureName ??= name; throw; }
        catch (ProcedureStatementException e) { e.ProcedureName ??= name; throw; }
        catch (ProcedureRaisedException e) { e.ProcedureName ??= name; throw; }
    }

    private int RunCore(DbConnection connection, IReadOnlyDictionary<string, object?>? parameters,
        Action<DbDataReader>? read, DbTransaction? transaction, CancellationToken cancellation, Action? interrupt, ExecutionOutput? output)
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
            // Binding reports a name that is not known.
            parameter.Value = Find(script.Metadata.Parameters, "@" + pair.Key.TrimStart('@')) is { } declared ? ToDeclared(pair.Value, declared) : DBNull.Value;
            return (IDataParameter)parameter;
        }).ToArray() ?? [];
        var bound = Bind(script, supplied, factory.CreateParameter, executionTime);
        return Undoable(connection, transaction, script.OnlyReads, inside =>
        {
            int rows = Run(connection, inside, script, bound, cancellation, read,
                interrupt == null ? null : (_, token) => new Interrupter(interrupt, token), StoredValue, output);
            cancellation.ThrowIfCancellationRequested();
            return rows;
        });
    }
}
