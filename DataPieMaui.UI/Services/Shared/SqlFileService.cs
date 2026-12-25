namespace DataPieMaui.Services.Shared;

/// <summary>Opens SQL files in the editor and saves its text.</summary>
public sealed class SqlFileService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private SqlQueryTabs Queries => Context.SqlWorkbench.Queries;

    public Task OpenAsync() => RunAsync("Open SQL file", async watch =>
    {
        var path = await Desktop.OpenAsync(".sql", ".txt");
        if (path == null) return;
        watch.Start();
        string sql = await Task.Run(() => SqlFile.Read(path));
        var query = Queries.Open(sql);
        query.FileName = Path.GetFileName(path);
        query.Error = null;
        State.SetStatus("SQL file opened: " + path, "已打开 SQL 文件：" + path);
    });

    public Task SaveAsync() => RunAsync("Save SQL file", async watch =>
    {
        var query = Queries.Active;
        string sql = Required(query.Sql, "Enter SQL.", "请输入 SQL。");
        var path = await Desktop.SaveAsync(query.FileName.Length > 0 ? Path.GetFileNameWithoutExtension(query.FileName) : "query", ".sql");
        if (path == null) return;
        watch.Start();
        await Task.Run(() => SqlFile.Write(path, sql));
        query.FileName = Path.GetFileName(path);
        State.SetStatus("SQL file saved: " + path, "已保存 SQL 文件：" + path);
    });
}
