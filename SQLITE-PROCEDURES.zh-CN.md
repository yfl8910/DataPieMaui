# SQLite 存储过程使用说明

[用户操作指南](USER-GUIDE.zh-CN.md) | [项目说明](README.zh-CN.md)

SQLite 没有原生的存储过程。DataPie 将定义保存在数据库文件中，支持参数、变量和条件判断。你可以在 DataPie 中运行，也可以在 .NET 程序中通过 [独立组件](DataPie.SQLite.Procedures/README.md) 调用。普通 SQLite 客户端无法直接用 `CALL` 执行。

适合用来做这些事：每天重复执行的几条 SQL、需要填条件的查询、必须“要么全部完成、要么都不改”的数据处理。

**目录**

1. [快速开始](#1-快速开始)
2. [语法说明](#2-语法说明)
3. [案例](#3-案例)
4. [从 SQL Server 写法改过来](#4-从-sql-server-写法改过来)
5. [容易出错的地方](#5-容易出错的地方)
6. [常见提示和解决办法](#6-常见提示和解决办法)
7. [保存位置、备份和修改历史](#7-保存位置备份和修改历史)
8. [跨库导入导出](#8-跨库导入导出)

## 1. 快速开始

下面的查询需要 `产品` 表。使用空数据库时，请先运行[第 3 节](#3-案例)开头的建表和插入语句。

1. 连接 SQLite 数据库，打开 **数据库对象**。
2. 点击 **存储过程** 分类旁的 **+ 新建**，填写名称，例如 `低库存产品`。
3. 填写内容。第一行 `CREATE PROCEDURE …` 会自动生成，不用写：

   ```sql
   AS
   SELECT 编号, 名称, 库存 FROM 产品 WHERE 库存 < 10;
   ```

4. 点击 **创建** 或按 `Ctrl+S`。如需先核对完整语句，可点击 **预览 SQL**。创建时会检查语法、表名、字段名和变量名，但不会运行。
5. 选中新建的存储过程，点击 **运行**。

以后可以这样使用：

| 要做什么 | 怎么操作 |
|---|---|
| 修改 | **查看定义 → 编辑**，修改后点击 **保存更改**。需要对比差异时先点 **预览更改** |
| 以它为起点再写一个 | **更多 → 复制为新存储过程…**，修改名称或正文后点击 **创建副本**。原过程保持不变 |
| 删除 | **更多 → 删除存储过程…** |
| 一次运行多个 | 在 **存储过程** 页勾选无参数或只有输出参数的过程，可调整顺序并保存为方案。含输入参数的过程即使有默认值也需单独运行 |
| 把结果导出到 Excel | 运行后在结果窗口点击 **导出结果到 Excel** |

## 2. 语法说明

### 2.1 整体结构

```text
    参数（可以没有）
AS
DECLARE 变量（可以没有，必须紧跟在 AS 后面）;

语句;
语句;
```

- **每条语句都以分号结尾**，包括 `IF 条件;`、`ELSE;` 和 `END IF;`。
- 不需要写 `BEGIN` 和 `END`。
- 注释可以用 `-- 单行` 或 `/* 多行 */`。
- 名称和字段可以用中文；含空格等特殊字符时用双引号，例如 `"订单 明细"`。

### 2.2 参数

写在 `AS` 前面，用逗号隔开：

```text
    @分类 TEXT,                  -- 没有默认值，运行时必须填写
    @最低库存 INTEGER = 10,      -- 有默认值
    @关键字 TEXT = '',
    @开始日期 DATE = NULL
AS
```

- 默认值只能是固定值：数字、`'文本'`、`'2026-01-31'` 这样的日期或 `NULL`，不能写计算或函数。
- 文本里的单引号要写两个：`'it''s'`。
- 在参数类型或默认值后加 `OUTPUT` 或 `OUT` 可返回单个值，例如 `@total DECIMAL(12,2) OUTPUT AS SET @total = 12.34;`。多行结果仍用 `SELECT`。

省略有默认值的参数时使用默认值。显式传入 `NULL` 会覆盖默认值。即使参数要求提供，也应在写入前用 `IS NULL` 检查不允许为空的值。

批量运行时，输出参数以声明的默认值开始，未声明默认值时从 `NULL` 开始。可在运行消息中查看输出值和显式返回的状态码，包括 `RETURN 0;`。

常用类型：

| 类型 | 用于 | 说明 |
|---|---|---|
| `INTEGER` | 整数、编号、数量 | 也可写 `INT`、`BIGINT` |
| `REAL` | 比例、测量值 | 浮点近似值。需要精确到分的金额可用整数分保存，见案例 12 |
| `DECIMAL(10,2)` | 需要按位数舍入的数 | 先四舍五入到两位小数，再检查总位数。超出范围会报 `DP2003` |
| `TEXT` | 文字 | 不限长度 |
| `NVARCHAR(50)` | 限制长度的文字 | 超出的部分会被截掉 |
| `DATE` | 日期 | 填写 `2026-01-31` |
| `DATETIME` | 日期和时间 | 填写 `2026-01-31 08:30:00` |
| `BIT` | 是 / 否 | `1` 或 `0` |
| `BLOB` | 二进制 | 应用参数窗口不支持输入，请通过 .NET 组件传入 `byte[]` |

### 2.3 变量

用 `DECLARE` 声明，**全部放在 `AS` 后面、其他语句前面**：

```sql
DECLARE @数量 INTEGER = 0;
DECLARE @合计 REAL, @名称 TEXT;
DECLARE @现在 DATETIME = GETDATE();
DECLARE @去年 INTEGER = YEAR(GETDATE()) - 1;
```

没有写初始值的变量是 `NULL`。初始值可以是固定值、`GETDATE()`、`YEAR(GETDATE())`、`MONTH(GETDATE())`、`DAY(GETDATE())`，或者前面声明过的同类型数字变量，后面还可以加减整数。更复杂的计算请先声明，再用 `SET` 赋值。

赋值有两种写法：

```sql
-- 计算一个值
SET @合计 = @单价 * @数量;

-- 从查询取值，可以一次取多个，个数要与查询的列数一致
SET (@名称, @库存) = SELECT 名称, 库存 FROM 产品 WHERE 编号 = @产品编号;
```

值会转换为变量声明的类型，例如文本 `'5'` 存入 `INTEGER` 变量后是数字 5，2.7 会舍去小数变成 2。无法转换时（例如把 `'abc'` 存入 `INTEGER`）停止运行，并撤销所有修改。

第二种写法有两条规则：

- 查询**没有找到数据时，变量保持原来的值**。所以常把初始值设为 `NULL` 或 `0`，之后用来判断是否找到。
- 查询返回多行时，取**最后一行**。

> 不能用 SQL Server 的 `SELECT @a = …` 赋值。SQLite 会把它当成比较，所以程序会拒绝保存并提示改写。

### 2.4 条件判断

```sql
IF @库存 >= @数量;
    UPDATE 产品 SET 库存 = 库存 - @数量 WHERE 编号 = @产品编号;
ELSE;
    SELECT '库存不足' AS 结果;
END IF;
```

- 每个 `IF` 都要有 `END IF;`，`ELSE;` 可以省略。`IF` 可以嵌套。
- 条件可以用 `AND`、`OR`、`IS NULL`、`IN`、`EXISTS (SELECT …)` 等。
- 条件的结果是 `NULL` 时按“不成立”处理，例如 `@a = 1` 中的 `@a` 是 `NULL`。判断空值请用 `@a IS NULL`。
- 没有 `ELSE IF`，请在 `ELSE;` 里再写一个 `IF`，见[案例 6](#案例-6多级判断会员折扣)。

### 2.5 提前结束和主动报错

`RETURN;` 立即结束过程。`RETURN 0;` 或 `RETURN @code;` 还可返回一个 32 位整数。**返回非零也不会撤销前面的修改**，需要撤销时请用 `RAISE`。

`RAISE` 报错并停止，**同时撤销过程的所有修改**。后面写提示文字，也可以用 `||` 拼接变量：

```sql
IF @库存 < @数量;
    RAISE '库存不足，现有 ' || @库存;
END IF;
```

只想说明原因、不算出错时用 `SELECT` 加 `RETURN;`，需要撤销或让调用方知道失败时用 `RAISE`。

### 2.6 可以使用的语句

`SELECT`、`INSERT`、`UPDATE`、`DELETE`、`REPLACE`、`WITH`，以及上面的 `SET`、`IF`、`RETURN`、`RAISE`。

不支持：循环、游标、临时表、建表和改表、`PRINT`、调用其他存储过程、手动控制事务。需要逐行处理时，通常可以改成一条 `UPDATE` 或 `INSERT … SELECT`。

### 2.7 失败时会怎样

在 DataPie 中，**每个过程单独使用一个事务**。语句出错、执行 `RAISE` 或中途取消时，当前过程的修改会撤销。语句错误提示会指出定义中的行号和出错语句。

批量运行遇到错误或取消时会停止，先前已提交的过程仍然生效。非零 `RETURN` 会正常提交并继续下一项。若几步修改必须一起成功或一起撤销，请写在同一个过程中，并用 `RAISE` 报告失败。

## 3. 案例

案例 1 至 11 使用下面这组数据。请在新建的空数据库中打开 **SQL 查询** 页，运行下面的 SQL。示例结果以初始数据为准，运行调价、下单等写入操作后，后续查询结果可能不同。案例 12 无需建表。

<!-- 建表 -->
```sql
CREATE TABLE 产品 (
    编号 INTEGER PRIMARY KEY,
    名称 TEXT NOT NULL,
    分类 TEXT,
    单价 REAL,
    库存 INTEGER NOT NULL DEFAULT 0 CHECK (库存 >= 0),
    更新时间 DATETIME
);
CREATE TABLE 订单 (
    编号 INTEGER PRIMARY KEY,
    产品编号 INTEGER,
    客户 TEXT,
    数量 INTEGER,
    金额 REAL,
    下单时间 DATETIME
);
CREATE TABLE 历史订单 (
    编号 INTEGER PRIMARY KEY,
    产品编号 INTEGER,
    客户 TEXT,
    数量 INTEGER,
    金额 REAL,
    下单时间 DATETIME
);
CREATE TABLE 日报 (
    日期 TEXT PRIMARY KEY,
    订单数 INTEGER,
    金额 REAL
);
CREATE TABLE 导入产品 (
    编号 INTEGER,
    名称 TEXT,
    分类 TEXT,
    单价 REAL
);

INSERT INTO 产品 (编号, 名称, 分类, 单价, 库存) VALUES
    (1, '苹果', '水果', 5.0, 100),
    (2, '香蕉', '水果', 3.5, 8),
    (3, '牛奶', '饮品', 12.0, 40),
    (4, '果汁', '饮品', 9.9, 0);
INSERT INTO 订单 (编号, 产品编号, 客户, 数量, 金额, 下单时间) VALUES
    (1, 1, '张三', 10, 50.0, '2025-03-01 09:00:00'),
    (2, 3, '李四', 2, 24.0, '2026-01-05 10:30:00'),
    (3, 1, '张三', 4, 20.0, '2026-01-05 15:00:00'),
    (4, 2, '王五', 6, 21.0, '2026-01-06 08:20:00');
INSERT INTO 导入产品 VALUES
    (3, '牛奶', '饮品', 13.0),
    (5, '面包', '烘焙', 8.0);
```

### 案例 1：没有参数的查询

列出库存不多的产品，少的排在前面。

名称：`低库存产品`

```sql
AS
SELECT 编号, 名称, 库存
FROM 产品
WHERE 库存 < 10
ORDER BY 库存;
```

结果：果汁（0）、香蕉（8）。没有参数的过程可以在 **存储过程** 页和其他过程一起运行。

### 案例 2：条件可填可不填的查询

分类和关键字都可以不填，不填就不限制。

名称：`查询产品`

```sql
    @分类 TEXT = NULL,
    @关键字 TEXT = '',
    @最低单价 REAL = 0
AS
SELECT 编号, 名称, 分类, 单价, 库存
FROM 产品
WHERE (@分类 IS NULL OR 分类 = @分类)
  AND 名称 LIKE '%' || @关键字 || '%'
  AND 单价 >= @最低单价
ORDER BY 编号;
```

要点：

- `@分类 IS NULL OR …` 是“可选条件”的标准写法。
- SQLite 用 `||` 连接文字，不能用 `+`。

运行示例：`@分类 = 水果`、`@最低单价 = 4`，只返回苹果。

### 案例 3：按日期范围统计

统计一段时间内每种产品的销售情况，开始和结束当天都包括在内。

名称：`销售统计`

```sql
    @开始日期 DATE,
    @结束日期 DATE
AS
SELECT p.名称,
       COUNT(*) AS 订单数,
       SUM(o.数量) AS 销量,
       ROUND(SUM(o.金额), 2) AS 销售额
FROM 订单 AS o
JOIN 产品 AS p ON p.编号 = o.产品编号
WHERE date(o.下单时间) BETWEEN date(@开始日期) AND date(@结束日期)
GROUP BY p.编号, p.名称
ORDER BY 销售额 DESC;
```

要点：比较日期时，**两边都用 `date(…)` 包起来**，否则可能漏掉第一天或最后一天的数据，原因见[第 5 节](#5-容易出错的地方)。

运行示例：`2026-01-05` 到 `2026-01-06`，返回牛奶 24、香蕉 21、苹果 20。

### 案例 4：批量修改并返回结果

按百分比调整某个分类的单价，并记录修改时间。

名称：`调整单价`

```sql
    @分类 TEXT,
    @涨幅 REAL            -- 百分比，10 表示涨 10%，-5 表示降 5%
AS
DECLARE @现在 DATETIME = GETDATE();
DECLARE @个数 INTEGER = 0;

SET (@个数) = SELECT COUNT(*) FROM 产品 WHERE 分类 = @分类;

IF @个数 = 0 OR @涨幅 IS NULL OR @涨幅 <= -100;
    SELECT '没有修改：分类不存在，或涨幅不正确' AS 结果;
    RETURN;
END IF;

UPDATE 产品
SET 单价 = ROUND(单价 * (1 + @涨幅 / 100), 2),
    更新时间 = @现在
WHERE 分类 = @分类;

SELECT '已调整 ' || @个数 || ' 个产品' AS 结果;
SELECT 名称, 单价 FROM 产品 WHERE 分类 = @分类;
```

要点：先检查，再修改。检查不通过时用 `SELECT` 说明原因，然后 `RETURN;`。

运行示例：`@分类 = 水果`、`@涨幅 = 10`，苹果变为 5.5，香蕉变为 3.85。

### 案例 5：下单并扣减库存

多步操作要么全部成功、要么都不改，这是存储过程最有用的地方。

名称：`下单`

```sql
    @产品编号 INTEGER,
    @客户 TEXT,
    @数量 INTEGER = 1
AS
DECLARE @名称 TEXT = NULL;
DECLARE @单价 REAL = 0;
DECLARE @库存 INTEGER = 0;
DECLARE @现在 DATETIME = GETDATE();

-- 一次取出三个值；找不到产品时 @名称 仍是 NULL
SET (@名称, @单价, @库存) = SELECT 名称, 单价, 库存 FROM 产品 WHERE 编号 = @产品编号;

IF @名称 IS NULL;
    SELECT '没有这个产品' AS 结果;
    RETURN;
END IF;

IF @单价 IS NULL;
    SELECT '请先填写产品单价' AS 结果;
    RETURN;
END IF;

IF @数量 IS NULL OR @数量 <= 0 OR @数量 > @库存;
    SELECT '数量不正确或库存不足，' || @名称 || '现有 ' || @库存 AS 结果;
    RETURN;
END IF;

UPDATE 产品 SET 库存 = 库存 - @数量, 更新时间 = @现在 WHERE 编号 = @产品编号;
INSERT INTO 订单 (产品编号, 客户, 数量, 金额, 下单时间)
VALUES (@产品编号, @客户, @数量, ROUND(@单价 * @数量, 2), @现在);

SELECT '下单成功' AS 结果, last_insert_rowid() AS 订单编号, ROUND(@单价 * @数量, 2) AS 金额;
```

要点：

- `last_insert_rowid()` 返回刚刚插入的编号。
- 如果插入订单失败，前面扣减的库存也会恢复。
- 表上的 `CHECK (库存 >= 0)` 是第二道保险：即使忘了检查，库存也不会变成负数，过程会报错并撤销全部修改。

运行示例：`@产品编号 = 3`、`@客户 = 赵六`、`@数量 = 5`，下单成功，金额 60，牛奶库存从 40 变为 35。`@产品编号 = 4` 时提示库存不足。

### 案例 6：多级判断（会员折扣）

根据客户的累计消费计算折扣。

名称：`会员折扣`

```sql
    @客户 TEXT,
    @原价 REAL
AS
DECLARE @累计 REAL = 0;
DECLARE @折扣 REAL = 1;
DECLARE @等级 TEXT = '普通';

SET (@累计) = SELECT COALESCE(SUM(金额), 0) FROM 订单 WHERE 客户 = @客户;

IF @累计 >= 100;
    SET @折扣 = 0.8;
    SET @等级 = '金卡';
ELSE;
    IF @累计 >= 50;
        SET @折扣 = 0.9;
        SET @等级 = '银卡';
    END IF;
END IF;

SELECT @客户 AS 客户, @累计 AS 累计消费, @等级 AS 等级, ROUND(@原价 * @折扣, 2) AS 折后价;
```

要点：

- 里面和外面的 `IF` 各有一个 `END IF;`。
- 没有记录时 `SUM` 返回 `NULL`，用 `COALESCE(…, 0)` 换成 0。
- 只是选一个值时，用 `CASE` 更短：`SET @折扣 = CASE WHEN @累计 >= 100 THEN 0.8 WHEN @累计 >= 50 THEN 0.9 ELSE 1 END;`

运行示例：`@客户 = 张三`、`@原价 = 200`，累计 70，银卡，折后价 180。

### 案例 7：有则更新，无则新增

保存一个产品：编号已存在就更新，不存在就新增。

名称：`保存产品`

```sql
    @编号 INTEGER,
    @名称 TEXT,
    @分类 TEXT = NULL,
    @单价 REAL = 0
AS
DECLARE @现在 DATETIME = GETDATE();

INSERT INTO 产品 (编号, 名称, 分类, 单价, 更新时间)
VALUES (@编号, @名称, @分类, @单价, @现在)
ON CONFLICT (编号) DO UPDATE SET
    名称 = excluded.名称,
    分类 = COALESCE(excluded.分类, 分类),
    单价 = excluded.单价,
    更新时间 = excluded.更新时间;

SELECT * FROM 产品 WHERE 编号 = @编号;
```

要点：

- `ON CONFLICT (编号)` 要求 `编号` 是主键或有唯一约束。
- `excluded.` 表示本来要插入的新值。这里没有填分类时保留原来的分类。
- 库存没有出现在语句里，所以更新时不会被改动。

### 案例 8：合并导入的数据

先把 Excel 导入 `导入产品` 表，再用这个过程合并到正式表。

名称：`合并导入产品`

```sql
AS
DECLARE @更新 INTEGER = 0;
DECLARE @新增 INTEGER = 0;
DECLARE @重复 INTEGER = 0;
DECLARE @现在 DATETIME = GETDATE();

SET (@重复) = SELECT COUNT(*) - COUNT(DISTINCT 编号) FROM 导入产品;
IF @重复 > 0;
    SELECT '有重复或空的编号，没有合并' AS 结果;
    SELECT 编号, COUNT(*) AS 次数 FROM 导入产品 GROUP BY 编号 HAVING COUNT(*) > 1 OR 编号 IS NULL;
    RETURN;
END IF;

SET (@更新) = SELECT COUNT(*) FROM 导入产品 WHERE 编号 IN (SELECT 编号 FROM 产品);
SET (@新增) = SELECT COUNT(*) FROM 导入产品 WHERE 编号 NOT IN (SELECT 编号 FROM 产品);

UPDATE 产品
SET 名称 = d.名称, 分类 = d.分类, 单价 = d.单价, 更新时间 = @现在
FROM 导入产品 AS d
WHERE d.编号 = 产品.编号;

INSERT INTO 产品 (编号, 名称, 分类, 单价, 更新时间)
SELECT 编号, 名称, 分类, 单价, @现在
FROM 导入产品
WHERE 编号 NOT IN (SELECT 编号 FROM 产品);

DELETE FROM 导入产品;

SELECT @更新 AS 更新个数, @新增 AS 新增个数;
```

结果：更新 1 个（牛奶），新增 1 个（面包）。中途出错时，正式表和导入表都不变，改好后可以重新运行。

### 案例 9：归档旧数据

把指定天数以前的订单移到历史表。

名称：`归档订单`

```sql
    @保留天数 INTEGER = 365
AS
DECLARE @截止日期 TEXT = NULL;
DECLARE @个数 INTEGER = 0;

IF @保留天数 IS NULL OR @保留天数 < 30;
    SELECT '至少保留 30 天' AS 结果;
    RETURN;
END IF;

SET @截止日期 = date('now', 'localtime', '-' || @保留天数 || ' days');
SET (@个数) = SELECT COUNT(*) FROM 订单 WHERE date(下单时间) < @截止日期;

INSERT INTO 历史订单 (编号, 产品编号, 客户, 数量, 金额, 下单时间)
SELECT 编号, 产品编号, 客户, 数量, 金额, 下单时间 FROM 订单 WHERE date(下单时间) < @截止日期;
DELETE FROM 订单 WHERE date(下单时间) < @截止日期;

SELECT @截止日期 AS 截止日期, @个数 AS 归档个数;
```

要点：

- 截止日期只计算一次，保证“插入”和“删除”处理的是同一批数据。
- 会删除数据的过程，第一次运行前请先[备份数据库](USER-GUIDE.zh-CN.md#备份-sqlite-数据库)。

### 案例 10：生成日报

计算某一天的汇总，重复运行也不会产生重复记录。不填日期时统计昨天。

名称：`生成日报`

```sql
    @日期 DATE = NULL
AS
DECLARE @统计日 TEXT = NULL;

SET @统计日 = COALESCE(date(@日期), date('now', 'localtime', '-1 day'));

REPLACE INTO 日报 (日期, 订单数, 金额)
SELECT @统计日, COUNT(*), ROUND(COALESCE(SUM(金额), 0), 2)
FROM 订单
WHERE date(下单时间) = @统计日;

SELECT * FROM 日报 WHERE 日期 = @统计日;
```

运行示例：`@日期 = 2026-01-05`，返回 2 个订单，金额 44。

### 案例 11：一次返回多个结果

一个过程可以有多个 `SELECT`，每个结果单独显示。点击 **导出结果到 Excel** 时，每个结果是一张工作表，适合做固定报表。

名称：`经营概览`

```sql
AS
-- 1. 总体情况
SELECT COUNT(*) AS 订单数, ROUND(SUM(金额), 2) AS 销售额, COUNT(DISTINCT 客户) AS 客户数
FROM 订单;

-- 2. 每月销售额和累计
WITH 月度 AS (
    SELECT strftime('%Y-%m', 下单时间) AS 月份, SUM(金额) AS 金额
    FROM 订单
    GROUP BY 1
)
SELECT 月份, 金额, SUM(金额) OVER (ORDER BY 月份) AS 累计金额
FROM 月度
ORDER BY 月份;

-- 3. 客户排名
SELECT RANK() OVER (ORDER BY SUM(金额) DESC) AS 名次, 客户, SUM(金额) AS 消费金额
FROM 订单
GROUP BY 客户
ORDER BY 名次, 客户;
```

### 案例 12：用输出参数返回金额，用状态码说明结果

名称：`计算金额`

```sql
    @数量 INTEGER,
    @单价分 INTEGER,
    @总额分 INTEGER OUTPUT
AS
SET @总额分 = NULL;
IF @数量 IS NULL OR @数量 <= 0 OR @单价分 IS NULL OR @单价分 < 0;
    RETURN 7;
END IF;
IF @单价分 > 9223372036854775807 / @数量;
    RETURN 8;
END IF;
SET @总额分 = @数量 * @单价分;
RETURN 0;
```

输入数量 `3`、单价 `125` 分，得到 `@总额分 = 375` 和状态码 `0`。数量为 `0` 时返回 `7`，乘积超过 64 位有符号整数范围时返回 `8`，两种情况下总额均为 `NULL`。这里的状态码由示例自行约定。

## 4. 从 SQL Server 写法改过来

| SQL Server | SQLite 存储过程 |
|---|---|
| `SELECT @a = 列 FROM 表` | `SET (@a) = SELECT 列 FROM 表;` |
| `IF 条件 BEGIN … END ELSE BEGIN … END` | `IF 条件; … ELSE; … END IF;` |
| `SELECT TOP 10 …` | `SELECT … LIMIT 10` |
| `ISNULL(a, b)` | `IFNULL(a, b)` 或 `COALESCE(a, b)` |
| `'a' + 'b'` | `'a' \|\| 'b'` |
| `LEN(a)` | `length(rtrim(a))` 可忽略末尾的普通空格。直接用 `length(a)` 会计入这些空格 |
| `SUBSTRING(a, 1, 3)` | `substr(a, 1, 3)` |
| `CHARINDEX('b', a)` | `instr(a, 'b')` |
| `CONVERT(varchar(10), 日期, 120)` | `strftime('%Y-%m-%d', 日期)` |
| `YEAR(日期)`（在语句中） | `CAST(strftime('%Y', 日期) AS INTEGER)` |
| `DATEADD(day, 7, 日期)` | `date(日期, '+7 days')` |
| `DATEDIFF(day, a, b)` | `julianday(date(b)) - julianday(date(a))` |
| `GETDATE()`（在语句中） | `datetime('now', 'localtime')`，或先声明为变量 |
| `SCOPE_IDENTITY()` | `last_insert_rowid()` |
| `MERGE` | 按唯一键新增或更新时可用 `INSERT … ON CONFLICT … DO UPDATE`。删除等其他分支需另写语句 |
| `PRINT '消息'` | `SELECT '消息' AS 结果;` |
| `RAISERROR` / `THROW` | `RAISE '原因';` |

在 **数据库迁移** 页可以尝试自动转换存储过程。转换器支持 `OUTPUT`、`OUT` 和返回整数常量或变量的 `RETURN`。遇到无法转换的返回表达式时，过程会被跳过。请查看迁移报告中的跳过原因，再按上表手动调整。检查通过后，仍需在测试库对比结果集、输出参数、状态码和实际写入的数据。

## 5. 容易出错的地方

- **部分转换后仍有写入语句。** 如果定义中保留了 `-- UNSUPPORTED:` 迁移注释，运行时会在第一条语句前阻止整个写入过程。请对照源过程补全逻辑，再移除标记并重新测试。只读过程可执行，但查询结果可能不完整。参见[双向转换案例](PROCEDURE-ROUNDTRIP.zh-CN.md)。

- **日期比较漏掉当天。** SQLite 按文本比较日期，`2026-01-05` 和 `2026-01-05 00:00:00` 不相等。`DATE` 参数和变量只有日期；在 DataPie 从 SQL Server 迁移的数据库中则带 `00:00:00`，与迁移后的日期列一致（3.1 版及更早版本迁移的数据库除外）。如果列里有时间，或者不确定保存的形式，请两边都写成 `date(…)`。
- **`'now'` 是标准时间，不是本地时间。** 例如北京时间比它快 8 小时，请写成 `datetime('now', 'localtime')`。`GETDATE()` 是本地时间，但只能用在 `DECLARE` 中，变量类型用 `DATE` 或 `DATETIME`。
- **小数连接成文字时格式会变。** `REAL` 和 `DECIMAL` 参数的值是 10 时，`'单价：' || @单价` 显示为 `单价：10.0`。需要固定两位小数时请写成 `printf('%.2f', @单价)`。SQLite 的小数只有约 15 位有效数字。
- **整数相除没有小数。** `5 / 2` 等于 `2`，请写成 `5 / 2.0` 或 `5 * 1.0 / 2`。
- **`NULL` 会让整个结果变成 `NULL`。** 例如 `'现有 ' || @库存` 中的 `@库存` 是 `NULL` 时，什么都不显示。请用 `COALESCE(@库存, 0)`。
- **两种赋值在没有数据时不一样。** `SET (@a) = SELECT …;` 保持原值，`SET @a = (SELECT …);` 变为 `NULL`。
- **忘记写 `WHERE`。** `UPDATE` 和 `DELETE` 没有 `WHERE` 会影响整张表。可以先把同样的条件写成 `SELECT` 核对。

## 6. 常见提示和解决办法

改过表或字段后，可在 **存储过程** 页点击 **检查全部**，找出引用了不存在的表或字段的过程。检查时不会运行它们。

| 提示 | 解决办法 |
|---|---|
| 请在参数后面写 AS，没有参数时以 AS 开头 | 在语句前面加一行 `AS` |
| 没有参数或变量 @x | 检查拼写，或在 `AS` 前添加参数、在 `AS` 后用 `DECLARE` 声明 |
| 请把 DECLARE 语句都放在 AS 后面 | 把所有 `DECLARE` 移到最前面，需要计算的值之后再用 `SET` |
| DECLARE 语句要以分号结尾 | 在 `DECLARE` 语句末尾加 `;` |
| 变量的初始值只支持固定值和 GETDATE() 等日期函数 | 先声明变量，再用 `SET` 赋值 |
| SQLite 会把 SELECT @x = … 当成比较，不会赋值 | 改为 `SET (@x) = SELECT …;` |
| 不需要 BEGIN 和 END | 改用 `IF 条件; … END IF;` |
| 脚本中的 IF 缺少 END IF; | 每个 `IF` 都要有一个 `END IF;` |
| `near "SELECT": syntax error`，并且用了 `IF` | 多半是 `IF 条件` 后面少了分号 |
| no such table / no such column | 检查表名和字段名，表必须先建好 |
| no such function | 这是 SQL Server 的函数，对照[第 4 节](#4-从-sql-server-写法改过来)改写 |
| 变量 @x 应为整数（数字、日期等），这个值无法转换 | 检查 `SET` 的值，或改用合适的变量类型，例如 `TEXT` |
| 查询返回的列数必须与变量个数一致 | `SET (…)` 中的变量个数要与 `SELECT` 的列数相同 |
| CHECK / UNIQUE constraint failed | 数据不符合表的规则，全部修改已撤销，检查填写的值 |

## 7. 保存位置、备份和修改历史

- 存储过程保存在数据库文件的 `_datapie_procedures` 表中，备份、复制、移动或改名数据库时会一起带走。这张表不显示在对象列表中，请在 DataPie 中修改存储过程，不要直接改表。
- 编辑或删除后，每个过程保留最近 10 份旧内容，相同的内容只保留一份。
- 查看定义时点击 **历史记录**，选择时间即可看到与当前内容的差异。点击 **恢复此内容** 后，恢复前的内容也会留在历史中。
- 找回已删除的过程：在 **存储过程** 页点击 **已删除**，选择后点击 **找回**。没有可找回的过程时不显示这个按钮。
- 恢复或找回前会检查表和字段是否存在，不存在时不会保存，可复制旧内容后自行修改。
- 恢复没有存储过程的旧备份时会先提示。当前的存储过程可从恢复前的备份找回。
- 3.1 版的存储过程保存在数据库旁的 `StoredProcedures` 文件夹中，仍可直接使用。在 **存储过程** 页点击 **存入数据库**，或第一次新建、编辑、删除时，会全部存入数据库，原文件保留不变。
- 其他 .NET 程序可以用 [DataPie.SQLite.Procedures](DataPie.SQLite.Procedures/README.md) 读取、修改和运行这些存储过程。
- 新保存的定义使用 `OUTPUT`、`OUT` 或带值的 `RETURN` 时采用格式 2，其余采用格式 1。已有定义不会被批量改写。共享数据库时，请先升级所有读写端，再保存格式 2 的过程。

## 8. 跨库导入导出

如果只需把过程复制到另一个 SQLite 数据库，可使用独立组件的 .NET API。导出内容只包含过程定义，不含业务表、数据或修改历史。请先准备目标表，并在运行外部过程前核对其中的写入和删除语句。

- **单个过程**可用 `Export` 导出为 JSON，再用 `Import` 导入。
- **多个过程**可用 `ExportAll` 导出到新目录。请一起复制 `manifest.json` 和对应的 SQL 文件。
- **导入前审核**可用 `PreviewImport` 查看定义和同名冲突，再用 `ApplyImport` 写入。默认遇到重名会取消整批导入，也可明确选择跳过、改名或替换。若出现 `DP3003`，说明目标定义已变化，请重新预览并核对差异。

完整调用示例见[独立组件文档](DataPie.SQLite.Procedures/README.md)。
