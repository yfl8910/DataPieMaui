using DataPieMaui.Services.Shared;

namespace DataPieMaui;

public partial class App : Application
{
    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) => { if (args.ExceptionObject is Exception ex) ErrorLog.Write("Unhandled error", ex); };
        TaskScheduler.UnobservedTaskException += (_, args) => ErrorLog.Write("Unobserved background error", args.Exception);
        InitializeComponent();
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(FileSystem.AppDataDirectory, "WebView2"));
        UserAppTheme = AppTheme.Light;
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var page = new MainPage();
        var window = new Window(page) { Title = "DataPieMaui", Width = 1024, Height = 760, MinimumWidth = 960, MinimumHeight = 650 };
        window.Created += (_, _) =>
        {
            var native = (Microsoft.UI.Xaml.Window)window.Handler!.PlatformView!;
            native.AppWindow.Closing += (_, args) =>
            {
                if (page.Workspace.CanClose && !page.HasPendingTableEdits) { page.Close(); return; }
                args.Cancel = true;
                if (page.HasPendingTableEdits)
                {
                    page.Workspace.Context.State.SetStatus("Save or cancel table editor drafts and wait for table operations to finish before closing the application.",
                        "请先保存或取消表编辑中的修改，并等待表操作完成，再关闭程序。");
                    return;
                }
                page.Workspace.NotifyCloseBlocked();
            };
        };
        window.Destroying += (_, _) => page.Release();
        return window;
    }
}
