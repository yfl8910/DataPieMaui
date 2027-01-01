using Microsoft.Data.SqlClient;
using System.Diagnostics;
using DBUtil;

namespace DataPieMaui.Services.Shared;

public sealed class ProcedureParameterInput(ProcedureParameter parameter)
{
    public ProcedureParameter Parameter { get; } = parameter;
    public bool CanOmit => Parameter.HasDefault != false;
    /// <summary>What omitting the parameter means.</summary>
    public (string English, string Chinese) OmitText => Parameter.HasDefault == true
        ? ($"Default: {DefaultText}", $"默认值：{DefaultText}") : ("Omit (default if available)", "省略（如有默认值则使用）");
    internal string DefaultText => Parameter.DefaultText is not { } text ? "NULL" : Parameter.Type == System.Data.SqlDbType.NVarChar ? "\"" + text + "\"" : text;
    public string Mode { get; set; } = parameter.HasDefault == true ? "Omit" :
        parameter.Direction is System.Data.ParameterDirection.Output or System.Data.ParameterDirection.InputOutput ? "NULL" : "Value";
    public string Text { get; set; } = "";
}

public sealed class ProcedureExecutionSession(string database, DefinitionObject target, IReadOnlyList<ProcedureParameter> parameters,
    Func<IReadOnlyList<SqlParameter>, CancellationToken, Task<ProcedureExecutionResult>> execute) : IDialogForm, IDialogTask
{
    public string Title => "Run with parameters";
    public string ChineseTitle => "带参数运行";
    public string Database { get; } = database;
    /// <summary>Whether a run that fails or is canceled changes nothing.</summary>
    public bool RollsBack { get; init; }
    /// <summary>The statements that were left out of the procedure, joined with " | ".</summary>
    public string Skipped { get; init; } = "";
    public DefinitionObject Target { get; } = target;
    public List<ProcedureParameterInput> Inputs { get; } = parameters.Select(p => new ProcedureParameterInput(p)).ToList();
    public bool Supported => Inputs.All(p => p.Parameter.Supported);
    public bool Reviewing { get; private set; }
    public bool Running { get; private set; }
    private CancellationTokenSource? cancellation;
    public bool CanCancel => cancellation is { IsCancellationRequested: false };
    public bool Canceled { get; private set; }
    public void Cancel() { if (CanCancel) cancellation!.Cancel(); }
    public event Action? BecameIdle;
    public string Error { get; private set; } = "";
    public string ChineseError { get; private set; } = "";
    public string Summary { get; private set; } = "";
    public string ChineseSummary { get; private set; } = "";
    public ProcedureExecutionResult? Result { get; private set; }
    /// <summary>The messages and results of the last run, also when it failed.</summary>
    public ProcedureOutput Output { get; private set; } = new();
    public ProcedureOutputFiles? Files { get; init; }
    public double ElapsedSeconds { get; private set; }
    private SqlParameter[] approved = [];
    public void Review()
    {
        if (Running || Result != null || !Supported) return;
        Error = "";
        try
        {
            var values = new List<SqlParameter>();
            foreach (var input in Inputs)
            {
                if (input.Mode == "Omit") continue;
                values.Add(input.Parameter.Bind(input.Mode, input.Text));
            }
            approved = values.ToArray();
            Summary = string.Join(Environment.NewLine, Inputs.Select(p => p.Parameter.Name + " = " + (p.Mode == "Omit" ? p.Parameter.HasDefault == true ? p.DefaultText + " [default]" : "[omitted; server default if available]" : p.Mode == "NULL" ? "NULL" : "\"" + p.Text + "\"")));
            ChineseSummary = string.Join(Environment.NewLine, Inputs.Select(p => p.Parameter.Name + " = " +
                (p.Mode == "Omit" ? p.Parameter.HasDefault == true ? p.DefaultText + "［默认值］" : "［已省略，如有默认值则使用］" : p.Mode == "NULL" ? "NULL" : "\"" + p.Text + "\"")));
            Reviewing = true;
        }
        catch (Exception ex) { Error = ex.Message; ChineseError = ex.Chinese(); Reviewing = false; approved = []; }
    }
    public void Back() { if (!Running) { Reviewing = false; approved = []; } }
    public async Task ConfirmAsync()
    {
        if (!Reviewing || Running || Result != null) return;
        Running = true; Error = ""; Canceled = false; Output.Dispose(); Output = new();
        using var source = new CancellationTokenSource();
        cancellation = source;
        var watch = Stopwatch.StartNew();
        try { Result = await execute(approved, source.Token); }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            Canceled = true;
            Error = RollsBack ? "Run canceled. Nothing was changed." : "Run canceled. An uncommitted transaction was rolled back; earlier changes may remain. Check the database before retrying.";
            ChineseError = RollsBack ? "已取消运行，未修改任何数据。" : "已取消运行。未提交的事务已撤销，之前完成的修改可能已保留，重试前请检查数据库。";
        }
        catch (Exception ex)
        {
            Error = ex.Message.Sentence(".") + (RollsBack ? " Nothing was changed." : " Execution may have partially modified data. Check the database before retrying.");
            ChineseError = ex.Chinese().Sentence("。") + (RollsBack ? "未修改任何数据。" : "执行可能已修改部分数据，重试前请检查数据库。");
        }
        finally { cancellation = null; ElapsedSeconds = watch.Elapsed.TotalSeconds; Running = false; Reviewing = false; approved = []; BecameIdle?.Invoke(); }
    }
}
