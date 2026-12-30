using DataPieCore;
using DataPieMaui.ViewModels;
using System.Diagnostics;

namespace DataPieMaui.Services.Shared;

internal readonly record struct BatchExportTiming(TimeSpan Preparation, TimeSpan Writing)
{
    public TimeSpan Total => Preparation + Writing;
    public (string English, string Chinese) Details =>
        ($"Preparation {Preparation.TotalSeconds:F1} s · Writing {Writing.TotalSeconds:F1} s",
         $"准备耗时 {Preparation.TotalSeconds:F1} 秒 · 写入耗时 {Writing.TotalSeconds:F1} 秒");
}

/// <summary>Prepares and writes exports of the selected tables and views.</summary>
public sealed class ExportService(WorkspaceContext context) : WorkspacePageActions(context)
{
    public ExportOutput Output { get; internal set; } = new();
    /// <summary>Files written by the last export.</summary>
    public IReadOnlyList<string> Files { get; private set; } = [];
    internal BatchExportTiming Timing { get; private set; }
    private DatabaseConnectionInfo Connection => Database.Connection ?? throw new UserException("Connect to a database first.", "请先连接数据库。");
    private IEnumerable<SelectableObject> Selected => Context.Exports.Where(x => x.Selected);

    internal void ClearFiles() { Files = []; Timing = default; }

    private ExportQuery Query(SelectableObject item) => new(Connection.DatabaseType, item.Schema, item.Name);
    public Task LoadColumnsAsync(SelectableObject item) => item.Export.Available != null ? Task.CompletedTask
        : Context.Operations.RunReadAsync("Read fields", async watch =>
        {
            watch.Start();
            var schema = Database.Schema;
            var settings = item.Export;
            var query = Query(item);
            var connection = Connection;
            var columns = await Task.Run(() =>
            {
                using var access = DBUtil.DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
                return query.ReadColumns(access);
            });
            if (ReferenceEquals(schema, Database.Schema) && ReferenceEquals(settings, item.Export)) settings.Available = columns;
        });

    /// <summary>The dialog disables its own controls during an export, so that the export can be canceled there.</summary>
    internal bool DialogOpen { get; set; }

    /// <summary>Checks the settings of one object without reading its data.</summary>
    public ExportException? Check(SelectableObject item)
    {
        var settings = item.Export;
        try { Query(item).Build(settings.Available!, settings.Columns, settings.Filter, settings.Rows, DateTime.Now); return null; }
        catch (ExportException ex) { return ex; }
    }

    // Both spellings work, so that a plan survives a change of language.
    private static string Expand(string template, DateTime now, string name) => FileNames.SafeFileName(template
        .Replace("{日期}", "{date}").Replace("{时间}", "{time}").Replace("{名称}", "{name}")
        .Replace("{date}", now.ToString("yyyy-MM-dd")).Replace("{time}", now.ToString("HHmmss")).Replace("{name}", name));
    private string FileName(ExportOutput output, string name, DateTime now) => (output.OnePerObject
        ? Expand(string.IsNullOrWhiteSpace(output.ItemName) ? "{name}" : output.ItemName.Trim(), now, name)
        : Expand(string.IsNullOrWhiteSpace(output.FileName) ? Connection.DisplayName + "_{date}" : output.FileName.Trim(), now, Connection.DisplayName)) + (output.Csv ? ".csv" : ".xlsx");
    public string ExampleFileName => Database.Connection == null ? "" : FileName(Output, Selected.FirstOrDefault()?.Name ?? "Orders", DateTime.Now);

