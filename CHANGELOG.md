# Release notes

English | [简体中文](CHANGELOG.zh-CN.md)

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
