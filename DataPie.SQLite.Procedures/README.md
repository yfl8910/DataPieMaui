# DataPie.SQLite.Procedures

**0.3.0-preview.1** · [English](README.en.md) · [版本记录](CHANGELOG.md)

在 .NET 11 应用中保存、修改和运行 DataPie SQLite 存储过程。类库使用 ADO.NET，自身不引用 NuGet 包、DataPieCore 或 MAUI。调用方选择 SQLite 驱动，负责打开和关闭连接。SQLite 本身不会因此获得原生 `CALL` 语法。

## 安装和运行

使用 .NET 11。用本地 NuGet 源安装预览包，或使用下面的项目引用。驱动由调用方提供。仓库中的独立示例只引用包，不引用组件源码。

```powershell
dotnet pack DataPie.SQLite.Procedures -c Release -o ./publish/packages
dotnet restore DataPie.SQLite.Procedures.Sample --source ./publish/packages --source https://api.nuget.org/v3/index.json
dotnet run --project DataPie.SQLite.Procedures.Sample -c Release --no-restore
```

在调用方项目目录运行 `dotnet add package DataPie.SQLite.Procedures --version 0.3.0-preview.1 --source ./publish/packages`。请将源路径改为实际的包目录，并保持该源在后续还原时可用。

## 按名称执行、输出参数和状态码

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
Console.WriteLine(SQLiteProcedures.ExecuteScalar<long>(db, "Quote", input)); // 再执行一次
```

- 已加载的过程可用 `ExecuteResult` 或 `ExecuteScalar<T>`。新接口接受字典或具有公开属性的对象。原有 `Execute` 仍返回影响行数。
- `OUTPUT` 和 `OUT` 可传初值。省略时使用默认值，没有默认值则为 NULL。输出字典的键不带 @，忽略大小写。SQL NULL 返回 C# null。
- `RETURN 整数表达式;` 接受 32 位整数。普通结束或 `RETURN;` 时 ReturnCode 为 0，HasReturnCode 为 false。非零状态码也会正常提交。要撤销修改请使用 RAISE。
- 当前源码会在执行前阻止含写入语句且带 `-- UNSUPPORTED:` 迁移注释的过程。请补全遗漏的逻辑后再清除标记。只读过程仍可运行。
- `ExecuteScalar<T>` 读取第一个结果集的首行首列，空集或 NULL 返回 default(T)。后续语句继续执行，转换失败会撤销本次修改。需要区分 0 和 NULL 时使用可空类型。
- `DECIMAL(p,s)` 和 `NUMERIC(p,s)` 要求 1 ≤ p ≤ 38，0 ≤ s ≤ p。绑定及赋值时先四舍五入（中点远离零），再检查整数位。实际范围受 .NET decimal 限制。SQLite REAL 运算仍有浮点误差，精确金额宜用整数分并检查范围。
- 多人编辑时先保存 Load 返回的 Definition，再将它传给 Alter、Drop 或 RenameIfUnchanged。定义已变则收到 DP3003。

## 在数据库之间部署过程

接着上面的 `Quote` 示例运行。目标库要先建好定义引用的表和视图。以下示例在系统临时目录创建一个新文件夹，保留导出文件供检查。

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

| 使用场景 | 导出方法 | 导入方法 |
| --- | --- | --- |
| 单个过程 | `Export(db, "Quote", "Quote.json")` | `Import(target, "Quote.json")` |
| 批量部署 | `ExportAll(db, folder)` | `ImportAll(target, folder)` |
| 先审核后部署 | 单文件或目录均可 | `PreviewImport` 后调用 `ApplyImport` |

以上方法都属于 `SQLiteProcedures`。单个 JSON 文件包含定义和元数据。批量目录包含 `manifest.json` 和按清单顺序编号的 UTF-8 文件，第一项对应 `000001.sql`。请一起保存清单和 SQL，避免单独调整顺序。导出要求使用新文件或新目录，不含业务数据和历史记录。

**只导入可信文件。** 预览会编译定义并检查目标库中的表和列，不执行过程。可在 `plan.Items` 中比较 `CurrentDefinition` 与 `Definition`。应用计划时使用预览快照，不会重新读取文件。文件改动后请重新预览。

| 重名策略 | 处理方式 |
| --- | --- |
| `Error`（默认） | 拒绝整批导入，撤销已写入的项目 |
| `Skip` | 保留已有定义，继续导入其余项目 |
| `Rename` | 为导入项添加 `_2`、`_3` 等后缀 |
| `Replace` | 替换内容不同的定义，旧文本进入历史记录 |

导入返回实际写入的数量。整批写入使用同一事务。传入外部事务时，由调用方提交或回滚。预览后目标定义有变会触发 `DP3003`，请重新预览并确认差异。

## 预览和恢复历史版本

以下示例在刚导入的目标库中修改 `Quote`，核对两个版本后恢复。实际应用中应让用户确认差异。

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

目标已删除时，`CurrentDefinition` 为 null。若预览后同名过程重新出现，或选中的历史版本发生变化，恢复会停止。历史按名称归组，同名重建后的历史可能合并，不适合作为独立审计记录。

## 升级注意事项

- 新写入的定义使用 `OUTPUT`、`OUT` 或带值的 `RETURN` 时采用格式 2，其余采用格式 1。旧库不会被批量改写。共享数据库前请先升级所有读写端。
- `ExecuteScalar<int>` 会拒绝带小数部分的值。标量读取也支持 `Guid`、`DateTime` 和 `DateOnly`。
- 宿主应用的 SQL Server 转换仍属实验功能。转入支持整数常量、整数变量和分支提前返回。其他返回表达式请核对迁移报告。独立组件不连接 SQL Server 执行转换。

## 引用项目

在调用方的项目中添加项目引用，按实际目录调整相对路径。

```xml
<ItemGroup>
  <ProjectReference Include="../DataPie.SQLite.Procedures/DataPie.SQLite.Procedures.csproj" />
