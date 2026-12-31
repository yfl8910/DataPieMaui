# Release notes

English | [简体中文](CHANGELOG.zh-CN.md)

## Unreleased

Changes since 3.1.0, to be included in the next version.

### Interface

- Imports no longer start with the first table selected, to avoid importing into the wrong one. All pages sort tables by schema and name.
- The connection list marks the current connection. Status messages are cleared when you change pages.
- **Clear data** moved from **More** to above the table. The **Stored procedures** page can be searched, shows the number of procedures on each tab, and opens the tab that has any.
- The execution order of several selected procedures can be changed. They run in the order you select them; in the window shown before the run, drag them, use the buttons or the Up and Down keys, or sort them by name. The selection and its order can be saved as a plan.
- After procedures run, a window shows what they printed or returned (up to 100 rows for each result), and which ones failed or did not run. **Copy messages** copies the text, and **Export results to Excel** saves the complete results, each on its own sheet.
- The **Stored procedures** page opens and responds faster when there are many procedures.
- With SQL Server, running SQL and procedures, imports, exports, and migrations no longer have a total time limit that stops them halfway; cancel them when needed. An import waits up to 10 minutes for data that another connection locks.
- On a Windows that is not in English, common SQL Server errors are recognized again, for example text that is too long during an import.
- If the selection in the SQL editor cannot be read, nothing runs, instead of the risk of running the whole script.
- Definitions of views and procedures can be edited from the **Database objects** page. If a SQL Server definition has no schema name, saving adds it instead of refusing.
- Views and stored procedures can be created: click **New** beside the category on the **Database objects** page, or keep a query with **More → Save as view** on the SQL page. The complete SQL is shown first, and an existing object is never replaced.
- Stored procedures can be written for SQLite too, with parameters, variables and `IF … ELSE`. A failed run changes nothing, and one that only reads runs while another program writes. `RAISE` stops with a message and undoes the changes, and errors name the line. The parameters of procedures converted from SQL Server can be changed too.
- SQLite procedures are saved in the database file, so a backup, copy or new file name keeps them. After an edit or a deletion, the last 10 earlier texts are kept: compare and restore them with **History**, and bring back deleted procedures. Procedures of version 3.1 in the folder `StoredProcedures` can still be used; **Save in the database** on the **Stored procedures** page moves them into the file. Version 3.1 does not see later changes.
- Views and stored procedures can be copied as a new object or deleted, with **More** on the **Database objects** page. Before deleting, the objects that use it are listed and its definition is shown, so that it can be kept.
- Before a table is deleted, or a column is changed or removed, the views, procedures and triggers that may be affected are listed. For SQLite, **Check all** on the **Stored procedures** page finds procedures whose tables or columns are missing.
- **Back up** on the **Database objects** page is now in the **⋯** menu beside the data source name, together with **Restore from backup**, so that more of the name is shown.
- The Up and Down keys go through the object and table lists.
- The window remembers its size, its place and whether it was maximized. The first time it opens in the middle of the screen, no longer partly hidden by the taskbar.
- Hidden navigation, object and table lists and the height of the SQL editor are remembered. The buttons of the SQL page fit on one line at the default window size.
- Simpler pages for the SQL designer, new connections, and database migration.
- Common errors appear in the language of the interface and say what to do, including common SQL Server errors, failed connections, and problems with files and folders.

### SQL queries

- F5 also runs the query, as in SSMS.
- While SQL that changes data runs, or when it fails, the status bar says so instead of calling it a query.
- Creating a table from Excel, editing saved SQL, and editing the definition of a view or procedure now have syntax colors, line numbers, and find and replace (Ctrl+F).
- Typing in long SQL no longer lags: with 1,000 lines, each key takes about 0.15 s instead of about 2 s.
- When the SQL in the editor cannot be saved on this computer, the page says so and it is tried again later. Very long SQL is saved as well.
- SQL Server scripts with `GO` can be run directly, including repeats such as `GO 5`.
- When one of several statements fails, its number and line are shown, and **Select in editor** takes you there (SQL Server: only the approximate line).
- Large SQLite scripts run faster: 40,000 statements take about 0.2 seconds instead of about 48. A script stops at the first error.
- **Saved SQL** can be exported to a file and imported on another computer. The values used last are left out by default.
- If SQL starts a transaction without `COMMIT`, a message says that its changes were rolled back, instead of reporting success.
- In the SQL designer, a date without a time means the whole day, and text that is not a date is reported.

