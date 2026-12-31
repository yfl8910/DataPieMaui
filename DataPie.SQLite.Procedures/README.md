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

使用 `SQLiteProcedure.Load(databasePath, "GetOrders")` 读取数据库旁的过程定义。传入实际数据库文件路径和不带扩展名的过程名。该方法读取现有索引和脚本，支持按数据库分目录的格式和旧版目录。调用方应传入与该文件对应的连接。脚本更新后需重新加载。

- 通过 `Parameters` 查看参数名、类型、是否有默认值及默认值文本。省略键表示使用默认值，显式传入 `null` 表示 SQL NULL。
- `Execute` 返回驱动报告的受影响行数。每个结果集触发一次 `read`，请在回调内读完，不要保存或关闭读取器。
- 默认每次执行使用独立事务，执行或回调失败时回滚。传入 `transaction` 时，由调用方负责提交及回滚。回调收到结果时事务尚未提交。
- `cancellation` 支持取消。能否立即中断正在执行的单条 SQL 取决于驱动。DataPie 应用保留了自己的驱动中断处理。
- 仅加载可信定义。按参数传值，避免拼接 SQL。脚本校验无法代替数据库权限控制。

创建和编辑 DataPie 脚本文件、转换 SQL Server 对象仍由应用负责。详见[语法与案例](../SQLITE-PROCEDURES.zh-CN.md)。

## 验证

在仓库根目录运行独立测试。测试使用内存数据库，分别覆盖 Microsoft.Data.Sqlite 和 System.Data.SQLite。

```powershell
dotnet run --project DataPie.SQLite.Procedures.Tests -c Release
```
