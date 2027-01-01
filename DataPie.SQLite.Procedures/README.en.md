# DataPie.SQLite.Procedures

**0.3.0-preview.1** · [中文](README.md) · [Release notes](CHANGELOG.md)

Run trusted DataPie procedure definitions on an open SQLite ADO.NET connection in .NET 11. The package has no provider dependencies. Your application chooses the driver and owns the connection. SQLite itself does not gain a native CALL statement.

## Install and run

From the repository root, build a local package and run the standalone consumer.

```powershell
dotnet pack DataPie.SQLite.Procedures -c Release -o ./publish/packages
dotnet restore DataPie.SQLite.Procedures.Sample --source ./publish/packages --source https://api.nuget.org/v3/index.json
dotnet run --project DataPie.SQLite.Procedures.Sample -c Release --no-restore
```

In your own project, run `dotnet add package DataPie.SQLite.Procedures --version 0.3.0-preview.1 --source ./publish/packages` with the actual path to the feed. Keep that feed available for restores. Alternatively, reference the component project directly. The examples below use Microsoft.Data.Sqlite and .NET implicit usings.

## Create and execute a procedure

```csharp
using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;

using var db = new SqliteConnection("Data Source=:memory:");
db.Open();
SQLiteProcedures.Create(db, "Quote", """
    @quantity INT, @cents INT, @total INT OUTPUT AS
    SET @total = @quantity * @cents;
    SELECT @total;
    RETURN 0;
    """);
var input = new { quantity = 3, cents = 125 };
var result = SQLiteProcedures.Execute(db, "Quote", input);
Console.WriteLine(result.OutputParameters["total"]); // 375
Console.WriteLine(result.ReturnCode); // 0
Console.WriteLine(SQLiteProcedures.ExecuteScalar<long>(db, "Quote", input)); // Runs the procedure again
```

- `SQLiteProcedures.Execute` loads by name. For repeated calls, use `SQLiteProcedures.Load` once and call `ExecuteResult` on the returned object. Reload after changing a definition. Use `SQLiteProcedure.Parse` to run text without saving it.
- `ExecuteResult` reports affected rows, output parameters, return status, result set count and elapsed time. The instance method `SQLiteProcedure.Execute` returns the affected row count, or -1 for a query-only procedure.
- Pass a dictionary or an object with public properties to the result and scalar APIs. An omitted output parameter uses its default or NULL. An explicit null means SQL NULL. Keys in `OutputParameters` omit @ and ignore case.
- A bare `RETURN;` or normal completion gives `HasReturnCode == false` and `ReturnCode == 0`. An explicit signed 32-bit status sets `HasReturnCode` to true. A nonzero status still completes successfully. Use `RAISE` to abort and roll back.
- The current source blocks procedures containing both writes and `-- UNSUPPORTED:` migration comments before execution. Restore missing logic before removing the markers. Read-only procedures can still run.
- `ExecuteScalar<T>` returns the first cell of the first result set, or default(T) for NULL or no row. Use a nullable type to distinguish zero from NULL. Subsequent statements still run. A conversion failure rolls back the procedure.

## Transfer definitions between databases

Continue the example above. Create any required tables and views in the target first. The example leaves a new folder under the system temporary directory for inspection.

```csharp
using var target = new SqliteConnection("Data Source=:memory:");
target.Open();
var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
SQLiteProcedures.ExportAll(db, folder);
var plan = SQLiteProcedures.PreviewImport(target, folder);
foreach (var name in plan.Conflicts) Console.WriteLine(name);
var count = SQLiteProcedures.ApplyImport(target, plan, ProcedureConflict.Error);
Console.WriteLine(count); // 1
Console.WriteLine(SQLiteProcedures.ExecuteScalar<long>(target, "Quote", input)); // 375
```

| Task | Export | Import |
| --- | --- | --- |
| Single definition | `Export(db, "Quote", "Quote.json")` | `Import(target, "Quote.json")` |
| Batch | `ExportAll(db, folder)` | `ImportAll(target, folder)` |
| Review before writing | Either format | `PreviewImport` followed by `ApplyImport` |

These methods belong to `SQLiteProcedures`. Use a new file or directory. Single JSON exports contain both metadata and text. Batch exports pair manifest.json entries with numbered UTF-8 files starting at 000001.sql. Keep the files together and preserve manifest order. Exports exclude table data and history.

**Only import trusted files.** Preview compiles statements against the target schema without running them. Compare CurrentDefinition and Definition in plan.Items. ApplyImport uses the snapshot, so preview again after editing files.

