# DataPie.SQLite.Procedures

Run trusted DataPie procedure definitions on an open SQLite ADO.NET connection in .NET 11. The package has no driver dependency. Choose a provider in your application, for example Microsoft.Data.Sqlite. It does not install native SQLite CALL syntax.

```csharp
using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;

using var db = new SqliteConnection("Data Source=:memory:");
db.Open();
SQLiteProcedures.Create(db, "DoubleIt", """
    @n INT, @value INT OUTPUT AS
    SET @value = @n * 2;
    SELECT @value;
    RETURN 0;
    """);
var result = SQLiteProcedures.Execute(db, "DoubleIt", new { n = 21 });
Console.WriteLine(result.OutputParameters["value"]); // 42
```

Load a reusable definition with SQLiteProcedures.Load or parse text using SQLiteProcedure.Parse. ExecuteResult reports changed rows, result set count, output values, elapsed time and return status. OUT and OUTPUT accept optional initial values. Output names omit @ and ignore case. SQL NULL maps to null. A bare RETURN or falling through sets HasReturnCode to false and ReturnCode to zero. An explicit signed 32-bit status ends execution successfully even when nonzero. Use RAISE for rollback.

ExecuteScalar<T> executes the entire procedure and returns the first cell of the first result set, or default for NULL or no row. Use a nullable type to distinguish zero from NULL. For streaming, consume each reader inside the callback. Pass the caller's transaction explicitly. Provide an interrupt callback for immediate cancellation of long statements where the driver requires it.

DECIMAL(p,s) and NUMERIC(p,s) round midpoint values away from zero before checking precision. The .NET decimal range applies and SQLite REAL arithmetic can still lose precision. Prefer integer minor units for exact amounts. Use IProcedureError.Code for diagnostics and RenameIfUnchanged with the original Definition to detect stale edits.
