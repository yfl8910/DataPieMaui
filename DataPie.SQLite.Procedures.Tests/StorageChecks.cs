using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using DataPie.SQLite.Procedures;
using static ValueChecks;

/// <summary>Procedures that are saved in the database, and those in the files of DataPie 3.1.</summary>
internal static class StorageChecks
{
    private const string Tables = "SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE name LIKE '%datapie%' AND type = 'table' ORDER BY name)";

    public static void Changes(DbConnection db)
    {
        Run(db, "CREATE TABLE Orders(Id INTEGER, Customer INTEGER)");
        // Reading creates nothing.
        Same(0, SQLiteProcedures.List(db).Count);
        Throws<ProcedureNotFoundException>(() => SQLiteProcedures.Load(db, "Find"));
        Throws<ProcedureNotFoundException>(() => SQLiteProcedures.Alter(db, "Find", "AS SELECT 1;"));
        Same("", Scalar(db, Tables));

        const string first = "  -- one\n@customer INT = 5 AS SELECT COUNT(*) FROM Orders WHERE Customer = @customer;\r\n";
        SQLiteProcedures.Create(db, "Find / 查询", first);
        Same("_datapie_procedure_history,_datapie_procedures", Scalar(db, Tables));
        var listed = SQLiteProcedures.List(db).Single();
        if (listed is not { Name: "Find / 查询", Note: null, Source: null } || Math.Abs((DateTime.UtcNow - listed.ModifiedAt).TotalMinutes) > 1) throw new Exception("Listed: " + listed);
        var loaded = SQLiteProcedures.Load(db, "FIND / 查询");
        Same(first, loaded.Definition);
        Same("0", Read(db, loaded));

        Throws<InvalidInputException>(() => SQLiteProcedures.Create(db, "find / 查询", "AS SELECT 1;"));
        foreach (string name in new[] { "", " ", "a\nb", new string('x', 129) }) Throws<InvalidInputException>(() => SQLiteProcedures.Create(db, name, "AS SELECT 1;"));
        foreach (string text in new[] { "SELECT 1;", "AS SELECT @x;", "AS DROP TABLE Orders;" }) Throws<InvalidInputException>(() => SQLiteProcedures.Create(db, "Bad", text));
        Throws<DbException>(() => SQLiteProcedures.Create(db, "Bad", "AS IF 1; SELECT Missing FROM Orders; END IF;"));
        Throws<DbException>(() => SQLiteProcedures.Alter(db, "Find / 查询", "AS SELECT * FROM Missing;"));
        Same(first, SQLiteProcedures.Load(db, "Find / 查询").Definition);
        Same(1, SQLiteProcedures.List(db).Count);

        // Somebody else saved another definition meanwhile.
        const string second = "AS SELECT 2;";
        SQLiteProcedures.Alter(db, "Find / 查询", second, first);
        Throws<InvalidInputException>(() => SQLiteProcedures.Alter(db, "Find / 查询", "AS SELECT 3;", first));
        Throws<InvalidInputException>(() => SQLiteProcedures.Drop(db, "Find / 查询", first));
        Same(second, SQLiteProcedures.Load(db, "Find / 查询").Definition);

        // The caller decides about its transaction.
        using (var transaction = db.BeginTransaction())
        {
            SQLiteProcedures.Create(db, "Other", "AS SELECT 1;", transaction);
            SQLiteProcedures.Drop(db, "Find / 查询", transaction: transaction);
            Same("Other", SQLiteProcedures.List(db, transaction).Single().Name);
            Same("AS SELECT 1;", SQLiteProcedures.Load(db, "Other", transaction).Definition);
            transaction.Rollback();
        }
        Same("Find / 查询", SQLiteProcedures.List(db).Single().Name);

        for (int i = 0; i < 15; i++) SQLiteProcedures.Alter(db, "Find / 查询", $"AS SELECT {i};");
        SQLiteProcedures.Alter(db, "Find / 查询", "AS SELECT 14;");
        SQLiteProcedures.Drop(db, "Find / 查询");
        Same("10|AS SELECT 14;", Scalar(db, "SELECT COUNT(*) || '|' || (SELECT definition FROM _datapie_procedure_history ORDER BY id DESC LIMIT 1) FROM _datapie_procedure_history"));
        Same(0, SQLiteProcedures.List(db).Count);

        // Earlier definitions, also of a deleted procedure.
        var history = SQLiteProcedures.History(db, "FIND / 查询");
        Same("10|AS SELECT 14;|AS SELECT 5;", $"{history.Count}|{history[0].Definition}|{history[^1].Definition}");
        if (Math.Abs((DateTime.UtcNow - history[0].ReplacedAt).TotalMinutes) > 1) throw new Exception("Time: " + history[0].ReplacedAt);
        Same(10, SQLiteProcedures.History(db).Count);
        Same(0, SQLiteProcedures.History(db, "Other").Count);
        using (var transaction = db.BeginTransaction())
        {
            SQLiteProcedures.Restore(db, history[1].Id, transaction: transaction);
            Same(1, SQLiteProcedures.List(db, transaction).Count);
            transaction.Rollback();
        }
        Same(0, SQLiteProcedures.List(db).Count);
        SQLiteProcedures.Restore(db, history[0].Id);
        Same("AS SELECT 14;", SQLiteProcedures.Load(db, "Find / 查询").Definition);
        Throws<InvalidInputException>(() => SQLiteProcedures.Restore(db, history[1].Id, expected: "AS SELECT 99;"));
        Throws<InvalidInputException>(() => SQLiteProcedures.Restore(db, -1));
        // Going back and forth keeps the other definitions.
        for (int i = 0; i < 12; i++) SQLiteProcedures.Restore(db, SQLiteProcedures.History(db, "Find / 查询").First(version => version.Definition == (i % 2 == 0 ? "AS SELECT 13;" : "AS SELECT 14;")).Id);
        Same("AS SELECT 14;", SQLiteProcedures.Load(db, "Find / 查询").Definition);
        Same("10|AS SELECT 5;", $"{SQLiteProcedures.History(db).Count}|{SQLiteProcedures.History(db)[^1].Definition}");
        // A definition whose table is gone is not restored.
        SQLiteProcedures.Alter(db, "Find / 查询", "AS SELECT * FROM Orders;");
        SQLiteProcedures.Alter(db, "Find / 查询", "-- UNSUPPORTED: x\nAS\n-- UNSUPPORTED: x\nSELECT 1;");
        Run(db, "ALTER TABLE Orders RENAME TO Moved");
        Throws<DbException>(() => SQLiteProcedures.Restore(db, SQLiteProcedures.History(db)[0].Id));
        Run(db, "ALTER TABLE Moved RENAME TO Orders");
        // What was not converted is still told after a deletion.
        SQLiteProcedures.Drop(db, "Find / 查询");
        SQLiteProcedures.Restore(db, SQLiteProcedures.History(db)[0].Id);
        Same("Unsupported statements were skipped", SQLiteProcedures.List(db).Single().Note);
        SQLiteProcedures.Drop(db, "Find / 查询");

        Run(db, "INSERT INTO _datapie_procedures VALUES('Newer', 'AS SELECT 1;', NULL, NULL, '2026-01-01', 3)");
        Same("Newer", SQLiteProcedures.List(db).Single().Name);
        Throws<InvalidInputException>(() => SQLiteProcedures.Load(db, "Newer"));
        Throws<InvalidInputException>(() => SQLiteProcedures.Alter(db, "Newer", "AS SELECT 2;"));
        Throws<InvalidInputException>(() => SQLiteProcedures.Drop(db, "Newer"));

        // A table of the user stays as it is.
        Run(db, "DROP TABLE _datapie_procedures; CREATE TABLE _datapie_procedures(name TEXT); INSERT INTO _datapie_procedures VALUES('mine')");
        Same(0, SQLiteProcedures.List(db).Count);
        Throws<InvalidInputException>(() => SQLiteProcedures.Create(db, "New", "AS SELECT 1;"));
        Same("mine", Scalar(db, "SELECT * FROM _datapie_procedures"));
        Run(db, "DROP TABLE _datapie_procedures; DROP TABLE _datapie_procedure_history; DROP TABLE Orders");
    }

