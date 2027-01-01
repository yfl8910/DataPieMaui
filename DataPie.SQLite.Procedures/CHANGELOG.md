# DataPie.SQLite.Procedures

## 0.3.0-preview.1

### 中文

- 新增单个 JSON 和批量 SQL 导出、导入预览、冲突策略与事务回滚。可在恢复前核对历史版本和目标定义。
- 新写入的 OUTPUT 和带值 RETURN 定义使用格式 2。请先升级共享数据库的读写端。整数标量拒绝带小数部分的值，新增 Guid 和 DateOnly 转换。
- 复用解析结果和参数属性信息，为按名称查询历史增加索引。宿主应用支持批量显示输出和显式状态码。SQL Server 转换仍为实验功能。

### English

- Added single JSON and batch SQL export, import previews, conflict policies, atomic writes and reviewed restore.
- Newly saved OUTPUT and valued RETURN definitions use format 2. Upgrade shared readers and writers first. Signed integer scalar conversions reject fractional values. Added Guid and DateOnly conversions.
- Reused parsing and property metadata, and indexed history lookup by name. The host now reports batch outputs and explicit status codes. SQL Server translation remains experimental.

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
