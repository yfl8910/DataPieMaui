using System.Data.Common;

namespace DataPie.SQLite.Procedures;

/// <param name="Note">For a converted procedure, what could not be converted. Otherwise null.</param>
/// <param name="Source">For a converted procedure, its name in SQL Server. Otherwise null.</param>
/// <param name="ModifiedAt">In UTC.</param>
public sealed record SQLiteProcedureInfo(string Name, string? Note, string? Source, DateTime ModifiedAt);

/// <summary>
/// The procedures that are saved in a SQLite database. The connection must be open. Without a transaction, each change is one of its own;
/// the caller commits or rolls back a supplied one. Only a change creates the internal tables.
/// </summary>
public static class SQLiteProcedures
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
        return SQLiteProcedure.Parse(ProcedureStorage.Find(connection, name, transaction).Definition);
    }

    /// <summary>Checks and saves a new procedure. Its tables and columns must exist. Nothing is run.</summary>
    public static void Create(DbConnection connection, string name, string definition, DbTransaction? transaction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition);
        ProcedureStorage.Create(connection, name, definition, transaction);
    }

    /// <summary>Checks and replaces a definition. The earlier one is kept in the table _datapie_procedure_history.</summary>
    /// <param name="expected">The definition that the change is based on, see <see cref="SQLiteProcedure.Definition"/>. If another one is saved by now, the change is refused.</param>
    public static void Alter(DbConnection connection, string name, string definition, string? expected = null, DbTransaction? transaction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition);
        ProcedureStorage.Alter(connection, name, definition, expected, transaction);
    }

    /// <summary>Deletes a procedure. Its definition is kept in the table _datapie_procedure_history.</summary>
    /// <param name="expected">If another definition is saved by now, nothing is deleted.</param>
    public static void Drop(DbConnection connection, string name, string? expected = null, DbTransaction? transaction = null)
        => ProcedureStorage.Drop(connection, name, expected, transaction);

    /// <summary>Saves the procedures that DataPie 3.1 wrote to the folder StoredProcedures beside the database. The files are not changed.
    /// Does nothing if the database already keeps its own procedures.</summary>
    /// <returns>The number of saved procedures.</returns>
    public static int ImportFiles(DbConnection connection, string databasePath, DbTransaction? transaction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        return ProcedureStorage.Import(connection, databasePath, transaction).Saved;
    }
}