    public Task ExportAsync() => RunAsync("Batch export", async watch =>
    {
        var items = Selected.ToArray();
        if (items.Length == 0) throw new ExportException("Select the tables or views to export.", "请选择要导出的表或视图。");
        ClearFiles();
        var output = Output.Copy();
        var now = DateTime.Now;
        if (string.IsNullOrWhiteSpace(output.Folder))
        {
            if (await Desktop.FolderAsync() is not { } folder) return;
            Output.Folder = output.Folder = folder;
        }
        string directory = output.Folder.Trim();
        var (sources, files, existing) = await PrepareAsync(watch, items, names =>
        {
            if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
                throw new ExportException("The destination folder does not exist: " + directory, "保存文件夹不存在：" + directory);
            return output.OnePerObject ? names.Select(name => Path.GetFullPath(Path.Combine(directory, FileName(output, name, now)))).ToArray()
                : [Path.GetFullPath(Path.Combine(directory, FileName(output, "", now)))];
        }, (item, cancellation) => BuildQuery(item, now, cancellation), checkForExisting: true);
        if (existing.Length > 0)
        {
            string list = string.Join("\n", existing.Take(5).Select(Path.GetFileName)) + (existing.Length > 5 ? "\n…" : "");
            if (!await Dialogs.ConfirmAsync("Replace files", $"The destination already contains {existing.Length} of these files:\n{list}", "Replace",
                "替换文件", $"目标文件夹中已有 {existing.Length} 个同名文件：\n{list}", "替换")) { ReportDeclined(); return; }
        }
        Timing = await WriteAsync(watch, output, sources, files, existing);
        Files = files;
    });

    internal Task ExportQuickAsync(string mode) => RunAsync("Batch export", async watch =>
    {
        if (mode is not ("standard" or "formatted" or "mini" or "csv")) throw new ArgumentException("Unsupported export format.", nameof(mode));
        var items = Selected.ToArray();
        if (items.Length == 0) throw new ExportException("Select the tables or views to export.", "请选择要导出的表或视图。");
        var output = new ExportOutput { Csv = mode == "csv", Engine = mode, Style = Context.Form.ExcelStyle };
        string type = Connection.DatabaseType;
        var first = items[0];
        string suggestedName = items.Skip(1).Any(item => item.Name.Equals(first.Name, StringComparison.OrdinalIgnoreCase)) ? first.DisplayName : first.Name;
        var path = output.Csv ? await Desktop.FolderAsync() : await Desktop.SaveAsync(suggestedName, ".xlsx");
        if (path == null) return;
        var (sources, files, existing) = await PrepareAsync(watch, items, names => output.Csv
            ? names.Select(name => Path.Combine(path, FileNames.SafeFileName(name) + ".csv")).ToArray() : [path],
            (item, _) => TableSelection.SelectAll(item, type), checkForExisting: output.Csv);
        if (existing.Length > 0 && !await Dialogs.ConfirmAsync("Replace CSV files", "The destination contains CSV files with the same names. Replace them?", "Replace",
            "替换 CSV 文件", "目标文件夹中有同名的 CSV 文件，要替换吗？", "替换")) { ReportDeclined(); return; }
        await WriteAsync(watch, output, sources, files, existing);
    });

    private void ReportDeclined() => State.SetStatus("Batch export canceled.", "批量导出已取消。");