| ProcedureConflict | Effect |
| --- | --- |
| Error (default) | Reject the entire batch on a name conflict |
| Skip | Keep the existing definition |
| Rename | Add an unused suffix such as _2 or _3 to the incoming name |
| Replace | Archive the old text before replacing a changed definition |

An import returns the number of definitions written. All writes share a transaction. If the target text changes after preview, review a fresh plan after DP3003.

## Review and restore a version

The following example changes the imported Quote procedure, checks both texts and restores the original. In an interactive application, ask the reviewer to confirm the differences.

```csharp
var original = SQLiteProcedures.Load(target, "Quote").Definition;
SQLiteProcedures.Alter(target, "Quote", "AS SELECT 0;", expected: original);
var id = SQLiteProcedures.History(target, "Quote")[0].Id;
var preview = SQLiteProcedures.PreviewRestore(target, id);
Console.WriteLine(preview.CurrentDefinition);
Console.WriteLine(preview.Version.Definition);
if (preview.Version.Definition == original && preview.CurrentDefinition == "AS SELECT 0;")
    SQLiteProcedures.RestoreReviewed(target, preview);
```

CurrentDefinition is null for a deleted target. RestoreReviewed refuses a stale selection or a target recreated after a deletion preview. History groups versions by name and retains up to ten distinct previous texts per name. Reusing a name can combine histories.

## Storage and compatibility

- Create and Alter check syntax, variables, tables and columns without running the procedure. Use Check after schema changes. Pass the original Definition as expected to Alter, Drop or RenameIfUnchanged to guard against conflicting edits.
- The first write creates `_datapie_procedures` and `_datapie_procedure_history`. Backup of the SQLite database includes both tables. Use `ImportFiles(db, databasePath)` for legacy DataPie 3.1 files before the first database write. It leaves the files intact and skips databases already using the procedure table.
- New writes using OUTPUT, OUT or a valued RETURN require format 2. Simpler definitions retain format 1. Existing databases are not rewritten in bulk. Upgrade all readers before sharing newer definitions.
- SQL Server translation belongs to the host application and is experimental. It supports integer constants, integer variables and early returns on import. Check migration reports for skipped expressions.

## Types, transactions and cancellation

Integer inputs and signed integer scalar conversions reject fractional values. SET truncates a fractional number assigned to an integer variable. DECIMAL(p,s) and NUMERIC(p,s) require 1 ≤ p ≤ 38 and 0 ≤ s ≤ p. Values round away from zero at midpoints before precision checks. The .NET decimal range applies. SQLite REAL expressions can still lose precision. Prefer integer minor units for exact amounts.

Use invariant numeric strings and ISO dates. Scalar conversions include Guid, DateTime and DateOnly. GUID parameters use 16 bytes. For text GUID columns, use VARCHAR(36). DateTimeOffset inputs retain local clock fields without offset conversion.

Consume each reader inside the callback, before commit. Failures and cancellation undo the procedure's changes. If you supply a transaction, commit or roll it back yourself. Severe SQLite errors can roll back the entire transaction.

Pass a CancellationToken via `cancellation`. For long-running statements also supply `interrupt: () => SQLitePCL.raw.sqlite3_interrupt(db.Handle)` with Microsoft.Data.Sqlite or `interrupt: db.Cancel` with System.Data.SQLite. The callback may run repeatedly on another thread. Cancellation raises OperationCanceledException.

## Diagnostics

Use `IProcedureError.Code` for component errors. ProcedureName, LineNumber and StatementIndex are available where known. Positions start at one. ProcedureStatementException preserves the driver's exception and error number.

| Code | Meaning |
| --- | --- |
| DP1001 / DP1002 / DP1003 | Invalid input or definition / undeclared variable / duplicate argument |
| DP2001 / DP2002 / DP2003 / DP2004 | Missing argument / conversion failure / decimal overflow / unknown argument |
| DP3001 / DP3002 / DP3003 | Missing procedure / name conflict / stale definition |
| DP4001 / DP4004 | SQL statement failure / explicit RAISE |

## Verification

Run the following from the repository root with .NET 11 and PowerShell 7.

```powershell
dotnet run --project DataPie.SQLite.Procedures.Tests -c Release
dotnet run --project DataPie.SQLite.Procedures.Tests -c Release -- --benchmark
./DataPie.SQLite.Procedures/Verify-Release.ps1 -SkipApplication
```

Tests cover Microsoft.Data.Sqlite and System.Data.SQLite. The release script checks package contents and runs the consumer with a fresh package cache. Omit -SkipApplication to include Windows application and UI checks. Use -Offline for a populated local NuGet cache and -PreviousPackage with an earlier nupkg for compatibility checks. Live SQL Server checks require DATAPIE_TEST_SQLSERVER pointing to a dedicated test instance.
