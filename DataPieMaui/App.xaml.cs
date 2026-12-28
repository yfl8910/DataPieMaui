using DataPieMaui.Services.Shared;

namespace DataPieMaui;

public partial class App : Application
{
    private const string PlacementPreference = "window-place";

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
            var place = Place(window, native);
            native.AppWindow.Changed += (app, _) => Track(app, ref place);
            native.AppWindow.Closing += (_, args) =>
            {
                if (page.Workspace.CanClose && !page.HasPendingTableEdits)
                {
                    Preferences.Default.Set(PlacementPreference, place.ToString());
                    page.Close();
                    return;
                }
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

    /// <summary>
    /// Puts the window where it was last time, or in the middle of the screen, always beside the taskbar and smaller on small screens.
    /// Windows itself may start it partly behind the taskbar.
    /// </summary>
    private static WindowPlacement Place(Window window, Microsoft.UI.Xaml.Window native)
    {
        var app = native.AppWindow;
        var saved = WindowPlacement.Parse(Preferences.Default.Get(PlacementPreference, ""));
        // The screen may be gone or have another size by now.
        var area = (saved is { } last
            ? Microsoft.UI.Windowing.DisplayArea.GetFromRect(new(last.X, last.Y, last.Width, last.Height), Microsoft.UI.Windowing.DisplayAreaFallback.Nearest)
            : Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(app.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest)).WorkArea;
        // The window takes the scale of the screen it is on.
        if (saved != null) app.Move(new(area.X, area.Y));
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(native)) / 96.0;
        if (scale <= 0) scale = 1;
        window.MinimumWidth = Math.Min(window.MinimumWidth, area.Width / scale);
        window.MinimumHeight = Math.Min(window.MinimumHeight, area.Height / scale);
        int width = (int)(window.Width * scale), height = (int)(window.Height * scale);
        var place = (saved ?? new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height))
            .Fit(area.X, area.Y, area.Width, area.Height, (int)(window.MinimumWidth * scale), (int)(window.MinimumHeight * scale));
        app.MoveAndResize(new(place.X, place.Y, place.Width, place.Height));
        if (place.Maximized) (app.Presenter as Microsoft.UI.Windowing.OverlappedPresenter)?.Maximize();
        return place;
    }

    // A maximized or minimized window keeps the place it returns to.
    private static void Track(Microsoft.UI.Windowing.AppWindow app, ref WindowPlacement place)
    {
        if (app.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: var state }) return;
        if (state == Microsoft.UI.Windowing.OverlappedPresenterState.Restored) place = new(app.Position.X, app.Position.Y, app.Size.Width, app.Size.Height);
        else if (state == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized) place = place with { Maximized = true };
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}
