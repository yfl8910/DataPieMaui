using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>Copies and exports what procedures returned, while the window with their output is open.</summary>
public sealed class ProcedureOutputFiles(IDesktopServices desktop, Func<ExcelStyle?> style)
{
    private CancellationTokenSource? cancellation;
    /// <summary>The output that is being exported now.</summary>
    public ProcedureOutput? Exporting { get; private set; }
    /// <summary>The output that was copied or exported last, and how that ended.</summary>
    public ProcedureOutput? Last { get; private set; }
    public bool Copied { get; private set; }
    public string? Path { get; private set; }
    public Exception? Error { get; private set; }

    private void Start(ProcedureOutput output) { Last = output; Copied = false; Path = null; Error = null; }

    public async Task CopyMessagesAsync(ProcedureOutput output)
    {
        if (Exporting != null) return;
        Start(output);
        try { await desktop.CopyTextAsync(string.Join(Environment.NewLine, output.Messages)); Copied = true; }
        catch (Exception ex) { ErrorLog.Write("Copy procedure messages failed", ex); Error = ex; }
    }

    /// <summary>Writes the complete results to one workbook.</summary>
    public async Task ExportAsync(ProcedureOutput output, string suggestedName, Func<int, string> sheetName, Action changed)
    {
        if (Exporting != null) return;
        Start(output);
        Exporting = output;
        using var source = new CancellationTokenSource();
        try
        {
            if (await desktop.SaveAsync(suggestedName, ".xlsx") is not { } path) return;
            cancellation = source;
            changed();
            var format = style();
            await Task.Run(() => output.Export(path, sheetName, format, source.Token));
            Path = path;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            Error = new UserException("Export canceled. No file was written.", "已取消导出，没有写入文件。");
        }
        catch (Exception ex) { ErrorLog.Write("Export procedure results failed", ex); Error = ex; }
        finally { cancellation = null; Exporting = null; }
    }

    public bool CanCancel => cancellation is { IsCancellationRequested: false };
    public void Cancel() { if (CanCancel) cancellation!.Cancel(); }

    public async Task OpenAsync()
    {
        if (Path is not { } path) return;
        Error = null;
        try { await desktop.OpenWrittenAsync(path, inFolder: false); }
        catch (Exception ex) { ErrorLog.Write("Open exported file failed", ex); Error = ex; }
    }
}