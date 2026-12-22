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

    public List<FolderCustomization> Folders { get; set; } = new();
    public List<SystemIconCustomization> SystemIcons { get; set; } = new();
    public List<AppShortcutCustomization> AppShortcuts { get; set; } = new();
}
