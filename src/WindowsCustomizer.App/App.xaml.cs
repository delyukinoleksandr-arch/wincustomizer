using System.IO.Pipes;
using Microsoft.UI.Xaml;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.App;

public partial class App : Application
{
    private const string PipeName = "WindowsCustomizer_IPC_v1";
    private static Mutex? _singleInstanceMutex;
    private MainWindow? _window;
    private TrayIconService? _trayIcon;
    private CancellationTokenSource? _ipcCts;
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
        string[] cmdArgs = Environment.GetCommandLineArgs();
        string? customizeFolderArg = ExtractCustomizeFolderArg(cmdArgs);

        // Guard against multiple background instances — forward right-click folder path over Named Pipe!
        _singleInstanceMutex = new Mutex(true, "Local\\WindowsCustomizer_SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            SendIpcCommand(string.IsNullOrWhiteSpace(customizeFolderArg) ? "SHOW" : $"CUSTOMIZE:{customizeFolderArg}");
            Exit();
            return;
        }

        Services = new AppServices();
        bool startInBackground = cmdArgs
            .Any(a => string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));

        _window = new MainWindow(Services);
        _window.Closed += OnWindowClosed;
        _window.ApplyThemePreference(Services.Settings.Theme);
        _window.ApplyBackdropPreference(Services.Settings.Backdrop);

        _trayIcon = new TrayIconService(
            Services,
            onOpen: () => _window?.DispatcherQueue.TryEnqueue(ShowMainWindow),
            onExit: () => _window?.DispatcherQueue.TryEnqueue(ExitApplication));

        StartIpcServer();

        if (!string.IsNullOrWhiteSpace(customizeFolderArg))
        {
            _window.Activate();
            _window.DispatcherQueue.TryEnqueue(() => _window.OpenQuickCustomizeFolder(customizeFolderArg));
        }
        else if (!startInBackground)
        {
            _window.Activate();
        }
    }

    private static string? ExtractCustomizeFolderArg(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--customize-folder", StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1].Trim().Trim('"');
            }
        }
        return null;
    }

    private void StartIpcServer()
    {
        _ipcCts = new CancellationTokenSource();
        var token = _ipcCts.Token;
        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server);
                    string? line = await reader.ReadLineAsync(token);
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    _window?.DispatcherQueue.TryEnqueue(() =>
                    {
                        ShowMainWindow();
                        if (line.StartsWith("CUSTOMIZE:", StringComparison.Ordinal))
                        {
                            string path = line["CUSTOMIZE:".Length..].Trim();
                            _window?.OpenQuickCustomizeFolder(path);
                        }
                    });
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(250, token); }
            }
        }, token);
    }

    private static void SendIpcCommand(string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1200);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(command);
        }
        catch { }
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
        _ipcCts?.Cancel();
        _ipcCts?.Dispose();
        _ipcCts = null;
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
