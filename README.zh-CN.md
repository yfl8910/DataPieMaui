# DataPieMaui

[English](README.md) | 简体中文

DataPieMaui 是面向 Windows x64 的 SQL Server 和 SQLite 桌面工具，使用 .NET 11 和 .NET MAUI Blazor Hybrid 构建。可切换简体中文和英文，外观支持浅色、深色或跟随系统。

[用户指南](USER-GUIDE.zh-CN.md) · [SQLite 存储过程示例](SQLITE-PROCEDURES.zh-CN.md) · [更新说明](CHANGELOG.zh-CN.md) · [开发与运行要求](#开发与运行要求) · [回归检查](#回归检查)

> 本文对应当前 main 分支。使用 3.1.0 的用户可在更新说明的“未发布”部分查看版本差异，包括存储过程方案、结果导出及新建视图等功能。

## 功能与操作入口

| 任务 | 支持范围 |
| --- | --- |
| [连接数据库](USER-GUIDE.zh-CN.md#1-连接数据库) | 支持 Windows 身份验证、SQL Server 身份验证及本地 SQLite 文件，包括使用默认参数的 SQLCipher 4 文件。 |
| [管理对象与备份](USER-GUIDE.zh-CN.md#2-浏览数据库结构) | 管理表、索引、视图和存储过程。支持 SQLite 备份与恢复、SQL Server 服务器端备份。 |
| [查询与导出](USER-GUIDE.zh-CN.md#3-查询搜索和导出) | 编写 SQL 或可视化关联多张表，搜索并导出结果。SQL Server 支持估计执行计划。 |
| [编辑记录](USER-GUIDE.zh-CN.md#4-表数据编辑) | 分页浏览表数据，新增、修改或删除记录。 |
| [从 Excel 建表](USER-GUIDE.zh-CN.md#8-从-excel-建表) | 根据工作表推断字段类型，生成可审核的建表 SQL。 |
| [导入文件](USER-GUIDE.zh-CN.md#5-导入数据) | 导入 Excel、CSV 或 SQLite 数据。支持文件夹批量导入和低内存读取 XLSX。 |
| [批量导出](USER-GUIDE.zh-CN.md#6-批量导出) | 导出到 Excel 或 CSV，可保存字段、筛选条件和行数限制。 |
| [运行存储过程](USER-GUIDE.zh-CN.md#7-运行存储过程) | 按指定顺序批量运行、保存方案、传入参数并导出结果。 |
| [迁移数据库](USER-GUIDE.zh-CN.md#9-数据库迁移) | SQL Server 转 SQLite 支持结构和数据。反向转换生成 SQL 脚本，不复制数据。 |

首次使用请看[用户指南](USER-GUIDE.zh-CN.md)。遇到问题先查[常见问题](USER-GUIDE.zh-CN.md#10-常见问题)。以下内容面向从源码构建、测试和发布应用的开发者。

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

### 单文件发布（不裁剪）

在 Visual Studio 中选择 **SingleFileProfile**，或执行：

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -p:PublishProfile=SingleFileProfile
```

输出为 `publish/win-x64-single-file-untrimmed/DataPieMaui.exe`。使用标准 .NET 自包含、压缩单文件，关闭裁剪及 Native AOT。运行框架、Windows App SDK、程序程序集和本地网页资源均打包在 EXE 中，无需另带 wwwroot 文件夹；运行时会解压所需文件。仍需 WebView2 Runtime。开发用 PDB 不随包分发。此 Windows App SDK 配置需要完整解压，因此 SDK 会提示兼容模式警告。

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
| [DataPie.SQLite.Procedures](DataPie.SQLite.Procedures/README.md) | 独立的 SQLite 存储过程解析和执行库，可供其他 .NET 项目引用 |
| `DataPie.SQLite.Procedures.Tests/` | 使用两种 SQLite 驱动验证独立库的公开接口 |
| `DataPieMaui.Tests/` | 控制台回归检查 |

`publish/`、`.vs/`、`bin/`、`obj/` 和临时目录不提交到 Git；wwwroot 中的源码资源仍受版本管理。

<details>
<summary>驱动依赖与运行时兼容性</summary>

加密连接使用 `Microsoft.Data.Sqlite.Core` 与 `SQLitePCLRaw.bundle_e_sqlcipher 2.1.11`（包含 `provider.e_sqlcipher`、`batteries_v2` 和原生库）；普通 SQLite 保留原驱动。此 SQLCipher bundle 已被上游标记为停止维护，后续升级需验证新原生库的兼容性。

SQL Server 使用 Microsoft.Data.SqlClient 8.0.0，连接默认 Encrypt=Mandatory、TrustServerCertificate=True：流量加密，但跳过服务器证书验证。旧保存设置在成功连接后更新。支持 Windows 和 SQL 登录；未包含 Azure 身份验证扩展。

弹窗 JavaScript 失败或超时时，控件保留在普通打开的对话框中。WebView 消失时取消待确认操作；运行中的过程或定义保存会保留操作锁直至完成。

</details>
