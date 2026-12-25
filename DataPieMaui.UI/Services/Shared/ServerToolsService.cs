using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>Where a SQL Server backup is written, and later its result.</summary>
public sealed class ServerBackupForm(SqlServerBackupPlan plan, string path) : IDialogForm
{
    public string Title => Result == null ? "Back up database · " + Plan.Database : "Backup completed";
    public string ChineseTitle => Result == null ? "备份数据库 · " + Plan.Database : "备份完成";
    public SqlServerBackupPlan Plan { get; } = plan;
    public string Path { get; set; } = path;
    public bool Valid => SqlServerBackupPlan.ValidPath(Path);
    public SqlServerBackupResult? Result { get; init; }
}

/// <summary>The table chosen in the list of table sizes.</summary>
public sealed class TableSpaceForm(DatabaseSpace space) : IDialogForm
{
    public string Title => "Table sizes · " + Space.Database;
    public string ChineseTitle => "表空间 · " + Space.Database;
    public DatabaseSpace Space { get; } = space;
    public TableSpace? Chosen { get; set; }
}

/// <summary>Backup and table sizes of a SQL Server database.</summary>
public sealed class ServerToolsService(WorkspaceContext context)
{
    public Task BackupAsync() => context.Operations.RunAsync("Back up database", async watch =>
    {
        string connection = context.Database.Connection!.ConnectionString;
        var plan = await Task.Run(() => SqlServerBackup.Prepare(connection));
        var form = new ServerBackupForm(plan, plan.SuggestedPath(DateTime.Now));
        if (!await context.Dialogs.ShowAsync(form)) return;
        watch.Start();
        SqlServerBackupResult result;
        try
        {
            result = await context.Operations.RunWithProgressAsync((report, cancellation) => SqlServerBackup.Run(connection, plan, form.Path, report, cancellation),
                "Backing up the database…", "正在备份数据库…", "Checking the backup…", "正在检查备份…", ("Cancel backup", "取消备份"));
        }
        catch (OperationCanceledException)
        {
            context.State.SetStatus("Backup canceled.", "已取消备份。");
            if (await Task.Run(() => SqlServerBackup.Exists(connection, form.Path)) != false)
                await context.Dialogs.AlertAsync("Backup canceled", "An incomplete file may be left on the server. Do not use it as a backup, and delete it there:\n" + form.Path,
                    "已取消备份", "服务器上可能留有不完整的文件，不能作为备份使用，请在服务器上删除：\n" + form.Path);
            return;
        }
        context.State.SetStatus("Database backed up on the server: " + result.Path, "数据库已备份到服务器：" + result.Path);
        await context.Dialogs.ShowAsync(new ServerBackupForm(plan, result.Path) { Result = result });
    });

    /// <summary>Shows the table sizes and returns the table that was chosen to look at.</summary>
    public async Task<DefinitionObject?> ShowSpaceAsync()
    {
        TableSpace? chosen = null;
        await context.Operations.RunAsync("Table sizes", async watch =>
        {
            string connection = context.Database.Connection!.ConnectionString;
            watch.Start();
            var form = new TableSpaceForm(await Task.Run(() => SqlServerSpace.Read(connection)));
            watch.Stop();
            await context.Dialogs.ShowAsync(form);
            chosen = form.Chosen;
        });
        return chosen == null ? null : new DefinitionObject("Table", chosen.Schema, chosen.Name);
    }
}
