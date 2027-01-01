using System.Data.Common;
using System.Data.SQLite;
using System.Diagnostics;
using System.Globalization;
using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;

/// <summary>Values and cancellation. Every check must give the same result with each provider.</summary>
internal static class ValueChecks
{
    private static readonly Guid Id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

    public static void Values(DbConnection db)
    {
        Run(db, """
            CREATE TABLE stored (id INTEGER PRIMARY KEY, d DATE, t DATETIME, g UNIQUEIDENTIFIER, b BIT, m DECIMAL(18,2));
            INSERT INTO stored VALUES (1, '2026-01-02', '2026-01-02 03:04:05', X'33221100554477668899AABBCCDDEEFF', 1, 10.25),
                (2, 20260102, 1.5, 'plain text', 7, 'n/a'), (3, NULL, NULL, NULL, NULL, 10);
            """);

        // A text must not be compared as a text with a number.
        foreach (object five in new object[] { "5", 5, 5L, 5m, 5.0, (byte)5 })
        {
            Same("0|integer", Read(db, "@a INT AS SELECT @a > 100, typeof(@a);", five));
            Same("0|real", Read(db, "@a DECIMAL(10,2) AS SELECT @a > 100, typeof(@a);", five));
            Same("0|real", Read(db, "@a FLOAT AS SELECT @a > 100, typeof(@a);", five));
        }
        foreach (object yes in new object[] { true, 1, "1", "true" }) Same("1|integer", Read(db, "@a BIT AS SELECT @a, typeof(@a);", yes));
        Same("5|text", Read(db, "@a VARCHAR(10) AS SELECT @a, typeof(@a);", 5));
        Same("|null", Read(db, "@a INT AS SELECT @a, typeof(@a);", null));

        foreach (object day in new object[] { "2026-01-02 03:04:05", "2026-01-02T03:04:05", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local) })
            Same("2026-01-02 03:04:05|1", Read(db, "@a DATETIME AS SELECT CAST(@a AS TEXT), (SELECT COUNT(*) FROM stored WHERE t = @a);", day));
        foreach (object day in new object[] { "2026-01-02", new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2) })
            Same("2026-01-02|1", Read(db, "@a DATE AS SELECT CAST(@a AS TEXT), (SELECT COUNT(*) FROM stored WHERE d = @a);", day));
        foreach (object id in new object[] { Id, Id.ToString(), Id.ToByteArray() })
            Same("blob|1", Read(db, "@a UNIQUEIDENTIFIER AS SELECT typeof(@a), (SELECT COUNT(*) FROM stored WHERE g = @a);", id));

        foreach (var (type, value) in new (string, object)[] { ("INT", "abc"), ("INT", 2.5), ("INT", 2.5m), ("INT", ""), ("INT", ulong.MaxValue), ("INT", DateTime.Now), ("DECIMAL", "1,5"), ("DECIMAL", double.NaN),
            ("BIT", "maybe"), ("DATETIME", "01/02/2026"), ("DATETIME", 5), ("UNIQUEIDENTIFIER", "x"), ("UNIQUEIDENTIFIER", new byte[3]), ("VARBINARY", "x"), ("VARCHAR(9)", new byte[1]) })
        {
            var error = Throws<InvalidInputException>(() => Read(db, $"@a {type} AS SELECT @a;", value));
            if (!error.Message.Contains("@a") || !error.ChineseMessage.Contains("@a")) throw new Exception("The error does not name the parameter");
        }
        Throws<ArgumentException>(() => SQLiteProcedure.Parse("AS SELECT 1;").Execute(db, new Dictionary<string, object?> { ["b"] = 1 }));

        // A variable keeps what is stored, whatever the type of the column.
        const string copy = "SET (@d, @t, @g, @m) = SELECT d, t, g, m FROM stored WHERE id = @a;";
        const string declare = "@a INT AS DECLARE @d VARCHAR(40); DECLARE @t VARCHAR(40); DECLARE @g UNIQUEIDENTIFIER; DECLARE @m VARCHAR(40); ";
        Same("2026-01-02|2026-01-02 03:04:05|10.25", Read(db, declare + copy.Replace("@g, ", "").Replace("g, ", "") + " SELECT @d, @t, @m;", 1));
        Same("20260102|1.5|n/a", Read(db, declare + copy.Replace("@g, ", "").Replace("g, ", "") + " SELECT @d, @t, @m;", 2));
        Same("||10", Read(db, declare + copy.Replace("@g, ", "").Replace("g, ", "") + " SELECT @d, @t, @m;", 3));
        Same("1", Read(db, "AS DECLARE @g UNIQUEIDENTIFIER; SET (@g) = SELECT g FROM stored WHERE id = 1; SELECT COUNT(*) FROM stored WHERE g = @g;"));
        Same("1", Read(db, "AS DECLARE @d DATE; SET (@d) = SELECT d FROM stored WHERE id = 1; SELECT COUNT(*) FROM stored WHERE d = @d;"));
    }

    /// <summary>SET stores a value in the declared type, like an argument.</summary>
    public static void Variables(DbConnection db)
    {
        string Set(string type, string value) => Read(db, $"AS DECLARE @v {type}; SET @v = {value}; SELECT @v, typeof(@v);");
        foreach (var (type, value, expected) in new[]
        {
            ("INT", "'5'", "5|integer"), ("INT", "2.7", "2|integer"), ("INT", "-2.7", "-2|integer"), ("INT", "NULL", "|null"), ("BIGINT", "9007199254740993", "9007199254740993|integer"),
            ("REAL", "5", "5|real"), ("REAL", "'2.5'", "2.5|real"), ("DECIMAL(10,2)", "'2.555'", "2.56|real"), ("DECIMAL(20)", "9007199254740993", "9007199254740993|integer"),
            ("BIT", "7", "1|integer"), ("BIT", "'false'", "0|integer"), ("VARCHAR(10)", "5", "5|text"), ("VARCHAR(2)", "123", "12|text"), ("BLOB", "X'01'", "System.Byte[]|blob"),
            ("DATE", "date('2026-01-02')", "2026-01-02|text"), ("DATE", "datetime('2026-01-02 03:04:05')", "2026-01-02|text"), ("DATETIME", "'2026-01-02 03:04:05.500'", "2026-01-02 03:04:05.500|text"),
        }) Same(expected, Set(type, value));
        // Whole numbers divide with decimals in a variable that can hold them.
        Same("2.5", Read(db, "AS DECLARE @v REAL; SET @v = 5; SELECT @v / 2;"));
        foreach (var (type, value) in new[] { ("INT", "'abc'"), ("INT", "''"), ("INT", "1e300"), ("DECIMAL", "'n/a'"), ("BIT", "'maybe'"), ("DATE", "'2026/1/2'"), ("DATETIME", "5"), ("VARCHAR(9)", "X'01'"), ("BLOB", "'x'"), ("UNIQUEIDENTIFIER", "'x'") })
        {
            var error = Throws<InvalidInputException>(() => Set(type, value));
            if (!error.Message.Contains("@v") || !error.ChineseMessage.Contains("变量 @v")) throw new Exception("The error does not name the variable");
        }
        // Every DATE has one form, that of the DATE columns. DataPie writes them with a time when it converts a database.
        const string days = "@a DATE, @b DATE = '2026-01-02' AS DECLARE @c DATE = '2026-01-02'; DECLARE @d DATE; DECLARE @now DATE = GETDATE(); SET @d = '2026-01-02'; SELECT @a, @a = @b AND @b = @c AND @c = @d, length(@now);";
        Same("2026-01-02|1|10", Read(db, days, new DateTime(2026, 1, 2, 3, 4, 5)));
        foreach (int converted in new[] { 0x44506932, 0x44506965 })
        {
            Run(db, $"PRAGMA application_id = {converted}");
            Same("2026-01-02 00:00:00|1|19", Read(db, days, "2026-01-02"));
        }
        Run(db, "PRAGMA application_id = 0");
        Same("|null", Read(db, "@a DATE AS SELECT @a, typeof(@a);", null));
    }

    /// <summary>A failure undoes the procedure, but not what the caller did before.</summary>
    public static void Transactions(DbConnection db)
    {
        Run(db, "CREATE TABLE kept (id INTEGER PRIMARY KEY)");
        var failing = SQLiteProcedure.Parse("AS INSERT INTO kept VALUES (2); INSERT INTO kept VALUES (1);");
        using (var tx = db.BeginTransaction())
        {
            SQLiteProcedure.Parse("AS INSERT INTO kept VALUES (1);").Execute(db, transaction: tx);
            Throws<DbException>(() => failing.Execute(db, transaction: tx));
            Throws<InvalidOperationException>(() => SQLiteProcedure.Parse("AS INSERT INTO kept VALUES (3); SELECT 1;").Execute(db, read: _ => throw new InvalidOperationException(), transaction: tx));
            Throws<DbException>(() => SQLiteProcedures.Create(db, "Failing", "AS SELECT missing FROM kept;", tx));
            SQLiteProcedure.Parse("AS INSERT INTO kept VALUES (4);").Execute(db, transaction: tx);
            tx.Commit();
        }
        Same("1,4", Scalar(db, "SELECT group_concat(id) FROM kept"));
        Same("0", Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name GLOB '_datapie*'"));
        // The database itself ends the whole transaction here. The first error must be reported.
        using (var tx = db.BeginTransaction())
            if (!Throws<DbException>(() => SQLiteProcedure.Parse("AS INSERT OR ROLLBACK INTO kept VALUES (1);").Execute(db, transaction: tx)).Message.Contains("kept.id")) throw new Exception("Another error hid the first");
        // A query that fails leaves no transaction open.
        Throws<InvalidOperationException>(() => SQLiteProcedure.Parse("AS SELECT 1;").Execute(db, read: _ => throw new InvalidOperationException()));
        using (db.BeginTransaction()) { }
    }

    /// <summary>RAISE undoes everything and gives its message. Other errors name the line of the definition.</summary>
    public static void Failures(DbConnection db)
    {
        Run(db, "CREATE TABLE stock (id INTEGER PRIMARY KEY, amount INTEGER)");
        var take = SQLiteProcedure.Parse("@a INT AS INSERT INTO stock VALUES (@a, 1); IF @a > 5; RAISE 'Too many: ' || @a; END IF; INSERT INTO stock VALUES (@a + 100, 1);");
        var raised = Throws<ProcedureRaisedException>(() => take.Execute(db, new Dictionary<string, object?> { ["a"] = 6 }));
        Same("Too many: 6|Too many: 6", raised.Message + "|" + raised.ChineseMessage);
        Same(2, take.Execute(db, new Dictionary<string, object?> { ["a"] = 1 }));
        Same("1,101", Scalar(db, "SELECT group_concat(id) FROM stock"));
        if (!Throws<ProcedureRaisedException>(() => SQLiteProcedure.Parse("AS RAISE NULL;").Execute(db)).ChineseMessage.Contains("RAISE")) throw new Exception("RAISE NULL has no message");
        Throws<InvalidInputException>(() => SQLiteProcedure.Parse("AS RAISE;"));
        Throws<InvalidInputException>(() => SQLiteProcedure.Parse("AS RAISE 'a', 'b';").Execute(db));
        Throws<InvalidInputException>(() => SQLiteProcedure.Parse("AS RAISE @missing;"));

        // The same text stands in a comment before, which must not be taken for the statement.
        const string insert = "INSERT INTO stock VALUES (1, 1)";
        foreach (string script in new[] { $"@x INT = 0\nAS\n-- {insert}\n/*{insert}*/;\nSELECT 1;\n\n  {insert};", $"AS\nDECLARE @n INT;\nSET @n = 1;\nIF @n = 1;\n  -- note\n  SELECT 1;\n{insert};\nEND IF;", $"AS SELECT '\n\n\n\n\n';\n{insert}" })
        {
            var error = Throws<ProcedureStatementException>(() => SQLiteProcedure.Parse(script).Execute(db));
            Same("7|" + insert, error.Line + "|" + error.Statement);
            if (!error.Message.StartsWith("Line 7 (") || !error.ChineseMessage.StartsWith("第 7 行（") || error.InnerException!.GetType().Namespace != db.GetType().Namespace || !error.Message.Contains("stock.id")) throw new Exception("Message: " + error.Message);
        }
        Same("第 3 行（SET @n = 'abc'）：", Throws<InvalidInputException>(() => SQLiteProcedure.Parse("AS\nDECLARE @n INT;\nSET @n = 'abc';").Execute(db)).ChineseMessage[..22]);
        // An error of the caller stays as it is.
        Throws<InvalidOperationException>(() => SQLiteProcedure.Parse("AS SELECT 1;").Execute(db, read: _ => throw new InvalidOperationException()));
        // Statements without variables run one by one, and count together.
        Same(3, SQLiteProcedure.Parse("AS INSERT INTO stock VALUES (7, 1); SELECT 1; UPDATE stock SET amount = 2 WHERE id IN (1, 7); SELECT 2;").Execute(db));
    }

    /// <summary>A procedure that only reads does not wait for another connection that writes.</summary>
    public static void Locks(DbConnection db)
    {
        string file = Path.Combine(Path.GetTempPath(), $"datapie-{Guid.NewGuid():N}.db");
        DbConnection Open()
        {
            DbConnection opened = db is SqliteConnection ? new SqliteConnection($"Data Source={file};Pooling=False;Default Timeout=1") : new SQLiteConnection($"Data Source={file};Default Timeout=1");
            opened.Open();
            return opened;
        }
        try
        {
            using var writer = Open();
            using var other = Open();
            Run(writer, "CREATE TABLE t (id INTEGER); INSERT INTO t VALUES (1); BEGIN IMMEDIATE");
            foreach (string query in new[] { "SELECT COUNT(*) FROM t;", "WITH c AS (SELECT id FROM t) SELECT COUNT(*) FROM c;", "DECLARE @n INT; SET (@n) = SELECT COUNT(*) FROM t; IF @n > 0; SELECT @n; END IF;" })
            {
                Same("1", Read(other, "AS " + query));
                Same(-1, SQLiteProcedure.Parse("AS " + query).Execute(other));
            }
            Throws<DbException>(() => SQLiteProcedure.Parse("AS WITH c AS (SELECT 2 AS id) INSERT INTO t SELECT id FROM c;").Execute(other));
            Run(writer, "COMMIT");
            SQLiteProcedures.Create(writer, "Concurrent", "AS SELECT 1;");
            var stale = SQLiteProcedures.Load(other, "Concurrent").Definition;
            SQLiteProcedures.Alter(writer, "Concurrent", "AS SELECT 2;", stale);
            Same("DP3003", Throws<InvalidInputException>(() => SQLiteProcedures.RenameIfUnchanged(other, "Concurrent", "Wrong", stale)).Code);
            Same("DP3003", Throws<InvalidInputException>(() => SQLiteProcedures.Alter(other, "Concurrent", "AS SELECT 3;", stale)).Code);
            Same(2, SQLiteProcedures.ExecuteScalar<int>(other, "Concurrent"));
            Same(1, SQLiteProcedure.Parse("AS DECLARE @n INT; SET @n = 1; WITH c AS (SELECT 2 AS id) INSERT INTO t SELECT id FROM c;").Execute(other));
        }
        finally { File.Delete(file); }
    }

    public static void Cancellation(DbConnection db)
    {
        Action interrupt = db switch
        {
            SqliteConnection connection => () => SQLitePCL.raw.sqlite3_interrupt(connection.Handle),
            SQLiteConnection connection => connection.Cancel,
            _ => throw new NotSupportedException()
        };
        Run(db, "CREATE TABLE changed (id INTEGER)");
        const string numbers = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000000000) ";
        // The first is stopped while it reads, the second while it writes, the third while a condition is checked.
        foreach (string statement in new[] { numbers + "SELECT COUNT(*) FROM n;", numbers + "INSERT INTO changed SELECT i FROM n;", $"IF ({numbers} SELECT COUNT(*) FROM n) > 0; SELECT 1; END IF;" })
        {
            var procedure = SQLiteProcedure.Parse("AS INSERT INTO changed VALUES (0); " + statement);
            using var stop = new CancellationTokenSource(200);
            var time = Stopwatch.StartNew();
            Throws<OperationCanceledException>(() => procedure.Execute(db, cancellation: stop.Token, interrupt: interrupt));
            if (time.Elapsed > TimeSpan.FromSeconds(5)) throw new Exception($"Stopping took {time.Elapsed}");
            // The connection still works, and nothing was kept.
            Same("0", Read(db, "AS SELECT COUNT(*) FROM changed;"));
        }
        using var unused = new CancellationTokenSource();
        Same(1, SQLiteProcedure.Parse("AS INSERT INTO changed VALUES (1);").Execute(db, cancellation: unused.Token, interrupt: () => throw new Exception("Not canceled")));
    }

    private static string Read(DbConnection db, string definition, object? value) => Read(db, SQLiteProcedure.Parse(definition), new Dictionary<string, object?> { ["a"] = value });
    private static string Read(DbConnection db, string definition) => Read(db, SQLiteProcedure.Parse(definition), (Dictionary<string, object?>?)null);
    internal static string Read(DbConnection db, SQLiteProcedure procedure, string value) => Read(db, procedure, new Dictionary<string, object?> { ["a"] = value });

    internal static string Read(DbConnection db, SQLiteProcedure procedure, Dictionary<string, object?>? parameters = null)
    {
        string row = "";
        procedure.Execute(db, parameters, reader =>
        {
            while (reader.Read()) row = string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)));
        });
        return row;
    }

    internal static void Run(DbConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    internal static string Scalar(DbConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
    }

    internal static void Same<T>(T expected, T actual)
    {
        if (!Equals(expected, actual)) throw new Exception($"Expected {expected}, but got {actual}");
    }

    internal static T Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T ex) { return ex; }
        throw new Exception($"Expected {typeof(T).Name}");
    }
}
