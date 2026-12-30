# DataPieMaui

English | [简体中文](README.zh-CN.md)

For step-by-step instructions, see the [English user guide](USER-GUIDE.md) or [中文操作指南](USER-GUIDE.zh-CN.md). What changed in each version is in the [release notes](CHANGELOG.md).

A Windows desktop workspace for querying, importing, exporting, designing tables, and converting SQL Server and SQLite data. Built with .NET 11 and .NET MAUI Blazor Hybrid, with a Blazor interface throughout the workspace, a unified Table editor page for read-only query previews and editable table tabs.

<img width="1262" height="937" alt="image" src="https://github.com/user-attachments/assets/b3ca694d-e905-4772-8ec2-1fb8b9aeb46b" />

<img width="1260" height="938" alt="image" src="https://github.com/user-attachments/assets/9efb7965-92d6-4c95-9f90-fb3be5076f4e" />


## Features

- Connect to SQL Server using Windows or SQL Server authentication, open a local SQLite database, or create a blank SQLite database and connect automatically without saving its connection configuration.
- Navigate between Blazor pages without losing SQL or form inputs; review operations in shared confirmation dialogs and a persistent status bar.
- Save, rename, edit, and delete connections. The most recently used come first, and a connection can be made read-only.
- Browse tables, views, and stored procedures in a dedicated Database objects page, with search, type filtering, and a data preview.
- Add, change, and delete table columns and indexes after reviewing the SQL.
- Back up a SQLite database with one click, or before a risky action, and restore it from a backup.
- Compact a SQLite file to free the space left by deleted data.
- Back up a SQL Server database on its server, and see how much space each table uses.
- Find and replace in the SQL editor, and save statements with parameters to fill in and run again. Export them to a file and import them on another computer.
- Shrink a SQL Server log, and optionally change to the simple recovery model so that it stops growing without end.
- Run large SQL Server deletes and updates in batches, with progress and a stop button, to keep the log small.
- Show the execution plan of a SQL text, with possibly slow steps highlighted, without running it.
- Light and dark appearance, or follow the system setting.
- Write SQL with highlighting, formatting, and suggestions for tables, views, columns, and keywords. Run everything or only the selection, and keep up to 10 queries open.
- Keep SQL drafts and the last 20 statements for each database, and open or save `.sql` files.
- Join tables, choose fields, and add filters in a visual SQL designer.
- Confirm SQL that may change data or structure, with warnings for UPDATE/DELETE without WHERE, TRUNCATE, and DROP. Cancel SQL while it runs.
- Preview query results below the editor with dynamic columns, typed sorting, and full-result search.
- Export queries and tables to Excel or CSV; export multiple tables or views to worksheets or separate CSV files.
- Customize an export with chosen fields, filters, row limits, CSV encoding, and dated file names, and save it as a plan.
- Import Excel, CSV, or a matching table from a SQLite database through Import a file; use Batch import for CSV/XLSX folders. Optional field-length validation reports SQL Server field-length problems.
- Design tables from Excel worksheets, review CREATE TABLE SQL, and open a separate table data editor from SQL query, Import data or Database objects.
- Add, edit, and delete table records in editor tabs, with full-table paging, current-page selection, modal dialogs, and conflict checks; drop entire tables through Database objects.
- Run selected procedures without parameters, or run SQL Server procedures individually with typed parameter inputs, review, OUTPUT values, and RETURN codes.
- Create, copy, and delete views and stored procedures in SQL Server and SQLite, and save a query as a view.
- View and edit supported SQL Server and SQLite view/procedure definitions with diff review and explicit save confirmation.
- Convert SQL Server databases to SQLite, with progress, cancellation, and warnings for unsupported view or procedure SQL.
- Export SQL Server schemas, supported tables, primary keys, defaults, views and stored procedures to a creation script, with skipped-object and dependency warnings.
- Generate a SQL Server schema/procedure script from SQLite without copying rows or executing it against a server.
- Switch the interface between English and Simplified Chinese.

## SQLite passwords

The optional SQLite password supports SQLCipher 4 files with default encryption settings. The field is hidden until the file seems to be encrypted or you select the encryption option. Passwords remain in the current session and are excluded from saved connections; re-enter the password when reconnecting. Queries, editing and exports reuse these credentials. The connection page does not change file encryption or create encrypted databases.

Encrypted connections use `Microsoft.Data.Sqlite.Core` and `SQLitePCLRaw.bundle_e_sqlcipher 2.1.11`, including the provider, batteries and native binaries. Plain files retain the existing provider. Upstream has deprecated this bundle; future native-library upgrades require compatibility testing.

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



## View object definitions

SQL Server connections initially load table names and view/procedure listings without reading every table's columns. Column metadata is loaded for the selected table when needed for SQL generation or schema details and cached until schema refresh; editor tabs load their own selected table metadata. SQL Server to SQLite migration reads the complete schema before conversion. Connection status reports separate connection, object-list and workspace setup times. Metadata listing and single-table reads use a 30-second command timeout.

