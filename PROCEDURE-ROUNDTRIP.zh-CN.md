# SQL Server 与 DataPie SQLite 存储过程双向转换实测

2027-01-01 · 24 组配对案例 · 测试起点为本仓库工作区的迁移组件

**24 组 SQLite 定义均成功导出为 T-SQL，回导 SQLite 后观测结果全部一致。** 手写 T-SQL 正向转换中，23 组完整转换，1 组因写入后的异常无法安全保留而被阻止执行。

## 测试范围

| 阶段 | 结果 |
|---|---|
| DataPie SQLite 原始过程 | 24 组均执行，含 2 组主动报错并验证回滚 |
| T-SQL 源定义转 SQLite | 23 组完整转换且与基准一致，1 组部分转换并阻止执行 |
| SQLite 转 T-SQL | 生成 24 组，全部通过语法解析 |
| 生成的 T-SQL 再导入 SQLite | 24 组一致，优化前为 19 组 |

每次使用独立内存数据库。正向调用项目的 `SQLiteProcedureScripts.Export`，反向调用 `SqlServerDefinitions`。以原生 DataPie SQLite 过程为基准，比较结果集边界、行值与顺序、显式返回码、输出参数和 Items 表最终内容。数据来自合成样本，不含业务记录。测试按文本比较值，不验证列类型、执行计划、并发、排序规则或跨引擎精度边界。

LocalDB 无法访问实例注册表配置，连接超时。本次用 Microsoft ScriptDom 的 TSql160Parser 额外检查了 24 份源 T-SQL 和 24 份生成的 T-SQL，均通过语法解析。未在 SQL Server 上创建或执行过程，不能据此确认类型绑定、真实事务或跨引擎行为一致。语法解析是本次独立验证，不属于常规测试依赖。

## 逐项对比

“正向”指手写 T-SQL 导入 SQLite。“反向”指独立编写的 SQLite 定义导出为 T-SQL。“往返”指将后者重新导入空白测试库并与 SQLite 基准比较。

| 案例 | 业务场景与 SQLite 基准 | 正向 | 反向 | 往返 |
|---|---|---|---|---|
| Lookup | 按编号查询，返回苹果 | 一致 | 已生成 | 一致 |
| Threshold | 默认库存阈值，返回编号 1 | 一致 | 已生成 | 一致 |
| SummaryByCode | 分组汇总，空分类 21、B 类 0，各一行 | 一致 | 已生成 | 一致 |
| Fallback | 空值替换，返回未知和 B | 一致 | 已生成 | 一致 |
| Prefix | 取前两字符，返回苹果和 Ba | 一致 | 已生成 | 一致 |
| AddRow | 插入新品，数量 6 | 一致 | 已生成 | 一致 |
| StockOut | 正常出库，21 减至 18 | 一致 | 已生成 | 一致 |
| RemoveZero | 删除零库存，剩一行 | 一致 | 已生成 | 一致 |
| Dashboard | 两个结果集，分别为 2 和 21 | 一致 | 已生成 | 一致 |
| Quote | 输出总额 375，显式返回 0 | 一致 | 已生成 | 一致 |
| Guard | 非法数量提前返回 7 | 一致 | 已生成 | 一致 |
| FillCode | 关联补码，空值补 A，原 B 保留 | 一致 | 已生成 | 一致 |
| Latest | 按编号降序取第一条 Banana | 一致 | 已生成 | 一致 |
| AbortWrite | 显式回滚，原数量 21 和 0 | 一致 | 已生成 | 一致 |
| YearOfSale | 提取年份 2026 | 一致 | 已生成 | 一致 |
| AverageQty | 平均库存 10.5 | 一致 | 已生成 | 一致 |
| LengthCheck | 忽略尾随空格后长度为 3 | 一致 | 已生成 | 一致 |
| RoundAmount | 金额舍入为 12.35 | 一致 | 已生成 | 一致 |
| NullFilter | 可空筛选，默认返回两条的计数 | 一致 | 已生成 | 一致 |
| SubqueryUpdate | 子查询更新，第二行数量变为 2 | 一致 | 已生成 | 一致 |
| WriteThenThrow | 写入后报错，SQLite 基准撤销更新 | 部分，已拦截 | 已生成 | 一致 |
| JoinText | 拼接文本，返回苹果-NA 和 Banana-B | 一致 | 已生成 | 一致 |
| GuardPass | 合法数量通过，返回结果 2 和状态码 0 | 一致 | 已生成 | 一致 |
| Overdraw | 库存不足，数量保持 21 | 一致 | 已生成 | 一致 |

