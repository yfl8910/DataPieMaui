using DataPie.SQLite.Procedures;

namespace DataPieMaui.Services.Shared;

/// <summary>The choice of a deleted SQLite procedure to restore.</summary>
public sealed class DeletedProceduresForm(IReadOnlyList<SQLiteProcedureVersion> procedures) : IDialogForm
{
    public string Title => "Restore a deleted procedure";
    public string ChineseTitle => "找回已删除的存储过程";
    public IReadOnlyList<SQLiteProcedureVersion> Procedures { get; } = procedures;
    public SQLiteProcedureVersion? Selected { get; set; } = procedures.FirstOrDefault();
}
