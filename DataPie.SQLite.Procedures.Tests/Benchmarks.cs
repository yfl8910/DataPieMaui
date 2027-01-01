using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;
using System.Diagnostics;

internal static class Benchmarks
{
    internal static void Run()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        const string definition = "@a INT AS SELECT @a + 1;";
        using (var tx = db.BeginTransaction())
        {
            for (int i = 0; i < 1000; i++)
            {
                SQLiteProcedures.Create(db, $"p{i}", "AS SELECT 1;", tx);
                SQLiteProcedures.Alter(db, $"p{i}", definition, transaction: tx);
            }
            tx.Commit();
        }
        var proc = SQLiteProcedures.Load(db, "p0");
        foreach (object args in new object[] { new { a = 1 }, new Dictionary<string, object?> { ["a"] = 1 } })
        {
            string mode = args is Dictionary<string, object?> ? "map" : "object";
            Measure("load-" + mode, 10000, () => SQLiteProcedures.ExecuteScalar<int>(db, "p0", args), 2);
            Measure("reuse-" + mode, 10000, () => proc.ExecuteScalar<int>(db, args), 2);
        }
        Measure("list", 1, () => SQLiteProcedures.List(db).Count, 1000);
        Measure("check", 1, () => SQLiteProcedures.Check(db).Count, 0);
        int n = 0;
        Measure("history", 1000, () => SQLiteProcedures.History(db, $"p{n++ % 1000}").Count, 1);
        var stream = SQLiteProcedure.Parse("AS WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1000000) SELECT i FROM n;");
        Measure("stream", 1, () =>
        {
            int rows = 0;
            stream.Execute(db, read: reader => { while (reader.Read()) rows++; });
            return rows;
        }, 1000000);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"Peak working set (bytes): {process.PeakWorkingSet64}");
    }

    private static void Measure(string name, int count, Func<int> operation, int expected)
    {
        var time = new List<double>();
        var memory = new List<long>();
        for (int round = 0; round < 6; round++)
        {
            long start = Stopwatch.GetTimestamp(), before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++)
                if (operation() != expected) throw new Exception(name);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (round == 0) continue;
            time.Add(ms);
            memory.Add(bytes);
        }
        Console.WriteLine($"{name} {time.Order().ElementAt(2):F2} ms {memory.Order().ElementAt(2)} bytes");
    }
}
