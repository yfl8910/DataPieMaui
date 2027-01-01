using DataPie.SQLite.Procedures;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using DBUtil;
using static DataPie.SQLite.Procedures.ProcedureRuntime;

namespace DataPieCore;

/// <summary>
/// SQLite procedures, converted from SQL Server or written by the user. They are saved in the database, see <see cref="ProcedureStorage"/>.
/// Those of DataPie 3.1 are files beside the database. They can be used there, and the first change saves them in the database.
/// </summary>
internal static partial class SQLiteProcedureScripts
{
    internal static Script Parse(string text) => ParseText(text, MigrationMessages.Chinese);

    internal static SQLiteProcedure Load(DbConnection db, string name) => ProcedureStorage.Exists(db)
        ? SQLiteProcedures.Load(db, name) : SQLiteProcedure.Load(FilePath(db, null), name);

    internal static List<Proc> List(DbConnection db) => Describe(ReadAll(db));

    /// <summary>The same list, and how many of its procedures are files of DataPie 3.1.</summary>
    internal static int InFiles(DbConnection db, out List<Proc> procedures)
    {
        bool saved = ProcedureStorage.Exists(db);
        var found = saved ? ProcedureStorage.Read(db) : ReadFiles(db).Found;
        procedures = Describe(found);
        return saved ? 0 : found.Count;
    }

    private static List<Proc> Describe(List<ProcedureStorage.Stored> procedures) => procedures.Select(stored =>
    {
        Metadata? metadata = null;
        try { metadata = Parse(stored.Definition).Metadata; }
        catch (InvalidInputException) { /* The list shows it all the same. Its definition says more. */ }
        return new Proc { Name = stored.Name, HasParameters = metadata?.Parameters.Any(p => !p.IsOutput) == true, ScriptWarning = stored.Note ?? string.Join(" | ", metadata?.Warnings ?? []) };
    }).ToList();

    internal static List<ProcedureStorage.Stored> ReadAll(DbConnection db) => ProcedureStorage.Exists(db) ? ProcedureStorage.Read(db) : ReadFiles(db).Found;

    /// <summary>The procedures of DataPie 3.1 that are not saved in the database, and the number of those that cannot be used.</summary>
    internal static (List<ProcedureStorage.Stored> Found, int Skipped) ReadFiles(DbConnection db)
        => ProcedureStorage.Exists(db) ? ([], 0) : ProcedureFiles.Read(FilePath(db, null));

    /// <summary>Saves the procedures of DataPie 3.1 in the database.</summary>
    internal static (int Saved, int Skipped) ImportFiles(DbConnection db) => ProcedureStorage.Import(db, FilePath(db, null));

    internal static ObjectDefinition ReadDefinition(DbConnection db, string name)
    {
        var stored = Find(db, name);
        return new(stored.Definition, stored.Note ?? "")
        {
            ChineseNotice = stored.Note == null ? "" : "转换说明：" + MigrationMessages.ChineseList(stored.Note) + "。", CanEdit = true, EditRestriction = "",
            Earlier = SQLiteProcedures.History(db, name).Where(version => version.Definition != stored.Definition).ToList()
        };
    }

    internal static void Create(DbConnection db, string name, string text) => Change(db, transaction => SQLiteProcedures.Create(db, name, text, transaction));

    internal static ObjectDefinition SaveDefinition(DbConnection db, string name, ObjectDefinition original, string draft)
    {
        Parse(draft);
        Change(db, transaction => SQLiteProcedures.Alter(db, name, draft, original.Sql, transaction));
        return ReadDefinition(db, name);
    }

    internal static void Delete(DbConnection db, string name, string expected) => Change(db, transaction => SQLiteProcedures.Drop(db, name, expected, transaction));

    private static ProcedureStorage.Stored Find(DbConnection db, string name) => ProcedureStorage.Exists(db) ? ProcedureStorage.Find(db, name)
        : ReadFiles(db).Found.Find(stored => stored.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new ProcedureNotFoundException(name);

    // The other procedures of DataPie 3.1 would disappear if only one were saved.
    private static void Change(DbConnection db, Action<DbTransaction> change)
    {
        using var transaction = db.BeginTransaction(IsolationLevel.Serializable);
        ProcedureStorage.Import(db, FilePath(db, transaction), transaction);
        change(transaction);
        transaction.Commit();
    }

    private static string FilePath(DbConnection db, DbTransaction? transaction)
        => db.Rows("PRAGMA database_list", row => (Name: row.GetString(1), File: row.IsDBNull(2) ? "" : row.GetString(2)), transaction).Find(found => found.Name == "main").File ?? "";
}