    private async Task<((string Name, string Query)[] Sources, string[] Files, string[] Existing)> PrepareAsync(Stopwatch watch,
        SelectableObject[] items, Func<string[], string[]> getFiles, Func<SelectableObject, CancellationToken, string> buildQuery, bool checkForExisting)
    {
        watch.Start();
        try
        {
            return await Context.Operations.RunCancelableAsync(cancellation =>
            {
                cancellation.ThrowIfCancellationRequested();
                var duplicates = items.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
                    .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var names = items.Select(item => duplicates.Contains(item.Name) ? item.DisplayName : item.Name).ToArray();
                var files = getFiles(names);
                if (files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
                    throw new ExportException("Several objects would be written to the same file. Export them to different folders, or use a file name with {name} in Custom export.", "多个对象会写入同一个文件。请分别导出到不同文件夹，或在自定义导出中使用包含 {名称} 的文件名。");
                var sources = new (string Name, string Query)[items.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    ReportPhase("Preparing", "正在准备", names[i], i, items.Length, cancellation);
                    sources[i] = (names[i], buildQuery(items[i], cancellation));
                }
                var existing = new List<string>();
                if (checkForExisting)
                {
                    foreach (string file in files)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (File.Exists(file)) existing.Add(file);
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                return (sources, files, existing.ToArray());
            }, "Preparing export…", "正在准备导出…", ("Cancel export", "取消导出"));
        }
        catch (OperationCanceledException ex)
        {
            throw new StoppedException("Export preparation canceled. No file was written.", "已取消导出准备，没有写入文件。", ex);
        }
        finally { watch.Stop(); }
    }

    private async Task<BatchExportTiming> WriteAsync(Stopwatch watch, ExportOutput output, (string Name, string Query)[] sources, string[] files, string[] existing)
    {
        TimeSpan preparation = watch.Elapsed;
        watch.Start();
        try
        {
            await Context.Operations.ExportAsync(cancellation =>
            {
                foreach (string file in existing)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (File.Exists(file)) EnsureNotOpen(file);
                }
                OutputFile.WriteAll(files, temporary => Write(output, sources, temporary,
                    i => ReportPhase("Writing", "正在写入", sources[i].Name, i, sources.Length, cancellation), cancellation), cancellation);
            }, "Writing export…", "正在写入导出文件…");
        }
        finally { watch.Stop(); }
        var timing = new BatchExportTiming(preparation, watch.Elapsed - preparation);
        State.SetBatchExported(timing, files);
        return timing;
    }

    private void ReportPhase(string english, string chinese, string name, int index, int count, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        State.SetStatus($"{english} {name} ({index + 1:N0} of {count:N0})…", $"{chinese} {name}（{index + 1:N0} / {count:N0}）…");
    }

    private string BuildQuery(SelectableObject item, DateTime now, CancellationToken cancellation)
    {
        var settings = item.Export;
        if (settings.IsDefault) return TableSelection.SelectAll(item, Connection.DatabaseType);
        using var access = Database.OpenAccess();
        var query = Query(item);
        // Fields may have changed since the settings were opened.
        string sql = query.Build(query.ReadColumns(access, cancellation), settings.Columns, settings.Filter, settings.Rows, now);
        query.CheckDates(access, settings.Filter, cancellation);
        return sql;
    }

    private static void EnsureNotOpen(string path)
    {
        try { using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ExportException("The file is open in another program or cannot be changed: " + path, "文件正被其他程序打开，或无法修改：" + path);
        }
    }

    private void Write(ExportOutput output, (string Name, string Query)[] sources, string[] files, Action<int> progress, CancellationToken cancellation)
    {
        using var access = Database.OpenAccess();
        for (int i = 0; i < files.Length; i++)
        {
            if (output.Csv)
            {
                progress(i);
                using var reader = access.GetDataReader(sources[i].Query, cancellation);
                try { CsvExporter.SaveCsv(reader, files[i], output.Encoding, output.Separator.Single()); }
                catch (System.Text.EncoderFallbackException)
                {
                    throw new ExportException($"{sources[i].Name} contains characters that GBK cannot store. Choose UTF-8.", $"{sources[i].Name} 中有 GBK 无法保存的字符，请改用 UTF-8。");
                }
                continue;
            }
            var sheets = output.Separate ? [sources[i]] : sources;
            if (output.Engine == "mini")
            {
                ExcelIO.ExportSheetsWithMiniExcel(sheets, files[i], access, cancellation, sheet => progress(output.Separate ? i : sheet));
                continue;
            }
            using var workbook = new ExcelExporter(files[i]);
            for (int sheet = 0; sheet < sheets.Length; sheet++)
            {
                progress(output.Separate ? i : sheet);
                using var reader = access.GetDataReader(sheets[sheet].Query, cancellation);
                workbook.WriteSheet(sheets[sheet].Name, reader, ExcelExportOptions.For(output.Engine == "formatted" ? output.Style : null));
            }
            cancellation.ThrowIfCancellationRequested();
            workbook.Complete();
        }
    }

    /// <summary>Opens the file named in the status message, or shows it in its folder. The message stays, so that both can be used.</summary>
    public async Task OpenReportedAsync(bool folder)
    {
        var files = State.StatusFiles;
        if (files.Count == 0) return;
        try
        {
            await Desktop.OpenWrittenAsync(files.FirstOrDefault(File.Exists) ?? files[0], folder);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Open exported file failed", ex);
            if (Dialogs.Current == null) await Dialogs.AlertAsync("The file could not be opened", ex.Message, "无法打开文件", ex.Chinese());
        }
    }

    public Task OpenAsync(bool folder) => RunAsync(folder ? "Open folder" : "Open file", async watch =>
    {
        if (Files.Count == 0) return;
        watch.Start();
        await Desktop.OpenWrittenAsync(Files[0], folder);
    });
}
