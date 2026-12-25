using DataPieMaui.Services.Shared;
using Microsoft.AspNetCore.Components.Web;

namespace DataPieMaui.Components.Shared;

/// <summary>Shows a message in place of a page that failed, and records the error.</summary>
public sealed class LoggedErrorBoundary : ErrorBoundary
{
    protected override Task OnErrorAsync(Exception exception)
    {
        ErrorLog.Write("Page failed", exception);
        return base.OnErrorAsync(exception);
    }
}
