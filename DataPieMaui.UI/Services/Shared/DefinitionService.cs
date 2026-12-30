using DataPieCore;
using DBUtil;
using DataPieMaui.ViewModels;

namespace DataPieMaui.Services.Shared;

public sealed class DefinitionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private const string ProcedureTemplate = "    -- @Id int = 0\nAS\nBEGIN\n    SET NOCOUNT ON;\n\n    \nEND";
    private const string ScriptTemplate = "    -- @Id INTEGER = 0\nAS\n\n";

    /// <summary>Lets the user create a view or procedure. Returns the new object, or null when none was created.</summary>
    /// <param name="query">The query that a new view starts with.</param>
    public Task<DefinitionObject?> CreateAsync(string kind, string query = "") => CreateAsync(kind, query, null);

    /// <summary>Lets the user create an object with the same definition and another name.</summary>
    public Task<DefinitionObject?> CopyAsync(DefinitionObject source) => CreateAsync(source.Kind, "", source);

    private async Task<DefinitionObject?> CreateAsync(string kind, string query, DefinitionObject? source)
    {
        DefinitionObject? created = null;
        await RunAsync(kind == "View" ? "New view" : "New stored procedure", async watch =>
        {
            Database.EnsureWritable();
            var connection = Database.Connection!;
            var copied = source == null ? null : NewDefinition.Copy(source, connection.DatabaseType, await ReadTextAsync(connection, source));
            bool sqlServer = connection.DatabaseType == DatabaseTypes.SqlServer;
            var (schemas, own) = !sqlServer ? ([], kind == "View" ? "main" : "") : await Task.Run(() =>
            {
                using var access = (SqlServerDbAccess)DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
                return access.ReadSchemas();
            });
            var form = new NewDefinitionForm(kind, connection.DatabaseType, State.Connection, schemas, source?.Schema ?? own,
                copied?.Body ?? (kind == "View" ? query.Trim() : sqlServer ? ProcedureTemplate : ScriptTemplate), (item, body) =>
            {
                if (!ReferenceEquals(connection, Database.Connection)) throw new UserException("Connection changed. Reopen this window.", "数据库连接已变化，请重新打开此窗口。");
                return Task.Run(() =>
                {
                    using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
                    access.CreateDefinition(item, body, copied);
                });
            }, source, source == null ? "" : FreeName(source), copied);
            await Dialogs.ShowAsync(form);
            if (form.Created is not { } target) return;
            string label = TableSelection.Label(target, connection.DatabaseType);
            var (done, chineseDone) = kind == "View" ? ($"View {label} created", $"视图 {label} 已创建") : ($"Procedure {label} created", $"存储过程 {label} 已创建");
            State.SetStatus(done + ".", chineseDone + "。");
            if (!await Context.RefreshAfterChangeAsync(form.Title, done, chineseDone)) return;
            created = Database.Schema!.DefinitionObjects.FirstOrDefault(o => o.Kind == kind && o.Schema == target.Schema && o.Name == target.Name);
        });
        return created;
    }

    private static async Task<ObjectDefinition> ReadTextAsync(DatabaseConnectionInfo connection, DefinitionObject item)
    {
        var definition = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            var definition = access.ReadDefinition(item);
            // Converted procedures keep their parameters apart from the statements.
            return access is SQLiteDbAccess file && item.Kind == "Procedure" ? definition with { Sql = file.ReadProcedureText(item.Name) } : definition;
        });
        return definition.Sql.Length > 0 ? definition : throw new UserException(definition.Notice, definition.ChineseNotice);
    }

    /// <summary>A name for a copy that the object list does not contain yet.</summary>
    private string FreeName(DefinitionObject source)
    {
        var schema = Database.Schema!;
        bool Taken(string name) => schema.DefinitionObjects.Any(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) || schema.Tables.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        string start = (source.Name.Length > 120 ? source.Name[..120] : source.Name) + "_copy", name = start;
        for (int number = 2; Taken(name); number++) name = start + number;
        return name;
    }

    /// <summary>Deletes a view or procedure after showing its definition and what uses it.</summary>
    public Task DropAsync(DefinitionObject item) => RunAsync(item.Kind == "View" ? "Delete view" : "Delete stored procedure", async watch =>
    {
        Database.EnsureWritable();
        var connection = Database.Connection!;
        var (definition, uses) = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            return (access.ReadDefinition(item), access.ReadUses(item));
        });
        string label = TableSelection.Label(item, connection.DatabaseType);
        bool view = item.Kind == "View", script = !view && connection.DatabaseType == DatabaseTypes.SQLite, hidden = definition.Sql.Length == 0;
        static string List(IReadOnlyList<string> names) => string.Join("\n", names.Take(10).Select(name => "• " + name)) + (names.Count > 10 ? $"\n… (+{names.Count - 10})" : "");
        string message = script ? $"Delete the procedure {label} from {State.Connection}? The database itself is not changed." : $"Permanently delete the {(view ? "view" : "procedure")} {label} from {State.Connection}? "
            + (view ? "The data in its tables is not changed." : "Programs and jobs that call it will fail.");
        string chineseMessage = script ? $"将从 {State.Connection} 中删除存储过程 {label}，数据库本身不会改变。" : $"将从 {State.Connection} 中永久删除{(view ? "视图" : "存储过程")} {label}。{(view ? "表中的数据不受影响。" : "调用它的程序和作业将会出错。")}";
        if (uses.Users.Count > 0)
        {
            message += "\n\nThese objects appear to use it and may stop working:\n" + List(uses.Users);
            chineseMessage += "\n\n以下对象似乎在使用它，删除后可能出错：\n" + List(uses.Users);
        }
        if (uses.Triggers.Count > 0)
        {
            message += "\n\nIts triggers are deleted too:\n" + List(uses.Triggers);
            chineseMessage += "\n\n它的触发器会一起删除：\n" + List(uses.Triggers);
        }
        message += script ? "\n\nIts script file is kept in the StoredProcedures folder with the extension .bak." : hidden ? $"\n\n{definition.Notice} It cannot be created again from here." : "\n\nThis cannot be undone here. Copy the definition below first if you may need it again.";
        chineseMessage += script ? "\n\n脚本文件会保留在 StoredProcedures 文件夹中，扩展名改为 .bak。" : hidden ? $"\n\n{definition.ChineseNotice}删除后无法在这里重新创建。" : "\n\n此操作无法在程序中撤销。如果以后可能用到，请先复制下面的定义。";
        // Scripts are not part of a database backup.
        var backup = script ? null : Context.Structure.OfferBackup();
        var (title, chineseTitle) = view ? ("Delete view", "删除视图") : ("Delete stored procedure", "删除存储过程");
        if (!await Dialogs.ConfirmAsync(title, message, title, chineseTitle, chineseMessage, chineseTitle, hidden ? null : definition.Sql, backup, danger: true)) return;
        if (!ReferenceEquals(connection, Database.Connection)) return;
        var (kept, chineseKept) = BackupNote(await Context.Structure.BackupAsync(backup));
        await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            access.DropDefinition(item, definition.Sql);
        });
        State.SetStatus($"{(view ? "View" : "Procedure")} {label} deleted.{kept}", $"已删除{(view ? "视图" : "存储过程")} {label}。{chineseKept}");
        await Context.RefreshAfterChangeAsync(view ? "View deleted" : "Procedure deleted", view ? "The view was deleted" : "The procedure was deleted", view ? "视图已删除" : "存储过程已删除");
    });

    public Task ShowAsync(SelectableObject item) => item.DefinitionObject is { } key ? ShowAsync(key) : Task.CompletedTask;

    /// <summary>Shows the definition of a view or procedure. It can be edited there when the database allows it.</summary>
    /// <param name="saved">Called after each save, while the dialog is still open.</param>
    public Task ShowAsync(DefinitionObject key, Action? saved = null) => RunAsync("Load definition", async watch =>
    {
        var current = Database.Connection;
        if (current is null || key.Kind is not ("View" or "Procedure") || Database.Schema?.DefinitionObjects.Contains(key) != true) return;
        watch.Start();
        var result = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(current.ConnectionString, current.DatabaseType);
            return access.ReadDefinition(key);
        });
        watch.Stop();
        if (!ReferenceEquals(current, Database.Connection)) return;
        DefinitionEditorSession? editor = null;
        if (current.DatabaseType == DatabaseTypes.SqlServer && !string.IsNullOrEmpty(result.Sql))
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(current.ConnectionString);
            editor = new DefinitionEditorSession(key, result, builder.DataSource + " / " + builder.InitialCatalog, SaveAsync);
        }
        else if (current.DatabaseType == DatabaseTypes.SQLite)
        {
            var builder = new System.Data.SQLite.SQLiteConnectionStringBuilder(current.ConnectionString);
            editor = new DefinitionEditorSession(key, result, builder.DataSource, SaveAsync, draft => DataPieCore.SQLiteDefinitionValidator.Prepare(key, draft));
            if (key.Kind == "Procedure" && result.CanEdit && !SQLiteProcedureScripts.HasDeclaration(result.Sql)) result = result with
            {
                Notice = result.Notice.Trim() + " Saving edits the script file only; parameters, local initializers and conversion warnings are retained.",
                ChineseNotice = result.ChineseNotice + "保存只修改脚本文件，参数、变量初始值和转换说明保持不变。"
            };
        }
        await Dialogs.ShowDefinitionAsync(TableSelection.Label(key, current.DatabaseType), result.Sql, result.Notice, editor, result.ChineseNotice);

        async Task<ObjectDefinition> SaveAsync(ObjectDefinition original, string draft)
        {
            if (!ReferenceEquals(current, Database.Connection)) throw new UserException("Connection changed. Reopen the definition.", "数据库连接已变化，请重新打开定义。");
            var result = await Task.Run(() =>
            {
                using var access = DbAccessFactory.Create(current.ConnectionString, current.DatabaseType);
                return access.SaveDefinition(key, original, draft);
            });
            if (key.Kind == "View")
            {
                try { await Context.RefreshSchemaAsync(afterChange: true, keepBrowserSelection: true); }
                catch (Exception ex)
                {
                    // The save committed and this dialog already owns the workspace dialog slot.
                    System.Diagnostics.Trace.TraceWarning("The view was saved but the object list could not be refreshed: {0}", ex);
                    State.SetStatus("View saved. Refresh the object list to reload the schema.", "视图已保存。请刷新对象列表以重新读取数据库结构。");
                }
            }
            saved?.Invoke();
            return result;
        }
    });
}
