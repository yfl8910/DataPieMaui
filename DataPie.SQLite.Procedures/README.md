# DataPie.SQLite.Procedures

在 .NET 11 应用中解析和运行 DataPie SQLite 存储过程。类库使用 ADO.NET，自身不引用 NuGet 包、DataPieCore 或 MAUI。调用方选择 SQLite 驱动，负责打开和关闭连接。SQLite 本身不会因此获得原生 `CALL` 语法。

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

## 加载已有过程

使用 `SQLiteProcedure.List(databasePath)` 列出可以加载的过程名，用 `SQLiteProcedure.Load(databasePath, "GetOrders")` 读取数据库旁的过程定义。传入实际数据库文件路径和不带扩展名的过程名。该方法读取现有索引和脚本，支持按数据库分目录的格式和旧版目录。调用方应传入与该文件对应的连接。脚本更新后需重新加载。

- 通过 `Parameters` 查看参数名、类型、是否有默认值及默认值文本。省略键表示使用默认值，显式传入 `null` 表示 SQL NULL。
- `Execute` 返回驱动报告的受影响行数。每个结果集触发一次 `read`，请在回调内读完，不要保存或关闭读取器。
- 默认每次执行使用独立事务，执行或回调失败时回滚。传入 `transaction` 时，由调用方负责提交及回滚。回调收到结果时事务尚未提交。
- `cancellation` 支持取消。要立即中断正在执行的长 SQL，请同时传入 `interrupt`，见[取消长查询](#取消长查询)。
- 仅加载可信定义。按参数传值，避免拼接 SQL。脚本校验无法代替数据库权限控制。

## 参数的类型

参数会先转换为声明的类型，两种驱动的结果相同。例如给 `INT` 参数传入文本 `"5"`，会按数字 5 比较。无法转换时抛出 `InvalidInputException`，不会执行任何语句。

- 数字文本用小数点，不用千位分隔符。`INT` 不接受带小数的值。
- 日期可传入 `DateTime`、`DateOnly`、`DateTimeOffset`，或 `2026-01-31`、`2026-01-31 08:30:00` 这样的文本。绑定的值总是带时间，例如 `2026-01-31 00:00:00`。如果列中只保存日期，请用 `date(列)` 比较。`DateTimeOffset` 只取其中的日期和时间，不换算时区。
- GUID 按 16 个字节保存，与 DataPie 迁移的数据库一致。如果列中保存的是 GUID 文本，请把参数声明为 `VARCHAR(36)`，并注意大小写。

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
| `InvalidInputException` | 定义的写法有误、缺少必填参数，或参数值无法转换。`ChineseMessage` 为中文说明 |
| `ArgumentException` | 传入了不存在或重复的参数。`InvalidInputException` 是它的子类 |
| `FileNotFoundException` | 数据库的过程列表中没有该名称 |
| `NotSupportedException` | 该过程迁移失败，不能运行 |
| `DbException` | 执行 SQL 时出错，由驱动抛出 |
| `OperationCanceledException` | 已取消 |

创建和编辑 DataPie 脚本文件、转换 SQL Server 对象仍由应用负责。详见[语法与案例](../SQLITE-PROCEDURES.zh-CN.md)。

## 验证

在仓库根目录运行独立测试。测试使用内存数据库，分别覆盖 Microsoft.Data.Sqlite 和 System.Data.SQLite。

```powershell
dotnet run --project DataPie.SQLite.Procedures.Tests -c Release
```
