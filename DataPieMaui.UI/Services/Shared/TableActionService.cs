using DataPieCore;
using DBUtil;
using System.Diagnostics;

namespace DataPieMaui.Services.Shared;

public sealed class TableImportOptions(string table, Func<Task<string?>> browse, Func<Task<string?>> browseFolder) : IDialogForm
{
    public string Title => "Import file";
    public string ChineseTitle => "导入文件";
    public string Table { get; } = table;
    public string Path { get; set; } = "";
    public string Folder { get; set; } = "";
    public bool Batch { get; set; }
    /// <summary>SQLite does not limit the length of its columns, so there is nothing to check.</summary>
    public bool CanValidateLengths { get; set; } = true;
    public bool ValidateLengths { get => field && CanValidateLengths; set; }
    public bool SampleCsv { get; set; }
    public bool LowMemoryXlsx { get; set; } = true;
    internal ImportReadOptions ReadOptions => new(SampleCsv, UseMiniExcel: !LowMemoryXlsx);
    public async Task BrowseAsync()
    {
        bool batch = Batch;
        var path = await (batch ? browseFolder() : browse());
        if (path != null) { if (batch) Folder = path; else Path = path; }
    }
}

public sealed class TableActionService(WorkspaceContext context)
{
    private readonly Dictionary<(string Connection, string Table, string Folder), BatchImportProgress> batches = new();
    private string Type => context.Database.Connection!.DatabaseType;
    private TableStruct Resolve(TableStruct table) => TableSelection.Resolve(context.Database.Schema!.Tables, TableSelection.Key(table, Type), Type);

    internal async Task ImportIntoAsync(string path, TableStruct table, bool validateLengths, ImportReadOptions readOptions, Stopwatch watch)
    {
        long rows = 0;
        await ImportKnownFieldsAsync(readOptions, watch, options => context.Operations.ImportAsync(cancellation =>
        {
            table = Resolve(table);
            using var access = context.Database.OpenAccess();
            rows = DatabaseOperations.Import(path, TableSelection.Key(table, Type), access, validateLengths, table.Name, options, cancellation);
        }), () => WorkspaceOperationRunner.ImportStopped);
        watch.Stop();
        context.State.SetStatus($"Import completed · {Plural.Of(rows, "row")} · {watch.Elapsed.TotalSeconds:F1} s.", $"数据导入完成 · 共 {rows:N0} 行 · 耗时 {watch.Elapsed.TotalSeconds:F1} 秒。");
    }

    /// <summary>Asks before columns of a file are skipped because the table does not have them. A folder asks once.</summary>
    private async Task ImportKnownFieldsAsync(ImportReadOptions options, Stopwatch watch, Func<ImportReadOptions, Task> import, Func<(string English, string Chinese)> stopped)
    {
        try { await import(options with { RefuseUnknownFields = true }); }
        catch (Exception ex) when ((ex as UnknownFieldsException ?? ex.InnerException as UnknownFieldsException) is { } unknown)
        {
            watch.Stop();
            string file = ex is BatchImportException batch ? batch.File : "";
            if (!await context.Dialogs.ConfirmAsync("Columns not in the table",
                (file.Length == 0 ? "" : file + "\n") + unknown.Message + "\nTheir data will not be imported." + (file.Length == 0 ? "" : " The same applies to the remaining files."), "Skip them and import",
                "表中没有的列", (file.Length == 0 ? "" : file + "\n") + unknown.ChineseMessage + "\n这些列的数据不会导入。" + (file.Length == 0 ? "" : "其余文件也按此处理。"), "忽略并导入"))
            {
                var (english, chinese) = stopped();
                throw new StoppedException(english, chinese, ex);
            }
            watch.Start();
            await import(options);
        }
    }