</ItemGroup>
```

使用应用已有的 SQLite 驱动。以下示例使用 Microsoft.Data.Sqlite 和内存数据库。

```csharp
using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;

using var db = new SqliteConnection("Data Source=:memory:");
db.Open();
var price = SQLiteProcedure.Parse("""
    @amount DECIMAL, @rate DECIMAL = 0.9 AS
    DECLARE @total DECIMAL;
    SET @total = @amount * @rate;
    SELECT @total;
    """);
price.Execute(db, new Dictionary<string, object?> { ["amount"] = 100m },
    read: reader =>
    {
        while (reader.Read()) Console.WriteLine(reader.GetValue(0));
    });
```

## 保存在数据库中

存储过程可以保存在数据库文件里，随文件一起备份和复制。以下示例要求已打开的连接 `db` 和包含 `Id`、`Customer` 两列的 `Orders` 表。

```csharp
SQLiteProcedures.Create(db, "FindOrders", "@customer INT AS SELECT * FROM Orders WHERE Customer = @customer;");
foreach (var item in SQLiteProcedures.List(db)) Console.WriteLine(item.Name);

var find = SQLiteProcedures.Load(db, "FindOrders");
find.Execute(db, new Dictionary<string, object?> { ["customer"] = 5 });

SQLiteProcedures.Alter(db, "FindOrders", "@customer INT AS SELECT Id FROM Orders WHERE Customer = @customer;", expected: find.Definition);
SQLiteProcedures.Rename(db, "FindOrders", "OrdersOf");
SQLiteProcedures.Drop(db, "OrdersOf");

var latest = SQLiteProcedures.History(db, "OrdersOf")[0];
SQLiteProcedures.Restore(db, latest.Id);

foreach (var problem in SQLiteProcedures.Check(db)) Console.WriteLine($"{problem.Name}: {problem.Error.Message}");
```

- `Create` 和 `Alter` 在保存前检查语法、变量，以及表和列是否存在，不会运行语句。名称不区分英文大小写，最多 128 个字符。
- `expected` 是修改所依据的定义。如果定义已被别人修改，就拒绝保存或删除。不传入时直接覆盖。
- 每次修改使用独立事务。传入 `transaction` 时，由调用方提交或回滚。
- 过程保存在 `_datapie_procedures` 表中，旧内容保存在 `_datapie_procedure_history` 表中，每个过程保留最近 10 份。第一次修改时才建立这两张表，只读取不会改动数据库。如果已有同名但结构不同的表，会拒绝保存，原表不变。
- `History` 按时间从新到旧列出旧内容，不传名称时列出全部过程的，包括已删除的。`Restore` 把其中一份重新保存，保存前同样会检查；已删除的过程会重新建立，仍存在的过程则把当前内容留在历史中。相同的内容只保留一份。
- `Rename` 改名，旧内容一起改到新名称下。新名称已被其他过程使用时拒绝。
- `Check` 检查全部过程引用的表和列是否存在，只返回有问题的过程，不会运行它们。适合在修改表结构后调用。
- `Load` 返回的对象不会跟随之后的修改。多次运行同一个过程时，保留这个对象可省去重新解析。

DataPie 3.1 把过程保存为数据库旁 `StoredProcedures` 文件夹中的文件。用 `SQLiteProcedures.ImportFiles(db, databasePath)` 可将它们存入数据库，返回存入的个数，原文件不变；数据库已有自己的过程表时不做任何事。只想读取这些文件时，使用 `SQLiteProcedure.List(databasePath)` 和 `SQLiteProcedure.Load(databasePath, "GetOrders")`。

## 运行

- 通过 `Parameters` 查看参数名、类型、是否有默认值及默认值文本。省略键表示使用默认值，显式传入 `null` 表示 SQL NULL。
- 实例方法 `SQLiteProcedure.Execute` 返回受影响的行数，只有查询时返回 -1。静态方法 `SQLiteProcedures.Execute` 返回结果对象。每个结果集触发一次 `read`，请在回调内读完，不要保存或关闭读取器。
- 默认每次执行使用独立事务，执行或回调失败时回滚。传入 `transaction` 时，由调用方负责提交及回滚；过程失败只撤销它自己的修改，调用方之前的修改保留。少数严重错误（例如磁盘已满）会使数据库撤销整个事务。回调收到结果时事务尚未提交。
- 只有查询的过程不占用写锁，其他连接正在写入时也能运行。
- `cancellation` 支持取消。要立即中断正在执行的长 SQL，请同时传入 `interrupt`，见[取消长查询](#取消长查询)。
- 仅加载可信定义。按参数传值，避免拼接 SQL。脚本校验无法代替数据库权限控制。

## 参数的类型

参数会先转换为声明的类型，两种驱动的结果相同。例如给 `INT` 参数传入文本 `"5"`，会按数字 5 比较。无法转换时抛出 `InvalidInputException`，不会执行任何语句。

- 数字文本用小数点，不用千位分隔符。`INT` 不接受带小数的值。
- 日期可传入 `DateTime`、`DateOnly`、`DateTimeOffset`，或 `2026-01-31`、`2026-01-31 08:30:00` 这样的文本。`DATETIME` 参数的值总是带时间，例如 `2026-01-31 00:00:00`。`DATE` 参数只有日期，例如 `2026-01-31`；在 DataPie 从 SQL Server 迁移的数据库中，日期列都带 `00:00:00`，所以 `DATE` 参数也带。3.1 版及更早版本迁移的数据库没有标记，请用 `date(列) = date(@参数)` 比较。`DateTimeOffset` 只取其中的日期和时间，不换算时区。
- GUID 按 16 个字节保存，与 DataPie 迁移的数据库一致。如果列中保存的是 GUID 文本，请把参数声明为 `VARCHAR(36)`，并注意大小写。

`SET` 给变量赋值时，也会转换为声明的类型，无法转换时停止运行并撤销修改。与参数有两点不同：给整数变量赋值会舍去小数，例如 2.7 变为 2；`DATETIME` 变量保留日期文本原来的写法。

## 取消长查询

类库不依赖具体驱动，所以由调用方传入中断方法。不传入时，正在执行的 SQL 可能要运行到结束才会停止。

```csharp
// Microsoft.Data.Sqlite
procedure.Execute(db, cancellation: token, interrupt: () => SQLitePCL.raw.sqlite3_interrupt(db.Handle));

