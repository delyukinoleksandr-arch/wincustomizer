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
        var (mode, arg1, arg2) = ParseCommandLine(cmdArgs);
        bool isHeadlessQuick = mode is "QUICK_COLOR" or "QUICK_MATERIAL" or "QUICK_EMOJI" or "QUICK_RESTORE"
            or "QUICK_SHORTCUT_APPLY" or "QUICK_SHORTCUT_RESTORE" or "UNINSTALL_CLEANUP";

        string ipcPayload = mode switch
        {
            "SHOW" => "SHOW",
            "CUSTOMIZE_FOLDER" => $"CUSTOMIZE:{arg1}",
            "CUSTOMIZE_SHORTCUT" => $"CUSTOMIZE_SHORTCUT:{arg1}",
            "QUICK_PHOTO" => $"QUICK_PHOTO:{arg1}",
            "QUICK_COLOR" => $"QUICK_COLOR:{arg1}|{arg2}",
            "QUICK_MATERIAL" => $"QUICK_MATERIAL:{arg1}|{arg2}",
            "QUICK_EMOJI" => $"QUICK_EMOJI:{arg1}|{arg2}",
            "QUICK_RESTORE" => $"QUICK_RESTORE:{arg1}",
            "QUICK_SHORTCUT_APPLY" => $"QUICK_SHORTCUT_APPLY:{arg1}",
            "QUICK_SHORTCUT_RESTORE" => $"QUICK_SHORTCUT_RESTORE:{arg1}",
            _ => "SHOW"
        };

        // Guard against multiple background instances — forward right-click command over Named Pipe!
        _singleInstanceMutex = new Mutex(true, "Local\\WindowsCustomizer_SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            if (mode == "UNINSTALL_CLEANUP")
            {
                SendIpcCommand("UNINSTALL_CLEANUP");
                Thread.Sleep(1500);
            }
            else
            {
                SendIpcCommand(ipcPayload);
            }
            Exit();
            return;
        }

        Services = new AppServices();

        // Execute headless cleanup / Explorer right-click quick actions without flashing the UI window
        if (isHeadlessQuick)
        {
            if (mode == "UNINSTALL_CLEANUP")
            {
                RunFullUninstallCleanup(Services);
            }
            else
            {
                ExecuteQuickCommand(ipcPayload, Services);
            }
            Services.Dispose();
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Exit();
            return;
        }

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

        if (mode == "CUSTOMIZE_FOLDER" && !string.IsNullOrWhiteSpace(arg1))
        {
            _window.Activate();
            _window.DispatcherQueue.TryEnqueue(() => _window.OpenQuickCustomizeFolder(arg1));
        }
        else if (mode == "QUICK_PHOTO" && !string.IsNullOrWhiteSpace(arg1))
        {
            _window.Activate();
            _window.DispatcherQueue.TryEnqueue(() => _window.OpenQuickPhotoFolder(arg1));
        }
        else if (mode == "CUSTOMIZE_SHORTCUT" && !string.IsNullOrWhiteSpace(arg1))
        {
            _window.Activate();
            _window.DispatcherQueue.TryEnqueue(() => _window.OpenQuickCustomizeShortcut(arg1));
        }
        else if (!startInBackground)
        {
            _window.Activate();
        }
        else
        {
            _window.TrimIdleMemory(delayMs: 2500);
        }
    }

    private static (string Mode, string Arg1, string Arg2) ParseCommandLine(string[] args)
    {
        for (int i = 1; i < args.Length; i++)
        {
            string flag = args[i];
            if (string.Equals(flag, "--uninstall-cleanup", StringComparison.OrdinalIgnoreCase))
                return ("UNINSTALL_CLEANUP", "", "");
            if (string.Equals(flag, "--customize-folder", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return ("CUSTOMIZE_FOLDER", Clean(args[i + 1]), "");
            if (string.Equals(flag, "--customize-shortcut", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return ("CUSTOMIZE_SHORTCUT", Clean(args[i + 1]), "");
            if (string.Equals(flag, "--quick-photo", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return ("QUICK_PHOTO", Clean(args[i + 1]), "");
            if (string.Equals(flag, "--quick-restore", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return ("QUICK_RESTORE", Clean(args[i + 1]), "");
            if (string.Equals(flag, "--quick-shortcut-apply", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return ("QUICK_SHORTCUT_APPLY", Clean(args[i + 1]), "");
            if (string.Equals(flag, "--quick-shortcut-restore", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return ("QUICK_SHORTCUT_RESTORE", Clean(args[i + 1]), "");
            if (string.Equals(flag, "--quick-color", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
                return ("QUICK_COLOR", Clean(args[i + 1]), Clean(args[i + 2]));
            if (string.Equals(flag, "--quick-material", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
                return ("QUICK_MATERIAL", Clean(args[i + 1]), Clean(args[i + 2]));
            if (string.Equals(flag, "--quick-emoji", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
                return ("QUICK_EMOJI", Clean(args[i + 1]), Clean(args[i + 2]));
        }
        return ("SHOW", "", "");

        static string Clean(string s) => s.Trim().Trim('"');
    }

    private static void ExecuteQuickCommand(string line, AppServices services)
    {
        try
        {
            if (line.StartsWith("QUICK_COLOR:", StringComparison.Ordinal))
            {
                var parts = line["QUICK_COLOR:".Length..].Split('|', 2);
                if (parts.Length == 2)
                {
                    var res = services.QuickSetFolderColor(parts[1], parts[0]);
                    services.RaiseStatus(res.Message);
                }
            }
            else if (line.StartsWith("QUICK_MATERIAL:", StringComparison.Ordinal))
            {
                var parts = line["QUICK_MATERIAL:".Length..].Split('|', 2);
                if (parts.Length == 2 && Enum.TryParse<FolderMaterial>(parts[0], true, out var mat))
                {
                    var res = services.QuickSetFolderMaterial(parts[1], mat);
                    services.RaiseStatus(res.Message);
                }
            }
            else if (line.StartsWith("QUICK_EMOJI:", StringComparison.Ordinal))
            {
                var parts = line["QUICK_EMOJI:".Length..].Split('|', 2);
                if (parts.Length == 2)
                {
                    var res = services.QuickSetFolderEmoji(parts[1], parts[0]);
                    services.RaiseStatus(res.Message);
                }
            }
            else if (line.StartsWith("QUICK_RESTORE:", StringComparison.Ordinal))
            {
                var res = services.RestoreFolder(line["QUICK_RESTORE:".Length..].Trim());
                services.RaiseStatus(res.Message);
            }
            else if (line.StartsWith("QUICK_SHORTCUT_APPLY:", StringComparison.Ordinal))
            {
                string lnk = line["QUICK_SHORTCUT_APPLY:".Length..].Trim();
                var p = services.Settings.GlobalParameters with { CustomImagePath = null };
                var res = services.ApplyAppShortcutIcon(lnk, services.EffectiveGlobalColorHex, services.Settings.GlobalMaterial, p);
                services.RaiseStatus(res.Message);
            }
            else if (line.StartsWith("QUICK_SHORTCUT_RESTORE:", StringComparison.Ordinal))
            {
                var res = services.RestoreAppShortcutIcon(line["QUICK_SHORTCUT_RESTORE:".Length..].Trim());
                services.RaiseStatus(res.Message);
            }
        }
        catch { }
    }

    private static void RunFullUninstallCleanup(AppServices services)
    {
        try
        {
            // Restore all folders, system icons (incl. Recycle Bin Default), and app shortcuts
            services.RestoreEverythingAsync().GetAwaiter().GetResult();
        }
        catch { }
        try { services.LabelStyleManager.RestoreDefaults(); } catch { }
        try { WindowsCustomizer.Core.Integration.ContextMenuManager.SetEnabled(false); } catch { }
        try { WindowsCustomizer.Core.Integration.StartupManager.SetEnabled(false); } catch { }
        try { WindowsCustomizer.Core.Integration.ExplorerCacheRefresher.NotifyAssociationsChanged(); } catch { }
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

                    if (string.Equals(line, "UNINSTALL_CLEANUP", StringComparison.Ordinal))
                    {
                        RunFullUninstallCleanup(Services);
                        _window?.DispatcherQueue.TryEnqueue(ExitApplication);
                        break;
                    }

                    if (line.StartsWith("QUICK_COLOR:", StringComparison.Ordinal)
                        || line.StartsWith("QUICK_MATERIAL:", StringComparison.Ordinal)
                        || line.StartsWith("QUICK_EMOJI:", StringComparison.Ordinal)
                        || line.StartsWith("QUICK_RESTORE:", StringComparison.Ordinal)
                        || line.StartsWith("QUICK_SHORTCUT_APPLY:", StringComparison.Ordinal)
                        || line.StartsWith("QUICK_SHORTCUT_RESTORE:", StringComparison.Ordinal))
                    {
                        ExecuteQuickCommand(line, Services);
                        continue;
                    }

                    _window?.DispatcherQueue.TryEnqueue(() =>
                    {
                        ShowMainWindow();
                        if (line.StartsWith("CUSTOMIZE:", StringComparison.Ordinal))
                        {
                            _window?.OpenQuickCustomizeFolder(line["CUSTOMIZE:".Length..].Trim());
                        }
                        else if (line.StartsWith("QUICK_PHOTO:", StringComparison.Ordinal))
                        {
                            _window?.OpenQuickPhotoFolder(line["QUICK_PHOTO:".Length..].Trim());
                        }
                        else if (line.StartsWith("CUSTOMIZE_SHORTCUT:", StringComparison.Ordinal))
                        {
                            _window?.OpenQuickCustomizeShortcut(line["CUSTOMIZE_SHORTCUT:".Length..].Trim());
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
            client.Connect(1500);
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
        _window?.CleanupSpotlightOnExit();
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