Use **View definition** beside a view on **Batch export**, or beside a procedure on **Stored procedures**. **Database objects** also offers a read-only definition viewer; the editing workflow described below is available through the first two pages. Only clicking this button reads the selected definition; initialization does not read SQL bodies. Viewing shows the original SQL and supports **Copy SQL**, **Edit** for supported objects, and **Close**. **Format SQL** is available only while editing the draft; it changes whitespace and indentation locally, adds a single blank line between statements and after completed blocks, preserves SQL tokens, and never saves automatically. Reformatting does not accumulate blank lines. Failures retain the draft. Saving still requires **Save changes…** and **Confirm save**; the save review has no formatting controls. Closing releases the text; reopening reads the latest definition. SQL Server permissions or encryption may prevent viewing a definition. SQLite shows converted procedure scripts. Database conversion still loads the definitions it needs.

### Editing SQL Server definitions

For ordinary SQL Server views and T-SQL procedures, **Edit** opens a draft. **Save changes…** validates one schema-qualified definition and displays a text diff and the full SQL to submit. Only **Confirm save** changes the database. Canceling or closing a modified draft prompts before discarding it.

The editor accepts CREATE, ALTER, or CREATE OR ALTER for the selected object and submits ALTER without executing the procedure. It rejects extra batches, object renames, encrypted definitions, and CLR/native procedures. A lightweight declaration scanner checks the exact target, quoted identifiers, comments, batch separators and unsupported options without a parser package. Complete syntax validation is performed by SQL Server during the save transaction, so some syntax errors appear only after Confirm save. The scanner conservatively rejects extra view commands and bare GO/ENCRYPTION/NATIVE_COMPILATION/EXTERNAL keywords; quote identifiers that use these names. This is not a full T-SQL grammar parser. Indexed views and signed modules remain read-only to avoid losing indexes or signatures. ALTER permission is required. Definitions lacking explicit schema qualification must be qualified before saving.

Saving rechecks the original definition, modification version, and persisted SET options inside a transaction, preserves QUOTED_IDENTIFIER / ANSI_NULLS, and reloads the result before commit. Errors keep the draft for correction. Saves from this editor use a transaction-scoped application lock; external tools such as SSMS do not share that lock, so the optimistic check is not a guarantee against a simultaneous external DDL change between the check and ALTER. Coordinate concurrent schema changes. If a connection fails during commit, reopen the object to verify its actual state before retrying.

### Editing SQLite views and procedure scripts

SQLite uses the same draft, diff, confirmation and unsaved-change controls. Views accept one `CREATE VIEW` statement for the selected `main` view. Saving reserves a database write transaction, checks the original text and schema version, and recreates the view and its triggers atomically. Validation prepares SQL without evaluating it and checks that previously valid views still compile. A view with triggers must retain its column names and order. Failures roll back the replacement and retain the draft. Column compatibility does not guarantee unchanged business semantics of triggers; review those when changing a view's logic.

Converted procedures edit only the SQL body in their existing `StoredProcedures/*.txt` file. Saving checks the active database export, full-file hash, SQL syntax, object references and existing parameter/local names. SELECT/INSERT/UPDATE/DELETE/REPLACE and WITH statements are supported; DDL, transaction and connection commands are rejected. Validation uses EXPLAIN and does not run the procedure. The original metadata header is retained, including parameter defaults, local initializers and conversion warnings. New parameters and changes to conversion metadata are outside this editor's scope.

Each successful script save atomically replaces the file and retains the original as a uniquely named sibling `.bak` file. File permissions must allow this. In-process saves are serialized and the file hash is rechecked immediately before replacement; an external editor can still race that final check, so avoid simultaneous external edits. Backups are retained for manual recovery. Saved scripts are used on the next explicit procedure execution.

## Using the app

The sidebar follows this order. Database operations become available after connecting.

| Menu | Purpose |
| --- | --- |
| Connections | Connect, create a blank SQLite database, or manage saved connections |
| Database objects | Browse objects, preview data, change columns and indexes, back up SQLite, and view definitions |
| SQL query | Write or design SQL in several queries, preview results, run statements, and export |
| Import data | Import a file/folder, export a template, or clear table data |
| Batch export | Export selected tables/views to Excel or CSV, with chosen fields, filters, and saved plans |
| Table from Excel | Create table structure from Excel |
| Stored procedures | Run procedures and inspect/edit supported definitions |
| Database migration | Convert SQL Server to SQLite, export SQL Server object scripts, or generate SQL Server scripts from SQLite |
| About | Application information and the error log folder |

