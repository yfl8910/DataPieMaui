using System.Data.Common;
using DataPie.SQLite.Procedures;
using static ValueChecks;
using static DataPie.SQLite.Procedures.SQLiteProcedures;

internal static class TransferChecks
{
    internal static void RunAll(DbConnection db)
    {
        string root = Directory.CreateTempSubdirectory("DataPieTransfer-").FullName;
        try
        {
            string folder = Path.Combine(root, "batch"), one = Path.Combine(root, "one.json");
            Run(db, "DROP TABLE _datapie_procedures; DROP TABLE IF EXISTS _datapie_procedure_history");
            const string special = "A/税:率", original = "AS SELECT 'RETURN 1; OUTPUT';", updated = "@n INT OUTPUT AS SET @n=4; RETURN 7;";
            Create(db, special, original);
            Same("1", Scalar(db, "SELECT format FROM _datapie_procedures"));
            Alter(db, special, updated);
            Same("2", Scalar(db, "SELECT format FROM _datapie_procedures"));
            var old = PreviewRestore(db, History(db).Single().Id);
            Same(updated, old.CurrentDefinition);
            RestoreReviewed(db, old);
            Same("1", Scalar(db, "SELECT format FROM _datapie_procedures"));
            Same("DP3003", Throws<InvalidInputException>(() => RestoreReviewed(db, old)).Code);
            RestoreReviewed(db, PreviewRestore(db, History(db).First(v => v.Definition == updated).Id));
            Create(db, "CON", "AS SELECT 5;");
            ExportAll(db, folder);
            Export(db, special, one);
            Throws<IOException>(() => ExportAll(db, folder));
            Throws<IOException>(() => Export(db, special, one));
            Same(2, Directory.GetFiles(folder, "*.sql").Length);
            Run(db, "DROP TABLE _datapie_procedures; DROP TABLE _datapie_procedure_history");
            var empty = PreviewImport(db, folder);
            Same(0, List(db).Count);
            Same(0, empty.Conflicts.Count());
            Same(2, ImportAll(db, folder));
            Same(updated, Load(db, special).Definition);
            Same(7, Execute(db, special).ReturnCode);
            Same(4L, Execute(db, special).OutputParameters["n"]);
            Same(5, ExecuteScalar<int>(db, "CON"));
            Same(2, PreviewImport(db, folder).Conflicts.Count());
            Same(0, ImportAll(db, folder, ProcedureConflict.Skip));
            Same(1, Import(db, one, ProcedureConflict.Rename));
            Same(updated, Load(db, special + "_2").Definition);
            Drop(db, special);
            var deleted = PreviewRestore(db, History(db, special).First().Id);
            Same(null, deleted.CurrentDefinition);
            Same("DP3002", Throws<InvalidInputException>(() => ImportAll(db, folder)).Code);
            Throws<ProcedureNotFoundException>(() => Load(db, special));
            Create(db, special, original);
            Same("DP3003", Throws<InvalidInputException>(() => RestoreReviewed(db, deleted)).Code);
            var stale = PreviewImport(db, one);
            Alter(db, special, "AS SELECT 11;");
            Same("DP3003", Throws<InvalidInputException>(() => ApplyImport(db, stale, ProcedureConflict.Replace)).Code);
            Same(11, ExecuteScalar<int>(db, special));
            using (var tx = db.BeginTransaction())
            {
                Same(1, Import(db, one, ProcedureConflict.Replace, tx));
                Same(updated, Load(db, special, tx).Definition);
                tx.Rollback();
            }
            Same(11, ExecuteScalar<int>(db, special));
            Same(1, Import(db, one, ProcedureConflict.Replace));
            Same("AS SELECT 11;", History(db, special).First().Definition);
            File.WriteAllText(Path.Combine(folder, "000002.sql"), "AS SELECT * FROM MissingTable;");
            Throws<DbException>(() => PreviewImport(db, folder));
            Same(3, List(db).Count);
        }
        finally { Directory.Delete(root, true); }
    }
}