## 优化结果与边界

1. **写入保护。** 优化前，WriteThenThrow 从手写 T-SQL 导入后丢失 THROW，隔离库的两行数量都变成了 99。现在保留定义供修订，并在任何语句运行前拦截。验证后数量仍为 21 和 0。原 T-SQL 没有声明事务，不能假定抛错会自动回滚。反向测试使用独立编写的 SQLite 定义，有明确的回滚语义，因此可以生成带事务保护的 T-SQL。
2. **异常与事务。** AbortWrite 的显式事务以 ROLLBACK 和固定消息 THROW 50001、状态 1 结束，可转换为 RAISE。反向生成的事务脚本拒绝在外部事务中运行，并在异常路径清理自身事务。仅覆盖直接执行的语句和终止报错，条件回滚、嵌套事务与动态消息仍需人工审核。
3. **日期回导。** 支持 TRY_CONVERT(DATETIME2, …) 的日期类型、ISO 日期常量和 NULL。额外测试验证了 2024 年闰日、2025 年非法闰日和空值。
4. **有序取数。** Latest 的常量 LIMIT 转为 TOP，保留 ORDER BY。无排序、OFFSET 和复合查询限行保持拒绝。
5. **文本拼接。** JoinText 根据 SQLite 表结构识别文本列，将文本投影中的各项转为 NVARCHAR(MAX) 后相加，保留 NULL 传播规则。数字混合拼接需明确改写。

下一步应在独立 SQL Server 测试库比较错误、事务状态、列类型和排序规则。当前结果仅覆盖本报告中的数据和转换路径。

## 重跑与示例

在仓库根目录执行下列命令。测试要求所有反向脚本均可回导，并对正向部分转换的 WriteThenThrow 验证拦截提示和数据未变。

```powershell
dotnet run --project DataPieMaui.Tests -- ProcedureRoundTrip Conversion
```

[测试源码](DataPieMaui.Tests/ProcedureRoundTripChecks.cs) 包含输入、架构和比较逻辑。下面保留本次转换输出。每个案例都从相同数据开始，使用独立库。SQLite 定义应在 DataPie 中按案例名创建，不能直接交给普通 SQLite 客户端。SQL Server 端每个 CREATE PROCEDURE 需独立批次。示例含删除和更新，仅供测试库使用。

```sql
CREATE TABLE Items(Id INTEGER PRIMARY KEY, Qty INTEGER, Label TEXT, Code TEXT);
CREATE TABLE Codes(K INTEGER PRIMARY KEY, Val TEXT);
INSERT INTO Items VALUES(1,21,'苹果',NULL),(2,0,'Banana','B');
INSERT INTO Codes VALUES(1,'A'),(2,'C');
```

SQL Server 测试架构将 Label、Code 和 Val 分别声明为 nvarchar(40)、nvarchar(10)、nvarchar(10)，中文文本使用 Unicode 字面量。

### 1. Lookup

按编号查询，返回苹果。调用参数为 `id=1`。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Lookup @id int AS SELECT Label FROM Items WHERE Id=@id
```

**正向生成的 SQLite 定义**

```sql
@id INTEGER
AS
SELECT Label FROM Items WHERE Id = @id;
```

**独立编写的 SQLite 基准**

```sql
@id INTEGER AS SELECT Label FROM Items WHERE Id=@id;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Lookup]
@id BIGINT
AS
BEGIN
SET NOCOUNT ON;

SELECT Label FROM Items WHERE Id = @id;;
END;
```

### 2. Threshold

默认库存阈值，返回编号 1。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Threshold @min int=20 AS SELECT Id FROM Items WHERE Qty>=@min ORDER BY Id
```

**正向生成的 SQLite 定义**

