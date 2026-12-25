using System.Data.SQLite;
using DataPieCore;

namespace DataPieMaui.Services.Shared;

public enum SavedSqlAction { None, Run, Insert, Batch, Add, Edit, Delete }

/// <summary>The choice of a saved statement and its parameter values.</summary>
public sealed class SavedSqlForm(string databaseType, bool hasEditorSql) : IDialogForm
{
    public string Title => "Saved SQL";
    public string ChineseTitle => "常用 SQL";
    // Typed values stay when another statement is looked at.
    private readonly Dictionary<int, Dictionary<string, string>> typed = [];
    public bool HasEditorSql { get; } = hasEditorSql;
    public IReadOnlyList<SavedSql> Items { get; private set; } = [];
    public SavedSql? Selected { get; private set; }
    public string Search { get; set; } = "";
    public SavedSqlAction Action { get; set; }

    public string[] Parameters => Selected == null ? [] : SqlTemplate.Parameters(Selected.Sql);
    public Dictionary<string, string> Values
    {
        get
        {
            if (Selected is not { } item) return [];
            return typed.TryGetValue(item.Id, out var values) ? values : typed[item.Id] = new(item.Values);
        }
    }
    public IReadOnlyList<SqlTemplatePart> Parts => Selected == null ? [] : SqlTemplate.Fill(Selected.Sql, Values);
    public string[] Missing => Parts.Where(part => part.Missing).Select(part => part.Parameter!).Distinct().ToArray();
    public bool Ready => Selected != null && Missing.Length == 0;
    /// <summary>Whether the statement deletes or updates rows in SQL Server, so that it can run in batches.</summary>
    public bool CanBatch => databaseType == DatabaseTypes.SqlServer && Selected != null && BatchedStatement.CanOffer(SqlTemplate.Text(Parts));

    public void Select(SavedSql item) => Selected = item;
    internal void Load(IReadOnlyList<SavedSql> items, int? select)
    {
        Items = items;
        Selected = items.FirstOrDefault(item => item.Id == select) ?? items.FirstOrDefault();
    }
}

/// <summary>A statement that is being saved or changed.</summary>
public sealed class SavedSqlEditForm(string databaseType, SavedSql? item, string sql) : IDialogForm
{
    public string Title => Item == null ? "Save SQL" : "Edit saved SQL";
    public string ChineseTitle => Item == null ? "保存为常用 SQL" : "修改常用 SQL";
    public string DatabaseType { get; } = databaseType;
    public SavedSql? Item { get; } = item;
    public string Name { get; set { field = value; NameTaken = false; } } = item?.Name ?? "";
    public string Sql { get; set; } = item?.Sql ?? sql;
    public bool Shared { get; set { field = value; NameTaken = false; } } = item?.Shared ?? false;
    public bool NameTaken { get; internal set; }
    public bool Valid => Name.Trim().Length > 0 && Sql.Trim().Length > 0;
}

/// <summary>Named statements that are filled in and run again.</summary>
public sealed class SavedSqlService(WorkspaceContext context)
{
    private int? last;
    private SavedSqlStore Store => new(context.StorePath);

    /// <summary>Shows the saved statements. Returns the filled SQL and whether to run it, or null when nothing was chosen or it already ran in batches.</summary>
    public async Task<(string Sql, bool Run)?> ChooseAsync(string? editorSql, Func<string, string, string> text)
    {
        (string, bool)? chosen = null;
        await context.Operations.RunAsync("Saved SQL", async watch =>
        {
            var connection = context.Database.Connection!;
            string key = connection.Key;
            var form = new SavedSqlForm(connection.DatabaseType, !string.IsNullOrWhiteSpace(editorSql));
            while (true)
            {
                form.Load(await Task.Run(() => Store.Load(key)), last);
                form.Action = SavedSqlAction.None;
                if (!await context.Dialogs.ShowAsync(form)) return;
                last = form.Selected?.Id;
                switch (form.Action)
                {
                    case SavedSqlAction.Add: await EditAsync(key, new(connection.DatabaseType, null, editorSql ?? "")); break;
                    case SavedSqlAction.Edit when form.Selected is { } item: await EditAsync(key, new(connection.DatabaseType, item, "")); break;
                    case SavedSqlAction.Delete when form.Selected is { } item: await DeleteAsync(item); break;
                    case SavedSqlAction.Run or SavedSqlAction.Insert or SavedSqlAction.Batch when form is { Ready: true, Selected: { } item }:
                        watch.Start();
                        var names = form.Parameters;
                        var values = form.Values.Where(value => names.Contains(value.Key)).ToDictionary();
                        try { if (names.Length > 0) await Task.Run(() => Store.SaveValues(item.Id, values)); }
                        // The statement can be used even if the values are not remembered.
                        catch (Exception ex) when (ex is SQLiteException or IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceError("Parameter values were not saved: {0}", ex); }
                        string sql = SqlTemplate.Text(form.Parts);
                        if (form.Action == SavedSqlAction.Batch)
                        {
                            // Going back shows the statement again with its values.
                            if (await context.Batches.RunSavedAsync(sql, text)) return;
                            break;
                        }
                        chosen = (sql, form.Action == SavedSqlAction.Run);
                        return;
                }
            }
        });
        return chosen;
    }

    private async Task EditAsync(string key, SavedSqlEditForm form)
    {
        while (await context.Dialogs.ShowAsync(form))
        {
            if (!form.Valid) continue;
            string name = form.Name.Trim();
            if (await Task.Run(() => Store.Save(key, form.Item?.Id, name, form.Sql, form.Shared)) is { } id)
            {
                last = id;
                context.State.SetStatus("SQL saved: " + name, "已保存常用 SQL：" + name);
                return;
            }
            form.NameTaken = true;
        }
    }

    private async Task DeleteAsync(SavedSql item)
    {
        if (!await context.Dialogs.ConfirmAsync("Delete saved SQL", $"Delete “{item.Name}”?" + (item.Shared ? " It will no longer be offered for any database." : "") + " This cannot be undone.", "Delete",
            "删除常用 SQL", $"删除“{item.Name}”吗？" + (item.Shared ? "所有同类数据库中都不再显示。" : "") + "删除后无法恢复。", "删除", danger: true)) return;
        await Task.Run(() => Store.Delete(item.Id));
        context.State.SetStatus("Saved SQL deleted: " + item.Name, "已删除常用 SQL：" + item.Name);
    }
}
