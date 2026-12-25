using Microsoft.Data.SqlClient;
using System.Diagnostics;
using DBUtil;

namespace DataPieMaui.Services.Shared;

public sealed class ProcedureParameterInput(ProcedureParameter parameter)
{
    public ProcedureParameter Parameter { get; } = parameter;
    public string Mode { get; set; } = parameter.Direction is System.Data.ParameterDirection.Output or System.Data.ParameterDirection.InputOutput ? "NULL" : "Value";
    public string Text { get; set; } = "";
}

public sealed class ProcedureExecutionSession(string database, DefinitionObject target, IReadOnlyList<ProcedureParameter> parameters,
    Func<IReadOnlyList<SqlParameter>, CancellationToken, Task<ProcedureExecutionResult>> execute) : IDialogForm, IDialogTask
{
    public string Title => "Run with parameters";
    public string ChineseTitle => "带参数运行";
    public string Database { get; } = database;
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
                try { values.Add(input.Parameter.Bind(input.Mode, input.Text)); }
                catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
                { throw new ArgumentException(input.Parameter.Name + ": " + ex.Message); }
            }
            approved = values.ToArray();
            Summary = string.Join(Environment.NewLine, Inputs.Select(p => p.Parameter.Name + " = " + (p.Mode == "Omit" ? "[omitted; server default if available]" : p.Mode == "NULL" ? "NULL" : "\"" + p.Text + "\"")));
            ChineseSummary = string.Join(Environment.NewLine, Inputs.Select(p => p.Parameter.Name + " = " +
                (p.Mode == "Omit" ? "［已省略，如有默认值则使用］" : p.Mode == "NULL" ? "NULL" : "\"" + p.Text + "\"")));
            Reviewing = true;
        }
        catch (Exception ex) { Error = ex.Message; ChineseError = ex.Chinese(); Reviewing = false; approved = []; }
    }
    public void Back() { if (!Running) { Reviewing = false; approved = []; } }
    public async Task ConfirmAsync()
    {
        if (!Reviewing || Running || Result != null) return;
        Running = true; Error = ""; Canceled = false;
        using var source = new CancellationTokenSource();
        cancellation = source;
        var watch = Stopwatch.StartNew();
        try { Result = await execute(approved, source.Token); }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            Canceled = true;
            Error = "Run canceled. An uncommitted transaction was rolled back; earlier changes may remain. Check the database before retrying.";
            ChineseError = "已取消运行。未提交的事务已撤销，之前完成的修改可能已保留，重试前请检查数据库。";
        }
        catch (Exception ex)
        {
            Error = ex.Message + " Execution may have partially modified data. Check the database before retrying.";
            ChineseError = ex.Chinese() + " 执行可能已修改部分数据，重试前请检查数据库。";
        }
        finally { cancellation = null; ElapsedSeconds = watch.Elapsed.TotalSeconds; Running = false; Reviewing = false; approved = []; BecameIdle?.Invoke(); }
    }
}