```sql
@min INTEGER = 20
AS
SELECT Id FROM Items WHERE Qty >= @min ORDER BY Id;
```

**独立编写的 SQLite 基准**

```sql
@min INTEGER=20 AS SELECT Id FROM Items WHERE Qty>=@min ORDER BY Id;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Threshold]
@min BIGINT = 20
AS
BEGIN
SET NOCOUNT ON;

SELECT Id FROM Items WHERE Qty >= @min ORDER BY Id;;
END;
```

### 3. SummaryByCode

分组汇总，空分类 21、B 类 0，各一行。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.SummaryByCode AS SELECT Code,SUM(Qty),COUNT(*) FROM Items GROUP BY Code ORDER BY Code
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT Code , SUM(Qty) , COUNT(*) FROM Items GROUP BY Code ORDER BY Code;
```

**独立编写的 SQLite 基准**

```sql
AS SELECT Code,SUM(Qty),COUNT(*) FROM Items GROUP BY Code ORDER BY Code;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[SummaryByCode]

AS
BEGIN
SET NOCOUNT ON;

SELECT Code , SUM(Qty) , COUNT(*) FROM Items GROUP BY Code ORDER BY Code;;
END;
```

### 4. Fallback

空值替换，返回未知和 B。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Fallback AS SELECT COALESCE(Code,N'未知') FROM Items ORDER BY Id
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT COALESCE(Code, '未知') FROM Items ORDER BY Id;
```

**独立编写的 SQLite 基准**

```sql
AS SELECT COALESCE(Code,'未知') FROM Items ORDER BY Id;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Fallback]

AS
BEGIN
SET NOCOUNT ON;

SELECT COALESCE(Code, N'未知') FROM Items ORDER BY Id;;
END;
```

### 5. Prefix

取前两字符，返回苹果和 Ba。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Prefix AS SELECT SUBSTRING(Label,1,2) FROM Items ORDER BY Id
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT (substr((Label), 1, 2)) FROM Items ORDER BY Id;
```

**独立编写的 SQLite 基准**

```sql
AS SELECT substr(Label,1,2) FROM Items ORDER BY Id;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Prefix]

AS
BEGIN
SET NOCOUNT ON;

SELECT SUBSTRING(Label, 1, 2) FROM Items ORDER BY Id;;
END;
```

### 6. AddRow

插入新品，数量 6。调用参数为 `qty=6`。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.AddRow @qty int AS INSERT INTO Items(Id,Qty,Label) VALUES(3,@qty,N'新品')
```

**正向生成的 SQLite 定义**

```sql
@qty INTEGER
AS
INSERT INTO Items ( Id , Qty , Label ) VALUES (3, @qty, '新品');
```

**独立编写的 SQLite 基准**

```sql
@qty INTEGER AS INSERT INTO Items(Id,Qty,Label) VALUES(3,@qty,'新品');
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[AddRow]
@qty BIGINT
AS
BEGIN
SET NOCOUNT ON;

INSERT INTO Items ( Id , Qty , Label ) VALUES ( 3 , @qty , N'新品' );;
END;
```

### 7. StockOut

正常出库，21 减至 18。调用参数为 `n=3`。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.StockOut @n int AS UPDATE Items SET Qty=Qty-@n WHERE Id=1 AND Qty>=@n
```

**正向生成的 SQLite 定义**

```sql
@n INTEGER
AS
UPDATE Items SET Qty = Qty - @n WHERE Id = 1 AND Qty >= @n;
```

**独立编写的 SQLite 基准**

```sql
@n INTEGER AS UPDATE Items SET Qty=Qty-@n WHERE Id=1 AND Qty>=@n;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[StockOut]
@n BIGINT
AS
BEGIN
SET NOCOUNT ON;

UPDATE Items SET Qty = Qty - @n WHERE Id = 1 AND Qty >= @n;;
END;
```

### 8. RemoveZero

删除零库存，剩一行。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.RemoveZero AS DELETE FROM Items WHERE Qty=0
```

**正向生成的 SQLite 定义**

```sql
AS
DELETE FROM Items WHERE Qty = 0;
```

**独立编写的 SQLite 基准**