1. Open **Connections** and connect to SQL Server or SQLite. In the **SQLite** tab, **Create blank database and connect** opens a save picker, creates a valid empty `.db` file and connects without saving its connection configuration. Existing files are never overwritten; choose a new filename. Canceling the picker preserves the current connection. Use **Table from Excel** afterward to create tables.
2. Open **SQL query**, double-click a table to generate SELECT or enter your own statement, and click **Run query**.
3. View the first 100 rows below the editor and click column headers to sort them. Use **Load full result** to search or export everything.
4. Use the export buttons for the full query result, or **Batch export** for selected tables and views.
5. Use **Import data** for its **Import a file** and **Batch import** tabs; **Clear data** empties the target table while keeping its structure.
6. Use **Stored procedures** to run procedures or inspect definitions, and **Database migration** to export a SQL Server database.
7. Open **Table from Excel** in the **Import and export** navigation group to create a table. To delete a table, select it in **Database objects** and choose **More → Drop table**. Creation defaults to the Excel sheet name; open a table editor from **Import data → Target table → Query&Edit** or **Database objects → select a table → Query&Edit**.

On **Import data**, select a **Target table** and click **Query&Edit** to open an independent Table editor, with add/edit/delete dialogs and full-table paging. The import inputs and existing query preview are preserved. Tables without primary keys can also be edited when a record can be located safely; SQL Server target choices display schema-qualified names, so same-named tables in different schemas can be selected independently. On **Batch export**, each table/view retains its own **Query data** button, independent of the export checkboxes. Export object previews reuse the query results tab and have the same 100-row preview, **Load full result** action, searching and sorting as SQL previews.

When saved connections exist, **Connections** opens on the **Saved connections** list: click **Connect** on a row, or **New connection** for the SQL Server and SQLite forms. Without saved connections it opens the form directly. If a saved SQLite connection fails, its row expands so you can enter the password. **More → Connection details** shows a read-only connection string with passwords hidden. **More → Edit** changes the name, the SQLite file, or the SQL Server server, database, and authentication; leave the password blank to keep the saved one. **Read-only** blocks changes through that connection. Saving does not test the connection, and an open connection keeps its current settings until you reconnect. Removing a saved connection removes its configuration, not the database.

Successful exports append the output file's full path to the bottom status message alongside the completion information. Batch CSV export lists the generated file paths. Failures show a short message in a dialog; the call stack goes to the [error log](#local-data-and-conversion). A failed Excel or CSV export keeps an existing file with the same name.

### SQL query