### Import and export

- After **Table from Excel** has created a table, the import page can be opened with the new table, the file and the worksheet already chosen, even if you renamed the table.
- **Formatted** Excel export shows decimals with thousands separators and two decimal places, and keeps the header row in place with filters. Columns and rows are compact, and long headers use two lines. Choose a style: **Compact** for the screen, **Report** for printing and sending, with long text shown in full, or **Grid** with a border around each cell. Printing on A4 repeats the header and fits all columns on one page; very wide tables continue on further pages. Only the display changes; full values are kept. The choice is remembered.
- After an export, **Open file** or **Open folder** opens the result.
- CSV files from **Batch export** and query results are now saved in UTF-8, so rare characters and emoji no longer turn into question marks. For GBK, use **Custom export**.
- Decimal columns of SQLite no longer show extra digits in pages and exported files: `19.99` stays `19.99` instead of `19.98999…`, and whole numbers with more than 15 digits are complete.
- TIME columns of SQLite are shown and exported as times, without the date of today. Dates that earlier edits or imports stored there are not removed automatically.
- Imported and edited SQLite dates are written like the dates the column already holds (`2026-01-02` or `2026-01-02 00:00:00`), so that a search for equal dates finds them. Dates stored earlier are not rewritten.
- Exported GUIDs and binary values can be imported again. SQLite stores them in the form the column already uses, and yes/no columns as 1 and 0.
- MiniExcel exports keep numbers with more than 15 digits, binary values and time zones complete, and stop with a message at more than 32,767 characters in a cell. Imports with MiniExcel no longer read dates in January and February 1900 one day early.
- CSV imports keep spaces around texts. Spaces around column names do not prevent a match.
- SQLite databases on network paths such as `\\server\folder\data.db` can be opened and imported. The window no longer freezes while a network location does not answer.
- Filters on SQLite TIME columns compare times: `9:00` finds `09:15:00` as later, and `8:30` equals `08:30:00`.
- Excel keeps only milliseconds. An export says which columns hold more exact times.
- Imports and exports can be canceled. A canceled export leaves no incomplete file and keeps the existing one. A canceled import undoes the current file; files already finished in a folder import are kept.
- If a file has columns that the table does not have, they are listed first and skipped only after you agree.
- SQLite imports check numbers and dates. If a value is not valid, its row and column are shown and nothing from the file is written.
- Numbers from Excel no longer get an extra `.0` in SQLite text columns, for example codes and phone numbers.
- Imports into SQL Server read dates and decimals the same on every computer. Ambiguous forms such as `3/4/2026` and `1,5` are refused with their row and column; remove thousands separators first. `1` and `0` can be imported into bit columns.
- Imports check foreign keys, and CHECK constraints in SQL Server. If a row does not fit, nothing from the file is written. Import parent tables first.
- A cell with an Excel error such as `#N/A` stops the import and is shown with its row and column, instead of silently becoming empty.
- Importing a small file into a large SQLite table is faster.
- Column names are no longer case-sensitive when importing into SQL Server.
- A SQLite table is not cleared while rows of another table still reference it; the message names that table.
- Folder imports skip the temporary `~$` files that Excel creates while a workbook is open.

### Table editing and stored procedures

- Double-click a row to edit it. Text fields can be **Set to NULL**.
- Slow searches, paging, and refreshes of large tables can be canceled; the previous records are still shown.
- **Check dates** finds and repairs dates that SQLite cannot read, so that the table opens again.
- Before a SQLite column is changed to a date type, its values are checked. The change is refused if a date cannot be read, because the whole table could no longer be opened.
- Dates that cannot be read are refused when editing encrypted SQLite tables.
- Searching for a date without a time finds records at any time of that day.
- Stored procedures show progress and can be canceled. SQLite procedures can run with parameters.

### Database migration

