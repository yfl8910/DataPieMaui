# DataPie.SQLite.Procedures

## 0.2.0-preview.1

### New APIs

- Load and run by name with `SQLiteProcedures.Execute` or `SQLiteProcedures.ExecuteScalar<T>`. Reuse a parsed definition with `SQLiteProcedure.ExecuteResult` or `ExecuteScalar<T>`.
- Declare `OUTPUT` or `OUT` parameters. Use `RETURN expression;` for a signed 32-bit status. Existing `Execute` calls continue to return affected rows.
- Handle component diagnostics through `IProcedureError`. Driver error numbers and the existing exception types remain available.
- Use `RenameIfUnchanged` to refuse a rename based on a stale definition.

### Compatibility

- Target remains .NET 11. The package does not select or install a SQLite provider.
- Explicit DECIMAL and NUMERIC declarations now reject invalid precision and scale. Overflow after rounding raises DP2003. Check existing procedures for values that used to exceed the declared precision.
- Non-finite REAL inputs are rejected. SQLite floating-point expressions retain SQLite semantics.
- Older parsers cannot execute definitions using OUTPUT or a RETURN expression. Upgrade all readers before saving such definitions in a shared database.

### Verification

Run `dotnet run --project DataPie.SQLite.Procedures.Tests -c Release` from the repository root. See README.md for the separate package consumer example.
