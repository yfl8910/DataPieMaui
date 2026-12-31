# 存储过程存入 SQLite 数据库：详细方案

> 2026-12-31 已全部实施。用 3.1 版代码生成的文件夹验证过：存入数据库前后，运行结果没有差异。

2026-12-31 · 基于提交 `2205743`

## 目标

- 存储过程随 SQLite 文件一起复制、改名、备份和恢复。
- 组件提供列出、加载、创建、修改和删除存储过程的公开 API，主程序也使用同一套 API。
- 3.1 版转换得到的过程继续可用，原文件不删除。

不做：全局解析缓存、改名功能、权限、导入导出单个过程、新的存储过程语法。

## 需要你确认的 4 点

| 问题 | 建议 | 原因 |
|---|---|---|
| 旧过程何时存入数据库？ | 页面提供“存入数据库”按钮；首次新建、编辑或删除过程时也自动存入 | 打开数据库不应写入内容；修改时如果只存一个，其余过程会不再显示 |
| 编辑和删除后，旧内容怎么保留？ | 存入历史表，每个过程保留最近 10 份，本期不做界面，用 SQL 查询找回 | 与现在的 `.bak` 文件作用相同，且会随备份一起走 |
| 转换失败的过程是否存入？ | 不存，只在转换结果窗口列出 | 现在的失败文件里只有错误原因，没有原来的 SQL |
| 转换得到的过程能否修改参数？ | 允许，与自己编写的过程一样编辑 | 两者存成同样的文本后，不再需要区别对待 |

## 1. 数据库中的表

```sql
CREATE TABLE _datapie_procedures (
    name        TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
    definition  TEXT NOT NULL,             -- 完整定义：参数、AS、DECLARE 和语句
    note        TEXT,                      -- 转换说明，自己编写的为 NULL
    source      TEXT,                      -- 转换来源，例如 dbo.GetOrders
    modified_at TEXT NOT NULL,             -- UTC 时间
    format      INTEGER NOT NULL DEFAULT 1 -- 遇到更高的格式版本时拒绝读取
);

CREATE TABLE _datapie_procedure_history (
    id          INTEGER PRIMARY KEY,
    name        TEXT NOT NULL COLLATE NOCASE,
    definition  TEXT NOT NULL,
    replaced_at TEXT NOT NULL
);
```

- **只存完整文本，不存解析结果。** 参数和变量在加载时从文本解析，不会出现文本与参数信息不一致。
- **第一次写入时才建表。** 仅打开、列出或运行过程，不会改动数据库。
- **已有同名但结构不同的表时拒绝写入**，不改动用户的表。
- 名称不再受文件名限制，可以包含 `/`、`:` 等字符；不能为空，不能含控制字符，最长 128 个字符。

## 2. 从哪里读取

1. 有 `_datapie_procedures` 表时，只读这张表，忽略文件夹。
2. 没有这张表时，读取原来的 `StoredProcedures` 文件夹。

两边不合并，也不同步。删除全部过程后表仍保留，避免文件夹里的旧过程重新出现。

## 3. 公开 API

```csharp
public static class SQLiteProcedures
{
    IReadOnlyList<SQLiteProcedureInfo> List(DbConnection db, DbTransaction? transaction = null);
    SQLiteProcedure Load(DbConnection db, string name, DbTransaction? transaction = null);
    void Create(DbConnection db, string name, string definition, DbTransaction? transaction = null);
    void Alter(DbConnection db, string name, string definition, string? expected = null, DbTransaction? transaction = null);
    void Drop(DbConnection db, string name, string? expected = null, DbTransaction? transaction = null);
    int ImportFiles(DbConnection db, string databasePath, DbTransaction? transaction = null);
}

public sealed record SQLiteProcedureInfo(string Name, string? Note, string? Source, DateTime ModifiedAt);
```

使用示例：

```csharp
SQLiteProcedures.Create(db, "GetOrders", "@customer INT AS SELECT * FROM Orders WHERE CustomerId = @customer;");
SQLiteProcedures.Load(db, "GetOrders").Execute(db, new Dictionary<string, object?> { ["customer"] = 5 }, read: ...);
```

