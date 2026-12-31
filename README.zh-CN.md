# DataPieMaui

[English](README.md) | 简体中文

DataPieMaui 是面向 Windows x64 的 SQL Server 和 SQLite 桌面工具，使用 .NET 11 和 .NET MAUI Blazor Hybrid 构建。可切换简体中文和英文，外观支持浅色、深色或跟随系统。

[用户指南](USER-GUIDE.zh-CN.md) · [SQLite 存储过程示例](SQLITE-PROCEDURES.zh-CN.md) · [更新说明](CHANGELOG.zh-CN.md) · [开发与运行要求](#开发与运行要求) · [回归检查](#回归检查)

> 本文对应当前 main 分支。使用 3.1.0 的用户可在更新说明的“未发布”部分查看版本差异，包括存储过程方案、结果导出及新建视图等功能。

## 快速开始

1. 在 **数据库连接** 中连接 SQL Server，或打开本地 SQLite 文件。初次查看现有数据时，建议开启只读模式。SQL Server 可使用只读账户进一步限制权限。
2. 打开 **SQL 查询**，输入 `SELECT 1 AS example`，按 **F5** 或 **Ctrl+Enter**。选中部分 SQL 时只运行选中内容。
3. 查询先显示前 100 行。超过 100 行时，点击 **加载完整结果** 后再搜索或导出。该操作会重新执行原 SQL，数据可能发生变化。
4. 导入 Excel 时，如果还没有目标表，先用 **从 Excel 建表** 审核并创建表结构。再到 **数据导入** 手动选择目标表，核对字段后导入。建表本身不会写入工作表数据。

## 功能概览

| 任务 | 操作与注意事项 |
| --- | --- |
| 查询与分析 | 使用可视化设计器关联表和视图，保存带参数的常用 SQL。一次运行最多查看 20 个结果。SQL Server 支持查看估计执行计划。 |
| 管理数据库对象 | 查看表结构、维护字段和索引，创建、复制或删除视图和存储过程。可将查询保存为视图，编辑已有定义时可核对差异。 |
| 编辑记录 | 选择表后点击 **查询并编辑**，分页查看、新增、修改或删除记录。查询预览只读。 |
| 导入数据 | 支持 XLSX、XLS、CSV 和 SQLite，文件夹批量导入支持 CSV 和 XLSX。高级选项默认开启 **低内存读取 XLSX**，检查字段和导入均使用 ExcelDataReader，取消勾选后改用 MiniExcel。 |
| 导出数据 | Excel 初始默认使用 **标准**，程序会记住后续选择。批量导出可按对象设置字段、筛选和行数上限，保存为当前数据库的方案。 |
| 运行存储过程 | 搜索过程，批量运行无参数过程，或单独填写参数执行。运行后可复制消息、导出结果。 |
| 备份与维护 | 在 **数据库对象** 页点击数据源旁的 **⋯ → 备份数据库**。SQLite 支持恢复和整理文件。SQL Server 支持服务器端备份、查看表空间、收缩日志及分批更新或删除。 |
| 迁移数据库 | SQL Server 转 SQLite 可迁移结构和数据。SQLite 转 SQL Server 仅生成结构和过程脚本，不复制数据，也不会自动执行。 |

> **备份 SQLite 存储过程** 时，请同时复制数据库旁的 `StoredProcedures\数据库文件名` 目录。脚本由 DataPie 管理，数据库文件的备份不包含这些脚本。


## 开发与运行要求

- Windows x64；项目声明的最低系统版本为 Windows 10 1809。
- 安装 `global.json` 指定的 .NET SDK `11.0.100`，以及匹配的 `maui-windows` 工作负载。如果 SDK 提示缺少 `maui-tizen`，请使用下面的命令安装 `maui-windows`。
- 当前目标框架为 `net11.0-windows10.0.19041.0`。MAUI Controls 和 Blazor WebView.Maui 使用 `11.0.20`。
- Microsoft Edge WebView2 Runtime。开发和发布版本都需要；缺少时原生宿主会显示安装提示。
- 首次还原依赖需要访问 NuGet。

项目当前仅面向 Windows。Visual Studio 必须支持 .NET 11 SDK。`global.json` 只选择已安装的 SDK，不负责安装。Visual Studio 通常使用系统目录 `C:\Program Files\dotnet` 下的 SDK，临时目录中的独立 SDK 不会自动被发现。

在仓库根目录执行：

```powershell
dotnet workload install maui-windows
dotnet restore DataPieMaui\DataPieMaui.csproj
dotnet build DataPieMaui\DataPieMaui.csproj -c Debug
dotnet build DataPieMaui\DataPieMaui.csproj -t:Run -c Debug
```

也可以在支持 .NET 11 和 MAUI 的 Visual Studio 中打开 `DataPieMaui.sln`，将 DataPieMaui 设为启动项目，选择 Windows Machine 运行。如果提示无法面向 .NET 11，请检查仓库根目录的 `dotnet --version` 和 `dotnet --list-sdks`，安装指定 SDK 及工作负载后重新启动 Visual Studio。

## 使用说明

### Connections：数据库连接

有已保存的连接时，页面先显示连接列表，点击 **连接** 即可进入；点击 **新建连接** 打开 SQL Server / SQLite 表单。没有已保存的连接时直接显示表单。

SQL Server 支持 Windows 或 SQL Server 身份验证。填写服务器和身份信息，点击 **Load databases** 选择数据库，再点击 **Connect and save**。

SQLite 支持使用默认加密参数的 SQLCipher 4 文件。密码框默认不显示，文件看起来已加密或勾选 **文件已加密，需要密码** 时才展开。密码只在当前会话内使用，不保存到连接配置；重新连接已保存的加密库时需再次输入。连接、查询、编辑和导出共享该凭据。此入口不修改现有文件的加密方式，也不创建加密库。

加密连接使用 `Microsoft.Data.Sqlite.Core` 与 `SQLitePCLRaw.bundle_e_sqlcipher 2.1.11`（包含 `provider.e_sqlcipher`、`batteries_v2` 和原生库）；普通 SQLite 保留原驱动。此 SQLCipher bundle 已被上游标记为停止维护，后续升级需验证新原生库的兼容性。

SQLite 提供两种操作：

- **Browse file → Connect and save**：打开已有数据库，并保存连接配置。
- **Create blank database and connect**：选择新 `.db` 文件的位置，创建有效的空白数据库并自动连接，不保存连接配置。

创建数据库使用只返回路径的保存对话框，不会提前生成占位文件。真正已存在的文件不会被覆盖；取消选择不影响当前连接。空白数据库创建后，可进入 **从 Excel 建表** 创建表。

在列表的 **更多** 中可编辑、查看连接详情或删除配置。**编辑** 可修改名称、SQLite 文件，或 SQL Server 的服务器、数据库和身份验证；密码留空则保留已保存的密码。保存时不测试连接，已打开的连接在重新连接后才使用新设置。已保存的 SQLite 连接打开失败时，该行会展开密码框，可输入密码后重试。删除连接配置不会删除数据库文件。

### SQL query：SQL 查询

SQL 查询页左侧显示可搜索的表与视图名称列表。双击名称生成 SELECT，在设计器模式下，点击名称旁的 **+** 或双击名称添加表。编辑器支持行号、语法高亮、格式化和 F5 或 Ctrl+Enter 运行查询；有选中内容时只运行选中的 SQL。输入时提示表、视图、字段和关键字，Ctrl+空格手动打开提示。更多菜单提供 SELECT、UPDATE、DELETE 模板、确认后执行 SQL和清空编辑器。查询结果可用时，在结果栏显示 Excel 和 CSV 快照导出按钮。

点击 **SQL 设计器** 可添加多个表或视图，勾选输出字段，设置别名、顺序、排序和 AND 筛选条件。拖动字段连接点到另一字段，或依次点击两个连接点，可建立关联，也可在关联区域选择字段。支持 INNER JOIN、LEFT JOIN 和多字段关联。设计器可直接预览前 100 行，结果显示在画布下方，可以收起；点击 **使用此 SQL** 后生成的 SQL 回填编辑器，替换已有 SQL 前需确认。切换编辑器或导航页面时保留当前结构下的设计草稿，重新连接或刷新数据库结构后重新设计。

可拖动表卡片标题调整画布，位置随设计草稿保留，也可使用 **自动排列**。关联以可点击连线显示，点击后设置左右字段、INNER／LEFT JOIN 或删除关联。添加表时按字段名和类型自动匹配唯一关联，例如 CustomerId 与 Customers.Id，或同名 SKU；自动匹配显示为蓝色线。多个候选或仅有 Id、Name 等通用同名字段时，使用手动关联。此匹配使用当前表的字段元数据。

表卡片支持搜索字段，以及仅显示已选字段；关联字段始终保留显示。输出字段、关联和筛选配置通过工具栏按钮按需打开侧边面板，关闭或按 Esc 返回画布。数据库对象页在当前数据库结构下记住所选对象、搜索词和列表收起状态，返回页面时重新读取所选对象的前 100 行。

查询结果直接显示在编辑器下方，支持列排序和全结果快照搜索。消息页显示错误和受影响行数。历史页显示当前数据库最近运行的 SQL，包括失败的语句，每个数据库最多保留 20 条，可搜索；默认以明文保存在本机，可取消保存。超过 100,000 字符的 SQL 不记入历史。可同时打开最多 10 个查询，各自保留 SQL 和结果；SQL 按数据库自动保留，也可打开和保存 `.sql` 文件。Excel 和 CSV 按钮导出当前快照；取消按钮可中止正在运行的查询。

- 预览仅显示前 100 条匹配记录；点击“搜索”按钮打开搜索对话框，点击“加载完整结果”并读取完成后可搜索完整查询结果，排序针对已显示的预览。
- 加载完整结果仍受原 SQL 中的 TOP 或 LIMIT 限制。
- “加载完整结果”会重新执行查询，数据可能与先前预览不同；Excel 和 CSV 导出使用已加载的完整结果。
- 结果表格只读；SQL editor 中的 SQL 可以修改数据库。

### Import data：数据导入

顶部卡片放置 **Target table、Query&Edit、Export template、Clear data**。下方白色卡片包含 **Import a file / Batch import** 两个 TAB，切换时只改变导入内容，并保留目标表、文件及文件夹路径。

**Import a file** 支持 XLSX、XLS、CSV，以及包含对应源表的 SQLite 数据库。SQL Server 普通导入和长度校验导入均将数字、日期时间、bit 目标列中的空字符串及纯空格转为 NULL，文本列保留原内容。没有适用默认值的 NOT NULL 列仍可能拒绝缺失值。SQLite 导入逐行重置参数类型，数字/日期目标列中的空字符串及纯空格转为 NULL；文本列保留空字符串和空格。NOT NULL 约束仍生效，文件导入失败会回滚，错误包含目标表名及数据行号。勾选 **Validate field lengths before importing** 可检查 SQL Server 目标字段长度，再点击 **Import file** 导入。SQL Server 导入遇到其他连接锁定数据时最多等待 10 分钟。

**Batch import** 顺序导入文件夹中的 CSV 和 XLSX，可选择是否进行字段长度校验。如果某个文件失败，已导入的数据会保留，状态信息指出失败文件。

**Query&Edit** 打开目标表的数据编辑标签页，**Export template** 导出只包含列结构的空白 Excel 模板。**Clear data** 经确认后清空数据，保留表结构。永久删除表位于“数据库对象”页的 **更多** 菜单。

### Batch export：批量导出

通过 **Tables / Views** TAB 选择对象，支持 Excel（标准、格式化导出或 MiniExcel）多工作表导出，以及每个对象一个文件的 CSV 导出。两个 TAB 的选择会保留；Select all 只作用于当前分类。CSV 同名文件覆盖前需要确认。**自定义导出…** 在弹出窗口中设置字段、筛选、行数、CSV 编码和带日期的文件名，并可保存为导出方案。

每个表或视图的 **Query data** 与导出勾选独立，复用查询结果标签页，不改变 SQL editor。视图旁的 **View definition** 按需读取 SQL 定义。

### Stored procedures：存储过程

无参数过程默认按勾选顺序执行。选中多个过程后，点击 **运行选中的存储过程**，在确认窗口内拖动、使用上下键或按名称排序。将所选过程和顺序保存为方案，下次可直接复用。

运行结束后可查看打印消息、失败及未执行的过程。每个结果最多预览 100 行。点击 **复制消息** 可保留运行记录，点击 **导出到 Excel** 可导出完整结果，每个结果单独占一张工作表。

SQLite 使用 DataPie 管理的脚本。可在 **数据库对象** 页新建过程，使用参数、局部变量和 IF/ELSE。变量赋值请使用 SET，避免使用 SELECT 赋值。详见 [SQLite 存储过程语法与案例](SQLITE-PROCEDURES.zh-CN.md)。

**SQL Server 参数执行**

SQL Server 分为 **Without parameters / With parameters** 两个 TAB。前者支持勾选和批量执行，后者为每个过程提供 **Run with parameters**。带默认值和 OUTPUT 参数也归入有参数分类，RETURN 值不参与分类。连接时只读取参数存在信息，打开执行窗口时再读取详细参数。外部修改签名后，请重新连接刷新分类。

参数窗口支持输入值、选择 NULL，或选择 Omit 让服务器使用默认值。省略必填参数会由服务器报错；空字符串保留为空字符串。OUTPUT 参数可提供初始值，省略的 OUTPUT 参数不收集输出值。

**Review and run…** 展示服务器、数据库、完整过程名称及参数值，只有 **Confirm run** 才会执行。程序使用带类型的参数，执行前复核参数信息，运行期间阻止重复提交和关闭窗口。完成后显示耗时、OUTPUT 值、RETURN 值及受影响行数；NOCOUNT 可能使行数不可用。

支持常见数字、字符串、日期时间、GUID 和 XML 类型。.NET decimal 的范围与精度限制适用于 decimal 输入。表值、二进制、CLR/UDT 等不支持的参数会禁用执行窗口。数据库负责最终值约束及权限检查。

SQL Server 过程执行时，程序不会自动开启应用层事务。出错后输入值会保留。失败或取消前可能已有修改提交，重试前请核实数据库状态。

### Database migration：数据库迁移

SQL Server → SQLite TAB 仅在连接 SQL Server 时可用。选择目标 `.db` 文件后转换数据库，状态栏显示进度并提供取消按钮。无法完整转换的视图或过程会产生警告。

SUBSTRING 的起点为正整数字面量、长度为非负整数字面量时，转换为简洁的 substr；同源 SUBSTRING(value,n,LEN(value)-(n-1)) 后缀模式使用 rtrim 加 substr，去除尾部空格；短于待去除前缀的值返回空字符串，而不是 SQL Server 的负长度错误。其他动态参数或非正起点继续使用兼容逻辑，处理 NULL、负长度及起点差异。

YEAR/MONTH/DAY 直接转换为 SQLite strftime 并转为整数。NULL 或无法解析的日期按 SQLite 行为返回 NULL，不再人为触发溢出错误；这与 SQL Server 对非法日期文本的报错行为不同。LEFT 的长度为非负整数字面量时生成简洁的 substr。

分发转换后的数据库时，应将生成的 `StoredProcedures` 文件夹一并保留在数据库旁。取消或失败可能留下不完整数据库，应重新转换后使用。

### 从 Excel 建表

该页面位于左侧导航的“导入导出”分组。切换页面时保留 Excel 选择和 SQL 草稿。

**Create table**：选择 XLSX 或 XLS 文件和工作表，点击 **Generate SQL**。第一行作为列名，Sheet 名称作为默认表名，无需另填表名。程序只读取表头后的前 1,000 行数据推断字段类型，不足 1,000 行则读取全部；用户可在 SQL editor 中修改表名、类型和约束，审核后点击 Create table 并确认。

| Excel 数据 | SQL Server | SQLite |
| --- | --- | --- |
| 文本、混合类型或空列 | 最大长度 ≤255 个 UTF-16 代码单元：NVARCHAR(255)，否则 NVARCHAR(MAX) | TEXT |
| 整数 | INT；任意值超出 INT 范围时使用 BIGINT | INTEGER |
| 小数 | FLOAT | REAL |
| 纯日期 / 日期含时间 | DATE / DATETIME2 | TEXT |
| 布尔值 | BIT | INTEGER |
| Id 列，不区分大小写 | BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY | INTEGER PRIMARY KEY AUTOINCREMENT |

真正的 Excel 日期单元格，以及有效的年在前文本日期（如 2026-10-12、2026/10/12、2026年10月12日，或带时间的年在前格式），在 SQL Server 中，样本全为纯日期时推断为 DATE；存在非零日期单元格时间或文本中明确写出的时间时使用 DATETIME2。两者可以混合在同一日期列。日/月顺序不明确的日期、纯数字日期编号、非法日期或含其他文本的混合列保留文本类型，SQLite 日期仍使用 TEXT。其他文本单元格保持文本类型，包括前导零编号。空单元格、空字符串和纯空格在推断时忽略；空数据行仍计入 1,000 行限制。长度按样本内最大值判断；混合列使用固定区域格式转换为文本后计数，空列长度为 0。INT 范围为 −2,147,483,648～2,147,483,647。Id 列优先应用自增主键规则，不受 Excel 中值的类型影响；其余列默认允许 NULL。空列名和重复列名会被拒绝。第 1,001 行之后的值可能需要更大的整数类型或文本长度；请审核推断结果，特别是小数精度、业务编号和主键要求。

SQLite 使用 AUTOINCREMENT 时会自动创建系统表 `sqlite_sequence`，用于记录已使用的最大编号，这是正常现象。`INTEGER PRIMARY KEY` 也能自动分配编号，但可能复用已删除的编号；需要这种行为时，可在 SQL 中移除 AUTOINCREMENT。

建表仅创建结构，不导入数据，不会自动覆盖同名表。成功后刷新共享表列表，再通过 Import data 导入数据。切换数据库连接会清空建表 SQL，便于针对新数据库重新生成。

**删除表**：在“数据库对象”页选择表，点击 **更多 → 删除表**，在确认弹窗中核对数据库和表名。无需输入表名确认。操作会永久删除表结构及全部数据，取消不会删除。

SQL Server 由数据库检查依赖限制；SQLite 先检查其他表的外键引用，避免级联删除数据。成功后刷新各页面表列表、清理失效选择和当前查询预览。

## 查看及编辑对象定义

在 Batch export 的视图或 Stored procedures 的过程旁点击 **View definition**。仅点击后读取对应定义，连接时不会预先加载 SQL 正文。查看状态显示原始 SQL，提供 Copy SQL、受支持对象的 Edit 和 Close。只有编辑草稿时提供 Format SQL，在本地调整换行和缩进，语句之间及代码块结束后补一个空行，并保留 SQL 标记；重复格式化不会累积空行；格式化不会自动保存，失败保留草稿。仍需 Save changes… 审核和 Confirm save 确认，保存审核中不提供格式化按钮。关闭释放文本，重新打开读取最新定义。权限不足或 SQL Server 对象加密可能使定义不可读。

### SQL Server 定义编辑

普通视图和 T-SQL 过程可编辑草稿。**Save changes…** 验证单个、带架构限定的对象定义，并展示差异及待提交 SQL；只有 Confirm save 会修改数据库。关闭已修改草稿前需要确认放弃。

编辑器接受所选对象的 CREATE、ALTER、CREATE OR ALTER，保存时提交 ALTER，不执行存储过程。拒绝额外批次、重命名、加密定义、CLR/native 过程。声明扫描器检查目标、引用标识符、注释和不支持选项，完整语法验证由 SQL Server 完成。GO、ENCRYPTION 等关键字作为标识符时需引用。索引视图和签名模块保持只读，避免丢失索引或签名；保存需要 ALTER 权限及显式架构名称。

保存事务内复核原始定义、修改版本及 SET 选项，保留 QUOTED_IDENTIFIER / ANSI_NULLS，并在提交前重新读取结果。失败保留草稿。应用锁只协调本编辑器的保存，不协调 SSMS 等外部工具；避免同时修改相同对象。提交期间断连后，重新打开核实状态再重试。

### SQLite 定义编辑

视图接受所选 main 视图的单条 CREATE VIEW。保存会取得写事务、复核原始文本和架构版本，原子重建视图及触发器。验证只准备 SQL，不执行查询，并检查原先有效的视图仍可编译。有触发器的视图需保留列名及顺序。失败回滚并保留草稿；列兼容不保证触发器业务语义不变。

转换后的过程仅编辑现有 `StoredProcedures/*.txt` 的 SQL 正文。支持 SELECT、INSERT、UPDATE、DELETE、REPLACE、WITH；拒绝 DDL、事务及连接命令。使用 EXPLAIN 校验语法及对象引用，不执行过程。原参数默认值、局部变量初始化和转换警告等元数据头保留，不支持新增参数或修改转换元数据。

保存前检查当前数据库、完整文件哈希及已有参数/局部变量。成功时原子替换文件，并保留唯一命名的 `.bak` 备份。进程内保存会串行化；外部编辑器仍可能竞争，避免同时修改。保存的脚本在下次明确执行时使用。

## 操作计时、连接设置与本地数据

选择保存位置或等待确认的时间不计入执行耗时。计时从最终确认后开始。查询期间可切换页面和查看已有标签，切换连接、导入和修改表结构等操作需等待读取完成。

SQL Server 的 SQL 执行、存储过程、导入、导出和迁移没有总时长限制。需要停止时点击 **取消**。取消不会撤销已提交的更改。

弹窗 JavaScript 失败或超时时，控件保留在普通打开的对话框中。WebView 消失时取消待确认操作；运行中的过程或定义保存会保留操作锁直至完成。

SQL Server 使用 Microsoft.Data.SqlClient 8.0.0，连接默认 Encrypt=Mandatory、TrustServerCertificate=True：流量加密，但跳过服务器证书验证。旧保存设置在成功连接后更新。支持 Windows 和 SQL 登录；未包含 Azure 身份验证扩展。

连接配置保存于 `%LOCALAPPDATA%\DataPie\connections.db`，未提供应用层加密，连接字符串可能包含数据库密码，请作为私有配置保管。创建空白 SQLite 数据库不会添加保存配置。

错误记录在 `%LOCALAPPDATA%\DataPie\logs`，内容为时间、操作、错误类型和代码、调用位置；错误原文可能含有密码、SQL 或数据，因此不写入。最多保留两个约 1 MB 的文件，不会发送到任何地方。

## Windows x64 发布

### 依赖运行时的发布

```powershell
dotnet publish DataPieMaui\DataPieMaui.csproj `
  -c Release `
  -f net11.0-windows10.0.19041.0 `
  -r win-x64 `
  --self-contained false `
  -p:WindowsAppSDKSelfContained=false `
  -o publish\win-x64
```

运行 `publish\win-x64\DataPieMaui.exe`。目标电脑需要匹配的 x64 .NET 11、Windows App Runtime 和 WebView2 Runtime。分发整个目录，包含 wwwroot 和依赖文件。由自包含切换到此方式时，应使用新的空目录，避免遗留运行库。

### 自包含发布

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -r win-x64 --self-contained true -p:WindowsAppSDKSelfContained=true -o publish/win-x64-self-contained
```

包含 .NET 和 Windows App SDK 运行库，仍需要 WebView2。发布前关闭正在运行的程序，避免文件占用；分发整个目录。

### Visual Studio 发布

停止调试，将 DataPieMaui 设为启动项目，选择 Release / Windows Machine，右键项目选择 Publish，使用 FolderProfile。修改项目配置后可重新加载项目或解决方案刷新菜单。

FolderProfile 当前是依赖运行时的发布方式，并包含绝对输出路径。在其他目录使用时建议覆盖输出位置：

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -p:PublishProfile=FolderProfile -o publish/win-x64
```

如果 Publish 仍不可用，可在 Visual Studio 终端执行该命令。本项目采用免安装的文件夹部署，MAUI 标准 Windows 发布向导主要面向 MSIX。

## 回归检查

```powershell
dotnet run --project DataPieMaui.Tests/DataPieMaui.Tests.csproj -c Release
```

只运行部分检查时，在命令末尾加上 `Program.cs` 中的分组名，或检查名称的一部分：`-- SavedSql` 或 `-- "Failed exports"`。

设置环境变量 `DATAPIE_TEST_SQLSERVER`（可丢弃的 SQL Server 或独立 LocalDB 实例的连接字符串），或加上参数 `-- --localdb` 使用 Visual Studio 自带的 LocalDB 后，会额外运行需要 SQL Server 的检查；这些检查自行创建并删除临时数据库。没有服务器时，最后一行会说明跳过了多少项。

控制台检查覆盖查询快照、排序和搜索、连接、空白数据库创建和文件保护、导入导出及长度校验、建表和 Id 自增、删除表及外键保护、过程参数、定义编辑、转换取消、操作确认、页面输入保留及 Razor 渲染。

生成静态页面预览到忽略目录 `tmp/ui-review`：

```powershell
dotnet run --project DataPieMaui.Tests/DataPieMaui.Tests.csproj -c Release -- --render-ui
```

检查使用测试桌面适配器，不自动操作原生窗口、剪贴板或文件选择框，也不依赖真实 SQL Server。静态预览不是可交互的桌面程序网页版。

## 代码结构

- `MainPage.cs` 承载主 BlazorWebView；`Components/Workspace.razor` 通过标签页承载查询结果和表编辑。
- `Components/Workspace.razor` 管理导航和状态栏，`Components/TableEditor.razor` 管理表编辑及查询预览。
- 页面的 `.razor` 文件只放标记和显示状态，较长的流程放在服务中：SQL 查询页用 `SqlRunService`、`SqlObjectService`、`SqlFileService`，连接页用 `ConnectionActionService`，对象页用 `ObjectBrowserSession`。
- `WorkspaceController` 协调工作区和窗口生命周期，`WorkspacePageBase` 为页面提供共享状态和操作能力。
- `WorkspaceContext` 与 `WorkspaceForm` 保存跨页面状态；共享架构刷新方法同步建表和删表后的列表。
- `WorkspaceOperationRunner` 统一计时、异常处理和防重复执行；查询预览、定义编辑、过程执行、转换及 Excel 建表推断使用共享服务或核心库。
- `IDesktopServices` 隔离 Windows 文件选择、只选路径的保存窗口、剪贴板及结果窗口操作，便于测试。
- Razor 组件在本机运行，无需 Web 服务器。

| 目录 | 内容 |
| --- | --- |
| `DataPieMaui/` | Windows 主程序：窗口、文件选择等系统功能 |
| `DataPieMaui/wwwroot/` | HTML、CSS、JavaScript 等源资源 |
| `DataPieMaui.UI/` | 界面类库，不依赖 Windows，测试项目直接引用 |
| `DataPieMaui.UI/Components/` | 页面、共用控件与弹窗 |
| `DataPieMaui.UI/Services/` | 页面流程、共享状态和本机存储 |
| `DataPieCore/` | 数据库引擎，按目录划分：`Query` 查询、`Sql` 语句处理、`Tables` 表编辑、`ImportExport` 导入导出、`Migration` 迁移、`Maintenance` 备份和日志等维护、`Common` 公共、`DBUtil` 连接和结构 |
| `DataPieMaui.Tests/` | 控制台回归检查 |

`publish/`、`.vs/`、`bin/`、`obj/` 和临时目录不提交到 Git；wwwroot 中的源码资源仍受版本管理。

### 存储过程转换索引

StoredProcedures 中的 `.datapie-<hash>.json` 使用版本 2 对象格式，记录数据库文件名、生成时间及过程列表。每个过程记录名称、脚本文件、SQL Server 来源对象、Status、Success、警告和错误。Status 分为 Success（完整转换且通过编译）、Partial（部分语句被跳过）、Failed（失败）；只有完整成功时 Success 为 true，并不代表已验证业务计算等价。旧名称数组索引仍兼容读取，重新转换可更新现有索引。

Database migration 读取当前 StoredProcedures/*.txt 正文转换为 SQL Server 过程，包含编辑后的内容。有索引时仅转换 Status = Success 的记录；没有索引时支持独立脚本。失败、部分成功及不支持的脚本会跳过并报告。SQL Server → SQLite 不再保存原始 T-SQL。

过程中的 `IF … ELSE`、`RETURN` 和运行时才能确定的变量赋值，会写成 `IF 条件;`、`ELSE;`、`END IF;`、`RETURN;`、`SET @a = 值;` 和 `SET (@a, @b) = SELECT …;`。这些语句由 DataPie 执行，其他 SQLite 工具和旧版 DataPie 不能运行；整个过程仍在一个事务中，出错或取消时全部撤销。包含这些语句的过程暂不能转换回 SQL Server。

### Database migration：SQLite → SQL Server

连接 SQLite 后，选择 Database migration → SQLite → SQL Server，保存为 `.sql` 文件。读取架构元数据，并抽样每张表返回的前 1000 行推断文本列长度，生成 dbo 下的表列、主键、AUTOINCREMENT 自增列、索引、可处理的外键及简单视图。不复制数据行，不连接 SQL Server，不执行生成的 SQL，也不修改源数据库或删除目标表。

类型映射需审核：INTEGER → BIGINT；由 SQL Server 转换来的数据库会还原原来的文本、小数、金额、位、日期和 GUID 类型。其他数据库中，写明长度且全部内容放得下的文本字段使用 NVARCHAR(n)，其余 TEXT/CHAR/CLOB 根据抽样最大 UTF-16 长度选择 NVARCHAR(255)（≤255）或 NVARCHAR(MAX)（>255）；忽略 NULL、空字符串和纯空格，混合内容仍保留文本类型。空表或空列默认 NVARCHAR(255)。抽样无显式排序，范围外的数据可能需要更长字段、BLOB → VARBINARY(MAX)、REAL → FLOAT、日期时间声明 → DATETIME2，其他数值声明 → DECIMAL(38,10)。UNIQUE 约束会转为唯一索引。默认值、CHECK 约束、级联动作、触发器以及不支持的视图和索引需要人工转换，报告中会列出；虚拟表和包含生成列的表会跳过。脚本使用 GO 分隔批次，过程使用 CREATE OR ALTER；核对类型、架构、权限和依赖后，在目标 SQL Server 数据库中手动执行。

支持 SELECT、INSERT、UPDATE、DELETE、WITH、常见字符串和日期函数，以及 DataPie 参数和局部变量元数据。动态 SUBSTR 边界、SQLite 专用选项和未知函数需人工转换。生成后请审核类型、排序规则和 NULL 语义。仅保存 .sql 结构脚本，不复制数据、不执行生成的 SQL。

### 单文件发布（不裁剪）

在 Visual Studio 中选择 **SingleFileProfile**，或执行：

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -p:PublishProfile=SingleFileProfile
```

输出为 `publish/win-x64-single-file-untrimmed/DataPieMaui.exe`。使用标准 .NET 自包含、压缩单文件，关闭裁剪及 Native AOT。运行框架、Windows App SDK、程序程序集和本地网页资源均打包在 EXE 中，无需另带 wwwroot 文件夹；运行时会解压所需文件。仍需 WebView2 Runtime。开发用 PDB 不随包分发。此 Windows App SDK 配置需要完整解压，因此 SDK 会提示兼容模式警告。

### 快速预览与后台读取

SQL 查询和设计器默认使用快速预览：读取前 100 行后结束，不在后台保存全部结果。结果不超过 100 行时可直接搜索和导出；超过时，需要全量搜索或 Excel/CSV 导出时，点击结果栏的“加载完整结果”，确认重新执行预览时的 SQL。重新执行时源数据可能已经变化；完整结果仍以临时文件保存，避免全部留在内存。

查询期间可切换主菜单、查看已有标签页，以及读取数据库对象和打开表编辑。切换连接、导入、DDL 等工作区写操作仍与读取任务互斥。表编辑先显示当前页，点击“统计匹配总行数”后才统计总行数和总页数；更新筛选或关闭标签页会取消旧统计。统计失败时保留当前页，并提示无法统计总行数。
重复打开同一连接下相同来源的表编辑时，会激活已有标签页，保留筛选、分页和未保存草稿。表编辑会在读取数据前检查已有页面；同名但连接不同的表仍独立打开。

表编辑的相邻翻页支持复合键以及非空文本、整数、decimal、GUID 等键的游标定位，前后翻页使用一致的完整键顺序。在较前位置删除记录时，可避免 OFFSET 位移造成的跳行；随机跳页、可空键和不适合精确边界比较的字段仍使用原有分页方式。
