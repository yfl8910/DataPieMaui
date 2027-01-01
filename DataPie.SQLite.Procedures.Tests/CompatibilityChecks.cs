using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;
using static ValueChecks;

internal static class CompatibilityChecks
{
    // Load the previous distribution in isolation, using the same open database.
    internal static void Run(string package)
    {
        using var zip = ZipFile.OpenRead(package);
        using var stream = zip.GetEntry("lib/net11.0/DataPie.SQLite.Procedures.dll")!.Open();
        using var image = new MemoryStream();
        stream.CopyTo(image);
        image.Position = 0;
        var context = new AssemblyLoadContext("previous", isCollectible: true);
        var api = context.LoadFromStream(image).GetType("DataPie.SQLite.Procedures.SQLiteProcedures")!;
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        SQLiteProcedures.Create(db, "Old", "AS SELECT 1;");
        SQLiteProcedures.Create(db, "New", "@n INT OUTPUT AS SET @n=4; RETURN 7;");
        object? Call(string method, params object?[] values) => api.GetMethod(method)!.Invoke(null, values);
        Call("Load", db, "Old", null);
        Call("Alter", db, "Old", "AS SELECT 2;", null, null);
        Same(2, SQLiteProcedures.ExecuteScalar<int>(db, "Old"));
        foreach (Action action in new Action[] {
            () => Call("Load", db, "New", null),
            () => Call("Alter", db, "New", "AS SELECT 0;", null, null),
            () => Call("Drop", db, "New", null, null) })
        {
            var error = Throws<TargetInvocationException>(action);
            if (error.InnerException?.Message.Contains("newer version") != true) throw error;
        }
        SQLiteProcedures.Alter(db, "New", "AS SELECT 3;");
        using var copy = new SqliteConnection("Data Source=:memory:");
        copy.Open();
        db.BackupDatabase(copy);
        var history = SQLiteProcedures.History(copy, "New").Single();
        SQLiteProcedures.RestoreReviewed(copy, SQLiteProcedures.PreviewRestore(copy, history.Id));
        Same(7, SQLiteProcedures.Execute(copy, "New").ReturnCode);
        Same("2", Scalar(copy, "SELECT format FROM _datapie_procedures WHERE name='New'"));
        context.Unload();
        Console.WriteLine("Previous reader, backup and restore checks passed.");
    }
}