    /// <summary>A new name keeps the earlier definitions. A check finds procedures whose tables are gone.</summary>
    public static void Names(DbConnection db)
    {
        ValueChecks.Run(db, "CREATE TABLE named (id INTEGER, extra INTEGER)");
        SQLiteProcedures.Create(db, "First", "AS SELECT 1;");
        SQLiteProcedures.Alter(db, "First", "AS\nSELECT extra\nFROM named;");
        SQLiteProcedures.Create(db, "Other", "AS SELECT id FROM named;");
        foreach (string name in new[] { "Other", "OTHER", "", "a\nb" }) ValueChecks.Throws<InvalidInputException>(() => SQLiteProcedures.Rename(db, "First", name));
        ValueChecks.Throws<KeyNotFoundException>(() => SQLiteProcedures.Rename(db, "Missing", "New"));
        SQLiteProcedures.Rename(db, "first", "FIRST");
        SQLiteProcedures.Rename(db, "First", "新名称");
        ValueChecks.Throws<KeyNotFoundException>(() => SQLiteProcedures.Load(db, "First"));
        ValueChecks.Same("AS\nSELECT extra\nFROM named;|AS SELECT 1;|0", SQLiteProcedures.Load(db, "新名称").Definition + "|" + SQLiteProcedures.History(db, "新名称").Single().Definition + "|" + SQLiteProcedures.History(db, "First").Count);
        using (var tx = db.BeginTransaction())
        {
            SQLiteProcedures.Rename(db, "新名称", "Undone", tx);
            tx.Rollback();
        }
        // The name of a deleted procedure can be used. Its definitions stay.
        SQLiteProcedures.Drop(db, "Other");
        SQLiteProcedures.Rename(db, "新名称", "Other");
        ValueChecks.Same(2, SQLiteProcedures.History(db, "Other").Count);
        SQLiteProcedures.Create(db, "Fine", "AS SELECT id FROM named;");
        ValueChecks.Same(0, SQLiteProcedures.Check(db).Count);
        ValueChecks.Run(db, "ALTER TABLE named DROP COLUMN extra");
        var problem = SQLiteProcedures.Check(db).Single();
        ValueChecks.Same("Other|2", problem.Name + "|" + ((ProcedureStatementException)problem.Error).Line);
        ValueChecks.Run(db, "DROP TABLE _datapie_procedures; DROP TABLE _datapie_procedure_history");
    }

