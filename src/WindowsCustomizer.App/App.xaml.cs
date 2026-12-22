using Microsoft.UI.Xaml;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.App;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;
    private MainWindow? _window;
    private TrayIconService? _trayIcon;
    private bool _explicitExit;

    public static AppServices Services { get; private set; } = null!;
    public static MainWindow? MainWindowInstance => ((App)Current)._window;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Guard against multiple background instances
        _singleInstanceMutex = new Mutex(true, "Local\\WindowsCustomizer_SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            Exit();
            return;
        }

        Services = new AppServices();
        bool startInBackground = Environment.GetCommandLineArgs()
            .Any(a => string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));

        _window = new MainWindow(Services);
        _window.Closed += OnWindowClosed;
        _window.ApplyThemePreference(Services.Settings.Theme);
        _window.ApplyBackdropPreference(Services.Settings.Backdrop);

        _trayIcon = new TrayIconService(
            Services,
            onOpen: () => _window?.DispatcherQueue.TryEnqueue(ShowMainWindow),
            onExit: () => _window?.DispatcherQueue.TryEnqueue(ExitApplication));

        if (!startInBackground)
        {
            _window.Activate();
        }
    }

    public void ShowMainWindow()
    {
        if (_window is null) return;
        _window.ShowFromTray();
    }

    public void RequestExit() => ExitApplication();

    private void ExitApplication()
    {
        _explicitExit = true;
        _trayIcon?.Dispose();
        _trayIcon = null;
        Services?.Dispose();
        _window?.Close();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        Exit();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (!_explicitExit && Services.Settings.MinimizeToTray)
        {
            args.Handled = true;
            _window?.HideToTray();
        }
        else if (!_explicitExit)
        {
            ExitApplication();
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        try
        {
            Services?.RaiseStatus($"Unexpected error: {e.Message}");
        }
        catch { }
    }
}
