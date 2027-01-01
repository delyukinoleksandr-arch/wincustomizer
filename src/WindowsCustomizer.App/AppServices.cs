using WindowsCustomizer.Core.Cursor;
using WindowsCustomizer.Core.Integration;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Privacy;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Spotlight;
using WindowsCustomizer.Core.Storage;
using WindowsCustomizer.Core.Updates;

namespace WindowsCustomizer.App;

/// <summary>
/// Lightweight central coordinator owning all core services and live app state.
/// Heavy file I/O and rendering helpers support async execution so the WinUI 3 UI stays fluid.
/// </summary>
public sealed class AppServices : IDisposable
{
    public ConfigurationManager ConfigManager { get; }
    public BackupManager BackupManager { get; }
    public FolderIconRenderer Renderer { get; }
    public FolderCustomizationEngine FolderEngine { get; }
    public SystemIconManager SystemIconManager { get; }
    public ShortcutIconManager ShortcutIconManager { get; }
    public LabelStyleManager LabelStyleManager { get; }
    public SpotlightSearchEngine SpotlightEngine { get; }
    public ClipboardHistoryService ClipboardHistory { get; }
    public PrivacyActivityMonitor PrivacyMonitor { get; }
    public MacCursorManager CursorManager { get; }
    public WindowsAccentColorService AccentService { get; }
    public GitHubUpdateManager UpdateManager { get; }

    public AppSettings Settings { get; private set; }
    public string CurrentAccentHex { get; private set; }
    public UpdateInfo? LastUpdateInfo { get; set; }

    private readonly object _stateLock = new();

    public enum StatusSeverity { Info = 0, Success = 1, Warning = 2, Error = 3 }
    public event EventHandler? StateChanged;
    public event EventHandler<(string Message, StatusSeverity Severity)>? StatusNotification;
    public event EventHandler<string>? AccentColorChanged;

    public AppServices()
    {
        ConfigManager = new ConfigurationManager();
        BackupManager = new BackupManager(ConfigManager.BackupsDirectory);
        Renderer = new FolderIconRenderer();
        FolderEngine = new FolderCustomizationEngine(Renderer, ConfigManager, BackupManager);
        SystemIconManager = new SystemIconManager(ConfigManager.DataDirectory);
        ShortcutIconManager = new ShortcutIconManager(ConfigManager.DataDirectory);
        LabelStyleManager = new LabelStyleManager(ConfigManager.DataDirectory);
        SpotlightEngine = new SpotlightSearchEngine();
        ClipboardHistory = new ClipboardHistoryService();
        PrivacyMonitor = new PrivacyActivityMonitor();
        CursorManager = new MacCursorManager(ConfigManager.DataDirectory);
        AccentService = new WindowsAccentColorService();
        UpdateManager = new GitHubUpdateManager();

        Settings = ConfigManager.Load();
        Localizer.SetLanguage(Settings.Language, notify: false);
        CurrentAccentHex = WindowsAccentColorService.GetCurrentAccentColorHex();

        // Sync startup & Explorer context menu toggles with live registry state (auto-upgrades menu schema)
        Settings.StartWithWindows = StartupManager.IsEnabled();
        if (Settings.EnableExplorerContextMenu && (!ContextMenuManager.IsRegistered() || Settings.ContextMenuSchemaVersion < ContextMenuManager.CurrentSchemaVersion))
        {
            if (ContextMenuManager.SetEnabled(true))
            {
                Settings.ContextMenuSchemaVersion = ContextMenuManager.CurrentSchemaVersion;
                ConfigManager.Save(Settings);
            }
        }

        if (Settings.SyncWithWindowsAccent)
        {
            Settings.GlobalColorHex = CurrentAccentHex;
        }

        // Clean any leftover orphaned icons from previous sessions on background thread
        Task.Run(() =>
        {
            try
            {
                List<string?> activePaths;
                lock (_stateLock)
                {
                    activePaths = Settings.Folders.Select(f => f.ActiveIconPath).ToList();
                }
                FolderEngine.CleanupOrphanedIcons(activePaths);
            }
            catch { }
        });

        AccentService.AccentColorChanged += OnSystemAccentChanged;
        AccentService.StartListening();
        ApplySpotlightClipboardState();

        if (Settings.CheckUpdatesOnStartup)
        {
            _ = CheckUpdatesSilentlyAsync();
        }
    }

