using System.Data;
using DataPieCore;
using DataPieMaui.Components;
using DataPieMaui.Services;
using DBUtil;

/// <summary>Short forms for steps that many checks repeat.</summary>
internal static class TestAccess
{
    public static DataTable Rows(this IDbAccess access, string sql)
    {
        using var reader = access.GetDataReader(sql);
        var table = new DataTable(); table.Load(reader);
        return table;
    }
    public static void Search(this TableEditorSession session, string? column, string text)
        => session.Search(string.IsNullOrEmpty(text) ? [] : new[] { new SearchCondition(column!, text) });
    /// <summary>Asks for the full result the way the button in the preview does.</summary>
    public static Task LoadFullAsync(this QueryResultSession results) => results.Current!.LoadFullResult!(results.Current);
}

/// <summary>Shows which rows of the result a preview displays, in order.</summary>
internal sealed class PreviewHarness : QueryResultsView
{
    public void Initialize() => base.OnInitialized();
    /// <summary>Takes over the shown result, for sessions that change while nothing is rendered.</summary>
    public void Reload() => LoadPreview();
    public object[] Shown(int column) => previewOrder.Select(i => previewSnapshot!.GetValue(i, column)).ToArray();
    public string Error => dialogError;
    public Task SearchAsync(params (string Column, string Text)[] contains) => ApplyAdvancedAsync(new([new(contains.Select((c, i) => new AnalysisFilterRule("r" + i, c.Column, "Contains", [c.Text])).ToArray())]));
}
