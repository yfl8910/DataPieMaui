# DataPieMaui user guide

[简体中文](USER-GUIDE.zh-CN.md) | [Project README](README.md)

This guide covers the Windows desktop application. Switch between English and 简体中文 at the top of the workspace; the moon button beside it offers **Use system setting**, **Light**, and **Dark**. Some settings and diagnostic messages may remain in English. The bottom status bar shows progress, errors, and export paths. Wait for a running operation to finish; queries, SQL execution, backups, and database conversion can be canceled from the status bar.

## Find a task

[1. Connect to a database](#1-connect-to-a-database) · [2. Browse database schema](#2-browse-database-schema) · [3. Query, search, and export](#3-query-search-and-export) · [4. Edit table data](#4-edit-table-data) · [5. Import data](#5-import-data)

[6. Batch export](#6-batch-export) · [7. Run stored procedures](#7-run-stored-procedures) · [8. Create a table from Excel](#8-create-a-table-from-excel) · [9. Database migration](#9-database-migration) · [10. Troubleshooting](#10-troubleshooting)

## First session

1. In **Connections**, connect to SQL Server or open a local SQLite file. Enable read-only mode when exploring an unfamiliar database. For SQL Server, use a read-only account to enforce permissions on the server.
2. Open **SQL query**, enter `SELECT 1 AS example` and press **F5** or **Ctrl+Enter**. If you select text, only the selection runs.
3. The preview shows the first 100 rows. For larger results, choose **Load full result** before searching or exporting. This runs the original SQL again, so the data may change.
4. To import a worksheet into a new table, use **Table from Excel** to review and create the schema. Then open **Import data**, select the target table manually, check the columns and import the rows. Creating the table alone leaves it empty.

## 1. Connect to a database

### SQL Server

1. Open **Connections → SQL Server** and enter the server, for example `server\instance`.
2. Choose **Windows** or **SQL Server** authentication. For SQL Server authentication, enter the username and password.
3. Click **Load databases**, select a database, and click **Connect and save**.
4. Later, the page opens on the **Saved connections** list; click **Connect** on a row. Use **New connection** to return to the forms and **More** to edit, view details, or delete an entry. When editing, leave the password blank to keep the saved one. The most recently used connections come first and show when they were last used; the one in use is marked **Connected**.

Select **Read-only** when you create or edit a connection to block changes to data and structure through this connection, for example for a production database. A change to a saved connection applies after you reconnect, and the header shows a **Read-only** badge. SQLite enforces this itself. For SQL Server, this app blocks write statements, stored procedures, and writes to temporary tables; use a database account with read permission only for a strict limit. With an availability group, a read-only connection may be routed to a readable secondary. Deleting an entry removes only its local configuration.

Connection loads an object list first; a table's fields are loaded when needed. The status bar reports connection, object-list, and workspace setup times. SQL Server connections are encrypted and trust the server certificate by default. Saved connection strings can contain passwords, so protect the local user configuration.

### SQLite

1. On the **SQLite** tab, click **Browse file** and choose an existing `.db`, `.sqlite`, or `.sqlite3` file.
2. Click **Connect and save**. If the file seems to be encrypted, the password field opens; you can also select **The file is encrypted and needs a password** yourself. SQLCipher 4 files with the default configuration are supported. The password is kept only for the session and must be re-entered after reconnecting.
3. To create a database, leave the encryption option off, click **Create blank database and connect**, and choose a new filename. This operation does not automatically save the connection.

<details>
<summary>Where are connections and logs stored?</summary>

Saved connections are stored in `%LOCALAPPDATA%\DataPie\connections.db`. Connection strings are stored without application-level encryption and can contain database passwords; treat this file as private configuration.

Errors are recorded in `%LOCALAPPDATA%\DataPie\logs`. The log holds the time, operation, error type and code, and call stack. It leaves out the error text, because that can contain passwords, SQL, or data. At most two files of about 1 MB are kept, and nothing is sent anywhere.

</details>

## 2. Browse database schema

Open **Database objects**, enter an object name in the search box, and choose from the table, view, and procedure categories. After clicking an object, the Up and Down keys go through the list. Select an object to see its actions. **↻ Refresh objects** reloads the object list.

- Table: the action area offers import, export, and clear data. **More** contains **Query&Edit**, **Show structure** (view and change columns and indexes, see below), **Check dates…** (SQLite only, see below), and drop table.
- View: query data or view its definition.
- Procedure: run it or view its definition.
- In the definition window, **Edit** changes a view or procedure. Review the differences and confirm to save. **Batch export** and **Stored procedures** open the same window. If a SQL Server definition has no schema name, saving adds it.

### Create views and stored procedures

Click **+ New** beside **Views** or **Stored procedures**, and enter a name and the content; for SQL Server, a schema can be chosen. The first line, `CREATE …`, is written for you: enter only the query of a view, or the parameters, `AS` and the statements of a procedure. Click **Create** or **Create copy**, or press `Ctrl+S`. **Preview SQL** is optional. If this fails, your text is kept and can be corrected.

- On the SQL page, **More → Save as view…** creates a view from the current or selected query.
- An existing object with the same name is never replaced. Creating a procedure does not run it.
- A view contains one query, and its column names must differ. SQL Server also needs a name for each column and does not allow `ORDER BY` alone.
- Read-only connections cannot create objects.

#### SQLite procedures

SQLite itself has no stored procedures. This program saves and runs them, and other programs cannot call them. They are written much like in SQL Server, with SQLite statements:

```sql
    @Id INTEGER,
    @Price DECIMAL = 1.5
AS
DECLARE @Now DATETIME = GETDATE();

IF @Price > 0;
    UPDATE Products SET Price = @Price, Changed = @Now WHERE Id = @Id;
ELSE;
    DELETE FROM Products WHERE Id = @Id;
END IF;
SELECT * FROM Products;
```

- Parameters come before `AS`; without parameters, start with `AS`. Types are `INTEGER`, `REAL`, `DECIMAL`, `TEXT`, `DATETIME`, `BIT` and `BLOB`, or SQL Server types such as `nvarchar(50)`, which cut values to their size. Default values must be constants.
- Variables are declared with `DECLARE`, after `AS` and before all other statements. Later, set them with `SET @name = …;` or `SET (@a, @b) = SELECT …;`. `SELECT @name = …`, as in SQL Server, is refused: SQLite would only compare the values.
- `SELECT`, `INSERT`, `UPDATE`, `DELETE`, `WITH`, `IF … ELSE … END IF` and `RETURN` can be used. End each statement with a semicolon, including `IF condition`, `ELSE` and `END IF`. Loops, creating tables and calling other procedures are unsupported.
- SQLite procedures with only `OUTPUT` or `OUT` parameters can run in a batch with default values or NULL. The report shows the outputs and any explicit integer return code. A nonzero code does not roll back changes. Use `RAISE` to fail the procedure.
- A procedure runs in one transaction. If it fails or is canceled, nothing is changed.
- Procedures are saved in the database file, so a backup, copy, move or new file name keeps them. Those that version 3.1 converted are in the folder `StoredProcedures` beside the database and can still be used. **Save in the database** on the **Stored procedures** page, or the first procedure that you create, edit or delete, saves all of them in the database. The files stay as they are and are no longer used. Version 3.1 does not see later changes.

### Copy and delete views and stored procedures

Select a view or a stored procedure, then use the **More** menu:

- **Copy as new view… / Copy as new procedure…** starts from the existing definition. The name gets `_copy`; the name, schema and text can be changed. The original stays as it is, and its permissions, indexes and triggers are not copied. If the text still contains the name of the original procedure, for example because it calls itself, a note asks you to check.
- **Delete view… / Delete procedure…** first lists the objects that use it and the triggers that are deleted with it, and shows the definition: click **Copy SQL** to keep it. For SQLite, a backup can be made first. Deleting a view or a SQL Server procedure cannot be undone in the program. In SQLite, uses are found by searching the text, so a column with the same name may be listed too; SQL built from text and other programs are not found.
- When a SQLite procedure is edited or deleted, its last 10 earlier texts are kept. Click **History** in its definition to compare and restore them. To bring back a deleted procedure, click **Deleted** on the **Stored procedures** page.

<details>
<summary>What should I check before editing a definition?</summary>

Use **View definition** beside a view on **Batch export**, or beside a procedure on **Stored procedures**. **Database objects** also offers a read-only definition viewer; the editing workflow described below is available through the first two pages. Only clicking this button reads the selected definition; initialization does not read SQL bodies. Viewing shows the original SQL and supports **Copy SQL**, **Edit** for supported objects, and **Close**. **Format SQL** is available only while editing the draft; it changes whitespace and indentation locally, adds a single blank line between statements and after completed blocks, preserves SQL tokens, and never saves automatically. Reformatting does not accumulate blank lines. Failures retain the draft. Click **Save changes** or press `Ctrl+S` to validate and save. Closing releases the text; reopening reads the latest definition. SQL Server permissions or encryption may prevent viewing a definition. SQLite shows converted procedure scripts. Database conversion still loads the definitions it needs.

### Editing SQL Server definitions

For ordinary SQL Server views and T-SQL procedures, **Edit** opens a draft. Saving validates one schema-qualified definition. Optionally select **Preview changes** to see a diff and the full SQL, then confirm or return to editing. Canceling or closing a modified draft prompts before discarding it.

The editor accepts CREATE, ALTER, or CREATE OR ALTER for the selected object and submits ALTER without executing the procedure. It rejects extra batches, object renames, encrypted definitions, and CLR/native procedures. A lightweight declaration scanner checks the exact target, quoted identifiers, comments, batch separators and unsupported options without a parser package. Complete syntax validation is performed by SQL Server during the save transaction, so some syntax errors appear only when saving. The scanner conservatively rejects extra view commands and bare GO/ENCRYPTION/NATIVE_COMPILATION/EXTERNAL keywords; quote identifiers that use these names. This is not a full T-SQL grammar parser. Indexed views and signed modules remain read-only to avoid losing indexes or signatures. ALTER permission is required. Definitions lacking explicit schema qualification must be qualified before saving.

Saving rechecks the original definition, modification version, and persisted SET options inside a transaction, preserves QUOTED_IDENTIFIER / ANSI_NULLS, and reloads the result before commit. Errors keep the draft for correction. Saves from this editor use a transaction-scoped application lock; external tools such as SSMS do not share that lock, so the optimistic check is not a guarantee against a simultaneous external DDL change between the check and ALTER. Coordinate concurrent schema changes. If a connection fails during commit, reopen the object to verify its actual state before retrying.

### Editing SQLite views and procedures

SQLite uses the same draft, diff, confirmation and unsaved-change controls. Views accept one `CREATE VIEW` statement for the selected `main` view. Saving reserves a database write transaction, checks the original text and schema version, and recreates the view and its triggers atomically. Validation prepares SQL without evaluating it and checks that previously valid views still compile. A view with triggers must retain its column names and order. Failures roll back the replacement and retain the draft. Column compatibility does not guarantee unchanged business semantics of triggers; review those when changing a view's logic.

The complete text of a procedure can be edited, with its parameters and variables, also if it was converted from SQL Server. SELECT/INSERT/UPDATE/DELETE/REPLACE and WITH statements, `SET`, `IF … ELSE … END IF` and `RETURN` are supported; DDL, transaction and connection commands are rejected. Validation uses EXPLAIN and does not run the procedure.

A change is saved in one transaction. If somebody else changed the definition after you opened it, nothing is saved and the draft is kept. The earlier text goes to the history table. The next run uses the saved text.

</details>

### Back up a SQLite database

Click **⋯ → Back up database** beside the data source name to create a timestamped copy in the same folder as the database, for example `shop.backup-20260102-030405.db`. The copy is checked before it is kept. The status bar shows the progress; **Cancel backup** stops it and removes the unfinished copy. When you clear or drop a table, change or delete a column, or execute SQL, the confirmation offers **Back up the database first**. It is not selected by default; select it when you need a backup. If the backup fails or is canceled, the action does not continue.

To restore, click **⋯ → Restore from backup** and choose a backup in the same folder or another file. The content of the current database is replaced; **Back up the current database first** is selected by default. The backup is checked first, and the current database stays unchanged if restoring fails or is canceled. Close table editing tabs before restoring; a read-only connection cannot be restored. You can also open a backup from **Database connection** to look at it. A backup of an encrypted database uses the same password, which must match the current one when restoring. Old backups are not removed automatically. Stored procedure scripts are separate files and are not included. For SQL Server, use the server's own backup features.

### Compact the database file

A SQLite file does not shrink by itself after deleting a lot of data. Click **⋯ → Compact database file** to see the current size and how much can be freed, then confirm. The data does not change, compacting can be canceled, and it needs some temporary disk space.

### Repair dates that cannot be read

If a date column of a SQLite table holds a single date that SQLite does not recognize, the whole table may fail to preview, edit, and export. Data imported earlier can contain such dates. Click **Check dates…** beside the preview error, or select the table and click **More → Check dates…**. The dates are listed by column and kind, with their number and an example:

- **Another way of writing it**, such as `2026/1/31`, becomes `2026-01-31`.
- **Date number of Excel**, such as `46053`, becomes `2026-01-31`. Check the example first.
- **Year at the end**, such as `3/4/2026`. If other dates in the column show the order of day and month, it is chosen for you; otherwise choose it yourself.
- **Not a valid date**, such as `N/A`, stays as it is unless you select it to store NULL.

Only the selected dates are repaired, and you can back up the database first. Either all of them are repaired or none; nothing changes if you cancel or the repair fails. Close this table's editing tab first.

### Back up a SQL Server database

With SQL Server connected, click **⋯ → Back up database** beside the data source name, check the file path, and start. The file is saved on the **database server**, not on this computer, and the SQL Server service needs permission to write to the folder.

- Progress is shown, and the backup can be canceled. An incomplete file may then be left on the server; delete it there.
- The finished backup is checked. If the account may not check backups, this is shown.
- The backup is copy-only, so scheduled backups are not affected. An existing file is never replaced.
- The account needs the `db_backupoperator`, `db_owner`, or `sysadmin` role. Restoring a SQL Server database is not available here; use a tool such as SSMS.

### View table sizes

With SQL Server connected, click **⋯ → Table sizes** to see the rows, data size, and index size of each table. Click a column header to sort, and a table name to show that table.

### Shrink the SQL Server log

Large deletes and updates make the SQL Server log file grow. With SQL Server connected, click **⋯ → Shrink log** beside the data source name to see the log size, the space in use, and the recovery model, then confirm the selected changes:

- **Change to the simple recovery model**: old log content is cleared automatically, so the log stops growing without end. Afterwards only the last full or differential backup can be restored, not any point in time, so keep making regular backups. This is not possible with an availability group or mirroring, and it stops log shipping. Disable any scheduled log backups.
- **Shrink to**: keeps some space, so that the file does not have to grow again for the next large change. The result can be slightly larger than the target.
- **Grow by 256 MB each time**: shown when the file grows by a percentage or in very small steps.

While a transaction is open, the log may not reach the target size. The session is shown, and is never ended for you. This needs the `db_owner` or `sysadmin` role, and data files are not shrunk.

A single statement that changes many rows still makes the log grow for a while. Use **More → Run in batches** on the SQL Query page instead, and **Clear Data** to empty a whole table.

### Change columns and indexes

Click **Show structure**, then switch between **Columns** and **Indexes**:

- **Add column**: enter a name, type, and default. A column that does not allow empty values needs a default to fill existing rows.
- **Edit**: change the name, type, default, or whether empty values are allowed. Primary key, auto-generated ID, and computed columns can only be renamed.
- **New index**: select columns in order and optionally make the index unique. Leave the name blank to generate one.
- **Delete**: remove a column or index. Indexes that belong to a primary key or unique constraint cannot be removed separately.

The complete SQL is shown before it runs. Before a column is changed or removed, or a table is deleted, the views, procedures and triggers that may be affected are listed too. Columns are found by searching the text, so other things with the same name may be listed; indirect uses, SQL built from text and other programs are not found. If the database rejects a change, everything is rolled back and your input is kept. Enclose text defaults in single quotes, for example `'New'`. Close the table's editing tab before changing its structure.

In SQLite, changing a type, default, or empty-value rule rebuilds the table, which can take a while for large tables. A change to a numeric type is refused if it would alter codes with leading zeros, numbers longer than 15 digits, or non-numeric text. A change to a date type is refused if the column holds empty text or dates that cannot be read, such as `2026/1/31`; write them like `2026-01-31` or set them to NULL first. SQL Server converts data by its own rules, for example rounding when decimal places are reduced, and there is no automatic backup. After a rename, update SQL Server views, procedures, and external programs yourself. SQLite updates its views and triggers, but not procedures: update them, then click **Check all** on the **Stored procedures** page.

**Clear data** preserves the table structure. It is refused while rows of another table still reference this one; clear those tables first. SQL Server never clears a table that a foreign key references, even if those tables are empty. **Drop table** deletes the structure and data. Check the destination database and object in the confirmation dialog.

## 3. Query, search, and export

1. Open **SQL query**, double-click a table or view to generate SELECT, use **More** to generate UPDATE or DELETE, or enter your own SQL in the editor. `{{Id}}` in a template stands for the key value: replace it, or keep the statement under **Saved SQL** and fill in the value each time.
2. Click **Run query** (or press F5 or Ctrl+Enter) to see the result below the editor. The result is read-only, but the SQL itself can modify the database. To run a non-query statement, use **More → Execute SQL…** and confirm. UPDATE/DELETE without WHERE, TRUNCATE, and DROP always list their effect and ask first; other statements that may change data or structure show their SQL and ask, too. Queries run directly. While SQL is executing, click **Cancel** next to **Running…** or **Cancel execution** in the status bar: unfinished changes are rolled back, and statements committed before that are kept. When part of the SQL is selected, the button becomes **Run selection**, and running or executing uses only that part.
3. The preview shows the first 100 rows. A result of up to 100 rows can be searched and exported to Excel or CSV at once. For a larger one, to search or export everything, click **Load full result** and confirm; this runs the query again, so data may have changed. Loading can be canceled. A `TOP` or `LIMIT` in the SQL still limits the result. Column headers sort the displayed rows. When the SQL returns several results, switch between them with the **Result 1**, **Result 2** buttons; up to 20 are kept. Search, sorting, export and **Load full result** apply to the result shown. If a query fails or is canceled, the results read before it are kept. When one of several statements fails, **Messages** shows its number and line (SQL Server: only the approximate line), and **Select in editor** takes you there.
4. For simple search, select a field and enter a value; added conditions use AND. **Advanced filters** supports equals, not-equals, contains, ranges, multiple values, NULL, and other operations, combined with AND. **Clear search** removes filters. A date without a time, such as `2026-01-31`, means the whole day and finds records at any time of that day; with a time, that time is compared.
5. After the full result is loaded, use **Excel** or **CSV** in the result bar to export it.

### Execution plans, scripts and batch updates

For a slow query, click **More → Show execution plan** to see how the database would read the data, without running the SQL. Highlighted steps, such as reading a whole table or using temporary space, may be slow on large tables. SELECT, INSERT, UPDATE, and DELETE are supported; a SQL Server account needs permission to view plans (SHOWPLAN).

With SQL Server connected, scripts that contain `GO` can be run directly. `GO` must be alone on its line. The batches run in order, and `GO 5` runs the batch before it five times. The script stops at the first batch that fails, and the message shows the batch and line. Changes completed by earlier batches are kept; an uncommitted transaction is rolled back.

**Saved SQL** keeps statements in which only a few values change each time. Write the SQL in the editor, write the parts that change as `{{name}}`, and click **Saved SQL → Save the current SQL**. Later, choose it, fill in the values, and click **Run** or **Put in editor**. The values used last are filled in for you.

```sql
DELETE FROM Orders WHERE CreatedAt < '{{before}}' AND Status IN ({{status}})
```

Put quotes around text and dates in the SQL; quotes inside a value are handled. Numbers and lists such as `1,2,3` need no quotes and are used exactly as typed, so check the complete statement in the window before running it. Changes to data still ask first. A saved statement is offered for the current database only, unless you offer it for all databases of the same type. The SQL and the values used last are saved on this computer as plain text; do not include passwords.

Press **Ctrl+F** to find and **Ctrl+H** to replace, or click **More → Find and replace**. Enter goes to the next match, **Shift+Enter** to the previous one, and **Esc** closes the bar. **Ctrl+Z** undoes a replacement.

When you use `BEGIN TRAN` (`BEGIN` in SQLite), include `COMMIT` in the same run. If it is missing, a message says so and the changes in the transaction are rolled back.

To delete or update many rows in SQL Server, click **More → Run in batches**. It splits one `DELETE` or `UPDATE` into small batches that are committed one by one, which keeps the log small and affects other users less:
- A saved `DELETE` or `UPDATE` can run this way too: choose it in **Saved SQL**, fill in the values, and click **Run in batches**.
- The number of rows is shown first, and you can set the rows per batch and a pause between batches. Progress is shown while it runs, and you can stop at any time.
- Each matching row is processed at most once. An update needs a table with a primary key, and cannot change that key.
- After a stop or an error, the unfinished batch is rolled back, but **earlier batches are not restored**. To continue a delete, run the same SQL again. To continue an update, add the condition shown in the window, so that no row is updated twice.
- Only one table is supported, without `JOIN`, `TOP`, `OUTPUT`, `WITH`, variables, or a query inside `SET`.
- The log is cleared between batches only with the simple recovery model. Other models need log backups.

### History, tabs and designer

The editor suggests tables, views, columns, and keywords while you type: use the arrow keys to choose, Tab or Enter to accept, Esc to close, and Ctrl+Space to open the list. After `o.` it lists the columns of the table with the alias `o`.

**History** keeps the last 20 SQL texts you ran in each database, including failed ones. Click one to place it in the editor; **Restore previous SQL** undoes that. History is saved on this computer as plain text, including any passwords or personal data in the SQL. Clearing **Save on this computer** deletes the saved history and SQL drafts of all databases; later content lasts until you close the app.

Click **New query** or press Ctrl+T to keep up to 10 queries open. Each has its own SQL, results, and messages; the history is shared. One query runs at a time, and you can look at the others meanwhile. After closing a query, click **Undo** in the status bar to bring it back. Opening a `.sql` file or a query from **Database objects** uses a new query when the current one has content.

The SQL of all queries is saved automatically for each database and restored, without results and without running it, when you connect again after switching databases or restarting the app. Use **More** to open or save a `.sql` file, or press Ctrl+O and Ctrl+S in the editor. UTF-8, UTF-16, and GBK files up to 5 MB can be opened; files are saved as UTF-8 and always contain the whole text.

**Designer**, at the right of the toolbar, builds a query from the tables and columns you choose. Write a date in a condition as `2026-01-31` or `2026-01-31 08:30`; a date without a time means the whole day here, too.

**Query&Edit** opens an independent editor for the selected database table; it uses the table itself, rather than the SQL editor's result.

## 4. Edit table data

Select a table on SQL query, Import data, or Database objects, and click **Query&Edit**. The editor displays 100 records per page and can browse the whole table. Search, paging, refresh, and **Export Excel** use the currently applied conditions.

1. **Add record**: enter editable values and save. The database supplies defaults or NULL for omitted optional fields; generated fields cannot be entered.
2. **Edit**: double-click a record, or select it and click **Edit**; change it in the dialog, and save. Primary keys, generated fields, and unsupported fields are read-only. An unchanged NULL remains NULL. Clearing a text field saves an empty string; click **Set to NULL** next to the field for NULL. Clearing a number or date field saves NULL.
3. **Delete selected**: select one or more rows, optionally use **Select all** for the current page, then review and confirm deletion.
4. Closing a modified draft requires confirmation. Record dialogs support dragging, resizing, and maximizing.

Tables without primary keys can be edited when records can be located safely. Writes are rejected or rolled back if a record cannot be identified uniquely or has changed; refresh and check before retrying. Simple and advanced filters are applied separately in this editor: applying simple search replaces the advanced filters. When searching, paging, or refreshing a large table takes a while, **Cancel search** or **Cancel loading** appears; after canceling, the previous records are still shown.

## 5. Import data

Need a target table? [Create one from Excel](#8-create-a-table-from-excel), then return here to import the rows.

1. On **Import data**, choose the target table. No table is preselected after you connect. Optionally click **Export template** for an empty Excel workbook with column headers.
2. **Import a file** supports `.xlsx`, `.xls`, `.csv`, and `.db`. Choose a file and click **Import file**. Multi-sheet workbooks or SQLite sources need a matching worksheet/source-table name.
3. **Batch import** processes the folder's CSV and XLSX files sequentially and skips the temporary `~$` files that Excel creates while a workbook is open. Source data is appended; generated IDs are supplied by the database.
4. With SQL Server connected, to check `nvarchar` / `nchar` lengths, open **Advanced options** and select **Validate field lengths before importing**. An overlength error identifies the file, data-row number, column, actual length, and allowed length. Leave it unchecked for normal import.
5. **Low-memory XLSX import** (under **Advanced options**) is enabled by default. Field review and import use ExcelDataReader. Clear the checkbox to use MiniExcel. Check headers and dates before importing unfamiliar files. In batch mode this setting affects only XLSX files.

If a file has columns that the table does not have, they are listed first, and the other columns are imported only after you agree to skip them. A folder import asks once. Columns missing from the file use database defaults or NULL; a required field with no usable value causes failure.

If a number column contains text, thousands separators, or a percent sign, or an integer column contains decimals, nothing from the file is written, and the message names the row and column. Date columns accept dates that start with the year, such as `2026-01-31`, `2026/1/31`, or `2026年1月31日`. Forms in which day and month could be confused, such as `1/31/2026`, are refused in the same way. These rules do not depend on the language or region of the computer, and real date and number cells in Excel are not affected.

Foreign keys are checked: if a referenced row does not exist, nothing from the file is written, so import the parent table first. SQL Server also checks CHECK constraints, except those that are disabled. **Imports into SQL Server do not fire the triggers of the table.**

Column names are not case-sensitive; for example, `name` in the file is imported into the column `Name`. If a cell shows an Excel error such as `#N/A` or `#DIV/0!`, nothing from the file is written, and the message names the row and column. Correct the formula or clear the cell, then import again. Columns that are not imported do not matter.

Imports into SQL Server have no total time limit and can be canceled. If another connection locks the data they need, they wait up to 600 seconds; canceling does not take effect during this wait. In a folder import, previously successful files remain imported after a later failure; check the destination before retrying.

Click **Cancel import** at the bottom to stop an import; nothing from the current file is added. In a folder import, finished files are kept, and importing the folder again in the same window continues with the canceled file. **Review files and fields** opens every file; click **Cancel reading** to stop it when the files are large.

Empty strings and whitespace in numeric and date columns become NULL, as do blank SQL Server bit values. Text columns preserve the input. Check NOT NULL constraints before importing.

## 6. Batch export

Excel starts in **Standard** mode. The app remembers your choice under **Advanced export options**.

Under **Batch export**, select objects on the Tables or Views tab; Select all affects the current tab only. Click **Export Excel** or **CSV folder** and choose a destination to export all data. For a workbook that is ready to read, choose **Formatted** under **Advanced export options**: decimals show thousands separators and two decimal places, dates without a time show only the date, and the header stays visible with filters. Only the display changes; cells keep the full values. Numbers longer than 15 digits are saved as text, because Excel cannot store them exactly. The choice is remembered. **Formatted** also applies when you export to Excel from database objects, query results, or the table editor. Dates that Excel cannot store correctly, such as those before 1900, are saved as text in every format. Per-object query and definition buttons do not change export selections. When an export finishes, click **Open file** or **Open folder** next to the message at the bottom; for several files there is only **Open folder**. The same buttons appear after exporting data or an import template on other pages. Click **Cancel export** to stop an export; no incomplete file is left, and existing files with the same name are not changed.

**Custom export…** opens a separate window. Its settings apply only to custom exports, not to the two export buttons on the page:

- **Objects**: the window starts with the objects selected on the page; **+ Add tables or views** adds more. Click an object to choose its fields, add one filter, or limit the rows. Date filters include **This month** and **Last month**, calculated when the export runs. In SQLite, dates must start like `2026-01-31`; other formats are reported instead of being skipped.
- **Format**: encoding, separator, and the Excel writer are under **More options**. Excel writes one workbook or one file per object. CSV writes one file per object, in UTF-8 by default; choose GBK for programs that need it.
- **File name**: use `{date}` and `{time}`, and `{name}` when each object has its own file. You are asked before files are replaced, and a failed export keeps the old files.
- **Export plan**: **Save as plan** stores the selected objects and all settings for next time. Going back to **No plan** or deleting a plan clears the selected objects and settings. You are asked before unsaved changes are discarded or your selection is replaced. Plans are kept on this computer and belong to the current database; they no longer appear if its file path or server changes. Deleted objects are reported and skipped.
- **Close**: closing the window clears the selected tables and views and all settings of this export. Saved plans are kept. You are asked first if the settings were neither exported nor saved.

## 7. Run stored procedures

### Run a batch and save its order

1. In **Stored procedures → Without parameters**, search and select procedures in the order you want.
2. Choose **Run selected procedures**. Drag items, use the buttons or arrow keys, or choose **Sort by name**.
3. To reuse the selection and order, name it under **Save as a plan**. Choose the plan at the top of the page next time. Plans are local to this computer and database.
4. Confirm the order. The batch stops at the first failure.

### Supply parameters

Open **With parameters → Run with parameters**. Enter values or select NULL. SQL Server supports omitted parameters and SQLite shows defaults. Choose **Review and run…**, check the database, procedure and values, then confirm.

### Save results or cancel a run

- When a run returns messages, results or errors, the dialog groups them by procedure and previews 100 rows per result. Choose **Copy messages** to keep the log.
- **Before closing the dialog**, choose **Export results to Excel** to save each result on its own sheet. Each procedure can retain up to 512 MB of results. Beyond that limit, only the first 100 rows are shown.
- **Cancel run** stops the current procedure and skips the rest. A failed or canceled SQLite procedure rolls back. SQL Server changes already committed remain in place. Check the data before retrying.

See [SQLite procedure syntax and examples in Chinese](SQLITE-PROCEDURES.zh-CN.md).

<details>
<summary>SQL Server parameter types, defaults and return values</summary>

On **Stored procedures**, SQL Server procedures are grouped into **Without parameters** and **With parameters** tabs. Only the first tab offers selection and batch execution; the second offers **Run with parameters** per procedure. Classification reads only parameter existence alongside object names, excluding RETURN values. Defaulted and OUTPUT parameters count as parameters. Detailed parameter metadata loads only when the execution window is opened; definitions and parameter lists are not fetched at connection time. Reconnect after external signature changes to refresh classification. Enter values, select **NULL**, or choose **Omit** to let SQL Server use a default if one exists. An omitted required parameter produces a server error. Empty text remains an empty string. OUTPUT parameters support initial values; omitting one also means its output is not collected.

**Review and run…** displays the server/database, schema-qualified procedure and submitted values. Only **Confirm run** executes the command. The application passes typed SqlParameters, rechecks parameter metadata before execution, blocks duplicate submissions and window closure while running, and displays elapsed time, OUTPUT values and the procedure RETURN code separately from affected rows. Affected rows may be unavailable with NOCOUNT. Execution errors retain input; a failed or canceled procedure may already have modified data, so inspect the database before retrying. Execution is not automatically wrapped in an application transaction.

Supported inputs include common numeric, string, date/time, GUID and XML types. Decimal input currently uses .NET decimal's range/precision. Table-valued, binary, CLR/UDT and other unsupported parameter types disable this execution window. Complete value constraints and EXECUTE/metadata permissions are enforced by SQL Server.

</details>

## 8. Create a table from Excel

Under **Table from Excel**, select an Excel file and worksheet. The first row supplies column names. Click **Generate SQL**; types are inferred from the first 1,000 data rows. Click **Cancel reading** to stop reading a large file. Review and edit the SQL as needed, then click **Create table** and confirm. This creates structure only; import records separately. To delete a table, use **Database objects → More → Drop table**.

<details>
<summary>How Excel column types are inferred</summary>

Empty cells, empty strings, and whitespace-only strings are ignored during inference; blank rows still count toward the 1,000-row limit. Native Excel dates and valid year-first date text (yyyy-M-d, yyyy/M/d, yyyy年M月d日, and supported year-first date/time forms) infer DATE on SQL Server when the sample contains only dates; any nonzero native time or explicitly written time in recognized date text promotes the column to DATETIME2. Date cells and recognized date text can coexist in one date column. Ambiguous day/month-first dates, numeric date codes, invalid dates, and columns containing other text remain text; SQLite dates use TEXT. Other nonblank text retains its text type, including leading-zero identifiers. Values beyond the sample may require wider numeric types or longer text columns; review the generated SQL before importing. SQL Server whole numeric columns use INT within its range and BIGINT when any value exceeds that range; SQLite uses INTEGER. Text, mixed-type, and empty columns use NVARCHAR(255) when the maximum invariant-text length within the sample is at most 255 UTF-16 code units, otherwise NVARCHAR(MAX); SQLite uses TEXT. Fractional numeric values use FLOAT/REAL. SQL Server pure dates use DATE, dates with time use DATETIME2, and booleans use BIT; SQLite dates use TEXT and booleans use INTEGER. A column named Id (case-insensitive) defaults to BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY on SQL Server, or INTEGER PRIMARY KEY AUTOINCREMENT on SQLite, regardless of its Excel values. Other columns initially allow NULL. Review the SQL to change this default. Empty or duplicate headers are rejected. Generated SQL never drops or overwrites an existing table. Changing the database connection clears the SQL draft so it can be regenerated for the new provider.

SQLite automatically creates the internal `sqlite_sequence` table when an AUTOINCREMENT table is created; it tracks the largest assigned IDs. This is expected. `INTEGER PRIMARY KEY` also assigns IDs automatically but may reuse deleted IDs; remove AUTOINCREMENT in the SQL editor only if that behavior is acceptable.

</details>

## 9. Database migration

> SQLite procedures are saved in the database, and a backup contains them. If the **Stored procedures** page says that they are still in a folder, click **Save in the database** first.

Under **Database migration**:

- With SQL Server connected, choose a destination to convert to SQLite. Indexes and unique constraints are converted too. When it is done, a window lists each default value, index, view, procedure, or trigger that was not converted or differs, with the reason; **Show details** on the page opens it again. Procedures can use parameters, local variables, assignments (also from a query, such as `SELECT @a = Price FROM …`), `IF … ELSE`, and queries; views and queries can use common date, text, and conversion functions. `+` is converted when the column types show whether it adds numbers or joins text; otherwise the object is skipped with a note. Unsupported statements such as loops and temporary tables are skipped with a note. Converted text columns ignore upper and lower case of A to Z in comparisons, as SQL Server does, unless the source column distinguishes them. Ranges in `LIKE`, such as `[a-c]`, are not supported and are skipped with a note. `REPLACE` distinguishes upper and lower case in SQLite; objects where this can matter are listed in the result. Unlike in SQL Server, spaces at the end of ordinary text columns matter in comparisons. When you edit or import in a converted database, `char` / `nchar` values are filled with spaces, and texts longer than their column are refused; SQL that you run yourself is not checked. Triggers are not converted, and active ones are listed. SQLite stores decimals with about 15 significant digits; longer ones are rounded, and the result lists the columns and how many values changed. Procedures are saved in the new database, and the result lists those that were not converted. You can cancel at any time; if you cancel or the conversion fails, no file is written and an existing file stays unchanged. A destination that another program is using is reported before the conversion starts.
- With SQL Server connected, generate a SQL Server object script containing supported schemas, tables, primary keys, defaults, views, and procedures. It excludes data, other indexes and constraints, functions, triggers, and user-defined types. Review warnings and dependencies.
- With SQLite connected, generate a SQL Server script with tables, keys, indexes, simple views, and supported procedures. It neither copies data nor executes SQL. Views that might return other values in SQL Server are skipped and listed with the reason. Unique indexes on fields that can be empty ignore the empty values, as in SQLite. Review inferred types, omitted objects, and warnings.

<details>
<summary>Conversion rules and script limitations</summary>

SUBSTRING conversion uses compact `substr` when the start is a positive integer literal and the length is a nonnegative integer literal. The same-source suffix pattern SUBSTRING(value, n, LEN(value)-(n-1)) uses substr with rtrim to exclude trailing spaces; inputs shorter than the removed prefix return empty text rather than a SQL Server negative-length error. Other dynamic arguments and nonpositive starts retain compatibility handling.

YEAR/MONTH/DAY convert directly to integer casts of SQLite strftime. NULL or unparseable dates return NULL using SQLite behavior rather than forcing an overflow error; this differs from SQL Server error handling for invalid date text. LEFT with a nonnegative integer literal length uses compact substr.

To distribute a converted SQLite database, only the database file is needed. A `StoredProcedures` folder that exists at the destination is neither changed nor used by the new database.

### Database migration: SQL Server object script

When connected to SQL Server, **Database migration** retains **Choose destination and convert** for SQLite conversion and adds a separate **Generate script** button. Choose a `.sql` destination to export object creation SQL from the current source database. Export requires SQL Server 2016 or later and database-level `VIEW DEFINITION` permission. Metadata is read on demand, without selecting table rows, changing source objects or executing the generated script.

The script includes non-system schemas and supported tables with field types, lengths, precision/scale, nullability, identity seed/increment, and computed expressions. Column COLLATE is emitted only when it differs from the source database default; other text columns inherit the target database default collation. Primary keys preserve their name, column order, ascending/descending keys and clustered/nonclustered form; creating a primary key necessarily creates its backing index. Defaults preserve their constraint name and expression. Views and procedures preserve their SQL bodies and persisted ANSI_NULLS/QUOTED_IDENTIFIER options; declarations become schema-qualified CREATE statements using current catalog names. Schema ownership is normalized to dbo rather than exporting source principals.

Foreign keys, independent UNIQUE/CHECK constraints, non-primary indexes, functions, triggers, user-defined types, sequences, permissions and data are excluded. Alias column types are expanded to base types with a warning. CLR user-defined/typed XML/encrypted/hidden/generated-always/FILESTREAM/column-set columns, legacy bound defaults and special tables such as temporal, memory-optimized and FileTable are not fully supported; affected tables are skipped with warnings. Encrypted, inaccessible, CLR or natively compiled module definitions are also skipped. EXECUTE AS/signature dependencies are reported; principals and signatures are not recreated.

Included objects are ordered using catalog dependencies. Excluded or unresolved dependencies, cross-database references and dependency cycles produce warnings for manual review; dynamic SQL dependencies may not be represented in the catalog. The script is not a complete database backup or version-downgrade tool and may require excluded objects to be created separately. Use a compatible target SQL Server and avoid concurrent source DDL while exporting.

SQL Server object scripts are saved as UTF-16 LE with a BOM, matching the supplied SSMS script encoding. Output contains no generated DROP statements or source-database USE directive. Review it before executing in the intended empty target database, using a GO-aware client such as SSMS. The application generates the complete text before replacing the destination through a sibling temporary file; a failed replacement preserves the previous file. Completion shows exported table/view/procedure counts, warning count, duration and full path. Warnings also appear as script comments and in a results dialog. No SMO dependency or server-side export procedure is installed.

### Converted procedure index

Procedures that were converted completely or in part are saved in the new database, the latter with a note. Failed ones are not saved and only listed in the result. Procedures with the same name in several schemas get the schema name, for example `dbo.UpdateStock`. A complete conversion means that all statements compile; it does not prove business-semantic equivalence. If the source has a table or view named `_datapie_procedures` or `_datapie_procedure_history`, rename it first.

SQLite → SQL Server translates the current text of the procedures, including edits. Those that were only partly converted, or use unsupported syntax, are skipped and reported.

**A partially converted procedure with remaining writes is blocked before its first statement.** Find `-- UNSUPPORTED:` in the definition, restore the missing logic from the original procedure, then remove the corresponding markers and test the corrected definition. Read-only partial procedures can still run and may return incomplete results.

Export converts a constant `LIMIT n` on a simple ordered query to `TOP (n)`. A single-table text projection can join text columns, string literals and two-argument text `COALESCE` expressions with `||`. The exporter uses Unicode string addition. Review pagination, compound limits and operands of unknown type manually.

A literal `RAISE` can become `THROW 50001`. Straight-line writes followed by an unconditional error use a standalone transaction that rolls back before throwing. Call this generated procedure outside any existing transaction. Conditional rollback, dynamic messages and complex transactions need manual review.

### Database migration: SQLite → SQL Server

Connect to SQLite, select **Database migration → SQLite → SQL Server**, and choose a `.sql` destination. The export reads schema metadata and samples up to 1,000 returned rows per table for text column lengths and generates SQL Server table columns, primary keys, AUTOINCREMENT identity columns, indexes, supported foreign keys and simple views under dbo. It does not copy rows, connect to SQL Server, execute DDL, drop target tables or modify the source database.

Review all mappings: INTEGER becomes BIGINT. Databases converted from SQL Server get their original text, decimal, money, bit, date and GUID types back. In others, a text column with a declared length becomes NVARCHAR(n) if all its texts fit; any other TEXT/CHAR/CLOB uses NVARCHAR(255) when the sampled maximum length is <=255 UTF-16 code units, otherwise NVARCHAR(MAX). NULL, empty and whitespace-only values are ignored; mixed values remain text. Empty tables/columns default to NVARCHAR(255). Sampling has no explicit row ordering, and later rows may require a wider type, BLOB becomes VARBINARY(MAX), REAL becomes FLOAT, date/time declarations become DATETIME2 and other numeric declarations use DECIMAL(38,10). UNIQUE constraints become unique indexes. SQLite defaults, CHECK constraints, cascading actions, triggers and unsupported views or indexes require manual conversion and are reported; virtual/generated-column tables are skipped. The generated script uses GO batch separators and CREATE OR ALTER procedures. Execute it manually in the intended SQL Server database after reviewing warnings, schemas, permissions and object dependencies.

Supported procedure bodies include SELECT/INSERT/UPDATE/DELETE/WITH, common string and date functions, and DataPie parameter/local metadata. Dynamic SUBSTR bounds, SQLite-specific options and unknown functions require manual conversion. Review generated SQL for type, collation and NULL semantics. Only a .sql schema script is saved; no data is copied and no generated SQL is executed.

Procedure export supports `UPDATE … SET … FROM … WHERE …` with one source table distinct from the target, optional aliases and multiple assignments. The generated SQL explicitly joins the target and keeps the full predicate in `INNER JOIN … ON`. Use the reported line numbers to check that each target row matches at most one source row. Multiple matches can yield unpredictable values. Rewrite self-joins, multiple sources and joined updates without a WHERE clause manually.

</details>

## 10. Troubleshooting

For SQL Server, the app sets no overall time limit on SQL execution, procedures, imports, exports or migrations. Imports wait up to 10 minutes for locked data. Use **Cancel** to stop a running task. Previously committed changes remain in the database.

- **Slow connection:** review the connection and object-list timings in the status bar; check the server name, network, and permissions. Table fields load on demand. Refresh the objects after external changes.
- **Import timeout:** check file size, SQL Server load, blocking, and network conditions. Verify destination data before retrying. An import into SQL Server waits up to 600 seconds for data that another connection locks.
- **Cannot edit a table:** check permissions and the page's explanation. A keyless table still needs safe record identification; binary and other unsupported fields are read-only.
- **Search misses records:** wait for the preview's full-result capture to finish. Search only covers rows returned by the original SQL; check field, type, and value, then clear and retry.
- **Something keeps failing:** open **About** and click **Open log folder**. `errors.log` shows what failed and where, without passwords, SQL, or data, so you can attach it to a report.
- **Where is the file?** Check the status bar after completion.
