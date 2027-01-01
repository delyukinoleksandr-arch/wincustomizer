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

    // Taskbar Widgets (Media Player, Photo/Video Frames, System/Disk/Net Monitor, Clock, Focus Timer)
    public bool EnableTaskbarWidgets { get; set; } = false;
    public bool WidgetsLockPositions { get; set; } = false;
    public bool WidgetsAlwaysOnTop { get; set; } = true;
    public List<WindowsCustomizer.Core.Widgets.TaskbarWidgetConfig> Widgets { get; set; } = new();

    // macOS-style Launchpad (full-screen animated app grid with folders & search)
    public bool EnableLaunchpad { get; set; } = false;
    public string LaunchpadHotkey { get; set; } = "Ctrl+Shift+L";
    public bool LaunchpadShowDesktopShortcuts { get; set; } = true;
    public int LaunchpadColumns { get; set; } = 7;
    public int LaunchpadRows { get; set; } = 5;

    public List<FolderCustomization> Folders { get; set; } = new();
    public List<SystemIconCustomization> SystemIcons { get; set; } = new();
    public List<AppShortcutCustomization> AppShortcuts { get; set; } = new();
}