- 需要已打开的连接。不传事务时自己开启并提交；传入时由调用方提交或回滚。
- `Create` 和 `Alter` 保存前检查语法，并用 `EXPLAIN` 检查表和字段，不会执行语句。
- `expected` 是调用方看到的旧定义。传入后，如果定义已被别人修改，就拒绝保存或删除。
- `SQLiteProcedure` 增加 `Definition` 属性，并在对象内记住解析结果，重复执行时不再解析。
- 现有的 `SQLiteProcedure.Load(路径, 名称)` 和 `List(路径)` 保留，只用于读取旧文件。

错误沿用现有类型：名称已存在、写法有误或定义已被修改时抛出 `InvalidInputException`；找不到过程时抛出 `KeyNotFoundException`；数据库只读或被锁定时抛出驱动的 `DbException`。

## 4. 旧文件存入数据库

- 在一个事务中写入全部可用的过程，任何一个失败就全部撤销，继续使用文件夹。
- 转换失败的过程不写入，完成后告知跳过了几个。
- 原文件夹原样保留，3.1 版仍可打开旧内容。3.1 版不认识新表，会把它显示为普通表，也看不到之后的修改。

## 5. 主程序的变化

| 位置 | 变化 |
|---|---|
| 存储过程页 | 过程仍在文件夹中时，显示一行提示和“存入数据库”按钮，存入后消失 |
| 新建、编辑、复制、删除 | 操作方式不变，保存到数据库；删除提示不再提 `.bak` 文件 |
| 数据库对象、批量导出、SQL 提示 | 不显示两张内部表 |
| SQL Server 转 SQLite | 过程直接写入新数据库，不再生成文件夹；源库有同名表时拒绝转换 |
| SQLite 转 SQL Server | 从表中读取过程，跳过两张内部表 |
| 备份 | 代码不变，自动包含过程 |
| 恢复 | 当前数据库有内部表、备份中没有时，先提示再继续 |
| 只读数据库 | 可以列出和运行查询类过程，不能存入或修改 |

提示文字草稿：

> 这些存储过程保存在数据库旁的文件夹中，备份不会包含它们。　[存入数据库]

> 这个备份中没有存储过程。恢复后，当前数据库中的 5 个存储过程将不再显示，可从恢复前的备份找回。

转换到新文件时始终建立内部表，即使没有过程。否则目标位置旧文件夹中的过程会被误认为属于新数据库。

## 6. 实施步骤

| 步骤 | 内容 | 完成标志 |
|---|---|---|
| 1 | 组件：两张表、6 个 API、对象内缓存 | 两种驱动的组件测试通过，加密库通过 |
| 2 | 主程序改用新 API，隐藏内部表 | 现有全部测试通过，对象列表和导出中没有内部表 |
| 3 | 旧文件存入、恢复提醒、两种方向的转换 | 用 3.1 格式的文件夹完成存入、编辑、备份、恢复和再次转换 |
| 4 | 界面实测，更新中英文说明和更新日志 | 按说明操作一遍，结果一致 |

每一步单独提交。第 1 步不影响主程序，可以先验收 API。

## 7. 重点测试

- 新建过程后备份、改名、复制和恢复，过程内容一致，可以运行。
- 存入过程中途失败，数据库没有内部表，文件夹仍可使用。
- 两个连接同时修改同一过程，后保存的一方被拒绝。
- 调用方回滚事务后，过程没有改变。
- 数据库只读、被锁定、带密码时，提示准确。
- 用户已有同名表时，数据不变。
- 转换得到的过程存入前后，参数、默认值、返回结果和修改的行数一致。

## 已验证

- 不带密码和带密码的数据库，备份和恢复都会带上内部表；恢复没有该表的旧备份后，表会消失。
- 目前内部表会出现在对象列表中，需要按方案隐藏。
- 用 8 个转换得到的过程比较了“原结构”和“完整文本重新解析”：6 个完全一致；另 2 个内部写法不同，从代码看结果应相同，还需在第 3 步实际运行确认。
- 3.1 版只支持转换和编辑语句，没有新建过程的功能，因此只需兼容转换得到的文件。

## 主要风险

- **旧过程转成文本后结果改变。** 用现有转换测试逐个比较运行结果，不一致就不存入。
- **新旧版本混用。** 3.1 版看不到存入后的修改，在更新说明中写明。
- **来自他人的数据库可能带有过程。** 与现在一样，只有用户点击运行才会执行，运行前可以查看定义。
