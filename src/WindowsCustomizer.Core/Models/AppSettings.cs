namespace WindowsCustomizer.Core.Models;

public enum AppThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2
}

public enum AppBackdropPreference
{
    Mica = 0,
    MicaAlt = 1,
    Acrylic = 2
}

public enum PerformanceMode
{
    Auto = 0,
    Quality = 1,
    LowEnd = 2
}

public sealed class AppSettings
{
    public string GlobalColorHex { get; set; } = "#0078D4";
    public FolderMaterial GlobalMaterial { get; set; } = FolderMaterial.LiquidGlass;
    public MaterialParameters GlobalParameters { get; set; } = MaterialParameters.DefaultFor(FolderMaterial.LiquidGlass);
    public bool SyncWithWindowsAccent { get; set; } = false;

    public bool StartWithWindows { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    public bool EnableExplorerContextMenu { get; set; } = true;
    public int ContextMenuSchemaVersion { get; set; } = 0;
    public bool ApplyToAllMode { get; set; } = true;
    public string Language { get; set; } = "en-US";
    public AppThemePreference Theme { get; set; } = AppThemePreference.System;
    public AppBackdropPreference Backdrop { get; set; } = AppBackdropPreference.Mica;

    public string GitHubRepository { get; set; } = "delyukinoleksandr-arch/wincustomizer";
    public bool CheckUpdatesOnStartup { get; set; } = true;
    public string? SkippedUpdateVersion { get; set; } = null;

    /// <summary>Opt-in beta feature allowing stylizing third-party app shortcut (.lnk) icons.</summary>
    public bool EnableThirdPartyAppIconsBeta { get; set; } = false;

    // macOS Tahoe-inspired Spotlight Launcher
    public bool EnableSpotlight { get; set; } = false;
    public string SpotlightHotkey { get; set; } = "Alt+Space";
    public bool SpotlightSearchApps { get; set; } = true;
    public bool SpotlightSearchFiles { get; set; } = true;
    public bool SpotlightCalculator { get; set; } = true;
    public bool SpotlightActions { get; set; } = true;
    public bool SpotlightClipboardHistory { get; set; } = true;
    public bool SpotlightWebSearch { get; set; } = true;

    // Performance Mode for low-end ("potato") PCs
    public PerformanceMode PerformanceMode { get; set; } = PerformanceMode.Auto;

    // macOS-style Privacy Indicators (real-time Mic orange & Camera green dots)
    public bool EnablePrivacyIndicators { get; set; } = false;

    // macOS Tahoe 26.2 Edge Light (virtual ring light for video calls)
    public bool EnableEdgeLight { get; set; } = false;
    public bool EdgeLightAutoOnCamera { get; set; } = false;
    public double EdgeLightBrightness { get; set; } = 0.72;
    public double EdgeLightWidthDip { get; set; } = 68.0;
    public int EdgeLightTemperatureK { get; set; } = 4600; // 2700 warm -> 6500 cool
    public bool EdgeLightCursorRecession { get; set; } = true;

    // macOS Cursor theme
    public bool EnableMacCursor { get; set; } = false;

    // macOS Precision Touchpad Gestures & Settings
    public bool EnableTrackpadGestures { get; set; } = false;
    public bool TrackpadNaturalScroll { get; set; } = true;
    public bool TrackpadThreeFingerDrag { get; set; } = false;
    public string TrackpadSwipeUpAction { get; set; } = "TaskView";
    public string TrackpadSwipeDownAction { get; set; } = "ShowDesktop";
    public string TrackpadSwipeHorizontalAction { get; set; } = "SwitchDesktop";
    public string TrackpadPinchAction { get; set; } = "Launchpad";

    // macOS Quick Look (Spacebar preview in Explorer & Desktop)
    public bool EnableQuickLook { get; set; } = false;

    // macOS-style Launchpad v2 (Win32 + Store apps, local DB + icon cache, hide & sort)
    public bool EnableLaunchpad { get; set; } = false;
    public string LaunchpadHotkey { get; set; } = "Ctrl+Shift+L";
    public bool LaunchpadShowDesktopShortcuts { get; set; } = true;
    public bool LaunchpadIncludeStoreApps { get; set; } = true;
    public string LaunchpadSortMode { get; set; } = "Custom"; // Custom | NameAsc | Category
    public int LaunchpadColumns { get; set; } = 7;
    public int LaunchpadRows { get; set; } = 5;
    public List<string> LaunchpadHiddenIds { get; set; } = new();

    public List<FolderCustomization> Folders { get; set; } = new();
    public List<SystemIconCustomization> SystemIcons { get; set; } = new();
    public List<AppShortcutCustomization> AppShortcuts { get; set; } = new();
}
