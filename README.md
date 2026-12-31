# DataPieMaui

English | [简体中文](README.zh-CN.md)

DataPieMaui is a Windows x64 desktop app for SQL Server and SQLite, built with .NET 11 and .NET MAUI Blazor Hybrid. The interface supports English and Simplified Chinese, with light, dark and system themes.

[User guide](USER-GUIDE.md) · [SQLite procedure examples in Chinese](SQLITE-PROCEDURES.zh-CN.md) · [Release notes](CHANGELOG.md) · [Build and run](#build-and-run) · [Regression checks](#regression-checks)

> This README describes the current main branch. If you use 3.1.0, see the unreleased changes in the release notes for features such as procedure plans, result exports and view creation.

## Features and guides

| Task | Capabilities |
| --- | --- |
| [Connect](USER-GUIDE.md#1-connect-to-a-database) | Use Windows or SQL Server authentication, or open SQLite files including SQLCipher 4 with default settings. |
| [Manage objects and backups](USER-GUIDE.md#2-browse-database-schema) | Manage tables, indexes, views and procedures. Back up and restore SQLite files or back up SQL Server databases on the server. |
| [Query and export](USER-GUIDE.md#3-query-search-and-export) | Write SQL or join tables visually, search results and export data. Inspect estimated SQL Server execution plans. |
| [Edit rows](USER-GUIDE.md#4-edit-table-data) | Page through records, add rows, edit values and delete records. |
| [Create tables from Excel](USER-GUIDE.md#8-create-a-table-from-excel) | Infer column types and review generated SQL before creating a table. |
| [Import files](USER-GUIDE.md#5-import-data) | Import Excel, CSV or SQLite data. Process folders in batches and stream XLSX files with low memory usage. |
| [Batch export](USER-GUIDE.md#6-batch-export) | Export Excel or CSV files and save field selections, filters and row limits. |
| [Run procedures](USER-GUIDE.md#7-run-stored-procedures) | Order batch runs, save plans, supply parameters and export results. |
| [Migrate databases](USER-GUIDE.md#9-database-migration) | Move schema and rows from SQL Server to SQLite. The reverse direction generates SQL scripts without copying rows. |

Start with the [user guide](USER-GUIDE.md) or [troubleshooting](USER-GUIDE.md#10-troubleshooting). The sections below cover building, testing and publishing from source.

<details>
<summary>Workspace screenshots</summary>

<img width="1262" height="937" alt="image" src="https://github.com/user-attachments/assets/b3ca694d-e905-4772-8ec2-1fb8b9aeb46b" />

<img width="1260" height="938" alt="image" src="https://github.com/user-attachments/assets/9efb7965-92d6-4c95-9f90-fb3be5076f4e" />

</details>

## Requirements

- Windows x64. The project declares Windows 10 version 1809 as its minimum OS version.
- The .NET SDK `11.0.100` selected in `global.json` and the matching `maui-windows` workload for development. The project targets `net11.0-windows10.0.19041.0`.
- Microsoft Edge WebView2 Runtime for the entire application interface, including when running a published copy. If it is missing, the native host displays an installation message instead of opening the workspace.
- Access to NuGet when restoring dependencies for the first time.

The current project targets Windows only.

The project uses .NET 11. MAUI Controls and Blazor WebView.Maui use `11.0.20`. The base Blazor WebView and Microsoft.Extensions.Logging.Debug packages use `11.0.1`. Use a Visual Studio version that supports .NET 11.

Visual Studio needs the SDK installed system-wide (normally under `C:\Program Files\dotnet`), plus the matching MAUI workload. An SDK installed only in `tmp/net11/sdk/` is sufficient for explicit command-line validation but is not automatically discovered by Visual Studio. `global.json` selects an installed SDK; it does not install one.

If Visual Studio reports that the current SDK cannot target .NET 11, install the x64 SDK version above, run the workload installation command below, and restart Visual Studio. Check `dotnet --list-sdks` and `dotnet --version` from the repository root. If the SDK reports a missing `maui-tizen` workload, install `maui-windows` using the command below.

## Build and run

Run these PowerShell commands from the repository root:

```powershell
dotnet workload install maui-windows
dotnet restore DataPieMaui\DataPieMaui.csproj
dotnet build DataPieMaui\DataPieMaui.csproj -c Debug
dotnet build DataPieMaui\DataPieMaui.csproj -t:Run -c Debug
```

Alternatively, open `DataPieMaui.sln` in a Visual Studio installation that supports .NET 11 and .NET MAUI, select `DataPieMaui` as the startup project, and run the Windows target.

## Regression checks

The test project is a console-based regression runner. Run it with:

```powershell
dotnet run --project DataPieMaui.Tests\DataPieMaui.Tests.csproj -c Release
```

Add a group name from `Program.cs`, or part of a check's name, to run only those checks: `-- SavedSql` or `-- "Failed exports"`.

Checks cover SQL Server script generation from metadata fixtures (types, defaults, primary keys, declaration normalization, dependency ordering, warnings and atomic file replacement), SQLite access, connection management, schema browsing and type formatting, table-editor insertion/defaults, editing, page selection, confirmed deletion and conflict rollback, query previews, import/export and length validation, Excel-based table creation and Id identity defaults, table deletion and foreign-key protection, procedure parameters, definition editing, conversion, cancellation, result snapshots, typed sorting, result-component updates, and desktop clipboard delegation. Workspace checks also exercise confirmation and cancellation, concurrent-operation protection, state retention, and rendering of the actual Razor pages. These checks use a test desktop adapter; they do not automate native window/file-picker interactions or require a live SQL Server instance. Set `DATAPIE_TEST_SQLSERVER` to the connection string of a disposable server, such as a private LocalDB instance, or add `-- --localdb` to use the LocalDB instance of Visual Studio, to also run the checks that need SQL Server. They create and drop their own databases. Without a server, the last line tells how many checks were skipped.

To also write static page previews to the ignored `tmp/ui-review/` directory, run:

```powershell
dotnet run --project DataPieMaui.Tests\DataPieMaui.Tests.csproj -c Release -- --render-ui
```

These previews are render snapshots, not an interactive web version of the desktop application.

With Node.js available, run the dialog geometry interaction checks separately:

```powershell
node DataPieMaui.Tests/table-editor-window-checks.cjs
```

These checks exercise dragging, resizing, viewport bounds, maximize/restore, busy guards, keyboard controls and remembered geometry using a simulated DOM; they do not automate the native desktop UI.

## Publish for Windows x64

```powershell
dotnet publish DataPieMaui\DataPieMaui.csproj `
  -c Release `
  -f net11.0-windows10.0.19041.0 `
  -r win-x64 `
  --self-contained false `
  -p:WindowsAppSDKSelfContained=false `
  -o publish\win-x64
```

Launch `publish\win-x64\DataPieMaui.exe`. Distribute the **entire folder**, including `wwwroot` and the dependency files, rather than the executable alone.

This produces a framework-dependent, unpackaged application. The destination computer must have the matching x64 .NET 11 runtime, Windows App Runtime, and WebView2 Runtime installed. Application libraries (including MAUI, database/Excel libraries, and Windows API projections) still ship with the application. Publish to a new empty folder when switching from self-contained deployment so old runtime files are not left behind.

### Publish from Visual Studio

Open `DataPieMaui.sln` in Visual Studio with .NET 11 and the Windows MAUI workload installed. Stop debugging, set `DataPieMaui` as the startup project, and select **Release** and **Windows Machine**. Right-click the **DataPieMaui project** and select **Publish**, then use `FolderProfile`.

The project explicitly declares `Publish` and `FolderPublish` capabilities for its unpackaged Windows configuration. After changing the project file, reload the project (or reopen the solution) so Visual Studio refreshes the commands. The profile publishes a framework-dependent Windows x64 application to the destination configured in `FolderProfile.pubxml`; distribute the entire directory. The matching x64 .NET 11 runtime, Windows App Runtime, and WebView2 Runtime must already be installed on the destination computer.

If the MAUI tooling still disables the Publish command, the same profile can be run from Visual Studio's terminal:

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -p:PublishProfile=FolderProfile
```

Microsoft's standard MAUI Windows Publish wizard creates MSIX packages. This project uses folder deployment, so do not enable MSIX packaging solely to activate that wizard.

### Self-contained publishing

To include the .NET and Windows App SDK runtimes, publish to a separate directory:

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -r win-x64 --self-contained true -p:WindowsAppSDKSelfContained=true -o publish/win-x64-self-contained
```

WebView2 Runtime is still required. Close running copies of the app before overwriting their files. `FolderProfile` currently uses framework-dependent deployment and contains an absolute destination path; override it with `-o publish/win-x64` when publishing from a different checkout.

The repository also includes `SelfContainedProfile` for Visual Studio or command-line publishing:

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -p:PublishProfile=SelfContainedProfile
```

This profile writes to `publish/win-x64-self-contained` under the repository root. Both profiles produce folder deployments, with trimming and single-file publishing disabled for the self-contained profile. Copy the complete output folder, including the local web assets. Updating source files does not regenerate a previously published copy; publish again to distribute new features.

### Single file without trimming

Choose **SingleFileProfile** in Visual Studio, or run:

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -p:PublishProfile=SingleFileProfile
```

The output is `publish/win-x64-single-file-untrimmed/DataPieMaui.exe`. This uses the standard .NET self-contained single-file bundle with compression, with both trimming and Native AOT disabled. The framework, Windows App SDK, application assemblies and local web assets are included; no adjacent web folder is required. Runtime files are extracted at startup. WebView2 Runtime is still required. Debug PDB files are omitted from the distribution. The SDK's full-extraction compatibility warning is expected for this Windows App SDK configuration.

## UI architecture

- `Components/Workspace.razor` hosts the editor tabs; `Components/TableEditor.razor` provides paging, page selection, and add/edit/delete dialogs. `DataPieCore/Tables/TableEditorSession.cs` owns the bound connection/table, metadata, validation, parameterized writes, and conflict checks.
- `Components/Pages/DatabaseSchemaView.razor` is the independent schema-browser page. It uses cached object lists, selected-table SQLite detail reads, single-object definition loading, and column and index changes.
- `Components/TableEditor.razor` renders both read-only previews and editable table sessions. `Components/Shared/TableDataGrid.razor` shares grid rendering across both modes. The old Query results page and host are removed. `IDesktopServices.ShowTablePreviewAsync` reuses the preview tab; `CopyTextAsync` supplies clipboard access.
- `MainPage.cs` hosts the main `BlazorWebView` and provides a native fallback when WebView2 is missing.
- `Components/Workspace.razor` provides navigation and the status bar; `Components/Pages/` contains the business pages, and `Components/Shared/` contains shared controls and dialogs.
- Pages keep their markup and view state in one `.razor` file. Longer workflows live in services: `SqlRunService`, `SqlObjectService` and `SqlFileService` for the SQL page, `ConnectionActionService` for connections, and `ObjectBrowserSession` for database objects.
- `WorkspaceController` composes shared services and coordinates navigation and native-window lifecycle. Pages use `WorkspacePageBase` to access shared state and the operation runner. The connection page initializes saved connections once per workspace; revisiting the page preserves loaded configuration and operation status.
- `Services/Shared/WorkspaceContext` owns session state and the shared capabilities for one workspace. Shared services survive navigation; `WorkspaceForm` retains input values when page components are recreated. `DatabaseConversionService` owns conversion execution, progress, and cancellation so the status bar and native close handler do not depend on a page instance.
- `Services/Shared/WorkspaceOperationRunner` provides the single operation gate, error handling, and timing contract used by main-workspace pages. Table-editor tabs maintain their own busy and draft state. `QueryPreviewService` shares table/view and SQL result loading, `WorkspaceContext.RefreshSchemaAsync` refreshes table lists after creation/deletion, and `FileNames` shares export filename normalization. `TableSelection` carries schema-qualified import targets separately from source worksheet/table names, and `WorkspaceController.OpenTableEditorAsync` is shared by Import data and Database objects. `ExcelTableSql` reads worksheets and generates provider-specific table definitions.
- `IDesktopServices` separates the workspace from Windows-specific operations. `WindowsDesktopServices` dispatches native work to the UI thread, binds file pickers to their owner, and opens query and editor tabs through the workspace.
- `DataPieCore/Migration/SqlServerScriptExporter.cs` reads fresh SQL Server catalog metadata and generates scoped object-creation scripts independently of the lightweight connection-time `DbSchema` cache.
- `DataPieCore` remains the database/import/export engine. Razor components run locally; no web server is required.

## Repository layout

| Path | Purpose |
| --- | --- |
| `DataPieMaui/` | Windows program: MAUI host, window, and native dialogs |
| `DataPieMaui/wwwroot/` | Local HTML, CSS, JavaScript, and Blazor host assets |
| `DataPieMaui.UI/` | Interface library without Windows dependencies, shared with the tests |
| `DataPieMaui.UI/Components/` | Blazor workspace, business pages, dialogs, and query results |
| `DataPieMaui.UI/Services/` | Page workflows, shared context, operation execution, and local storage |
| `DataPieCore/` | Database engine, by folder: `Query`, `Sql`, `Tables`, `ImportExport`, `Migration`, `Maintenance` (backups, log, sizes), `Common`, and `DBUtil` (connections and schema) |
| [DataPie.SQLite.Procedures](DataPie.SQLite.Procedures/README.md) | Standalone SQLite procedure parser and runtime for .NET applications |
| `DataPie.SQLite.Procedures.Tests/` | Public API checks with two SQLite providers |
| `DataPieMaui.Tests/` | Console regression checks |

Generated directories such as `publish/`, `.vs/`, `bin/`, and `obj/` are excluded from Git. Source assets under `DataPieMaui/wwwroot/` remain tracked.

<details>
<summary>Driver dependencies and runtime compatibility</summary>

Encrypted connections use `Microsoft.Data.Sqlite.Core` and `SQLitePCLRaw.bundle_e_sqlcipher 2.1.11`, including the provider, batteries and native binaries. Plain files retain the existing provider. Upstream has deprecated this bundle; future native-library upgrades require compatibility testing.

SQL Server uses Microsoft.Data.SqlClient 8.0.0. All application SQL Server connections use Encrypt=Mandatory and TrustServerCertificate=True by default, including saved connections with older settings. Traffic stays encrypted while server certificate validation is skipped. There is no certificate selection control. Updated saved settings are persisted after a successful connection. The Azure authentication extension is not included; the application supports SQL login and Windows authentication.

If opening a modal via JavaScript fails or times out, its controls remain available in a plain open dialog, preserving drafts. When the WebView disappears, pending confirmations are canceled. An executing procedure or definition save retains its operation lock until completion before the unavailable dialog is dismissed. SQLite errors retain their original stack trace.

</details>