    private async Task CheckUpdatesSilentlyAsync()
    {
        try
        {
            await Task.Delay(2500);
            string repo = string.IsNullOrWhiteSpace(Settings.GitHubRepository)
                ? GitHubUpdateManager.DefaultRepository
                : Settings.GitHubRepository.Trim();
            var info = await UpdateManager.CheckForUpdatesAsync(repo);
            LastUpdateInfo = info;
            if (info.IsUpdateAvailable)
            {
                bool skipped = !string.IsNullOrWhiteSpace(Settings.SkippedUpdateVersion)
                    && string.Equals(Settings.SkippedUpdateVersion, info.LatestVersion, StringComparison.OrdinalIgnoreCase);
                if (!skipped)
                {
                    StatusNotification?.Invoke(this, ($"New update available: v{info.LatestVersion}. Open Updates to install or skip.", StatusSeverity.Info));
                }
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
    }

    public string EffectiveGlobalColorHex =>
        Settings.SyncWithWindowsAccent ? CurrentAccentHex : Settings.GlobalColorHex;

    public void SaveSettings()
    {
        lock (_stateLock)
        {
            ConfigManager.Save(Settings);
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Saves settings without broadcasting StateChanged on every slider tick.</summary>
    public void SaveSettingsQuiet()
    {
        lock (_stateLock)
        {
            ConfigManager.Save(Settings);
        }
    }

    public void RaiseStatus(string message, StatusSeverity severity = StatusSeverity.Success) =>
        StatusNotification?.Invoke(this, (message, severity));

    public void RaiseError(string message) =>
        StatusNotification?.Invoke(this, (message, StatusSeverity.Error));

    public void RaiseWarning(string message) =>
        StatusNotification?.Invoke(this, (message, StatusSeverity.Warning));

    public void SetLanguage(string code)
    {
        string normalized = Localizer.NormalizeCode(code);
        lock (_stateLock)
        {
            Settings.Language = normalized;
            ConfigManager.Save(Settings);
        }
        Localizer.SetLanguage(normalized, notify: true);
        if (Settings.EnableExplorerContextMenu && ContextMenuManager.IsRegistered())
        {
            ContextMenuManager.SetEnabled(true);
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public FolderOperationResult AddOrApplyFolder(
        string folderPath,
        string colorHex,
        FolderMaterial material,
        MaterialParameters parameters,
        bool followGlobal,
        bool syncWithAccent,
        bool refreshShellImmediately = true)
    {
        string normalized = BackupManager.NormalizePath(folderPath);
        string? prevIcon;
        lock (_stateLock)
        {
            prevIcon = Settings.Folders.FirstOrDefault(f =>
                string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase))?.ActiveIconPath;
        }

        string targetColor = syncWithAccent ? CurrentAccentHex : colorHex;
        var result = FolderEngine.ApplyCustomization(normalized, targetColor, material, parameters, prevIcon, refreshShellImmediately);

        if (result.Success)
        {
            lock (_stateLock)
            {
                var existing = Settings.Folders.FirstOrDefault(f =>
                    string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));

                if (material == FolderMaterial.Original)
                {
                    if (existing is not null) Settings.Folders.Remove(existing);
                }
                else
                {
                    if (existing is null)
                    {
                        existing = new FolderCustomization { FolderPath = normalized };
                        Settings.Folders.Add(existing);
                    }
                    existing.ColorHex = targetColor;
                    existing.Material = material;
                    existing.Parameters = parameters;
                    existing.FollowGlobalStyle = followGlobal;
                    existing.SyncWithAccentColor = syncWithAccent;
                    existing.ActiveIconPath = result.IconPath;
                    existing.BackupId = BackupManager.FindByFolder(normalized)?.BackupId;
                    existing.LastAppliedUtc = DateTimeOffset.UtcNow;
                }
                ConfigManager.Save(Settings);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    public Task<FolderOperationResult> AddOrApplyFolderAsync(
        string folderPath,
        string colorHex,
        FolderMaterial material,
        MaterialParameters parameters,
        bool followGlobal,
        bool syncWithAccent) =>
        Task.Run(() => AddOrApplyFolder(folderPath, colorHex, material, parameters, followGlobal, syncWithAccent, refreshShellImmediately: true));

    public (int Succeeded, int Failed) ApplyGlobalStyleToAllFolders(
        string? colorOverride = null,
        FolderMaterial? materialOverride = null,
        MaterialParameters? paramsOverride = null,
        bool? syncAccentOverride = null)
    {
        int ok = 0, fail = 0;
        List<FolderCustomization> snapshot;
        string color;
        FolderMaterial mat;
        MaterialParameters matParams;
        bool syncAccent;

        lock (_stateLock)
        {
            snapshot = Settings.Folders.ToList();
            color = colorOverride ?? EffectiveGlobalColorHex;
            mat = materialOverride ?? Settings.GlobalMaterial;
            matParams = paramsOverride ?? Settings.GlobalParameters;
            syncAccent = syncAccentOverride ?? Settings.SyncWithWindowsAccent;
        }

        foreach (var folder in snapshot)
        {
            var res = FolderEngine.ApplyCustomization(
                folder.FolderPath,
                color,
                mat,
                matParams,
                folder.ActiveIconPath,
                refreshShellImmediately: false);

            if (res.Success)
            {
                lock (_stateLock)
                {
                    var live = Settings.Folders.FirstOrDefault(f =>
                        string.Equals(BackupManager.NormalizePath(f.FolderPath), BackupManager.NormalizePath(folder.FolderPath), StringComparison.OrdinalIgnoreCase));
                    if (mat == FolderMaterial.Original)
                    {
                        if (live is not null) Settings.Folders.Remove(live);
                    }
                    else if (live is not null)
                    {
                        live.ColorHex = color;
                        live.Material = mat;
                        live.Parameters = matParams;
                        live.FollowGlobalStyle = true;
                        live.SyncWithAccentColor = syncAccent;
                        live.ActiveIconPath = res.IconPath;
                        live.LastAppliedUtc = DateTimeOffset.UtcNow;
                    }
                }
                ok++;
            }
            else
            {
                fail++;
            }
        }

        List<string?> keepIcons;
        lock (_stateLock)
        {
            ConfigManager.Save(Settings);
            keepIcons = Settings.Folders.Select(f => f.ActiveIconPath).ToList();
        }

        // Single clean shell icon cache nudge after bulk operation
        ExplorerCacheRefresher.RefreshShellIcons();
        FolderEngine.CleanupOrphanedIcons(keepIcons);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return (ok, fail);
    }

    public Task<(int Succeeded, int Failed)> ApplyGlobalStyleToAllFoldersAsync(
        string? colorOverride = null,
        FolderMaterial? materialOverride = null,
        MaterialParameters? paramsOverride = null,
        bool? syncAccentOverride = null) =>
        Task.Run(() => ApplyGlobalStyleToAllFolders(colorOverride, materialOverride, paramsOverride, syncAccentOverride));

    /// <summary>
    /// Discovers normal top-level user folders on the Desktop (never hidden/system/protected).
    /// </summary>
    public static List<string> GetUserDesktopFolders()
    {
        var result = new List<string>();
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop)) return result;

            foreach (string dir in Directory.EnumerateDirectories(desktop))
            {
                try
                {
                    var attrs = File.GetAttributes(dir);
                    if ((attrs & FileAttributes.Hidden) != 0 || (attrs & FileAttributes.System) != 0)
                        continue;
                    if (FolderCustomizationEngine.IsProtectedSystemPath(dir))
                        continue;
                    result.Add(BackupManager.NormalizePath(dir));
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    /// <summary>
    /// Unified macOS-style "Apply to All": saves the global style and applies it harmoniously
    /// across ALL customized folders + ALL top-level Desktop folders (preserving per-folder emoji/photos),
    /// ALL Windows System icons, and any customized Beta app shortcuts (if Beta is enabled).
    /// Fires a single clean Explorer &amp; Desktop refresh at the end.
    /// </summary>
    public Task<(int FoldersOk, int SystemOk, int AppsOk, int Failed)> ApplyStyleToEverythingAsync(
        string colorHex,
        FolderMaterial material,
        MaterialParameters parameters,
        bool syncWithAccent) => Task.Run(() =>
    {
        string targetColor = syncWithAccent ? CurrentAccentHex : colorHex;
        MaterialParameters cleanBaseParams = parameters with { CustomImagePath = null, EmojiGlyph = null };

        List<FolderCustomization> foldersSnapshot;
        List<string> desktopFolders = GetUserDesktopFolders();
        List<AppShortcutCustomization> shortcutsSnapshot;
        bool betaEnabled;
        lock (_stateLock)
        {
            Settings.GlobalColorHex = targetColor;
            Settings.GlobalMaterial = material;
            Settings.GlobalParameters = cleanBaseParams;
            Settings.SyncWithWindowsAccent = syncWithAccent;

            // Ensure every visible top-level Desktop folder is included so NOTHING stays old!
            foreach (string dPath in desktopFolders)
            {
                if (!Settings.Folders.Any(f => string.Equals(BackupManager.NormalizePath(f.FolderPath), dPath, StringComparison.OrdinalIgnoreCase)))
                {
                    Settings.Folders.Add(new FolderCustomization
                    {
                        FolderPath = dPath,
                        ColorHex = targetColor,
                        Material = material,
                        Parameters = cleanBaseParams,
                        FollowGlobalStyle = true,
                        SyncWithAccentColor = syncWithAccent
                    });
                }
            }

            foldersSnapshot = Settings.Folders.ToList();
            betaEnabled = Settings.EnableThirdPartyAppIconsBeta;
            shortcutsSnapshot = betaEnabled ? Settings.AppShortcuts.ToList() : [];
        }

        int fOk = 0, sOk = 0, aOk = 0, fail = 0;

        // 1. Folders (preserve each folder's personal symbol/photo if it has one)
        foreach (var folder in foldersSnapshot)
        {
            var mergedParams = cleanBaseParams with
            {
                EmojiGlyph = folder.Parameters.EmojiGlyph,
                CustomImagePath = folder.Parameters.CustomImagePath
            };
            var res = FolderEngine.ApplyCustomization(
                folder.FolderPath, targetColor, material, mergedParams, folder.ActiveIconPath, refreshShellImmediately: false);
            if (res.Success)
            {
                lock (_stateLock)
                {
                    var live = Settings.Folders.FirstOrDefault(f =>
                        string.Equals(BackupManager.NormalizePath(f.FolderPath), BackupManager.NormalizePath(folder.FolderPath), StringComparison.OrdinalIgnoreCase));
                    if (material == FolderMaterial.Original && string.IsNullOrWhiteSpace(mergedParams.CustomImagePath) && string.IsNullOrWhiteSpace(mergedParams.EmojiGlyph))
                    {
                        if (live is not null) Settings.Folders.Remove(live);
                    }
                    else if (live is not null)
                    {
                        live.ColorHex = targetColor;
                        live.Material = material;
                        live.Parameters = mergedParams;
                        live.FollowGlobalStyle = true;
                        live.SyncWithAccentColor = syncWithAccent;
                        live.ActiveIconPath = res.IconPath;
                        live.BackupId = BackupManager.FindByFolder(folder.FolderPath)?.BackupId;
                        live.LastAppliedUtc = DateTimeOffset.UtcNow;
                    }
                }
                fOk++;
            }
            else fail++;
        }

        // 2. Windows System & File Icons (defer shell notification until end of bulk op)
        foreach (var target in Enum.GetValues<SystemIconTarget>())
        {
            string? prevIcon;
            lock (_stateLock)
            {
                prevIcon = Settings.SystemIcons.FirstOrDefault(s => s.Target == target)?.ActiveIconPath;
            }
            var res = SystemIconManager.Apply(target, targetColor, material, cleanBaseParams, prevIcon, notifyShell: false);
            if (res.Success)
            {
                lock (_stateLock)
                {
                    var existing = Settings.SystemIcons.FirstOrDefault(s => s.Target == target);
                    if (material == FolderMaterial.Original)
                    {
                        if (existing is not null) Settings.SystemIcons.Remove(existing);
                    }
                    else
                    {
                        if (existing is null)
                        {
                            existing = new SystemIconCustomization { Target = target };
                            Settings.SystemIcons.Add(existing);
                        }
                        existing.ColorHex = targetColor;
                        existing.Material = material;
                        existing.Parameters = cleanBaseParams;
                        existing.ActiveIconPath = res.IconPath;
                        existing.LastAppliedUtc = DateTimeOffset.UtcNow;
                    }
                }
                sOk++;
            }
            else fail++;
        }

        // 3. Third-party app shortcuts (only if Beta enabled)
        foreach (var sc in shortcutsSnapshot)
        {
            var (res, updated) = ShortcutIconManager.Apply(sc.ShortcutPath, targetColor, material, cleanBaseParams, sc);
            if (res.Success)
            {
                lock (_stateLock)
                {
                    Settings.AppShortcuts.RemoveAll(s => string.Equals(s.ShortcutPath, sc.ShortcutPath, StringComparison.OrdinalIgnoreCase));
                    if (updated is not null) Settings.AppShortcuts.Add(updated);
                }
                aOk++;
            }
            else fail++;
        }

        List<string?> keepIcons;
        lock (_stateLock)
        {
            ConfigManager.Save(Settings);
            keepIcons = Settings.Folders.Select(f => f.ActiveIconPath).ToList();
        }

        // Single clean shell + desktop + association refresh after bulk operation
        ExplorerCacheRefresher.NotifyAssociationsChanged();
        FolderEngine.CleanupOrphanedIcons(keepIcons);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return (fOk, sOk, aOk, fail);
    });

    /// <summary>
    /// Truly restores EVERYTHING back to original Windows 11 icons:
    /// all tracked folders, all backup entries, any Desktop folder with our desktop.ini,
    /// all 6 system icons (including Recycle Bin Default!), and all customized app shortcuts.
    /// </summary>
    public Task<(int FoldersOk, int SystemOk, int AppsOk, int Failed)> RestoreEverythingAsync() => Task.Run(() =>
    {
        int fOk = 0, sOk = 0, aOk = 0, fail = 0;

        // Gather union of all folders from settings, backups, and live Desktop scan
        var allPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeIconMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        lock (_stateLock)
        {
            foreach (var f in Settings.Folders)
            {
                string norm = BackupManager.NormalizePath(f.FolderPath);
                allPaths.Add(norm);
                activeIconMap[norm] = f.ActiveIconPath;
            }
        }
        foreach (var b in BackupManager.GetAllEntries())
        {
            allPaths.Add(BackupManager.NormalizePath(b.FolderPath));
        }
        foreach (string d in GetUserDesktopFolders())
        {
            if (FolderCustomizationEngine.HasWindowsCustomizerIcon(d))
                allPaths.Add(d);
        }

        foreach (string path in allPaths)
        {
            activeIconMap.TryGetValue(path, out string? iconPath);
            var res = FolderEngine.RestoreFolder(path, iconPath, refreshShellImmediately: false);
            if (res.Success)
            {
                lock (_stateLock)
                {
                    Settings.Folders.RemoveAll(f =>
                        string.Equals(BackupManager.NormalizePath(f.FolderPath), path, StringComparison.OrdinalIgnoreCase));
                }
                fOk++;
            }
            else fail++;
        }

        // Restore all 6 system icons (deferring shell notification until the end)
        // P0 FIX: Only remove a SystemIcons record when restore SUCCEEDS!
        foreach (var target in Enum.GetValues<SystemIconTarget>())
        {
            string? prevIcon;
            lock (_stateLock)
            {
                prevIcon = Settings.SystemIcons.FirstOrDefault(s => s.Target == target)?.ActiveIconPath;
            }
            var res = SystemIconManager.Restore(target, prevIcon, notifyShell: false);
            if (res.Success)
            {
                lock (_stateLock)
                {
                    Settings.SystemIcons.RemoveAll(s => s.Target == target);
                }
                sOk++;
            }
            else fail++;
        }

        // Restore ALL customized app shortcuts regardless of whether Beta toggle is currently on
        // P0 FIX: Only remove an AppShortcuts record when restore SUCCEEDS!
        List<AppShortcutCustomization> shortcuts;
        lock (_stateLock)
        {
            shortcuts = Settings.AppShortcuts.ToList();
        }
        foreach (var sc in shortcuts)
        {
            var res = ShortcutIconManager.Restore(sc.ShortcutPath, sc.OriginalIconPath, sc.OriginalIconIndex, sc.ActiveIconPath);
            if (res.Success)
            {
                lock (_stateLock)
                {
                    Settings.AppShortcuts.RemoveAll(s => string.Equals(s.ShortcutPath, sc.ShortcutPath, StringComparison.OrdinalIgnoreCase));
                }
                aOk++;
            }
            else fail++;
        }

        List<string?> remainingIcons;
        List<string> remainingFolders;
        lock (_stateLock)
        {
            ConfigManager.Save(Settings);
            remainingIcons = Settings.Folders.Select(f => f.ActiveIconPath).ToList();
            remainingFolders = Settings.Folders.Select(f => f.FolderPath).ToList();
        }

        ExplorerCacheRefresher.NotifyAssociationsChanged();
        FolderEngine.CleanupOrphanedIcons(remainingIcons, remainingFolders.Concat(allPaths));
        StateChanged?.Invoke(this, EventArgs.Empty);
        return (fOk, sOk, aOk, fail);
    });

    #region Quick Explorer Context Menu Actions

    public FolderOperationResult QuickSetFolderColor(string folderPath, string colorHex)
    {
        if (!Directory.Exists(folderPath)) return new FolderOperationResult(false, folderPath, "Folder not found.");
        string normalized = BackupManager.NormalizePath(folderPath);
        FolderCustomization? existing;
        FolderMaterial mat;
        MaterialParameters matParams;
        lock (_stateLock)
        {
            existing = Settings.Folders.FirstOrDefault(f => string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));
            mat = existing?.Material is { } m && m != FolderMaterial.Original ? m : Settings.GlobalMaterial;
            if (mat == FolderMaterial.Original) mat = FolderMaterial.LiquidGlass;
            matParams = existing?.Parameters ?? Settings.GlobalParameters;
        }
        return AddOrApplyFolder(normalized, colorHex, mat, matParams, followGlobal: false, syncWithAccent: false);
    }

    public FolderOperationResult QuickSetFolderMaterial(string folderPath, FolderMaterial material)
    {
        if (!Directory.Exists(folderPath)) return new FolderOperationResult(false, folderPath, "Folder not found.");
        string normalized = BackupManager.NormalizePath(folderPath);
        FolderCustomization? existing;
        string color;
        MaterialParameters baseParams;
        lock (_stateLock)
        {
            existing = Settings.Folders.FirstOrDefault(f => string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));
            color = existing?.ColorHex ?? EffectiveGlobalColorHex;
            baseParams = existing?.Parameters ?? Settings.GlobalParameters;
        }
        var matParams = MaterialParameters.DefaultFor(material) with
        {
            ShowInnerSheet = baseParams.ShowInnerSheet,
            EmojiGlyph = baseParams.EmojiGlyph,
            CustomImagePath = null
        };
        return AddOrApplyFolder(normalized, color, material, matParams, followGlobal: false, syncWithAccent: existing?.SyncWithAccentColor ?? false);
    }

    public FolderOperationResult QuickSetFolderEmoji(string folderPath, string emoji)
    {
        if (!Directory.Exists(folderPath)) return new FolderOperationResult(false, folderPath, "Folder not found.");
        string normalized = BackupManager.NormalizePath(folderPath);
        FolderCustomization? existing;
        string color;
        FolderMaterial mat;
        MaterialParameters baseParams;
        lock (_stateLock)
        {
            existing = Settings.Folders.FirstOrDefault(f => string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));
            color = existing?.ColorHex ?? EffectiveGlobalColorHex;
            mat = existing?.Material is { } m && m != FolderMaterial.Original ? m : Settings.GlobalMaterial;
            if (mat == FolderMaterial.Original) mat = FolderMaterial.LiquidGlass;
            baseParams = existing?.Parameters ?? Settings.GlobalParameters;
        }
        var matParams = baseParams with { EmojiGlyph = emoji, CustomImagePath = null };
        return AddOrApplyFolder(normalized, color, mat, matParams, followGlobal: false, syncWithAccent: existing?.SyncWithAccentColor ?? false);
    }

    #endregion

    public FolderOperationResult RestoreFolder(string folderPath)
    {
        string normalized = BackupManager.NormalizePath(folderPath);
        string? activeIcon;
        lock (_stateLock)
        {
            activeIcon = Settings.Folders.FirstOrDefault(f =>
                string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase))?.ActiveIconPath;
        }

        var result = FolderEngine.RestoreFolder(normalized, activeIcon, refreshShellImmediately: true);
        if (result.Success)
        {
            lock (_stateLock)
            {
                var existing = Settings.Folders.FirstOrDefault(f =>
                    string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));
                if (existing is not null) Settings.Folders.Remove(existing);
                ConfigManager.Save(Settings);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        return result;
    }

    public Task<FolderOperationResult> RestoreFolderAsync(string folderPath) =>
        Task.Run(() => RestoreFolder(folderPath));

    public (int Restored, int Failed) RestoreAllFolders()
    {
        int ok = 0, fail = 0;
        List<FolderCustomization> snapshot;
        lock (_stateLock)
        {
            snapshot = Settings.Folders.ToList();
        }

        foreach (var folder in snapshot)
        {
            var res = FolderEngine.RestoreFolder(folder.FolderPath, folder.ActiveIconPath, refreshShellImmediately: false);
            if (res.Success)
            {
                lock (_stateLock)
                {
                    Settings.Folders.RemoveAll(f =>
                        string.Equals(BackupManager.NormalizePath(f.FolderPath), BackupManager.NormalizePath(folder.FolderPath), StringComparison.OrdinalIgnoreCase));
                }
                ok++;
            }
            else
            {
                fail++;
            }
        }

        foreach (var backup in BackupManager.GetAllEntries().ToList())
        {
            var res = FolderEngine.RestoreFolder(backup.FolderPath, null, refreshShellImmediately: false);
            if (res.Success) ok++; else fail++;
        }

        List<string?> remainingIcons;
        List<string> remainingFolders;
        lock (_stateLock)
        {
            ConfigManager.Save(Settings);
            remainingIcons = Settings.Folders.Select(f => f.ActiveIconPath).ToList();
            remainingFolders = Settings.Folders.Select(f => f.FolderPath).ToList();
        }
        ExplorerCacheRefresher.RefreshShellIcons();
        FolderEngine.CleanupOrphanedIcons(remainingIcons, remainingFolders);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return (ok, fail);
    }

    public Task<(int Restored, int Failed)> RestoreAllFoldersAsync() =>
        Task.Run(RestoreAllFolders);

    #region System & File Icons (ZIP, Recycle Bin, Word, This PC, Network)

    public FolderOperationResult ApplySystemIcon(SystemIconTarget target, string colorHex, FolderMaterial material, MaterialParameters parameters, bool notifyShell = true)
    {
        string? prevIcon;
        lock (_stateLock)
        {
            prevIcon = Settings.SystemIcons.FirstOrDefault(s => s.Target == target)?.ActiveIconPath;
        }

        var res = SystemIconManager.Apply(target, colorHex, material, parameters, prevIcon, notifyShell);
        if (res.Success)
        {
            lock (_stateLock)
            {
                var existing = Settings.SystemIcons.FirstOrDefault(s => s.Target == target);
                if (material == FolderMaterial.Original)
                {
                    if (existing is not null) Settings.SystemIcons.Remove(existing);
                }
                else
                {
                    if (existing is null)
                    {
                        existing = new SystemIconCustomization { Target = target };
                        Settings.SystemIcons.Add(existing);
                    }
                    existing.ColorHex = colorHex;
                    existing.Material = material;
                    existing.Parameters = parameters;
                    existing.ActiveIconPath = res.IconPath;
                    existing.LastAppliedUtc = DateTimeOffset.UtcNow;
                }
                ConfigManager.Save(Settings);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        return res;
    }

    public Task<FolderOperationResult> ApplySystemIconAsync(SystemIconTarget target, string colorHex, FolderMaterial material, MaterialParameters parameters, bool notifyShell = true) =>
        Task.Run(() => ApplySystemIcon(target, colorHex, material, parameters, notifyShell));

    public FolderOperationResult RestoreSystemIcon(SystemIconTarget target)
    {
        string? prevIcon;
        lock (_stateLock)
        {
            prevIcon = Settings.SystemIcons.FirstOrDefault(s => s.Target == target)?.ActiveIconPath;
        }
        var res = SystemIconManager.Restore(target, prevIcon);
        if (res.Success)
        {
            lock (_stateLock)
            {
                Settings.SystemIcons.RemoveAll(s => s.Target == target);
                ConfigManager.Save(Settings);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        return res;
    }

    public Task<FolderOperationResult> RestoreSystemIconAsync(SystemIconTarget target) =>
        Task.Run(() => RestoreSystemIcon(target));

    public Task<(int Restored, int Failed)> RestoreAllSystemIconsAsync() => Task.Run(() =>
    {
        int ok = 0, fail = 0;
        foreach (var target in Enum.GetValues<SystemIconTarget>())
        {
            string? prevIcon;
            lock (_stateLock)
            {
                prevIcon = Settings.SystemIcons.FirstOrDefault(s => s.Target == target)?.ActiveIconPath;
            }
            var res = SystemIconManager.Restore(target, prevIcon, notifyShell: false);
            if (res.Success)
            {
                lock (_stateLock)
                {
                    Settings.SystemIcons.RemoveAll(s => s.Target == target);
                }
                ok++;
            }
            else fail++;
        }
        lock (_stateLock) { ConfigManager.Save(Settings); }
        ExplorerCacheRefresher.NotifyAssociationsChanged();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return (ok, fail);
    });

    #endregion

    #region Third-Party App Shortcut Icons (Beta)

    public FolderOperationResult ApplyAppShortcutIcon(string shortcutPath, string colorHex, FolderMaterial material, MaterialParameters parameters)
    {
        AppShortcutCustomization? existing;
        lock (_stateLock)
        {
            existing = Settings.AppShortcuts.FirstOrDefault(s =>
                string.Equals(s.ShortcutPath, shortcutPath, StringComparison.OrdinalIgnoreCase));
        }

        var (res, updated) = ShortcutIconManager.Apply(shortcutPath, colorHex, material, parameters, existing);
        if (res.Success)
        {
            lock (_stateLock)
            {
                if (updated is null)
                {
                    Settings.AppShortcuts.RemoveAll(s =>
                        string.Equals(s.ShortcutPath, shortcutPath, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    Settings.AppShortcuts.RemoveAll(s =>
                        string.Equals(s.ShortcutPath, shortcutPath, StringComparison.OrdinalIgnoreCase));
                    Settings.AppShortcuts.Add(updated);
                }
                ConfigManager.Save(Settings);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        return res;
    }

    public Task<FolderOperationResult> ApplyAppShortcutIconAsync(string shortcutPath, string colorHex, FolderMaterial material, MaterialParameters parameters) =>
        Task.Run(() => ApplyAppShortcutIcon(shortcutPath, colorHex, material, parameters));

    public FolderOperationResult RestoreAppShortcutIcon(string shortcutPath)
    {
        AppShortcutCustomization? existing;
        lock (_stateLock)
        {
            existing = Settings.AppShortcuts.FirstOrDefault(s =>
                string.Equals(s.ShortcutPath, shortcutPath, StringComparison.OrdinalIgnoreCase));
        }
        if (existing is null)
            return new FolderOperationResult(true, shortcutPath, "Shortcut already at default.");

        var res = ShortcutIconManager.Restore(shortcutPath, existing.OriginalIconPath, existing.OriginalIconIndex, existing.ActiveIconPath);
        if (res.Success)
        {
            lock (_stateLock)
            {
                Settings.AppShortcuts.RemoveAll(s =>
                    string.Equals(s.ShortcutPath, shortcutPath, StringComparison.OrdinalIgnoreCase));
                ConfigManager.Save(Settings);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        return res;
    }

    public Task<FolderOperationResult> RestoreAppShortcutIconAsync(string shortcutPath) =>
        Task.Run(() => RestoreAppShortcutIcon(shortcutPath));

    public Task<(int Restored, int Failed)> RestoreAllAppShortcutsAsync() => Task.Run(() =>
    {
        int ok = 0, fail = 0;
        List<AppShortcutCustomization> snapshot;
        lock (_stateLock) { snapshot = Settings.AppShortcuts.ToList(); }
        foreach (var item in snapshot)
        {
            var res = RestoreAppShortcutIcon(item.ShortcutPath);
            if (res.Success) ok++; else fail++;
        }
        return (ok, fail);
    });

    public void RefreshAllExplorerViews()
    {
        List<string> paths;
        lock (_stateLock)
        {
            paths = Settings.Folders.Select(f => f.FolderPath).ToList();
        }
        foreach (string p in paths)
        {
            if (Directory.Exists(p))
            {
                ExplorerCacheRefresher.RefreshFolder(p, notifyShell: false);
            }
        }
        ExplorerCacheRefresher.RefreshShellIcons();
    }

    #endregion

    public void ResetAppSettingsOnly()
    {
        lock (_stateLock)
        {
            // P0 FIX: Preserve ALL applied customization records so nothing becomes orphaned/unrestorable!
            var preservedFolders = Settings.Folders;
            var preservedSystem = Settings.SystemIcons;
            var preservedShortcuts = Settings.AppShortcuts;
            Settings = new AppSettings
            {
                Folders = preservedFolders,
                SystemIcons = preservedSystem,
                AppShortcuts = preservedShortcuts
            };
            StartupManager.SetEnabled(false);
            ConfigManager.Save(Settings);
        }
        Localizer.SetLanguage(Settings.Language, notify: true);
        if (Settings.EnableExplorerContextMenu)
        {
            ContextMenuManager.SetEnabled(true);
            Settings.ContextMenuSchemaVersion = ContextMenuManager.CurrentSchemaVersion;
            ConfigManager.Save(Settings);
        }
        else
        {
            ContextMenuManager.SetEnabled(false);
        }
        ApplySpotlightClipboardState();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnSystemAccentChanged(object? sender, string newHex)
    {
        CurrentAccentHex = newHex;
        bool changedAny = false;
        List<FolderCustomization> targets;

        lock (_stateLock)
        {
            if (Settings.SyncWithWindowsAccent)
            {
                Settings.GlobalColorHex = newHex;
                changedAny = true;
            }
            targets = Settings.Folders
                .Where(f => f.SyncWithAccentColor || (f.FollowGlobalStyle && Settings.SyncWithWindowsAccent))
                .ToList();
        }

        foreach (var folder in targets)
        {
            var res = FolderEngine.ApplyCustomization(
                folder.FolderPath,
                newHex,
                folder.Material,
                folder.Parameters,
                folder.ActiveIconPath,
                refreshShellImmediately: false);

            if (res.Success)
            {
                lock (_stateLock)
                {
                    var live = Settings.Folders.FirstOrDefault(f =>
                        string.Equals(BackupManager.NormalizePath(f.FolderPath), BackupManager.NormalizePath(folder.FolderPath), StringComparison.OrdinalIgnoreCase));
                    if (live is not null)
                    {
                        live.ColorHex = newHex;
                        live.ActiveIconPath = res.IconPath;
                        live.LastAppliedUtc = DateTimeOffset.UtcNow;
                    }
                }
                changedAny = true;
            }
        }

        if (changedAny)
        {
            lock (_stateLock)
            {
                ConfigManager.Save(Settings);
            }
            if (targets.Count > 0) ExplorerCacheRefresher.RefreshShellIcons();
            StatusNotification?.Invoke(this, ($"Synced folders with new Windows accent color ({newHex}).", StatusSeverity.Info));
        }
        AccentColorChanged?.Invoke(this, newHex);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplySpotlightClipboardState()
    {
        if (Settings.EnableSpotlight && Settings.SpotlightClipboardHistory)
            ClipboardHistory.Start();
        else
            ClipboardHistory.Stop();
    }

    public void Dispose()
    {
        AccentService.AccentColorChanged -= OnSystemAccentChanged;
        AccentService.Dispose();
        ClipboardHistory.Dispose();
    }
}
