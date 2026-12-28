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

public sealed class TableActionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private readonly Dictionary<(string Connection, string Table, string Folder), BatchImportProgress> batches = new();
    private TableStruct Resolve(TableStruct table) => TableSelection.Resolve(Database.Schema!.Tables, TableSelection.Key(table, Type), Type);

    internal async Task ImportIntoAsync(string path, TableStruct table, bool validateLengths, ImportReadOptions readOptions, Stopwatch watch, string? worksheet = null)
    {
        long rows = 0;
        await ImportKnownFieldsAsync(readOptions, watch, options => Context.Operations.ImportAsync(cancellation =>
        {
            table = Resolve(table);
            using var access = Database.OpenAccess();
            rows = DatabaseOperations.Import(path, TableSelection.Key(table, Type), access, validateLengths, worksheet ?? table.Name, options, cancellation);
        }), () => WorkspaceOperationRunner.ImportStopped);
        watch.Stop();
        State.SetStatus($"Import completed · {Plural.Of(rows, "row")} · {watch.Elapsed.TotalSeconds:F1} s.", $"数据导入完成 · 共 {rows:N0} 行 · 耗时 {watch.Elapsed.TotalSeconds:F1} 秒。");
    }

    /// <summary>Asks before columns of a file are skipped because the table does not have them. A folder asks once.</summary>
    private async Task ImportKnownFieldsAsync(ImportReadOptions options, Stopwatch watch, Func<ImportReadOptions, Task> import, Func<(string English, string Chinese)> stopped)
    {
        try { await import(options with { RefuseUnknownFields = true }); }
        catch (Exception ex) when ((ex as UnknownFieldsException ?? ex.InnerException as UnknownFieldsException) is { } unknown)
        {
            watch.Stop();
            string file = ex is BatchImportException batch ? batch.File : "";
            if (!await Dialogs.ConfirmAsync("Columns not in the table",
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
        if (Database.Connection is not { } connection || string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return false;
        try { return batches.ContainsKey((connection.ConnectionString, table, BatchFolderKey(folder))); }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    private static string BatchFolderKey(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant();

    public Task ImportAsync(TableStruct table) => RunAsync("Import file", async watch =>
    {
        Database.EnsureWritable();
        table = Resolve(table);
        var options = new TableImportOptions(TableSelection.Label(table, Type), () => Desktop.OpenAsync(".xlsx", ".xls", ".csv", ".db"), () => Desktop.FolderAsync()) { CanValidateLengths = Type == DatabaseTypes.SqlServer };
        if (!await Dialogs.ShowAsync(options)) return;
        if (options.Batch)
        {
            await ImportFolderIntoAsync(options.Folder, table, options.ValidateLengths, options.ReadOptions, watch);
            return;
        }
        if (!await PathCheck.RunAsync(() => File.Exists(options.Path))) throw new UserException("Select an existing file.", "请选择已有的文件。");
        watch.Start();
        await ImportIntoAsync(options.Path, table, options.ValidateLengths, options.ReadOptions, watch);
    });

    internal Task ImportDirectoryAsync(string folder, TableStruct table, bool validateLengths, ImportReadOptions readOptions) => RunAsync("Batch import",
        watch => ImportFolderIntoAsync(folder, table, validateLengths, readOptions, watch));

    private async Task ImportFolderIntoAsync(string folder, TableStruct table, bool validateLengths, ImportReadOptions readOptions, Stopwatch watch)
    {
        Database.EnsureWritable();
        table = Resolve(table);
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var key = (Connection: Database.Connection!.ConnectionString, Table: TableSelection.Key(table, Type), Folder: BatchFolderKey(folder));
        if (!batches.TryGetValue(key, out var batch))
            batches.Add(key, batch = await PathCheck.RunAsync(() => BatchImportProgress.Open(folder)));
        watch.Start();
        string type = Type;
        BatchImportTiming timing;
        try
        {
            await ImportKnownFieldsAsync(readOptions, watch, options => Context.Operations.ImportAsync(cancellation =>
            {
                using var access = DbAccessFactory.CreateBatchImportAccess(key.Connection, type);
                batch.Run(path => DatabaseOperations.Import(path, key.Table, access, validateLengths, table.Name, options, cancellation), (index, count, name) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    State.SetStatus($"Importing {index}/{count}: {name}", $"正在导入 {index}/{count} · {name}");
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
        State.SetStatus($"Batch import completed · {Plural.Of(batch.Count, "file")} · {Plural.Of(batch.Rows, "row")} · {english}.",
            $"批量导入完成 · {batch.Count:N0} 个文件 · 共 {batch.Rows:N0} 行 · {chinese}。");
    }

    public Task ExportExcelAsync(TableStruct table) => RunAsync("Export data", async watch =>
    {
        table = Resolve(table);
        var path = await Desktop.SaveAsync(table.Name, ".xlsx");
        if (path == null) return;
        var style = Context.Form.ExportStyle;
        watch.Start();
        await Context.Operations.ExportAsync(cancellation =>
        {
            using var access = Database.OpenAccess();
            using var reader = access.GetDataReader(TableSelection.SelectAll(table, Type), cancellation);
            ExcelIO.Save(path, reader, table.Name, style);
        });
        watch.Stop();
        State.SetExported("Export data", "数据导出", watch.Elapsed, path);
    });

    public Task ClearAsync(TableStruct table) => RunAsync("Clear table", async watch =>
    {
        Database.EnsureWritable();
        table = Resolve(table);
        string label = TableSelection.Label(table, Type);
        var backup = Context.Structure.OfferBackup();
        if (!await Dialogs.ConfirmAsync("Clear table",
            $"Delete all data in {label} from {State.Connection}? The table structure will be kept. This action cannot be undone.", "Clear",
            "清空表", $"将清空 {State.Connection} 中 {label} 的全部数据，并保留表结构。此操作无法撤销。", "清空", backup: backup)) return;
        watch.Start();
        var (kept, chineseKept) = BackupNote(await Context.Structure.BackupAsync(backup));
        await Task.Run(() =>
        {
            using var access = Database.OpenAccess();
            access.TruncateTable(TableSelection.Key(table, Type));
        });
        ForgetBatches(TableSelection.Key(table, Type));
        Context.ClearResults();
        State.SetStatus($"Table {label} cleared.{kept}", $"已清空表 {label}。{chineseKept}");
    });

    public Task DropAsync(TableStruct table) => RunAsync("Drop table", async watch =>
    {
        Database.EnsureWritable();
        table = Resolve(table);
        string key = TableSelection.Key(table, Type), label = TableSelection.Label(table, Type);
        var backup = Context.Structure.OfferBackup();
        if (!await Dialogs.ConfirmAsync("Drop table",
            $"Permanently delete table {label} and ALL its data from {State.Connection}? This cannot be undone.", "Drop table",
            "删除表", $"将永久删除 {State.Connection} 中的表 {label} 及其全部数据。此操作无法撤销。", "删除表", backup: backup)) return;
        watch.Start();
        var (kept, chineseKept) = BackupNote(await Context.Structure.BackupAsync(backup));
        await Database.DropTableAsync(key);
        ForgetBatches(key);
        watch.Stop();
        if (Context.Form.ImportTable == key) Context.Form.ImportTable = "";
        if (Context.Form.QueryTable == key) Context.Form.QueryTable = "";
        Context.ClearResults();
        // Remove stale metadata even if reloading the database schema fails.
        Database.Schema!.Tables.Remove(table);
        Context.Exports.RemoveAll(x => x.Kind == "Table" && x.Name == table.Name && x.Schema == table.TableSchemaName);
        State.SetStatus($"Table {label} deleted in {watch.Elapsed.TotalSeconds:F1} s.{kept}", $"已删除表 {label}，耗时 {watch.Elapsed.TotalSeconds:F1} 秒。{chineseKept}");
        Context.Notify();
        await Context.RefreshAfterChangeAsync("Table deleted", "The table was deleted", "表已删除");
    });

    private void ForgetBatches(string table)
    {
        string connection = Database.Connection!.ConnectionString;
        foreach (var batch in batches.Keys.Where(key => key.Connection == connection && key.Table == table).ToArray())
            batches.Remove(batch);
    }
}
