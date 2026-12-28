using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.ViewModels;
using DBUtil;
using Microsoft.Data.SqlClient;

namespace DataPieMaui.Services.Shared;

/// <summary>Saves, edits and removes connections, and opens a database with the settings entered on the connection page.</summary>
public sealed class ConnectionActionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private ConnectionStore Store => Context.ConnectionStore;
    private WorkspaceForm Form => Context.Form;
    // 0 when the database was opened without a saved connection.
    private int connectedId;

    /// <summary>Reads the saved connections without changing the status.</summary>
    internal Task LoadAsync()
    {
        var (status, chineseStatus) = (State.Status, State.ChineseStatus);
        return RunAsync("Load connections", async watch =>
        {
            watch.Start();
            await ReloadAsync();
            State.SetStatus(status, chineseStatus);
        });
    }

    private async Task ReloadAsync()
    {
        Context.Connections = await Task.Run(() => Store.Load());
        Context.ConnectionsInitialized = true;
    }

    /// <summary>Selects a saved connection and forgets the password typed for another one.</summary>
    public void Select(int id)
    {
        if (Context.Operations.IsRunning) return;
        Form.SelectedConnectionId = id;
        var selected = Context.Connections.FirstOrDefault(x => x.Id == id);
        Form.ConnectionString = selected == null ? "" : ConnectionCredentials.Display(Info(selected).ConnectionString);
        Form.SqliteEncrypted = false;
        Context.Notify();
    }

    /// <summary>Saves an edited connection. Returns whether it was saved.</summary>
    internal async Task<bool> SaveAsync(ConnectionDraft edit)
    {
        bool saved = false;
        await RunAsync("Save connection", async watch =>
        {
            Required(edit.Name, "Enter a connection name.", "请输入连接名称。");
            if (edit.IsSqlite)
            {
                Required(edit.Path, "Select a database file.", "请选择数据库文件。");
                // An unchanged path may be on a drive that is currently disconnected.
                if (edit.PathChanged && !await PathCheck.RunAsync(() => File.Exists(edit.Path.Trim()))) throw new UserException("Select an existing SQLite database.", "请选择已存在的 SQLite 数据库文件。");
            }
            else
            {
                Required(edit.Server, "Enter a server address.", "请输入服务器地址。");
                Required(edit.Database, "Enter a database name.", "请输入数据库名称。");
                if (edit.Authentication != "Windows") Required(edit.UserName, "Enter a username.", "请输入用户名。");
            }
            watch.Start();
            var record = edit.ToRecord();
            await Task.Run(() => Store.Save(record));
            await ReloadAsync();
            saved = true;
            // Forget the previous selection, including a password typed for the old settings.
            ClearSelection();
            Form.SqliteEncrypted = false;
            bool reconnect = edit.ReadOnlyChanged && State.IsConnected;
            State.SetStatus($"Connection saved: {record.Dbname}{(reconnect ? ". Reconnect to apply the read-only setting." : "")}", $"已保存连接：{record.Dbname}{(reconnect ? "。只读设置在重新连接后生效。" : "")}");
        });
        return saved;
    }

    public Task DeleteAsync() => RunAsync("Delete connection", async watch =>
    {
        var item = SelectedConnection();
        if (!await Dialogs.ConfirmAsync("Delete connection", "Delete only the saved connection configuration: " + item.Dbname, "Delete",
            "删除连接", $"将删除已保存的连接配置「{item.Dbname}」。", "删除")) return;
        watch.Start();
        await Task.Run(() => Store.Delete(item.Id));
        ClearSelection();
        await ReloadAsync();
    });

    public Task ConnectSavedAsync() => RunAsync("Connect to database", async watch =>
    {
        var original = SelectedConnection();
        var record = new Dbinfo { Id = original.Id, Dbname = original.Dbname, Dbtype = original.Dbtype, ConnectionStrings = Info(original).ConnectionString };
        if (record.Dbtype == DatabaseTypes.SQLite) record.ConnectionStrings = ConnectionCredentials.WithSqlitePassword(record.ConnectionStrings, Form.SqlitePassword);
        watch.Start();
        await ConnectAsync(record, false);
        await Task.Run(() => Store.Save(record, used: true));
        await ReloadAsync();
    });

    public Task LoadDatabasesAsync() => RunAsync("Load databases", async watch =>
    {
        var connection = SqlConfig("master").GetSQLmasterConstring(); watch.Start();
        Context.Databases = await Task.Run(() => { using var access = (SqlServerDbAccess)DbAccessFactory.Create(connection, DatabaseTypes.SqlServer); return access.GetDataBaseInfo().ToArray(); });
        Form.DatabaseName = Context.Databases.FirstOrDefault() ?? "";
    });

    public Task ConnectServerAsync(bool save = true) => RunAsync("Connect to SQL Server", async watch =>
    {
        var name = Required(Form.DatabaseName, "Select a database.", "请选择数据库。"); watch.Start();
        await ConnectAsync(NewConnection(name, DatabaseTypes.SqlServer, SqlConfig(name).GetConstring()), save);
        Form.NewReadOnly = false;
    });

    public Task BrowseSqliteAsync() => RunAsync("Select SQLite file", async watch =>
    {
        var path = await SelectSqliteFileAsync();
        if (path == null) return;
        watch.Start(); Form.SqlitePath = path; Form.SqlitePassword = "";
        Form.DetectEncrypted(await PathCheck.RunAsync(() => ConnectionCredentials.MayBeEncrypted(path)));
    });

    /// <summary>Changes the file of a connection being edited.</summary>
    internal Task BrowseAsync(ConnectionDraft edit) => RunAsync("Select SQLite file", async watch =>
    {
        var path = await SelectSqliteFileAsync();
        if (path == null) return;
        watch.Start(); edit.Path = path;
    });

    private Task<string?> SelectSqliteFileAsync() => Desktop.OpenAsync(".db", ".sqlite", ".sqlite3");

    public Task ConnectSqliteAsync(bool save = true) => RunAsync("Connect to SQLite", async watch =>
    {
        string file = Form.SqlitePath;
        var (exists, encrypted) = await PathCheck.RunAsync(() => (File.Exists(file), ConnectionCredentials.MayBeEncrypted(file)));
        // Ask for the password only when the file seems to need one.
        if (encrypted && !Form.SqliteEncrypted)
        {
            Form.DetectEncrypted(true);
            State.SetStatus("This file is encrypted or not a SQLite database. If it is encrypted, enter its password.", "这个文件已加密，或者不是 SQLite 数据库。如果已加密，请输入密码。");
            return;
        }
        if (!exists) throw new UserException("Select an existing SQLite database.", "请选择已有的 SQLite 数据库文件。");
        var path = Path.GetFullPath(file); watch.Start();
        await ConnectAsync(NewConnection(Path.GetFileNameWithoutExtension(path), DatabaseTypes.SQLite,
            new DBConfig { ProviderName = DatabaseTypes.SQLite, DataBase = path, UserPwd = Form.SqlitePassword }.GetConstring()), save);
        Form.NewReadOnly = false;
    });

    /// <summary>Creates a blank database. The system dialog is shown in the language of the page.</summary>
    public Task CreateSqliteAsync(Func<string, string, string> text) => RunAsync("Create SQLite database", async watch =>
    {
        if (Form.SqliteEncrypted) throw new UserException("Clear the password to create a blank, unencrypted database. Creating encrypted databases is not supported.", "请清除密码以创建未加密的空数据库。");
        var selectedPath = await Desktop.SelectNewFilePathAsync(text("NewDatabase", "新数据库"), ".db", text("Create blank SQLite database", "创建空 SQLite 数据库"));
        if (selectedPath == null) return;
        var path = Path.GetFullPath(selectedPath);
        if (await PathCheck.RunAsync(() => File.Exists(path)))
        {
            await ShowExistingDatabaseAsync(path);
            return;
        }
        watch.Start();
        if (!await Task.Run(() => CreateBlankDatabase(path)))
        {
            watch.Stop();
            await ShowExistingDatabaseAsync(path);
            return;
        }
        Form.SqlitePath = path;
        await ConnectAsync(new Dbinfo { Dbname = Path.GetFileNameWithoutExtension(path), Dbtype = DatabaseTypes.SQLite, ConnectionStrings = new DBConfig { ProviderName = DatabaseTypes.SQLite, DataBase = path }.GetConstring() }, false);
        watch.Stop();
        State.SetStatus($"Blank SQLite database created and connected in {watch.Elapsed.TotalSeconds:F1} s · File: {path}",
            $"已创建并连接空 SQLite 数据库，耗时 {watch.Elapsed.TotalSeconds:F1} 秒。文件：{path}");
    });

    /// <summary>Returns false when the file exists. An existing database is never overwritten.</summary>
    private static bool CreateBlankDatabase(string path)
    {
        // Reserve a new file atomically; never truncate an existing database.
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException) when (File.Exists(path)) { return false; }
        using var connection = DBUtil.SQLiteConnections.Plain(new() { DataSource = path, Pooling = false });
        connection.Open();
        // Materialize a valid SQLite header and empty schema without adding a user table.
        using var command = new SQLiteCommand("VACUUM", connection);
        command.ExecuteNonQuery();
        return true;
    }

    private async Task ShowExistingDatabaseAsync(string path)
    {
        State.SetStatus("Database creation canceled: the selected file already exists.", "所选文件已存在，已取消创建数据库。");
        await Dialogs.AlertAsync("File already exists", $"{path} already exists. Choose a new filename to create a blank database. To open this database, use Browse file and Connect and save.",
            "文件已存在", $"文件 {path} 已存在。请使用新文件名创建空数据库。要打开此数据库，请使用“浏览文件”和“连接并保存”。");
    }

    // Opens the database and resets the pages that show its contents.
    private async Task ConnectAsync(Dbinfo record, bool save)
    {
        bool connecting = true;
        var progress = new Progress<string>(value =>
        {
            if (connecting && State.Busy)
                State.SetStatus(value, value switch
                {
                    "Connecting to database…" => "正在连接数据库…",
                    "Reading database object list…" => "正在读取数据库对象列表…",
                    _ => null
                });
        });
        try { await Database.ConnectAsync(Info(record), progress); }
        catch (Exception) when (record.Dbtype == DatabaseTypes.SQLite)
        {
            throw new UserException("Unable to open the SQLite database. Check the file, permissions and password. Encrypted files must use SQLCipher 4 with default encryption settings.", "无法打开 SQLite 数据库。请检查文件、权限和密码。加密文件须使用 SQLCipher 4 的默认加密设置。");
        }
        finally { connecting = false; }
        var setupWatch = System.Diagnostics.Stopwatch.StartNew();
        State.DatabaseType = Type;
        connectedId = record.Id;
        // The user chooses the target of an import. A preselected table could receive the wrong data.
        Form.ImportTable = "";
        Form.QueryTable = Database.Schema!.Tables.FirstOrDefault() is { } first ? TableSelection.Key(first, Type) : "";
        await Context.SqlDrafts.OpenAsync();
        Form.ImportPath = Form.ImportFolder = "";
        Form.CreateTableSql = "";
        Form.GeneratedTableSql = null;
        Context.ClearResults();
        Form.ExportTab = "Table";
        Form.ExportSearch = "";
        Form.ProcedureTab = "WithoutParameters";
        Form.ProcedureSearch = "";
        Context.LoadExportObjects(preserveSelection: false);
        Context.Procedures.Clear();
        Context.Procedures.AddRange(Database.Schema.DefinitionObjects.Where(o => o.Kind == "Procedure").Select(o => new SelectableObject(o.Name, o.Kind) { DefinitionObject = o }));
        State.Connection = record.Dbname + " · " + record.Dbtype;
        if (save) { await Task.Run(() => Store.Save(record, true, used: true)); await ReloadAsync(); }
        if (record.Dbtype == DatabaseTypes.SQLite) Form.SqliteEncrypted = false;
        Form.ConnectionTab = "";
        Context.Section = "Query";
        setupWatch.Stop();
        State.SetStatus("Connected · " + Database.ConnectionTiming + $" · Workspace {setupWatch.Elapsed.TotalSeconds:F2}s",
            "已连接 · " + Database.ChineseConnectionTiming + $" · 工作台初始化 {setupWatch.Elapsed.TotalSeconds:F2} 秒");
    }

    private void ClearSelection()
    {
        Form.SelectedConnectionId = 0;
        Form.ConnectionString = "";
    }

    private Dbinfo SelectedConnection() => Context.Connections.FirstOrDefault(x => x.Id == Form.SelectedConnectionId) ?? throw new UserException("Select a connection.", "请选择连接。");
    private static DatabaseConnectionInfo Info(Dbinfo record) => new(record.Dbtype, record.ConnectionStrings, record.Dbname);

    private Dbinfo NewConnection(string name, string type, string connectionString) => new()
    {
        Dbname = name, Dbtype = type,
        ConnectionStrings = Form.NewReadOnly ? ConnectionAccess.WithReadOnly(connectionString, type, true) : connectionString
    };

    private DBConfig SqlConfig(string name) => new()
    {
        ProviderName = DatabaseTypes.SqlServer, ServerName = Required(Form.Server, "Enter a server address.", "请输入服务器地址。").Trim(), DataBase = name,
        ValidataType = Form.Authentication, UserName = Form.UserName, UserPwd = Form.Password
    };

    /// <summary>Whether the open database was opened with this saved connection, or is the one it points to.</summary>
    internal bool IsCurrent(Dbinfo record)
        => Database.Connection is { } connection && connection.DatabaseType == record.Dbtype
            && (connectedId == 0 || connectedId == record.Id)
            && Location(record) is { Length: > 0 } location
            && location.Equals(Location(new() { Dbtype = connection.DatabaseType, ConnectionStrings = connection.ConnectionString }), StringComparison.OrdinalIgnoreCase);

    internal static bool IsReadOnly(Dbinfo record)
    {
        try { return ConnectionAccess.IsReadOnly(record.ConnectionStrings, record.Dbtype); }
        catch (Exception ex) when (IsDamaged(ex)) { return false; }
    }

    /// <summary>The file, or the server and database. One damaged entry must not hide the others.</summary>
    internal static string Location(Dbinfo record)
    {
        try
        {
            if (record.Dbtype == DatabaseTypes.SQLite) return new SQLiteConnectionStringBuilder(record.ConnectionStrings).DataSource;
            var builder = new SqlConnectionStringBuilder(record.ConnectionStrings);
            return builder.DataSource + " · " + builder.InitialCatalog;
        }
        catch (Exception ex) when (IsDamaged(ex)) { return ""; }
    }

    private static bool IsDamaged(Exception ex) => ex is ArgumentException or FormatException or KeyNotFoundException;
}