    internal bool HasPendingBatch(string folder, string table)
    {
        if (context.Database.Connection is not { } connection || string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return false;
        try { return batches.ContainsKey((connection.ConnectionString, table, BatchFolderKey(folder))); }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    private static string BatchFolderKey(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant();

    public Task ImportAsync(TableStruct table) => context.Operations.RunAsync("Import file", async watch =>
    {
        context.Database.EnsureWritable();
        table = Resolve(table);
        var options = new TableImportOptions(TableSelection.Label(table, Type), () => context.Desktop.OpenAsync(".xlsx", ".xls", ".csv", ".db"), () => context.Desktop.FolderAsync()) { CanValidateLengths = Type == DatabaseTypes.SqlServer };
        if (!await context.Dialogs.ShowAsync(options)) return;
        if (options.Batch)
        {
            await ImportFolderIntoAsync(options.Folder, table, options.ValidateLengths, options.ReadOptions, watch);
            return;
        }
        if (!await PathCheck.RunAsync(() => File.Exists(options.Path))) throw new UserException("Select an existing file.", "请选择已有的文件。");
        watch.Start();
        await ImportIntoAsync(options.Path, table, options.ValidateLengths, options.ReadOptions, watch);
    });

    internal Task ImportDirectoryAsync(string folder, TableStruct table, bool validateLengths, ImportReadOptions readOptions) => context.Operations.RunAsync("Batch import",
        watch => ImportFolderIntoAsync(folder, table, validateLengths, readOptions, watch));

    private async Task ImportFolderIntoAsync(string folder, TableStruct table, bool validateLengths, ImportReadOptions readOptions, Stopwatch watch)
    {
        context.Database.EnsureWritable();
        table = Resolve(table);
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var key = (Connection: context.Database.Connection!.ConnectionString, Table: TableSelection.Key(table, Type), Folder: BatchFolderKey(folder));
        if (!batches.TryGetValue(key, out var batch))
            batches.Add(key, batch = await PathCheck.RunAsync(() => BatchImportProgress.Open(folder)));
        watch.Start();
        string type = Type;
        BatchImportTiming timing;
        try
        {
            await ImportKnownFieldsAsync(readOptions, watch, options => context.Operations.ImportAsync(cancellation =>
            {
                using var access = DbAccessFactory.CreateBatchImportAccess(key.Connection, type);
                batch.Run(path => DatabaseOperations.Import(path, key.Table, access, validateLengths, table.Name, options, cancellation), (index, count, name) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    context.State.SetStatus($"Importing {index}/{count}: {name}", $"正在导入 {index}/{count} · {name}");
                });
            }, () => batch.Stopped), () => batch.Stopped);
        }
        finally
        {
            watch.Stop();
            timing = batch.RecordAttempt(watch.Elapsed);
        }
        batches.Remove(key);
        var (english, chinese) = timing.Details;
        context.State.SetStatus($"Batch import completed · {Plural.Of(batch.Count, "file")} · {Plural.Of(batch.Rows, "row")} · {english}.",
            $"批量导入完成 · {batch.Count:N0} 个文件 · 共 {batch.Rows:N0} 行 · {chinese}。");
    }

    public Task ExportExcelAsync(TableStruct table) => context.Operations.RunAsync("Export data", async watch =>
    {
        table = Resolve(table);
        var path = await context.Desktop.SaveAsync(table.Name, ".xlsx");
        if (path == null) return;
        var style = context.Form.ExportStyle;
        watch.Start();
        await context.Operations.ExportAsync(cancellation =>
        {
            using var access = context.Database.OpenAccess();
            using var reader = access.GetDataReader(TableSelection.SelectAll(table, Type), cancellation);
            ExcelIO.Save(path, reader, table.Name, style);
        });
        watch.Stop();
        context.State.SetExported("Export data", "数据导出", watch.Elapsed, path);
    });

    public Task ClearAsync(TableStruct table) => context.Operations.RunAsync("Clear table", async watch =>
    {
        context.Database.EnsureWritable();
        table = Resolve(table);
        string label = TableSelection.Label(table, Type);
        var backup = context.Structure.OfferBackup();
        if (!await context.Dialogs.ConfirmAsync("Clear table",
            $"Delete all data in {label} from {context.State.Connection}? The table structure will be kept. This action cannot be undone.", "Clear",
            "清空表", $"将清空 {context.State.Connection} 中 {label} 的全部数据，并保留表结构。此操作无法撤销。", "清空", backup: backup)) return;
        watch.Start();
        string? saved = await context.Structure.BackupAsync(backup);
        await Task.Run(() =>
        {
            using var access = context.Database.OpenAccess();
            access.TruncateTable(TableSelection.Key(table, Type));
        });
        ForgetBatches(TableSelection.Key(table, Type));
        context.ClearResults();
        context.State.SetStatus($"Table {label} cleared.{(saved == null ? "" : " Backup: " + saved)}", $"已清空表 {label}。{(saved == null ? "" : "备份：" + saved)}");
    });

    public Task DropAsync(TableStruct table) => context.Operations.RunAsync("Drop table", async watch =>
    {
        context.Database.EnsureWritable();
        table = Resolve(table);
        string key = TableSelection.Key(table, Type), label = TableSelection.Label(table, Type);
        var backup = context.Structure.OfferBackup();
        if (!await context.Dialogs.ConfirmAsync("Drop table",
            $"Permanently delete table {label} and ALL its data from {context.State.Connection}? This cannot be undone.", "Drop table",
            "删除表", $"将永久删除 {context.State.Connection} 中的表 {label} 及其全部数据。此操作无法撤销。", "删除表", backup: backup)) return;
        watch.Start();
        string? saved = await context.Structure.BackupAsync(backup);
        await context.Database.DropTableAsync(key);
        ForgetBatches(key);
        watch.Stop();
        if (context.Form.ImportTable == key) context.Form.ImportTable = "";
        if (context.Form.QueryTable == key) context.Form.QueryTable = "";
        context.ClearResults();
        // Remove stale metadata even if reloading the database schema fails.
        context.Database.Schema!.Tables.Remove(table);
        if (!context.Database.Schema.Tables.Any(t => t.Name == table.Name))
            context.Exports.RemoveAll(x => x.Kind == "Table" && x.Name == table.Name);
        context.State.SetStatus($"Table {label} deleted in {watch.Elapsed.TotalSeconds:F1} s.{(saved == null ? "" : " Backup: " + saved)}", $"已删除表 {label}，耗时 {watch.Elapsed.TotalSeconds:F1} 秒。{(saved == null ? "" : "备份：" + saved)}");
        context.Notify();
        try { await context.RefreshSchemaAsync(); }
        catch (Exception ex)
        {
            await context.Dialogs.AlertAsync("Table deleted", "The table was deleted, but refreshing the schema failed. Reconnect to reload the table list. " + ex.Message,
                "表已删除", "表已删除，但刷新结构失败。请重新连接以加载表列表。" + ex.Chinese());
        }
    });

    private void ForgetBatches(string table)
    {
        string connection = context.Database.Connection!.ConnectionString;
        foreach (var batch in batches.Keys.Where(key => key.Connection == connection && key.Table == table).ToArray())
            batches.Remove(batch);
    }
}