```sql
AS DELETE FROM Items WHERE Qty=0;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[RemoveZero]

AS
BEGIN
SET NOCOUNT ON;

DELETE FROM Items WHERE Qty = 0;;
END;
```

### 9. Dashboard

两个结果集，分别为 2 和 21。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Dashboard AS SELECT COUNT(*) FROM Items; SELECT SUM(Qty) FROM Items
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT COUNT(*) FROM Items;
SELECT SUM(Qty) FROM Items;
```

**独立编写的 SQLite 基准**

```sql
AS SELECT COUNT(*) FROM Items; SELECT SUM(Qty) FROM Items;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Dashboard]

AS
BEGIN
SET NOCOUNT ON;

SELECT COUNT(*) FROM Items;
SELECT SUM(Qty) FROM Items;;
END;
```

### 10. Quote

输出总额 375，显式返回 0。调用参数为 `n=3`。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Quote @n int,@total int OUTPUT AS SET @total=@n*125; RETURN 0
```

**正向生成的 SQLite 定义**

```sql
@n INTEGER,
    @total INTEGER OUTPUT
AS
SET @total = CAST(@n * 125 AS INTEGER);
RETURN 0;
```

**独立编写的 SQLite 基准**

```sql
@n INTEGER,@total INTEGER OUTPUT AS SET @total=@n*125; RETURN 0;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Quote]
@n BIGINT,
@total BIGINT OUTPUT
AS
BEGIN
SET NOCOUNT ON;
SET @total = @n * 125;
RETURN ( 0 );;
END;
```

### 11. Guard

非法数量提前返回 7。调用参数为 `n=0`。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Guard @n int AS IF @n<1 RETURN 7; SELECT @n; RETURN 0
```

**正向生成的 SQLite 定义**

```sql
@n INTEGER
AS
IF @n < 1;
    RETURN 7;
END IF;
SELECT @n;
RETURN 0;
```

**独立编写的 SQLite 基准**

```sql
@n INTEGER AS IF @n<1; RETURN 7; END IF; SELECT @n; RETURN 0;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Guard]
@n BIGINT
AS
BEGIN
SET NOCOUNT ON;

IF (CASE WHEN @n < 1 THEN 1 ELSE 0 END) = 1 BEGIN
RETURN ( 7 );
END
SELECT @n;
RETURN ( 0 );;
END;
```

### 12. FillCode

关联补码，空值补 A，原 B 保留。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.FillCode AS UPDATE t SET Code=m.Val FROM Items AS t INNER JOIN Codes AS m ON t.Id=m.K WHERE t.Code IS NULL
```

**正向生成的 SQLite 定义**

```sql
AS
UPDATE Items AS t SET Code = m . Val FROM Codes AS m WHERE ( t . Id = m . K ) AND ( t . Code IS NULL );
```

**独立编写的 SQLite 基准**

```sql
AS UPDATE Items AS t SET Code=m.Val FROM Codes AS m WHERE t.Id=m.K AND t.Code IS NULL;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[FillCode]

AS
BEGIN
SET NOCOUNT ON;

UPDATE t SET Code = m . Val FROM Items AS t INNER JOIN Codes AS m ON t . Id = m . K AND t . Code IS NULL;;
END;
```

### 13. Latest

按编号降序取第一条 Banana。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Latest AS SELECT TOP (1) Label FROM Items ORDER BY Id DESC
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT Label FROM Items ORDER BY Id DESC LIMIT 1;
```

**独立编写的 SQLite 基准**

```sql
AS SELECT Label FROM Items ORDER BY Id DESC LIMIT 1;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Latest]

AS
BEGIN
SET NOCOUNT ON;

SELECT TOP (1) Label FROM Items ORDER BY Id DESC;;
END;
```

### 14. AbortWrite

显式回滚，原数量 21 和 0。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.AbortWrite AS BEGIN TRANSACTION; UPDATE Items SET Qty=99; ROLLBACK TRANSACTION; THROW 50001,'cancel',1
```

**正向生成的 SQLite 定义**

```sql
AS
UPDATE Items SET Qty = 99;
RAISE 'cancel';
```

**独立编写的 SQLite 基准**

