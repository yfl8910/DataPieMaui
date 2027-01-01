using System.Data.Common;
using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;
using System.Data.SQLite;

if (args.Contains("--benchmark")) { Benchmarks.Run(); return; }
if (args is ["--previous-package", var package]) { CompatibilityChecks.Run(package); return; }
Check(new SqliteConnection("Data Source=:memory:"));
Check(new SQLiteConnection("Data Source=:memory:"));

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static void Check(DbConnection db)
{
    using var connection = db;
    connection.Open();
    using var command = db.CreateCommand();
    command.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY)";
    command.ExecuteNonQuery();
    command.CommandText = "SELECT COUNT(*) FROM items";
    long Count() => Convert.ToInt64(command.ExecuteScalar());

    var partial = SQLiteProcedure.Parse("AS SELECT 1; WITH source AS (SELECT 2 AS id) INSERT INTO items SELECT id FROM source;\n-- UNSUPPORTED: THROW");
    bool emitted = false;
    Expect<InvalidInputException>(() => partial.Execute(db, read: _ => emitted = true));
    if (emitted || Count() != 0) throw new Exception("A partial procedure ran before the write guard.");
    SQLiteProcedure.Parse("AS -- UNSUPPORTED: missing query\nSELECT 1;").Execute(db);
    SQLiteProcedure.Parse("AS DELETE FROM items WHERE '-- UNSUPPORTED: literal' = 'x';").Execute(db);

    var procedure = SQLiteProcedure.Parse("""
        @amount DECIMAL, @id INT = 1 AS
        DECLARE @next INT;
        SET @next = @id + 1;
        IF @amount > 1.5;
            INSERT INTO items VALUES (@id);
            SELECT @next;
            SELECT COUNT(*) FROM items;
        ELSE;
            RETURN;
        END IF;
        """);
    var rows = new List<long>();
    procedure.Execute(db, new Dictionary<string, object?> { ["amount"] = 1.25m });
    if (Count() != 0) throw new Exception("Decimal comparison");
    procedure.Execute(db, new Dictionary<string, object?> { ["@amount"] = 2m },
        reader => { while (reader.Read()) rows.Add(reader.GetInt64(0)); });
    if (!rows.SequenceEqual([2L, 1L]) || Count() != 1) throw new Exception("Default parameter or results");
    Expect<ArgumentException>(() => procedure.Execute(db));
    Expect<ArgumentException>(() => SQLiteProcedure.Parse("AS DROP TABLE items;"));
    Expect<ArgumentException>(() => SQLiteProcedure.Parse("AS SELECT @missing;"));
    var failure = SQLiteProcedure.Parse("AS INSERT INTO items VALUES (2); INSERT INTO items VALUES (1);");
    Expect<DbException>(() => failure.Execute(db));
    var insert = SQLiteProcedure.Parse("AS INSERT INTO items VALUES (2); SELECT 2;");
    using (var tx = db.BeginTransaction())
    {
        insert.Execute(db, transaction: tx);
        tx.Rollback();
    }
    using var cancel = new CancellationTokenSource();
    Expect<OperationCanceledException>(() => insert.Execute(db, read: _ => cancel.Cancel(), cancellation: cancel.Token));
    if (Count() != 1) throw new Exception("Rollback");
    ValueChecks.Values(db);
    ValueChecks.Variables(db);
    ValueChecks.Cancellation(db);
    ValueChecks.Transactions(db);
    ValueChecks.Locks(db);
    ValueChecks.Failures(db);
    StorageChecks.Changes(db);
    StorageChecks.Names(db);
    StorageChecks.Files(db);
    ResultChecks.RunAll(db);
    TransferChecks.RunAll(db);
    Console.WriteLine($"{db.GetType().FullName} passed");
}
