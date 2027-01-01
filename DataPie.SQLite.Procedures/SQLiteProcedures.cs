using System.Data.Common;

namespace DataPie.SQLite.Procedures;

/// <param name="Name">Saved procedure name.</param>
/// <param name="Note">For a converted procedure, what could not be converted. Otherwise null.</param>
/// <param name="Source">For a converted procedure, its name in SQL Server. Otherwise null.</param>
/// <param name="ModifiedAt">In UTC.</param>
public sealed record SQLiteProcedureInfo(string Name, string? Note, string? Source, DateTime ModifiedAt);

/// <summary>An earlier definition of a procedure.</summary>
/// <param name="Id">History entry identifier.</param>
/// <param name="Name">Procedure name.</param>
/// <param name="Definition">Earlier procedure text.</param>
/// <param name="ReplacedAt">When it was changed or deleted, in UTC.</param>
public sealed record SQLiteProcedureVersion(long Id, string Name, string Definition, DateTime ReplacedAt);

/// <summary>A procedure that would fail.</summary>
/// <param name="Name">Procedure name.</param>
/// <param name="Error">A <see cref="ProcedureStatementException"/> for a missing table or column, or an <see cref="InvalidInputException"/>.</param>
public sealed record SQLiteProcedureProblem(string Name, Exception Error);

/// <summary>
/// The procedures that are saved in a SQLite database. The connection must be open. Without a transaction, each change is one of its own;
/// the caller commits or rolls back a supplied one. Only a change creates the internal tables.
/// </summary>
public static partial class SQLiteProcedures
{
    /// <summary>The saved procedures, sorted by name. Empty if there are none.</summary>
    public static IReadOnlyList<SQLiteProcedureInfo> List(DbConnection connection, DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return ProcedureStorage.Read(connection, transaction).ConvertAll(stored => new SQLiteProcedureInfo(stored.Name, stored.Note, stored.Source, stored.ModifiedAt)).AsReadOnly();
    }

    /// <summary>Loads a procedure. It does not follow later changes; load it again after them.</summary>
    public static SQLiteProcedure Load(DbConnection connection, string name, DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return new SQLiteProcedure(ProcedureStorage.Find(connection, name, transaction).Definition, name);
    }

    /// <summary>Checks and saves a new procedure. Its tables and columns must exist. Nothing is run.</summary>
    public static void Create(DbConnection connection, string name, string definition, DbTransaction? transaction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition);
        ProcedureStorage.Create(connection, name, definition, transaction);
    }

    /// <summary>Checks and replaces a definition. The earlier one is kept, see <see cref="History"/>.</summary>
    /// <param name="connection">Open SQLite connection.</param>
    /// <param name="transaction">Optional caller-owned transaction.</param>
    /// <param name="name">Procedure name.</param>
    /// <param name="definition">Replacement text.</param>
    /// <param name="expected">The definition that the change is based on, see <see cref="SQLiteProcedure.Definition"/>. If another one is saved by now, the change is refused.</param>
    public static void Alter(DbConnection connection, string name, string definition, string? expected = null, DbTransaction? transaction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition);
        ProcedureStorage.Alter(connection, name, definition, expected, transaction);
    }

    /// <summary>Changes the name. The earlier definitions move with it. Refused if another procedure has the new name.</summary>
    public static void Rename(DbConnection connection, string name, string newName, DbTransaction? transaction = null)
        => ProcedureStorage.Rename(connection, name, newName, transaction);

    /// <summary>Checks all saved procedures against the tables and columns that exist now, for example after a change of a table. Nothing is run.</summary>
    /// <returns>Those that would fail. Empty if there are none.</returns>
    public static IReadOnlyList<SQLiteProcedureProblem> Check(DbConnection connection, DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return ProcedureStorage.Check(connection, ProcedureStorage.Read(connection, transaction), text => ProcedureRuntime.ParseText(text), transaction).AsReadOnly();
    }

    /// <summary>Deletes a procedure. Its definition is kept, see <see cref="History"/>.</summary>
    /// <param name="connection">Open SQLite connection.</param>
    /// <param name="transaction">Optional caller-owned transaction.</param>
    /// <param name="name">Procedure name.</param>
    /// <param name="expected">If another definition is saved by now, nothing is deleted.</param>
    public static void Drop(DbConnection connection, string name, string? expected = null, DbTransaction? transaction = null)
        => ProcedureStorage.Drop(connection, name, expected, transaction);

    /// <summary>The last 10 earlier definitions of a procedure, or of all when no name is given, also of deleted ones. The latest is first.</summary>
    public static IReadOnlyList<SQLiteProcedureVersion> History(DbConnection connection, string? name = null, DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return ProcedureStorage.ReadHistory(connection, transaction, name).AsReadOnly();
    }

    /// <summary>Checks and saves an earlier definition again, also of a deleted procedure. The current one is kept in the history.</summary>
    /// <param name="id">The <see cref="SQLiteProcedureVersion.Id"/> from <see cref="History"/>.</param>
    /// <param name="connection">Open SQLite connection.</param>
    /// <param name="transaction">Optional caller-owned transaction.</param>
    /// <param name="expected">If another definition is saved by now, the change is refused. Not used for a deleted procedure.</param>
    public static void Restore(DbConnection connection, long id, string? expected = null, DbTransaction? transaction = null)
        => ProcedureStorage.Restore(connection, id, expected, transaction);

    /// <summary>Saves the procedures that DataPie 3.1 wrote to the folder StoredProcedures beside the database. The files are not changed.
    /// Does nothing if the database already keeps its own procedures.</summary>
    /// <returns>The number of saved procedures.</returns>
    public static int ImportFiles(DbConnection connection, string databasePath, DbTransaction? transaction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        return ProcedureStorage.Import(connection, databasePath, transaction).Saved;
    }
}