```sql
AS UPDATE Items SET Qty=99; RAISE 'cancel';
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[AbortWrite]

AS
BEGIN
SET NOCOUNT ON;

IF @@TRANCOUNT <> 0 THROW 50002, N'Run outside an existing transaction.', 1;
BEGIN TRY
BEGIN TRANSACTION;
UPDATE Items SET Qty = 99;
ROLLBACK TRANSACTION;
THROW 50001, N'cancel', 1;
END TRY
BEGIN CATCH
IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
THROW;
END CATCH;
END;
```

### 15. YearOfSale

提取年份 2026。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.YearOfSale AS SELECT YEAR('2026-03-05')
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT (CAST(strftime('%Y', ('2026-03-05 00:00:00')) AS INTEGER));
```

**独立编写的 SQLite 基准**

```sql
AS SELECT CAST(strftime('%Y','2026-03-05') AS INTEGER);
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[YearOfSale]

AS
BEGIN
SET NOCOUNT ON;

SELECT CAST(CONVERT(NVARCHAR(4), DATEPART(YEAR, TRY_CONVERT(DATETIME2, N'2026-03-05'))) AS BIGINT);;
END;
```

### 16. AverageQty

平均库存 10.5。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.AverageQty AS SELECT AVG(CAST(Qty AS FLOAT)) FROM Items
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT AVG(CAST(Qty AS REAL)) FROM Items;
```

**独立编写的 SQLite 基准**

```sql
AS SELECT AVG(CAST(Qty AS REAL)) FROM Items;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[AverageQty]

AS
BEGIN
SET NOCOUNT ON;

SELECT AVG(CAST(CAST(Qty AS FLOAT) AS FLOAT)) FROM Items;;
END;
```

### 17. LengthCheck

忽略尾随空格后长度为 3。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.LengthCheck AS SELECT LEN(N'ABC  ')
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT (length(rtrim(('ABC  '), ' ')));
```

**独立编写的 SQLite 基准**

```sql
AS SELECT length(rtrim('ABC  '));
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[LengthCheck]

AS
BEGIN
SET NOCOUNT ON;

SELECT (CASE WHEN RTRIM(N'ABC  ') IS NULL THEN NULL ELSE LEN(CONCAT(CAST(RTRIM(N'ABC  ') AS NVARCHAR(MAX)), N'#')) - 1 END);;
END;
```

### 18. RoundAmount

金额舍入为 12.35。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.RoundAmount AS SELECT ROUND(CAST(12.345 AS decimal(10,3)),2)
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT round((round((12.345) * 1.0000000000001, 3)) * 1.0000000000001, 2);
```

**独立编写的 SQLite 基准**

```sql
AS SELECT ROUND(12.345,2);
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[RoundAmount]

AS
BEGIN
SET NOCOUNT ON;

SELECT ROUND(12.345, 2);;
END;
```

### 19. NullFilter

可空筛选，默认返回两条的计数。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.NullFilter @code nvarchar(10)=NULL AS SELECT COUNT(*) FROM Items WHERE @code IS NULL OR Code=@code
```

**正向生成的 SQLite 定义**

```sql
@code NVARCHAR(10) = NULL
AS
SELECT COUNT(*) FROM Items WHERE @code IS NULL OR Code = @code;
```

**独立编写的 SQLite 基准**

```sql
@code TEXT=NULL AS SELECT COUNT(*) FROM Items WHERE @code IS NULL OR Code=@code;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[NullFilter]
@code NVARCHAR(MAX) = NULL
AS
BEGIN
SET NOCOUNT ON;

SELECT COUNT(*) FROM Items WHERE @code IS NULL OR Code = @code;;
END;
```

### 20. SubqueryUpdate

子查询更新，第二行数量变为 2。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.SubqueryUpdate AS UPDATE Items SET Qty=(SELECT MAX(K) FROM Codes) WHERE Id=2
```

**正向生成的 SQLite 定义**

```sql
AS
UPDATE Items SET Qty = ( SELECT MAX(K) FROM Codes ) WHERE Id = 2;
```

**独立编写的 SQLite 基准**

