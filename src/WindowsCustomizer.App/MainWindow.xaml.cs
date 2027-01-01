using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using WindowsCustomizer.App.Features;
using WindowsCustomizer.App.Launchpad;
using WindowsCustomizer.App.Views;
using WindowsCustomizer.Core.Launchpad;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Spotlight;
using WindowsCustomizer.Core.Trackpad;
using WinRT.Interop;

namespace WindowsCustomizer.App;

public sealed partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hwnd;
    private readonly SpotlightHotkeyService _spotlightHotkey = new();
    private readonly LaunchpadHotkeyService _launchpadHotkey = new();
    private readonly TrackpadGestureService _trackpadGestures = new();
    public event EventHandler<(int Fingers, string? Gesture)>? TrackpadTelemetry;
    private NativeGlassSpotlight? _spotlightWindow;
    private NativeLaunchpadWindow? _launchpadWindow;
    private NativeEdgeLightOverlay? _edgeLight;
    private NativePrivacyIndicator? _privacyIndicator;
    private NativeQuickLookWindow? _quickLook;
    private DispatcherTimer? _privacyTimer;
    private DispatcherTimer? _bannerTimer;

    public MainWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        _appWindow.Resize(new SizeInt32(1240, 820));
        Title = "Windows Customizer";
        TitleVersionText.Text = $"v{WindowsCustomizer.Core.Updates.GitHubUpdateManager.CurrentAppVersion}";

        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(icoPath)) _appWindow.SetIcon(icoPath);
        }
        catch { }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }

        _services.StatusNotification += OnStatusNotification;
        Localizer.LanguageChanged += OnLanguageChanged;
        ApplyLocalization();

        _spotlightHotkey.HotkeyPressed += (_, _) => DispatcherQueue.TryEnqueue(ToggleSpotlight);
        if (_services.Settings.EnableSpotlight)
        {
            ConfigureSpotlight(true, _services.Settings.SpotlightHotkey);
        }

        _trackpadGestures.GestureDetected += (_, g) => DispatcherQueue.TryEnqueue(() => HandleTrackpadGesture(g));
        _trackpadGestures.LiveTelemetry += (_, t) => DispatcherQueue.TryEnqueue(() => TrackpadTelemetry?.Invoke(this, t));

        _launchpadHotkey.HotkeyPressed += (_, _) => DispatcherQueue.TryEnqueue(ToggleLaunchpad);
        if (_services.Settings.EnableLaunchpad)
        {
            ConfigureLaunchpad(true, _services.Settings.LaunchpadHotkey);
        }

        RefreshMacFeaturesState();

        // Default to Home page
        NavView.SelectedItem = NavView.MenuItems[0];
        NavigateTo("home");
    }

    public bool ConfigureSpotlight(bool enabled, string hotkey)
    {
        _services.ApplySpotlightClipboardState();
        if (!enabled)
        {
            _spotlightHotkey.Unregister();
            _spotlightWindow?.Dispose();
            _spotlightWindow = null;
            _services.SpotlightEngine.ClearCache();
            Helpers.ShellIconExtractor.ClearCache();
            return true;
        }
        return _spotlightHotkey.Register(hotkey);
    }

    public void ToggleSpotlight()
    {
        _spotlightWindow ??= new NativeGlassSpotlight(_services);
        _spotlightWindow.Toggle();
    }

    public void ShowSpotlightNow()
    {
        _spotlightWindow ??= new NativeGlassSpotlight(_services);
        _spotlightWindow.ShowSpotlight();
    }

    public void CleanupSpotlightOnExit()
    {
        _privacyTimer?.Stop();
        _privacyTimer = null;
        _spotlightHotkey.Dispose();
        _spotlightWindow?.Dispose();
        _spotlightWindow = null;
        _launchpadHotkey.Dispose();
        _launchpadWindow?.Dispose();
        _launchpadWindow = null;
        _trackpadGestures.Dispose();
        _edgeLight?.Dispose();
        _edgeLight = null;
        _privacyIndicator?.Dispose();
        _privacyIndicator = null;
        _quickLook?.Dispose();
        _quickLook = null;
    }

    public bool RefreshMacFeaturesState()
    {
        var s = _services.Settings;

        // 1. Trackpad HID Gesture Engine
        _trackpadGestures.ThreeFingerDragEnabled = s.TrackpadThreeFingerDrag;
        bool tpOk = true;
        if (s.EnableTrackpadGestures) tpOk = _trackpadGestures.Start();
        else _trackpadGestures.Stop();

        // 2. Quick Look (Spacebar preview)
        if (s.EnableQuickLook)
        {
            _quickLook ??= new NativeQuickLookWindow();
            _quickLook.SetEnabled(true);
        }
        else if (_quickLook is not null)
        {
            _quickLook.SetEnabled(false);
        }

        // 3. Privacy Indicators & Edge Light Auto-Camera polling (0% CPU when both off!)
        bool needMonitor = s.EnablePrivacyIndicators || s.EdgeLightAutoOnCamera;
        if (needMonitor)
        {
            if (s.EnablePrivacyIndicators) _privacyIndicator ??= new NativePrivacyIndicator();
            if (_privacyTimer is null)
            {
                _privacyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
                _privacyTimer.Tick += (_, _) => PollPrivacyAndEdgeLight();
                _privacyTimer.Start();
            }
            PollPrivacyAndEdgeLight();
        }
        else
        {
            _privacyTimer?.Stop();
            _privacyTimer = null;
            _privacyIndicator?.UpdateStatus(WindowsCustomizer.Core.Privacy.PrivacyStatus.Empty, false);
        }

        // 4. Manual Edge Light
        if (s.EnableEdgeLight)
        {
            _edgeLight ??= new NativeEdgeLightOverlay(_services);
            _edgeLight.UpdateState(true);
        }
        else if (!s.EdgeLightAutoOnCamera && _edgeLight is not null)
        {
            _edgeLight.UpdateState(false);
        }

        return tpOk;
    }

    public void RefreshEdgeLightVisuals()
    {
        _edgeLight?.RefreshVisualParameters();
    }

    private void PollPrivacyAndEdgeLight()
    {
        try
        {
            var s = _services.Settings;
            var status = _services.PrivacyMonitor.Sample();

            if (s.EnablePrivacyIndicators)
            {
                _privacyIndicator ??= new NativePrivacyIndicator();
                _privacyIndicator.UpdateStatus(status, true);
            }
            else
            {
                _privacyIndicator?.UpdateStatus(status, false);
            }

            bool wantEdge = s.EnableEdgeLight || (s.EdgeLightAutoOnCamera && status.CameraActive);
            if (wantEdge)
            {
                _edgeLight ??= new NativeEdgeLightOverlay(_services);
                _edgeLight.UpdateState(true);
            }
            else if (_edgeLight is not null)
            {
                _edgeLight.UpdateState(false);
            }
        }
        catch { }
    }

    private void HandleTrackpadGesture(string gesture)
    {
        var s = _services.Settings;
        string action = gesture switch
        {
            "SwipeUp" => s.TrackpadSwipeUpAction,
            "SwipeDown" => s.TrackpadSwipeDownAction,
            "SwipeLeft" or "SwipeRight" => s.TrackpadSwipeHorizontalAction,
            "PinchLaunchpad" => s.TrackpadPinchAction,
            _ => "None"
        };

        if (action == "None") return;
        if (action == "Launchpad") { ToggleLaunchpad(); return; }
        if (action == "Spotlight") { ToggleSpotlight(); return; }
        if (action == "SwitchDesktop")
        {
            TrackpadManager.ExecuteGestureAction(gesture == "SwipeLeft" ? "SwitchDesktopRight" : "SwitchDesktopLeft");
            return;
        }
        TrackpadManager.ExecuteGestureAction(action);
    }

    public bool ConfigureLaunchpad(bool enabled, string hotkey)
    {
        if (!enabled)
        {
            _launchpadHotkey.Unregister();
            _launchpadWindow?.Dispose();
            _launchpadWindow = null;
            Helpers.HighResIconExtractor.ClearCache();
            return true;
        }
        return _launchpadHotkey.Register(hotkey);
    }

    public void ToggleLaunchpad()
    {
        _launchpadWindow ??= new NativeLaunchpadWindow(_services);
        _launchpadWindow.Toggle();
    }

    public void ShowLaunchpadNow()
    {
        _launchpadWindow ??= new NativeLaunchpadWindow(_services);
        _launchpadWindow.ShowLaunchpad();
    }

    public void ResetLaunchpadLayout()
    {
        if (_launchpadWindow is not null) _launchpadWindow.ResetLayout();
        else new LaunchpadLayoutStore(_services.ConfigManager.DataDirectory).ResetLayout();
    }

    public void ReloadLaunchpadLayoutSettings()
    {
        _launchpadWindow?.ReloadLayoutSettings();
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    public void ApplyLocalization()
    {
        NavHomeText.Text = Localizer.T("nav_home");
        NavFoldersText.Text = Localizer.T("nav_folders");
        NavSystemText.Text = Localizer.T("nav_system");
        NavAppearanceText.Text = Localizer.T("nav_appearance");
        NavFontsText.Text = Localizer.T("nav_fonts");
        NavSpotlightText.Text = Localizer.T("nav_spotlight");
        NavLaunchpadText.Text = Localizer.T("nav_launchpad");
        NavTrackpadText.Text = Localizer.T("nav_trackpad");
        NavEdgeLightText.Text = Localizer.T("nav_edgelight");
        NavPrivacyText.Text = Localizer.T("nav_privacy");
        NavQuickLookText.Text = Localizer.T("nav_quicklook");
        NavCursorText.Text = Localizer.T("nav_cursor");
        NavUpdatesText.Text = Localizer.T("nav_updates");
        NavSettingsText.Text = Localizer.T("nav_settings");
    }

    public void NavigateTo(string tag)
    {
        // Map legacy "icons" tag smoothly to "folders"
        if (tag == "icons") tag = "folders";

        Type? pageType = tag switch
        {
            "home" => typeof(HomePage),
            "folders" => typeof(IconsPage),
            "system" => typeof(SystemAppsPage),
            "appearance" => typeof(AppearancePage),
            "fonts" => typeof(FontsPage),
            "spotlight" => typeof(SpotlightPage),
            "launchpad" => typeof(LaunchpadPage),
            "trackpad" => typeof(TrackpadPage),
            "edgelight" => typeof(EdgeLightPage),
            "privacy" => typeof(PrivacyPage),
            "quicklook" => typeof(QuickLookPage),
            "cursor" => typeof(CursorPage),
            "updates" => typeof(UpdatesPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(HomePage)
        };

        foreach (var item in NavView.MenuItems.Concat(NavView.FooterMenuItems).OfType<NavigationViewItem>())
        {
            if (item.Tag as string == tag && !ReferenceEquals(NavView.SelectedItem, item))
            {
                NavView.SelectedItem = item;
                break;
            }
        }

        if (pageType is not null && ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType, null, new EntranceNavigationTransitionInfo());
        }
    }

    public static string? PendingFolderToCustomize { get; set; }
    public static bool PendingOpenPhotoPicker { get; set; }
    public static string? PendingShortcutToCustomize { get; set; }

    public void OpenQuickCustomizeFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;

        PendingFolderToCustomize = folderPath;
        PendingOpenPhotoPicker = false;
        NavigateTo("folders");

        if (ContentFrame.Content is IconsPage iconsPage)
        {
            iconsPage.ConsumePendingFolderFromContextMenu();
        }
    }

    public void OpenQuickPhotoFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;

        PendingFolderToCustomize = folderPath;
        PendingOpenPhotoPicker = true;
        NavigateTo("folders");

        if (ContentFrame.Content is IconsPage iconsPage)
        {
            iconsPage.ConsumePendingFolderFromContextMenu();
        }
    }

    public void OpenQuickCustomizeShortcut(string shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) || !File.Exists(shortcutPath)) return;

        PendingShortcutToCustomize = shortcutPath;
        NavigateTo("system");

        if (ContentFrame.Content is SystemAppsPage systemPage)
        {
            systemPage.ConsumePendingShortcutFromContextMenu();
        }
    }

    public bool RootGridRequestedThemeIsDark() =>
        RootGrid.ActualTheme == ElementTheme.Dark;

    public void ApplyThemePreference(AppThemePreference theme)
    {
        RootGrid.RequestedTheme = theme switch
        {
            AppThemePreference.Light => ElementTheme.Light,
            AppThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
    }

    public void ApplyBackdropPreference(AppBackdropPreference backdrop)
    {
        try
        {
            SystemBackdrop = backdrop switch
            {
                AppBackdropPreference.MicaAlt => new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt },
                AppBackdropPreference.Acrylic => new DesktopAcrylicBackdrop(),
                _ => new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base }
            };
        }
        catch { }
    }

    public void SyncServicesFromSettings()
    {
        ApplyThemePreference(_services.Settings.Theme);
        ApplyBackdropPreference(_services.Settings.Backdrop);
        ApplyLocalization();
        ConfigureSpotlight(_services.Settings.EnableSpotlight, _services.Settings.SpotlightHotkey);
        ConfigureLaunchpad(_services.Settings.EnableLaunchpad, _services.Settings.LaunchpadHotkey);
        RefreshMacFeaturesState();
    }

    public void ShowBanner(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            StatusBanner.Message = message;
            StatusBanner.Severity = severity;
            StatusBanner.IsOpen = true;

            _bannerTimer?.Stop();
            // P2 FIX: Errors stay visible until the user explicitly dismisses them!
            if (severity is InfoBarSeverity.Error or InfoBarSeverity.Warning)
                return;

            _bannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.2) };
            _bannerTimer.Tick += (_, _) =>
            {
                StatusBanner.IsOpen = false;
                _bannerTimer?.Stop();
            };
            _bannerTimer.Start();
        });
    }

    public void HideToTray()
    {
        ShowWindow(_hwnd, SW_HIDE);
        TrimIdleMemory();
    }

    /// <summary>
    /// Releases transient preview caches, compacts the .NET Large Object Heap, and trims
    /// unused physical working-set pages so background tray operation uses minimal RAM.
    /// </summary>
    public void TrimIdleMemory(int delayMs = 600)
    {
        Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);
                _services.SystemIconManager.ClearBaseCache();
                Helpers.ShellIconExtractor.ClearCache();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (nint)(-1), (nint)(-1));
            }
            catch { }
        });
    }

    public void ShowFromTray()
    {
        ShowWindow(_hwnd, SW_SHOW);
        ShowWindow(_hwnd, SW_RESTORE);
        SetForegroundWindow(_hwnd);
        Activate();
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateTo(tag);
        }
    }

    private void OnStatusNotification(object? sender, (string Message, AppServices.StatusSeverity Severity) args)
    {
        var severity = args.Severity switch
        {
            AppServices.StatusSeverity.Error => InfoBarSeverity.Error,
            AppServices.StatusSeverity.Warning => InfoBarSeverity.Warning,
            AppServices.StatusSeverity.Info => InfoBarSeverity.Informational,
            _ => InfoBarSeverity.Success
        };
        ShowBanner(args.Message, severity);
    }

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);
}