// System.Data.SQLite
procedure.Execute(db, cancellation: token, interrupt: db.Cancel);
```

中断方法会在其他线程上调用，直到语句停止。取消后抛出 `OperationCanceledException`，未传入 `transaction` 时已回滚。

## 错误类型

| 错误 | 原因 |
| --- | --- |
| `InvalidInputException` | 定义的写法有误、名称已存在或无效、定义已被别人修改、缺少必填参数，或参数、变量的值无法转换。`ChineseMessage` 为中文说明 |
| `ArgumentException` | API 参数错误。`InvalidInputException` 是它的子类 |
| `KeyNotFoundException` | 没有该名称的过程。实际类型为 `ProcedureNotFoundException`，`ChineseMessage` 为中文说明 |
| `ProcedureStatementException` | 过程中的某条语句出错。`Line` 是它在定义中的行号，`Statement` 是语句开头，`InnerException` 是驱动的原始错误。它是 `DbException` 的子类 |
| `ProcedureRaisedException` | 过程用 `RAISE` 主动停止，修改已撤销。`Message` 是过程给出的提示 |
| `DbException` | 其他数据库错误，例如开始事务时数据库被锁定，由驱动抛出 |
| `OperationCanceledException` | 已取消 |

通过 `IProcedureError.Code` 判断组件错误。可用时读取 ProcedureName、LineNumber、StatementIndex，行号和语句序号从 1 开始。驱动自身的 ErrorCode 保留原值。取消仍抛出 OperationCanceledException。

| 代码 | 含义 |
| --- | --- |
| DP1001 / DP1002 / DP1003 | 定义或输入无效 / 未声明变量 / 重复传参 |
| DP2001 / DP2002 / DP2003 / DP2004 | 缺少必填参数 / 类型错误 / 小数溢出 / 未知参数 |
| DP3001 / DP3002 / DP3003 | 过程不存在 / 重名 / 定义冲突 |
| DP4001 / DP4004 | SQL 语句失败 / RAISE 主动停止 |

转换 SQL Server 对象由应用负责。独立组件只执行可信的 DataPie 定义。

## 验证

在仓库根目录运行独立测试。测试使用内存数据库和临时文件，覆盖 Microsoft.Data.Sqlite 和 System.Data.SQLite。

```powershell
dotnet run --project DataPie.SQLite.Procedures.Tests -c Release
dotnet run --project DataPie.SQLite.Procedures.Tests -c Release -- --benchmark
./DataPie.SQLite.Procedures/Verify-Release.ps1 -SkipApplication
```

发布脚本使用 PowerShell 7，检查包内容并在全新包缓存中运行示例。去掉 `-SkipApplication` 可在 Windows 上加入应用和 UI 回归。用 `-Offline` 从本地缓存还原，用 `-PreviousPackage` 指定旧版 nupkg 做兼容检查。真实 SQL Server 对照需要将 `DATAPIE_TEST_SQLSERVER` 指向专用测试环境。