```sql
AS UPDATE Items SET Qty=(SELECT MAX(K) FROM Codes) WHERE Id=2;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[SubqueryUpdate]

AS
BEGIN
SET NOCOUNT ON;

UPDATE Items SET Qty = ( SELECT MAX(K) FROM Codes ) WHERE Id = 2;;
END;
```

### 21. WriteThenThrow

写入后报错，SQLite 基准撤销更新。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.WriteThenThrow AS UPDATE Items SET Qty=99; THROW 50001,'cancel',1
```

**正向生成的 SQLite 定义（部分转换，禁止用于业务）**

```sql
AS
-- PARTIAL: unsupported statements were skipped; review before relying on the results.
UPDATE Items SET Qty = 99;
-- UNSUPPORTED: Control flow, declarations or assignments require manual conversion; remaining statements were skipped.
-- THROW 50001 , 'cancel' , 1
```

**独立编写的 SQLite 基准**

```sql
AS UPDATE Items SET Qty=99; RAISE 'cancel';
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[WriteThenThrow]

AS
BEGIN
SET NOCOUNT ON;

IF @@TRANCOUNT <> 0 THROW 50002, N'Run outside an existing transaction.', 1;
BEGIN TRY
BEGIN TRANSACTION;
UPDATE Items SET Qty = 99;
ROLLBACK TRANSACTION;
THROW 50001, N'cancel', 1;
END TRY
BEGIN CATCH
IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
THROW;
END CATCH;
END;
```

### 22. JoinText

拼接文本，返回苹果-NA 和 Banana-B。按默认值调用。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.JoinText AS SELECT Label + N'-' + COALESCE(Code,N'NA') FROM Items ORDER BY Id
```

**正向生成的 SQLite 定义**

```sql
AS
SELECT (Label || '-' || COALESCE(Code, 'NA')) FROM Items ORDER BY Id;
```

**独立编写的 SQLite 基准**

```sql
AS SELECT Label || '-' || COALESCE(Code,'NA') FROM Items ORDER BY Id;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[JoinText]

AS
BEGIN
SET NOCOUNT ON;

SELECT CAST(Label AS NVARCHAR(MAX)) + CAST(N'-' AS NVARCHAR(MAX)) + CAST(COALESCE(Code, N'NA') AS NVARCHAR(MAX)) FROM Items ORDER BY Id;;
END;
```

### 23. GuardPass

合法数量通过，返回结果 2 和状态码 0。调用参数为 `n=2`。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.GuardPass @n int AS IF @n<1 RETURN 7; SELECT @n; RETURN 0
```

**正向生成的 SQLite 定义**

```sql
@n INTEGER
AS
IF @n < 1;
    RETURN 7;
END IF;
SELECT @n;
RETURN 0;
```

**独立编写的 SQLite 基准**

```sql
@n INTEGER AS IF @n<1; RETURN 7; END IF; SELECT @n; RETURN 0;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[GuardPass]
@n BIGINT
AS
BEGIN
SET NOCOUNT ON;

IF (CASE WHEN @n < 1 THEN 1 ELSE 0 END) = 1 BEGIN
RETURN ( 7 );
END
SELECT @n;
RETURN ( 0 );;
END;
```

### 24. Overdraw

库存不足，数量保持 21。调用参数为 `n=22`。

**T-SQL 源定义**

```sql
CREATE PROCEDURE dbo.Overdraw @n int AS UPDATE Items SET Qty=Qty-@n WHERE Id=1 AND Qty>=@n
```

**正向生成的 SQLite 定义**

```sql
@n INTEGER
AS
UPDATE Items SET Qty = Qty - @n WHERE Id = 1 AND Qty >= @n;
```

**独立编写的 SQLite 基准**

```sql
@n INTEGER AS UPDATE Items SET Qty=Qty-@n WHERE Id=1 AND Qty>=@n;
```

**反向生成的 T-SQL**

```sql
CREATE OR ALTER PROCEDURE [dbo].[Overdraw]
@n BIGINT
AS
BEGIN
SET NOCOUNT ON;

UPDATE Items SET Qty = Qty - @n WHERE Id = 1 AND Qty >= @n;;
END;
```