The left side lists tables and views with a search box; double-click a name to generate SELECT. SQL Server names distinguish schemas. The [user guide](USER-GUIDE.md#3-query-search-and-export) explains each step.

- **Editor:** line numbers, highlighting, **Format**, and suggestions while you type. Ctrl+Space opens the suggestions and F5 or Ctrl+Enter runs the query. When part of the SQL is selected, only that part runs.
- **Queries:** **New query** or Ctrl+T keeps up to 10 queries open, each with its own SQL, results, and messages. One query runs at a time.
- **Drafts and files:** the SQL of all queries is saved for each database and restored after reconnecting. Ctrl+O and Ctrl+S open and save `.sql` files.
- **History:** the last 20 statements per database, including failed ones. Drafts and history are stored on this computer as plain text; clear **Save on this computer** to turn this off and delete them.
- **More:** SELECT, UPDATE, and DELETE templates, `.sql` files, **Execute SQL…**, and **Clear editor**.

**Designer** builds a SELECT from several tables or views. Click **+** next to a table on the left to add it, then tick the output fields, then set aliases, order, sorting, and AND filters. Connect two fields to join their tables with INNER JOIN or LEFT JOIN; when field names and types suggest a single match, the join is added automatically. **Preview data** shows the first 100 rows below the canvas, where they can be hidden again, and **Use this SQL** places the statement in the editor.

### SQL safeguards and read-only connections

**Run query** runs a plain query directly. UPDATE or DELETE without WHERE, TRUNCATE, and DROP list their effect and ask first; other statements that may change data or structure show their SQL and ask, too. While **Execute SQL…** is running it can be canceled: unfinished changes are rolled back, and statements committed earlier are kept.

**Read-only** on a new or saved connection blocks changes to data and structure through that connection, and the header shows a badge. SQLite enforces this itself. For SQL Server the app blocks write statements and stored procedures, so use a database account with read permission only when you need a strict limit.

### Batch export

**Export Excel** and **CSV folder** export all data of the selected tables and views. Under **Advanced export options**, **Formatted** shows decimals as `1,234.50`, fits column widths, freezes the header, and adds filters; the stored values are unchanged. Its **Style** is **Compact** for reading on screen, **Report** for printing and sending (shaded rows, long text in full, page numbers), or **Grid** for checking and filling in (a border around each cell). Printing fits all columns on one page; very wide tables continue on further pages and repeat the first column. The choice is remembered, and **Formatted** also applies to Excel exports from database objects, query results, and the table editor. **Custom export…** opens a separate window for one export: choose fields, a filter, or a row limit for each object, the file format, CSV encoding and separator, and a file name with `{date}`, `{time}`, or `{name}`. **Save as plan** stores the objects and settings for the current database. Closing the window clears settings that were not saved as a plan.

### Import data layout and validation

The top card contains **Target table**, **Query&Edit**, **Export template**, and **Clear data**. The selected SQL Server schema/table identity is used consistently for editing, file/folder import, template export and clearing data. Excel worksheets and SQLite source tables still match the original unqualified table name. Below it, **Import a file** and **Batch import** switch the content inside one shared white card. The target table and file/folder paths remain available when switching tabs or navigating away.

SQL Server bulk import uses a 600-second timeout, including when field-length validation is enabled.

**Import a file** supports XLSX, XLS, CSV, and a SQLite database containing the matching source table. SQL Server import normalizes blank strings and whitespace to NULL for numeric, date/time, and bit destination columns in both normal and length-validation modes; text columns retain their contents. NOT NULL constraints without a usable default can still reject missing values. SQLite import resets parameter types for each row, matches shared destination columns case-insensitively, and ignores extra source columns. Blank strings and whitespace in numeric/date destination columns become NULL; text columns retain empty strings and whitespace. NOT NULL constraints still apply. A failed SQLite file import is rolled back, and its errors identify the target table and data-row number. Select **Validate field lengths before importing** to check SQL Server destination field lengths. **Batch import** appends supported CSV/XLSX files sequentially; validation is optional. A failed batch retains data already imported; the status identifies the failing file. **Export template** writes the selected table's columns to an empty Excel workbook. **Clear data** requires confirmation and retains the table structure.

When selected, **Validate field lengths before importing** checks SQL Server `nvarchar`/`nchar` lengths as rows are read. A length failure reports the source file, data-row number excluding the header, column, actual length, and allowed length in UTF-16 units. Values are not truncated. SQL Server bulk import may retain records written before a failure; SQLite file imports use a rollback transaction.

### Running SQL Server procedures with parameters

On **Stored procedures**, SQL Server procedures are grouped into **Without parameters** and **With parameters** tabs. Only the first tab offers selection and batch execution; the second offers **Run with parameters** per procedure. Classification reads only parameter existence alongside object names, excluding RETURN values. Defaulted and OUTPUT parameters count as parameters. Detailed parameter metadata loads only when the execution window is opened; definitions and parameter lists are not fetched at connection time. Reconnect after external signature changes to refresh classification. Enter values, select **NULL**, or choose **Omit** to let SQL Server use a default if one exists. An omitted required parameter produces a server error. Empty text remains an empty string. OUTPUT parameters support initial values; omitting one also means its output is not collected.

**Review and run…** displays the server/database, schema-qualified procedure and submitted values. Only **Confirm run** executes the command. The application passes typed SqlParameters, rechecks parameter metadata before execution, blocks duplicate submissions and window closure while running, and displays elapsed time, OUTPUT values and the procedure RETURN code separately from affected rows. Affected rows may be unavailable with NOCOUNT. Execution errors retain input; a failed or timed-out procedure may already have modified data, so inspect the database before retrying. Timeout is 120 seconds; execution is not automatically wrapped in an application transaction.

Supported inputs include common numeric, string, date/time, GUID and XML types. Decimal input currently uses .NET decimal's range/precision. Table-valued, binary, CLR/UDT and other unsupported parameter types disable this execution window. Complete value constraints and EXECUTE/metadata permissions are enforced by SQL Server. Result sets are not displayed in the parameter execution dialog. The existing batch button remains available without parameter configuration and now uses schema-qualified SQL Server names. SQLite converted scripts use their existing execution flow.

### SQL Server driver and dialog reliability

SQL Server uses Microsoft.Data.SqlClient 8.0.0. All application SQL Server connections use Encrypt=Mandatory and TrustServerCertificate=True by default, including saved connections with older settings. Traffic stays encrypted while server certificate validation is skipped. There is no certificate selection control. Updated saved settings are persisted after a successful connection. The Azure authentication extension is not included; the application supports SQL login and Windows authentication.

If opening a modal via JavaScript fails or times out, its controls remain available in a plain open dialog, preserving drafts. When the WebView disappears, pending confirmations are canceled. An executing procedure or definition save retains its operation lock until completion before the unavailable dialog is dismissed. SQLite errors retain their original stack trace.

### Database objects

**Database objects** is an independent sidebar page in the **Browse and query** navigation group. The searchable object list is on the left and the selected object's actions and data preview are on the right; **↻ Refresh objects** reloads the list. For SQLite, **⋯ → Back up database** creates a checked, timestamped copy beside the database file, shows its progress and can be canceled.

Objects are grouped into **Tables**, **Views**, and **Stored procedures**, with a matching-object count for each category. Names include the schema where available and sort by schema and name within each category. Search matches object names and schemas.

Select a table to preview its first 100 rows. **More → Show structure** lists column names, types, primary keys, auto-generated IDs, nullability, computed fields, and defaults, and its **Indexes** tab lists the indexes. SQL Server character lengths, decimal precision/scale, and temporal scale are formatted from metadata; spatial columns are included. SQLite defaults, generated columns, and rowid identity details load only when a table is selected. Check constraints and foreign keys are not listed.

Columns can be added, renamed, changed, or deleted, and indexes can be created or deleted. The complete SQL is shown first, and a rejected change is rolled back. Changing a type, default, or empty-value rule in SQLite rebuilds the table. Check constraints and foreign keys cannot be edited here. See [Change columns and indexes](USER-GUIDE.md#change-columns-and-indexes). Select a table and click **Query&Edit** to open its data editor; this is also available from Import data. **View definition** loads one view or procedure definition into a read-only dialog on request; opening this page does not load SQL bodies. For supported definition editing, use the definition actions on **Batch export** or **Stored procedures**. SQLite procedure parameter metadata is shown as not loaded. **↻ Refresh objects** reloads the cached object list and clears the selected details.

The table action bar shows **Import file → Export Excel → Clear Data → More**; **More** contains **Query&Edit**, **Show structure**, and **Drop table**. Import opens a dialog bound to the selected table and appends `.xlsx`, `.xls`, `.csv`, or `.db` data using the existing import pipeline; length validation is optional and off by default. SQLite source databases must contain a table with the same name. Export Excel exports all table rows using MiniExcel and reports the full output path in the status bar. Clear Data requires confirmation and removes all rows while keeping the table structure, using the same operation as Import data. Drop table requires confirmation and removes both structure and data; SQL Server targets are schema-qualified, and SQLite tables referenced by foreign keys are rejected. Successful deletion clears the selected details and stale query results and refreshes the schema. Shared table actions and import/button components are reused by the existing import and query export workflows.

View details also provide **Query data**, reusing Table editor in read-only mode with a 100-row preview and a **Load full result** action. SQL Server views are addressed by schema and name, including from Batch export. Procedure details provide **Run** for the current procedure only: SQL Server procedures with parameters use the existing parameter input, review and confirmation dialog; other procedures require execution confirmation. SQLite conversion warnings are retained. These actions share the existing query and procedure execution services and operation gate; running a procedure here does not change the Stored procedures page's checked items. Parameters are loaded only when Run is clicked.

The import dialog supports **Import a file** and **Batch import** tabs. Each source input and browse button share one row; switching tabs retains both paths and the target table. Batch import appends the folder's CSV and XLSX files using the same sequential importer, progress and partial-failure reporting as Import data. Length validation is optional and off by default for both modes.

### Table from Excel

Connect to SQL Server or SQLite, open **Table from Excel**, and select an XLSX or XLS file and worksheet. **Generate SQL** samples at most the first 1,000 data rows after the header (all rows if fewer) and uses the worksheet name as the table name and the first row as column names. Review the editable SQL, including the table name, then select **Create table** and confirm execution. The shared table lists refresh after successful execution. This creates structure only; use **Import data** to load rows afterward.

Empty cells, empty strings, and whitespace-only strings are ignored during inference; blank rows still count toward the 1,000-row limit. Native Excel dates and valid year-first date text (yyyy-M-d, yyyy/M/d, yyyy年M月d日, and supported year-first date/time forms) infer DATE on SQL Server when the sample contains only dates; any nonzero native time or explicitly written time in recognized date text promotes the column to DATETIME2. Date cells and recognized date text can coexist in one date column. Ambiguous day/month-first dates, numeric date codes, invalid dates, and columns containing other text remain text; SQLite dates use TEXT. Other nonblank text retains its text type, including leading-zero identifiers. Values beyond the sample may require wider numeric types or longer text columns; review the generated SQL before importing. SQL Server whole numeric columns use INT within its range and BIGINT when any value exceeds that range; SQLite uses INTEGER. Text, mixed-type, and empty columns use NVARCHAR(255) when the maximum invariant-text length within the sample is at most 255 UTF-16 code units, otherwise NVARCHAR(MAX); SQLite uses TEXT. Fractional numeric values use FLOAT/REAL. SQL Server pure dates use DATE, dates with time use DATETIME2, and booleans use BIT; SQLite dates use TEXT and booleans use INTEGER. A column named Id (case-insensitive) defaults to BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY on SQL Server, or INTEGER PRIMARY KEY AUTOINCREMENT on SQLite, regardless of its Excel values. Other columns initially allow NULL. Review the SQL to change this default. Empty or duplicate headers are rejected. Generated SQL never drops or overwrites an existing table. Changing the database connection clears the SQL draft so it can be regenerated for the new provider.

SQLite automatically creates the internal `sqlite_sequence` table when an AUTOINCREMENT table is created; it tracks the largest assigned IDs. This is expected. `INTEGER PRIMARY KEY` also assigns IDs automatically but may reuse deleted IDs; remove AUTOINCREMENT in the SQL editor only if that behavior is acceptable.

### Drop a table

Select the table in **Database objects**, then choose **More → Drop table**. Confirm before permanently deleting the table structure and all data. Cancel leaves it intact. For SQLite, the confirmation offers **Back up the database first**, which is not selected by default. SQLite incoming foreign keys block deletion; SQL Server enforces database dependencies. Successful deletion refreshes the table lists and clears stale selections and query previews. Use a Table editor tab to edit records.

### Table editor

Query results and table editing share the Table editor component. SQL queries and Query data open read-only previews that read and display the first 100 rows. **Load full result** asks for confirmation, runs the query again, and saves the complete result that is shown to a temporary on-disk snapshot. SQL that returns several results shows a button for each one, up to 20; search, sorting and export apply to the selected result. **Search** then scans that snapshot without rerunning the SQL and displays the first 100 matching rows. This can require additional time and temporary disk space for large results. SQL's own TOP or LIMIT still restricts the result being searched. Sorting operates on the displayed rows. The preview tab updates for subsequent queries and clears when the workspace clears its result. It has no add/edit/delete actions. Query&Edit opens a separate table session with full-table database paging, search, row counts and existing edit dialogs. Editing sessions remain bound to their original database and are not replaced by a new query preview.

There is no standalone Table Edit menu. Open a **Table editor** tab using **SQL query → Table → Query&Edit**, **Import data → Target table → Query&Edit**, or select a table on **Database objects** and click **Query&Edit**. SQL Server table choices include the schema. Each editor tab stays bound to its original database and table, even if the main workspace changes connections.

The editor reads 100 records per page and can page through the entire table; it does not share the query preview's 100-row limit. **Count matching rows** shows the total and the number of pages. Opening a table that is already open in the same connection returns to its tab, with filters, page, and drafts intact. For common key types, moving to the next or previous page continues from the last key, so rows are not skipped after earlier records are deleted. Rows are ordered by the primary key or discovered unique identifier when available. Composite primary keys are supported. SQL Server tables without primary keys use an enabled, unfiltered unique index with nonnullable key columns when available. Ordinary keyless SQLite tables use an unshadowed internal rowid, which is kept out of the grid and export. Otherwise original comparable column values locate records; zero or multiple affected rows roll back the whole edit/delete transaction. Unsupported fields remain read-only without disabling other editable fields. If no usable comparison columns or rowid exist, editing remains unavailable. The editor does not offer arbitrary SQL. Its inline search supports multiple AND conditions; **Advanced filters** additionally supports typed comparisons, ranges, multiple values and NULL checks, combined with AND. Applying simple search replaces the editor's advanced filters. Search runs against the entire table before counts/paging; paging, refresh, editing and exporting preserve applied conditions. Invalid values retain prior results and active filters. **Clear search** returns to the full table. Read-only query previews search the complete captured result; text comparisons ignore case and sorting uses the displayed matches.

#### Add records

Click **Add record** to open a new-record dialog. Auto-generated identities, computed columns, rowversion fields, and other read-only fields cannot be entered; manual primary keys can be supplied for new records. Required fields must be supplied. Untouched optional fields are omitted so the database applies their default or NULL. Entering and then clearing an optional text field explicitly submits an empty string.

**Save** performs a parameterized insert in a transaction. Failed inserts retain the input and show the error inside the dialog. Success closes the dialog and reloads the first page; the new record may be on a later page depending on its key. Closing a modified draft asks whether to discard it.

#### Edit records

Select one record and click **Edit** to open a field-editing dialog. Primary keys, selected unique-index keys, generated fields, binary fields and unsupported fields remain read-only. Fields scroll while **Save** and **Cancel** stay visible. Both Edit record and New record dialogs support dragging the title bar, resizing from the lower-right corner, and maximize/restore. Position and size are remembered within the current editor tab and clamped when the window shrinks; dialogs cannot move outside it. Focus the title bar or resize handle and use arrow keys for keyboard movement/resizing (Shift uses larger steps). Saving disables these controls. Delete confirmation remains centered and compact. Dates use yyyy-MM-dd and decimals use a dot. Save failures retain input and display the error in the dialog.

There is no **Set to NULL** checkbox. An untouched NULL field stays NULL, and entering a value replaces it. Clearing an existing text value saves an empty string; clearing numeric/date fields does not automatically set NULL and may fail validation. Existing non-NULL fields cannot explicitly be set to NULL through this editor.

#### Select and delete records

Use the checkbox at the top of the Select column to select or clear the **current page**. A partial selection shows a mixed checkbox state. Individual row selection is also available; loading another page clears the selection.

**Delete selected** opens a confirmation dialog with the database/table, record count, and primary-key summary. Confirming deletes records, not the table structure; database cascades and triggers still apply. A successful delete refreshes the page and moves back one page if the current page becomes empty.

#### Drafts and concurrent changes

Updates and deletes compare original row values to detect conflicts, and a conflict rolls back the operation. Cancel the draft and refresh after another tool changes the record. Dialogs prevent background interaction; clicking the backdrop does not close them. Escape follows the same close checks as Cancel. Saving disables duplicate submissions and closing until the operation finishes.

Drafts block paging and refresh. Closing an editor with a modified draft asks whether to discard it; finish or cancel drafts before closing the main application. Existing query-preview snapshots and other editor tabs are not automatically refreshed after a write.

### Query preview behavior

- Previews read and display the first 100 rows. Sorting operates on the displayed rows only.
- Query preview uses a 1,000-second command timeout. Search and the **Excel** / **CSV** buttons are available at once for results of up to 100 rows, and otherwise after **Load full result** finishes; loading can be canceled.
- **Load full result** runs the SQL again. Data may have changed since the preview. Export uses the loaded snapshot.
- The result table is read-only; SQL entered in the editor can still modify the database.

For operations with a save picker or confirmation dialog, elapsed-time measurement starts after the final confirmation, excluding time spent choosing a destination or waiting to confirm.

While a query or preview is being read, you can switch pages, browse objects, and open table editors; operations that write or change the connection wait until it finishes. Writing operations run one at a time and disable the page while they run; converting a database and executing SQL can be canceled from the status bar. Each independent table editor has its own operation guard and remains bound to its original connection. Confirmation dialogs support keyboard focus and Escape to cancel. Native Windows file pickers remain in use for opening files and choosing export destinations.

### Local data and conversion

Opening an existing SQLite database with **Connect and save** saves its configuration. Creating a blank database only creates and connects; it does not add a saved connection. Its destination selector returns a path without creating a placeholder file, and creation refuses to overwrite an existing file.

Saved connections are stored in `%LOCALAPPDATA%\DataPie\connections.db`. Connection strings are stored without application-level encryption and can contain database passwords; treat this file as private configuration.

Errors are recorded in `%LOCALAPPDATA%\DataPie\logs`. The log holds the time, operation, error type and code, and call stack. It leaves out the error text, because that can contain passwords, SQL, or data. At most two files of about 1 MB are kept, and nothing is sent anywhere.

SUBSTRING conversion uses compact `substr` when the start is a positive integer literal and the length is a nonnegative integer literal. The same-source suffix pattern SUBSTRING(value, n, LEN(value)-(n-1)) uses substr with rtrim to exclude trailing spaces; inputs shorter than the removed prefix return empty text rather than a SQL Server negative-length error. Other dynamic arguments and nonpositive starts retain compatibility handling.

YEAR/MONTH/DAY convert directly to integer casts of SQLite strftime. NULL or unparseable dates return NULL using SQLite behavior rather than forcing an overflow error; this differs from SQL Server error handling for invalid date text. LEFT with a nonnegative integer literal length uses compact substr.

When distributing a converted SQLite database, keep its generated `StoredProcedures` folder alongside it. New migrations store scripts in a subfolder named after the database file. Existing shared-folder exports remain readable. The application validates the staged database and script index before publishing, and cancellation before publishing preserves the previous output. Unsupported SQL is reported in the conversion results.

### Database migration: SQL Server object script

When connected to SQL Server, **Database migration** retains **Choose destination and convert** for SQLite conversion and adds a separate **Generate script** button. Choose a `.sql` destination to export object creation SQL from the current source database. Export requires SQL Server 2016 or later and database-level `VIEW DEFINITION` permission. Metadata is read on demand, without selecting table rows, changing source objects or executing the generated script.

The script includes non-system schemas and supported tables with field types, lengths, precision/scale, nullability, identity seed/increment, and computed expressions. Column COLLATE is emitted only when it differs from the source database default; other text columns inherit the target database default collation. Primary keys preserve their name, column order, ascending/descending keys and clustered/nonclustered form; creating a primary key necessarily creates its backing index. Defaults preserve their constraint name and expression. Views and procedures preserve their SQL bodies and persisted ANSI_NULLS/QUOTED_IDENTIFIER options; declarations become schema-qualified CREATE statements using current catalog names. Schema ownership is normalized to dbo rather than exporting source principals.

Foreign keys, independent UNIQUE/CHECK constraints, non-primary indexes, functions, triggers, user-defined types, sequences, permissions and data are excluded. Alias column types are expanded to base types with a warning. CLR user-defined/typed XML/encrypted/hidden/generated-always/FILESTREAM/column-set columns, legacy bound defaults and special tables such as temporal, memory-optimized and FileTable are not fully supported; affected tables are skipped with warnings. Encrypted, inaccessible, CLR or natively compiled module definitions are also skipped. EXECUTE AS/signature dependencies are reported; principals and signatures are not recreated.

Included objects are ordered using catalog dependencies. Excluded or unresolved dependencies, cross-database references and dependency cycles produce warnings for manual review; dynamic SQL dependencies may not be represented in the catalog. The script is not a complete database backup or version-downgrade tool and may require excluded objects to be created separately. Use a compatible target SQL Server and avoid concurrent source DDL while exporting.

SQL Server object scripts are saved as UTF-16 LE with a BOM, matching the supplied SSMS script encoding. Output contains no generated DROP statements or source-database USE directive. Review it before executing in the intended empty target database, using a GO-aware client such as SSMS. The application generates the complete text before replacing the destination through a sibling temporary file; a failed replacement preserves the previous file. Completion shows exported table/view/procedure counts, warning count, duration and full path. Warnings also appear as script comments and in a results dialog. No SMO dependency or server-side export procedure is installed.

### Converted procedure index

Each `.datapie-<hash>.json` in StoredProcedures now uses a version-2 object with DatabaseFile, GeneratedUtc, and Procedures. Each entry records Name, ScriptFile, Source, Status, Success, Warnings, and Error. Status is Success (fully converted and compiled), Partial (some statements skipped), or Failed. Success is true only for complete conversions; it does not prove business-semantic equivalence. Old name-array indexes remain readable. Regenerate conversion output to upgrade an existing index.

SQLite → SQL Server translates the current StoredProcedures/*.txt bodies rather than restoring original T-SQL. Indexed scripts require Status = Success; independent scripts without an index are also supported. Failed, partial and unsupported scripts are skipped with warnings. SQL Server → SQLite no longer stores original T-SQL.

### Database migration: SQLite → SQL Server

Connect to SQLite, select **Database migration → SQLite → SQL Server**, and choose a `.sql` destination. The export reads schema metadata and samples up to 1,000 returned rows per table for text column lengths and generates SQL Server table columns, primary keys, AUTOINCREMENT identity columns, indexes, supported foreign keys and simple views under dbo. It does not copy rows, connect to SQL Server, execute DDL, drop target tables or modify the source database.

Review all mappings: INTEGER becomes BIGINT. Databases converted from SQL Server get their original text, decimal, money, bit, date and GUID types back. In others, a text column with a declared length becomes NVARCHAR(n) if all its texts fit; any other TEXT/CHAR/CLOB uses NVARCHAR(255) when the sampled maximum length is <=255 UTF-16 code units, otherwise NVARCHAR(MAX). NULL, empty and whitespace-only values are ignored; mixed values remain text. Empty tables/columns default to NVARCHAR(255). Sampling has no explicit row ordering, and later rows may require a wider type, BLOB becomes VARBINARY(MAX), REAL becomes FLOAT, date/time declarations become DATETIME2 and other numeric declarations use DECIMAL(38,10). UNIQUE constraints become unique indexes. SQLite defaults, CHECK constraints, cascading actions, triggers and unsupported views or indexes require manual conversion and are reported; virtual/generated-column tables are skipped. The generated script uses GO batch separators and CREATE OR ALTER procedures. Execute it manually in the intended SQL Server database after reviewing warnings, schemas, permissions and object dependencies.

Supported procedure bodies include SELECT/INSERT/UPDATE/DELETE/WITH, common string and date functions, and DataPie parameter/local metadata. Dynamic SUBSTR bounds, SQLite-specific options and unknown functions require manual conversion. Review generated SQL for type, collation and NULL semantics. Only a .sql schema script is saved; no data is copied and no generated SQL is executed.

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
| `DataPieMaui.Tests/` | Console regression checks |

Generated directories such as `publish/`, `.vs/`, `bin/`, and `obj/` are excluded from Git. Source assets under `DataPieMaui/wwwroot/` remain tracked.

### Single file without trimming

Choose **SingleFileProfile** in Visual Studio, or run:

```powershell
dotnet publish DataPieMaui/DataPieMaui.csproj -c Release -p:PublishProfile=SingleFileProfile
```

The output is `publish/win-x64-single-file-untrimmed/DataPieMaui.exe`. This uses the standard .NET self-contained single-file bundle with compression, with both trimming and Native AOT disabled. The framework, Windows App SDK, application assemblies and local web assets are included; no adjacent web folder is required. Runtime files are extracted at startup. WebView2 Runtime is still required. Debug PDB files are omitted from the distribution. The SDK's full-extraction compatibility warning is expected for this Windows App SDK configuration.
