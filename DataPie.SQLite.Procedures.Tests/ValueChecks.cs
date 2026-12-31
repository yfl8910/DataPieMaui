using System.Data.Common;
using System.Data.SQLite;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;

/// <summary>Values, cancellation and files. Every check must give the same result with each provider.</summary>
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
            Same("2026-01-02 00:00:00", Read(db, "@a DATE AS SELECT CAST(@a AS TEXT);", day));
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

    public static void Files()
    {
        string folder = Directory.CreateTempSubdirectory("datapie-procedures-").FullName;
        try
        {
            string database = Path.Combine(folder, "数据.db");
            if (SQLiteProcedure.List(database).Count != 0) throw new Exception("A database without procedures");
            Throws<FileNotFoundException>(() => SQLiteProcedure.Load(database, "查询"));

            string scripts = Directory.CreateDirectory(Path.Combine(folder, "StoredProcedures", "数据.db")).FullName;
            void Write(string name, string file, string rest, string sql)
                => File.WriteAllText(Path.Combine(scripts, name + ".txt"), $"-- DataPie SQLite procedure: {{\"DatabaseFile\":\"{file}\",\"Source\":\"\"{rest}}}\n{sql}");
            Write("查询", "数据.db", ",\"Parameters\":[{\"Name\":\"@a\",\"Type\":12,\"HasDefault\":true,\"DefaultValue\":\"3\"}]", "SELECT @a + 1;");
            Write("失败", "数据.db", ",\"Error\":\"Not converted\"", "SELECT 1;");
            Write("其他", "other.db", "", "SELECT 1;");
            Write("未列出", "数据.db", "", "SELECT 1;");
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("数据.DB")))[..12];
            File.WriteAllText(Path.Combine(scripts, $".datapie-{hash}.json"), """["查询","失败","其他"]""");

            if (!SQLiteProcedure.List(database).SequenceEqual(["查询"])) throw new Exception("Listed procedures");
            var loaded = SQLiteProcedure.Load(database, "查询");
            if (loaded.Parameters.Single() is not { Name: "@a", HasDefault: true, DefaultValue: "3" }) throw new Exception("Loaded parameters");
            using var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            Same("4", Read(db, loaded));
            Same("8", Read(db, loaded, "7"));
            Throws<NotSupportedException>(() => SQLiteProcedure.Load(database, "失败"));
            Throws<InvalidOperationException>(() => SQLiteProcedure.Load(database, "其他"));
            Throws<FileNotFoundException>(() => SQLiteProcedure.Load(database, "未列出"));
            Throws<ArgumentException>(() => SQLiteProcedure.Load(database, "..\\查询"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static string Read(DbConnection db, string definition, object? value) => Read(db, SQLiteProcedure.Parse(definition), new Dictionary<string, object?> { ["a"] = value });
    private static string Read(DbConnection db, string definition) => Read(db, SQLiteProcedure.Parse(definition), (Dictionary<string, object?>?)null);
    private static string Read(DbConnection db, SQLiteProcedure procedure, string value) => Read(db, procedure, new Dictionary<string, object?> { ["a"] = value });

    private static string Read(DbConnection db, SQLiteProcedure procedure, Dictionary<string, object?>? parameters = null)
    {
        string row = "";
        procedure.Execute(db, parameters, reader =>
        {
            while (reader.Read()) row = string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)));
        });
        return row;
    }

    private static void Run(DbConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Same<T>(T expected, T actual)
    {
        if (!Equals(expected, actual)) throw new Exception($"Expected {expected}, but got {actual}");
    }

    private static T Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T ex) { return ex; }
        throw new Exception($"Expected {typeof(T).Name}");
    }
}