    public static void Files(DbConnection db)
    {
        string folder = Directory.CreateTempSubdirectory("datapie-procedures-").FullName;
        try
        {
            string database = Path.Combine(folder, "数据.db");
            Same(0, SQLiteProcedures.ImportFiles(db, database));
            Same("", Scalar(db, Tables));

            // The folder of each database, and the older one for all, whose index is a list of names.
            foreach (bool shared in new[] { false, true })
            {
                string scripts = Directory.CreateDirectory(shared ? Path.Combine(folder, "StoredProcedures") : Path.Combine(folder, "StoredProcedures", "数据.db")).FullName;
                void Write(string name, string file, string rest, string sql)
                    => File.WriteAllText(Path.Combine(scripts, name + ".txt"), $"-- DataPie SQLite procedure: {{\"DatabaseFile\":\"{file}\",\"Source\":\"dbo.{name}\"{rest}}}\r\n{sql}");
                Write("查询", "数据.db", ",\"Warnings\":[\"one\",\"two\"],\"Parameters\":[{\"Name\":\"@a\",\"Type\":12,\"HasDefault\":true,\"DefaultValue\":\"3\"},{\"Name\":\"@s\",\"Type\":16,\"HasDefault\":true,\"DefaultValue\":\"it's long\",\"Declared\":\"varchar(4)\"}],"
                    + "\"Locals\":[{\"Name\":\"@n\",\"Type\":12,\"HasDefault\":true,\"SourceVariable\":\"@a\",\"Offset\":-1}],\"Assignments\":[{\"Left\":\"@n\",\"Operator\":\"=\",\"Right\":\"2\",\"Target\":\"@n\",\"Expression\":\"20\"}]",
                    "-- a comment; with a semicolon\r\nSELECT @a, @n, @s;");
                Write("失败", "数据.db", ",\"Error\":\"Not converted\"", "SELECT 1;");
                Write("其他", "other.db", "", "SELECT 1;");
                Write("未列出", "数据.db", "", "SELECT 1;");
                File.WriteAllText(Path.Combine(scripts, "损坏.txt"), "SELECT 1;");
                string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("数据.DB")))[..12];
                File.WriteAllText(Path.Combine(scripts, $".datapie-{hash}.json"), shared ? """["查询","失败","其他","损坏","没有"]"""
                    : """{"Version":2,"DatabaseFile":"数据.db","GeneratedUtc":"2026-01-01T00:00:00Z","Procedures":[{"Name":"查询","Success":true},{"Name":"失败"},{"Name":"其他"},{"Name":"损坏"},{"Name":"没有"}]}""");
                var before = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(file => file, File.ReadAllText);

                Same("查询", SQLiteProcedure.List(database).Single());
                Same("3|20|it's", Read(db, SQLiteProcedure.Load(database, "查询")));
                Throws<ProcedureNotFoundException>(() => SQLiteProcedure.Load(database, "失败"));
                using (var transaction = db.BeginTransaction())
                {
                    Same(1, SQLiteProcedures.ImportFiles(db, database, transaction));
                    transaction.Rollback();
                }
                Same("", Scalar(db, Tables));
                Same(1, SQLiteProcedures.ImportFiles(db, database));
                if (SQLiteProcedures.List(db).Single() is not { Name: "查询", Note: "one | two", Source: "dbo.查询" }) throw new Exception("Imported procedures");
                var imported = SQLiteProcedures.Load(db, "查询");
                Same("3|20|it's", Read(db, imported));
                Same("7|6|it's", Read(db, imported, "7"));
                // Later changes of the database win, also when all procedures are gone.
                SQLiteProcedures.Drop(db, "查询");
                Same(0, SQLiteProcedures.ImportFiles(db, database));
                Same(0, SQLiteProcedures.List(db).Count);
                foreach (var (file, text) in before) Same(text, File.ReadAllText(file));
                Run(db, "DROP TABLE _datapie_procedures; DROP TABLE _datapie_procedure_history");
                Directory.Delete(Path.Combine(folder, "StoredProcedures"), recursive: true);
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