- Converting SQL Server to SQLite includes indexes and unique constraints. It can be canceled at any time, and a canceled or failed conversion leaves no incomplete file.
- Columns with decimals that are too long to be stored exactly are listed in the result.
- Texts are compared as in SQL Server: upper and lower case of A to Z are the same, except in columns that distinguish them, and spaces at the end of `char` columns do not matter; editing and importing fill them with spaces. Text columns keep their length, and longer texts are refused when you edit or import. This applies to newly converted databases; convert earlier ones again.
- Parameters and variables of procedures keep to their declared length, decimals, and date type. `LIKE '[a-c]%'`, which SQLite does not support, is skipped with a note.
- More views and stored procedures are converted, with common date, text, and conversion functions, and `IF … ELSE`, `RETURN`, and variable assignments in procedures.
- SQL Server scripts generated from SQLite include indexes, unique constraints, and simple views.
- SQL Server scripts generated from SQLite keep the declared length of text columns. For databases converted from SQL Server, they also restore types such as `char`, `varchar`, `decimal(10,2)`, `money`, `bit`, and `date`; integers become `BIGINT`. Decimal places are only restored for newly converted databases.
- When it is done, objects that were not converted or differ are listed by type with the reason, including triggers. The list can be opened again.

### Fixes

- Dates before 1900 no longer appear as `####` in exported Excel files, and 1900-01-01 no longer becomes 1900-01-02.
- SQLite records with dates that have no time, no seconds, or a `T` can now be saved and deleted.
- Required fields can no longer be left empty in a new record.
- The SQL designer no longer flickers after all fields are selected.
- In SQL Server scripts generated from SQLite, averages of integer columns in procedures keep their decimals.
- In SQLite procedures without `IF` or assignments, comparing a `DECIMAL` parameter with a calculated value no longer gives a wrong result.
- `N'text'` defaults are no longer lost when converting SQL Server to SQLite.

### Other

- .NET MAUI was updated to 11.0.20, and the ASP.NET and logging components to 11.0.1.
- The SQL Server driver was updated to Microsoft.Data.SqlClient 8.0.0, and the Excel component to MiniExcel 2.0.1.

## 3.1.0 (2026-12-25)

Version 3.1 reorganizes the interface, adds Chinese, and improves SQL editing, data safety, and database maintenance.

### Interface

- Chinese and English, switchable at any time. A new dark appearance can follow the system.
- When connections are saved, the app opens on their list and connects with one click. Connections can be renamed and edited, and recently used ones come first.
- Query results and table editors open as tabs in the main window instead of separate windows.
- The **Database Objects** page shows tables, views, and stored procedures, previews data, changes columns and indexes, and clears or deletes tables.

### SQL queries

- A new editor with syntax colors, suggestions for tables, columns, and keywords, find and replace, and running only the selected SQL.
- Several query tabs, drafts that are kept, opening and saving `.sql` files, and a history of the last 20 SQL texts for each database.
- **Saved SQL** keeps statements you use often. Write the parts that change as `{{name}}`, fill in the values, and run.
- The **SQL designer** builds queries over several tables from the tables and columns you choose.
- When the SQL returns several results, you can switch between them. Running SQL can be canceled.
- Execution plans, with steps that may be slow highlighted.
- Advanced filters. Results of up to 100 rows can be searched and exported at once.

### Data safety

- SQL that changes data or structure asks first, with a special warning for statements such as UPDATE or DELETE without WHERE.
- A connection can be read-only, which blocks changes to data and structure.
- Encrypted SQLite (SQLCipher) databases can be opened, backed up, and restored. SQLite passwords are not saved.
- Before clearing data, deleting a table, or changing columns, you can choose to back up the SQLite database first.

### Database maintenance

- SQLite: one-click backup, restore from a backup, and compacting the file to free space.
- SQL Server: back up a database on the server, and see how much space each table uses.
- **Shrink log** makes the SQL Server log file smaller and can switch to the simple recovery model.
- **Run in batches** splits large deletes and updates into small batches, with progress and a stop button, to keep the log small.

### Import, export, and table editing

- **Custom export** chooses columns and filters, and saves them as an export plan.
- Import, batch export, and table lists can be searched. During imports, the database generates new identity Ids instead of using the values in the file.
- Tables without a primary key can be edited.
- When an export fails, the existing file is kept and no empty file is left behind.

### Speed and reliability

- Faster connections, query previews, paging, imports, and exports. Large tables open without waiting for the total row count.
- Upgraded to the final release of .NET 11.
- Errors are logged on this computer, without passwords, SQL, or data. Open the log from the **About** page.

### Upgrading from 3.0

- Close the old version and run the new one. Saved connections are kept.
- Query previews now show the first 100 rows first (previously up to 1,000). Click **Load full result** to search or export everything.
- **Table design** is now **Table from Excel**, and deleting tables moved to the **Database Objects** page.
- Excel export no longer uses EPPlus.
- Microsoft Edge WebView2 Runtime and Windows 10 version 1809 or later are still required.
