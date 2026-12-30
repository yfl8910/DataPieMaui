using DBUtil;

namespace DataPieMaui.Services.Shared;

public enum ProcedureState { Succeeded, Partial, Failed, Canceled, NotRun }

/// <summary>How one procedure of a run ended. The details explain anything but success.</summary>
public sealed record ProcedureOutcome(string Name, ProcedureState State, string Details = "", string ChineseDetails = "", ProcedureOutput? Output = null)
{
    public (string English, string Chinese) StateText => State switch
    {
        ProcedureState.Succeeded => ("Succeeded", "成功"),
        ProcedureState.Partial => ("Partly run", "部分执行"),
        ProcedureState.Failed => ("Failed", "失败"),
        ProcedureState.Canceled => ("Canceled", "已取消"),
        _ => ("Not run", "未执行")
    };
}

/// <summary>Shows how procedures ended, with their messages and results.</summary>
public sealed class ProcedureReportForm(string summary, string chineseSummary, IReadOnlyList<ProcedureOutcome> outcomes) : IDialogForm
{
    public string Title => "Procedure execution results";
    public string ChineseTitle => "存储过程执行结果";
    public string Summary { get; } = summary;
    public string ChineseSummary { get; } = chineseSummary;
    public IReadOnlyList<ProcedureOutcome> Outcomes { get; } = outcomes;
    public ProcedureOutputFiles? Files { get; init; }
}