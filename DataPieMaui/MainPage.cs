using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using Microsoft.AspNetCore.Components.WebView.Maui;

namespace DataPieMaui;

// The native page only hosts the web UI and owns desktop window integration.
public sealed class MainPage : ContentPage
{
    private readonly BlazorWebView? webView;
    private const string LanguagePreference = "ui-language";
    private string language;
    private const string ThemePreference = "ui-theme";
    private const string ExcelExportPreference = "excel-export", ExcelStylePreference = "excel-style", HiddenPanelsPreference = "hidden-panels";
    public WorkspaceController Workspace { get; }
    public bool HasPendingTableEdits => Workspace.Tabs.HasPendingEdits;

    public MainPage()
    {
        string systemLanguage = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        language = Preferences.Default.Get(LanguagePreference, systemLanguage == "zh" ? "zh-CN" : "en");
        string theme = Preferences.Default.Get(ThemePreference, "light");
        if (theme is not ("system" or "dark")) theme = "light";
        ApplyTheme(theme);
        var tabs = new WorkspaceTabs();
        var desktop = new WindowsDesktopServices(() => Window, tabs);
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DataPie");
        Directory.CreateDirectory(directory);
        ErrorLog.Start(Path.Combine(directory, "logs"));
        Workspace = new WorkspaceController(desktop, Path.Combine(directory, "connections.db"), tabs);
        Workspace.Context.Form.ExcelExportMode = Preferences.Default.Get(ExcelExportPreference, "standard");
        Workspace.Context.Form.ExcelExportModeChanged += value => Preferences.Default.Set(ExcelExportPreference, value);
        Workspace.Context.Form.ExcelStyle = (DataPieCore.ExcelStyle)Preferences.Default.Get(ExcelStylePreference, 0);
        Workspace.Context.Form.ExcelStyleChanged += value => Preferences.Default.Set(ExcelStylePreference, (int)value);
        Workspace.Context.Panels.Hidden = (SidePanels)Preferences.Default.Get(HiddenPanelsPreference, 0);
        Workspace.Context.Panels.Changed += value => Preferences.Default.Set(HiddenPanelsPreference, (int)value);
        try { _ = Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch
        {
            // This message must work even when no web UI can be rendered.
            Content = new VerticalStackLayout
            {
                Padding = 32, Spacing = 16,
                Children =
                {
                    new Label { Text = "Microsoft Edge WebView2 Runtime is required", FontSize = 24 },
                    new Label { Text = "Install Microsoft Edge WebView2 Runtime, then restart DataPieMaui. The application uses it to display its interface." }
                }
            };
            return;
        }
        webView = new BlazorWebView { HostPage = "wwwroot/workspace.html" };
        // Shown until the page has loaded.
        webView.BlazorWebViewInitialized += (_, args) =>
        {
            if (Application.Current is { } app && (app.UserAppTheme == AppTheme.Dark || app.UserAppTheme == AppTheme.Unspecified && app.PlatformAppTheme == AppTheme.Dark))
                args.WebView.DefaultBackgroundColor = Windows.UI.Color.FromArgb(255, 0x17, 0x1c, 0x21);
        };
        webView.RootComponents.Add(new RootComponent
        {
            Selector = "#app", ComponentType = typeof(Components.Workspace),
            Parameters = new Dictionary<string, object?>
            {
                ["Controller"] = Workspace,
                ["InitialLanguage"] = language,
                ["SaveLanguage"] = (Action<string>)SaveLanguage,
                ["InitialTheme"] = theme,
                ["SaveTheme"] = (Action<string>)(value => { Preferences.Default.Set(ThemePreference, value); ApplyTheme(value); })
            }
        });
        Content = webView;
    }

    // The title bar and the system dialogs follow this; the page itself is styled by theme.js.
    private static void ApplyTheme(string theme)
    {
        if (Application.Current is { } app) app.UserAppTheme = theme switch { "dark" => AppTheme.Dark, "system" => AppTheme.Unspecified, _ => AppTheme.Light };
    }

    private void SaveLanguage(string value)
    {
        language = value;
        Preferences.Default.Set(LanguagePreference, value);
    }

    public void Close()
    {
        Workspace.Context.SqlDrafts.Flush();
        Workspace.Context.Dialogs.Complete(false);
        Workspace.Tabs.Release();
        Workspace.Context.ClearResults();
    }
    public void Release() { Close(); webView?.Handler?.DisconnectHandler(); ErrorLog.Flush(); }
}
