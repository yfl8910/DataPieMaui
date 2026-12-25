using DataPieMaui.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace DataPieMaui.Components.Pages;

public abstract class DataGridPageBase : LocalizedComponent
{
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Parameter] public IDesktopServices Desktop { get; set; } = default!;
    [Parameter] public string InitialLanguage { get; set; } = "en";
    [Parameter] public bool IsActive { get; set; } = true;
    protected override string CurrentLanguage => Language ?? InitialLanguage;
    protected override bool ShouldRender() => IsActive;

    protected bool disposed;
    protected bool searchDialogOpen;
    protected string dialogError = "";
    protected abstract bool SearchBlocked { get; }

    public void OpenAdvancedSearch()
    {
        if (SearchBlocked) return;
        dialogError = "";
        searchDialogOpen = true;
    }

    protected void CloseAdvancedSearch() { searchDialogOpen = false; dialogError = ""; }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try { await JS.InvokeVoidAsync("tableEditorModal.sync"); }
        catch (JSDisconnectedException) { }
        catch (ObjectDisposedException) when (disposed) { }
    }
}
