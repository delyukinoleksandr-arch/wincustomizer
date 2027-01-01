using System.Runtime.InteropServices;
using System.Text.Json;

namespace WindowsCustomizer.Core.Launchpad;

public sealed class LaunchpadAppEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Category { get; set; } = "App";
    public bool IsStoreApp { get; set; }
    public string LaunchUri { get; set; } = string.Empty; // shell:AppsFolder\<AUMID> for Store apps
}

public sealed class LaunchpadEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public bool IsFolder { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool IsStoreApp { get; set; }
    public string LaunchUri { get; set; } = string.Empty;
    public string Category { get; set; } = "App";
    public List<LaunchpadAppEntry> Children { get; set; } = new();
}

public sealed class LaunchpadLayout
{
    public List<List<LaunchpadEntry>> Pages { get; set; } = new();
}

public sealed class LaunchpadDatabase
{
    public DateTimeOffset UpdatedUtc { get; set; }
    public List<LaunchpadAppEntry> Apps { get; set; } = new();
}

/// <summary>
/// Launchpad v2 app database &amp; layout store:
/// - Discovers REAL Win32 desktop apps AND Microsoft Store (UWP/MSIX) apps via shell:AppsFolder
/// - Strictly excludes installers, uninstallers, updaters, system stubs, docs, and web links
/// - Persists local database (launchpad-db.json) for INSTANT reopen even on potato PCs
/// - Refreshes database silently in the background
/// - Supports custom folders, sorting (Custom / A-Z / Category), and hiding apps
/// </summary>
public sealed class LaunchpadLayoutStore
{
    private readonly string _layoutPath;
    private readonly string _dbPath;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static readonly string[] IgnoredKeywords =
    [
        "uninstall", "деінсталяц", "видалит", "удалит", "unins000",
        "setup", "installer", "інсталятор", "установщик", "bootstrapper",
        "readme", "help", "manual", "documentation", "license", "eula",
        "release notes", "website", "changelog", "visit ", "homepage",
        "crash reporter", "error report", "telemetry", "redistributable",
        "vcredist", "update helper", "auto-update", "updater", "sdk command",
        "developer command", "debuggable", "diagnostic", "register ",
        "command prompt for vs", "powershell ise", "x64 native tools", "x86 native tools"
    ];

    public string IconCacheDirectory { get; }

    public LaunchpadLayoutStore(string dataDirectory)
    {
        _layoutPath = Path.Combine(dataDirectory, "launchpad-layout.json");
        _dbPath = Path.Combine(dataDirectory, "launchpad-db.json");
        IconCacheDirectory = Path.Combine(dataDirectory, "LaunchpadCache");
    }

    public List<LaunchpadAppEntry> LoadCachedDatabase()
    {
        try
        {
            if (File.Exists(_dbPath))
            {
                var db = JsonSerializer.Deserialize<LaunchpadDatabase>(File.ReadAllText(_dbPath));
                if (db is not null && db.Apps.Count > 0) return db.Apps;
            }
        }
        catch { }
        return new List<LaunchpadAppEntry>();
    }

    public void SaveDatabase(List<LaunchpadAppEntry> apps)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
            var db = new LaunchpadDatabase { UpdatedUtc = DateTimeOffset.UtcNow, Apps = apps };
            string tmp = _dbPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(db, JsonOpts));
            File.Move(tmp, _dbPath, overwrite: true);
        }
        catch { }
    }

    public LaunchpadLayout BuildLayoutInstant(
        bool includeDesktop,
        bool includeStore,
        int cols,
        int rows,
        string sortMode,
        IReadOnlyCollection<string>? hiddenIds,
        out bool needsBgScan)
    {
        var cached = LoadCachedDatabase();
        needsBgScan = cached.Count == 0;
        var apps = cached.Count > 0 ? cached : DiscoverApps(includeDesktop, includeStore);
        if (cached.Count == 0) SaveDatabase(apps);

        return ReconcileLayout(apps, cols, rows, sortMode, hiddenIds);
    }

    public LaunchpadLayout RefreshFromDisk(
        bool includeDesktop,
        bool includeStore,
        int cols,
        int rows,
        string sortMode,
        IReadOnlyCollection<string>? hiddenIds)
    {
        var fresh = DiscoverApps(includeDesktop, includeStore);
        SaveDatabase(fresh);
        return ReconcileLayout(fresh, cols, rows, sortMode, hiddenIds);
    }

    private LaunchpadLayout ReconcileLayout(
        List<LaunchpadAppEntry> discovered,
        int cols,
        int rows,
        string sortMode,
        IReadOnlyCollection<string>? hiddenIds)
    {
        int perPage = Math.Max(6, cols * rows);
        var hidden = hiddenIds is not null
            ? new HashSet<string>(hiddenIds, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var visibleApps = discovered.Where(a => !hidden.Contains(a.Id)).ToList();

        // Non-custom sort mode: produce crisp sorted pages immediately
        if (string.Equals(sortMode, "NameAsc", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sortMode, "Category", StringComparison.OrdinalIgnoreCase))
        {
            var sorted = string.Equals(sortMode, "Category", StringComparison.OrdinalIgnoreCase)
                ? visibleApps.OrderBy(a => a.Category).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
                : visibleApps.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            var sLayout = new LaunchpadLayout();
            for (int i = 0; i < sorted.Count; i += perPage)
            {
                sLayout.Pages.Add(sorted.Skip(i).Take(perPage).Select(ToEntry).ToList());
            }
            if (sLayout.Pages.Count == 0) sLayout.Pages.Add(new List<LaunchpadEntry>());
            return sLayout;
        }

        // Custom layout preserving folders & drag-and-drop ordering
        LaunchpadLayout? layout = null;
        try
        {
            if (File.Exists(_layoutPath))
                layout = JsonSerializer.Deserialize<LaunchpadLayout>(File.ReadAllText(_layoutPath));
        }
        catch { layout = null; }

        if (layout is null || layout.Pages.Count == 0)
        {
            layout = new LaunchpadLayout();
            var sorted = visibleApps.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            for (int i = 0; i < sorted.Count; i += perPage)
                layout.Pages.Add(sorted.Skip(i).Take(perPage).Select(ToEntry).ToList());
            if (layout.Pages.Count == 0) layout.Pages.Add(new List<LaunchpadEntry>());
            Save(layout);
            return layout;
        }

        var validById = visibleApps.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<List<LaunchpadEntry>>();

        foreach (var page in layout.Pages)
        {
            var cp = new List<LaunchpadEntry>();
            foreach (var entry in page)
            {
                if (entry.IsFolder)
                {
                    var kids = entry.Children.Where(c => validById.ContainsKey(c.Id)).ToList();
                    foreach (var k in kids) seenIds.Add(k.Id);
                    if (kids.Count == 1) cp.Add(ToEntry(kids[0]));
                    else if (kids.Count > 1) { entry.Children = kids; cp.Add(entry); }
                }
                else if (validById.TryGetValue(entry.Id, out var fresh))
                {
                    if (seenIds.Add(fresh.Id)) cp.Add(ToEntry(fresh));
                }
            }
            if (cp.Count > 0) cleaned.Add(cp);
        }

        if (cleaned.Count == 0) cleaned.Add(new List<LaunchpadEntry>());
        foreach (var app in visibleApps.Where(a => !seenIds.Contains(a.Id)).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var last = cleaned[^1];
            if (last.Count >= perPage) { last = new List<LaunchpadEntry>(); cleaned.Add(last); }
            last.Add(ToEntry(app));
        }

        layout.Pages = cleaned;
        return layout;
    }

    private static LaunchpadEntry ToEntry(LaunchpadAppEntry a) => new()
    {
        Id = a.Id,
        IsFolder = false,
        Name = a.Name,
        Path = a.Path,
        IsStoreApp = a.IsStoreApp,
        LaunchUri = a.LaunchUri,
        Category = a.Category
    };

    public void Save(LaunchpadLayout layout)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_layoutPath)!);
            string tmp = _layoutPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(layout, JsonOpts));
            File.Move(tmp, _layoutPath, overwrite: true);
        }
        catch { }
    }

    public void ResetLayout()
    {
        try { if (File.Exists(_layoutPath)) File.Delete(_layoutPath); } catch { }
    }

    public static List<LaunchpadAppEntry> DiscoverApps(bool includeDesktop, bool includeStore)
    {
        var list = new List<LaunchpadAppEntry>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static bool IsNoise(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length < 2) return true;
            string lower = name.ToLowerInvariant();
            return IgnoredKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal));
        }

        // 1. Real Win32 Start Menu (+ optional Desktop) shortcuts
        void ScanFolder(string? root, string category)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    try
                    {
                        string name = Path.GetFileNameWithoutExtension(lnk).Trim();
                        if (IsNoise(name) || !seenNames.Add(name)) continue;

                        list.Add(new LaunchpadAppEntry
                        {
                            Id = ComputeStableId(lnk),
                            Name = name,
                            Path = lnk,
                            Category = category,
                            IsStoreApp = false
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }

        ScanFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Apps");
        ScanFolder(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Apps");
        if (includeDesktop)
            ScanFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Desktop");

        // 2. Real Microsoft Store / UWP / Packaged apps via shell:AppsFolder COM enumeration
        if (includeStore)
        {
            foreach (var storeApp in DiscoverStoreApps())
            {
                if (IsNoise(storeApp.Name) || !seenNames.Add(storeApp.Name)) continue;
                list.Add(storeApp);
            }
        }

        return list;
    }

    private static List<LaunchpadAppEntry> DiscoverStoreApps()
    {
        var result = new List<LaunchpadAppEntry>();
        IntPtr pidlApps = IntPtr.Zero;
        IntPtr folderPtr = IntPtr.Zero;
        IntPtr enumPtr = IntPtr.Zero;
        try
        {
            // FOLDERID_AppsFolder = {1e87508d-89c2-42f0-8a7e-645a0f50ca58}
            Guid fidApps = new("1e87508d-89c2-42f0-8a7e-645a0f50ca58");
            if (SHGetKnownFolderIDList(ref fidApps, 0, IntPtr.Zero, out pidlApps) != 0 || pidlApps == IntPtr.Zero)
                return result;

            Guid iidItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
            if (SHCreateItemFromIDList(pidlApps, ref iidItem, out folderPtr) != 0 || folderPtr == IntPtr.Zero)
                return result;

            var folderItem = (IShellItem)Marshal.GetObjectForIUnknown(folderPtr);
            try
            {
                // BHID_EnumItems = {94f60519-2850-4924-aa5a-d15e84868039}
                Guid bhidEnum = new("94f60519-2850-4924-aa5a-d15e84868039");
                Guid iidEnum = new("70629033-e363-4a28-a567-0db78006e6d7");
                if (folderItem.BindToHandler(IntPtr.Zero, ref bhidEnum, ref iidEnum, out enumPtr) != 0 || enumPtr == IntPtr.Zero)
                    return result;

                var enumItems = (IEnumShellItems)Marshal.GetObjectForIUnknown(enumPtr);
                try
                {
                    var items = new IShellItem[1];
                    while (enumItems.Next(1, items, out uint fetched) == 0 && fetched == 1)
                    {
                        var it = items[0];
                        try
                        {
                            string? display = GetDisplayName(it, 0 /* SIGDN_NORMALDISPLAY */);
                            string? parsing = GetDisplayName(it, 0x80018001 /* SIGDN_PARENTRELATIVEPARSING */);
                            if (string.IsNullOrWhiteSpace(display) || string.IsNullOrWhiteSpace(parsing)) continue;

                            // Packaged Microsoft Store apps contain "!" (e.g. Microsoft.WindowsCalculator_8wekyb3d8bbwe!App)
                            if (!parsing.Contains('!')) continue;

                            string uri = $"shell:AppsFolder\\{parsing}";
                            result.Add(new LaunchpadAppEntry
                            {
                                Id = ComputeStableId(uri),
                                Name = display.Trim(),
                                Path = uri,
                                LaunchUri = uri,
                                Category = "Store",
                                IsStoreApp = true
                            });
                        }
                        catch { }
                        finally { Marshal.ReleaseComObject(it); }
                    }
                }
                finally { Marshal.ReleaseComObject(enumItems); }
            }
            finally { Marshal.ReleaseComObject(folderItem); }
        }
        catch { }
        finally
        {
            if (enumPtr != IntPtr.Zero) Marshal.Release(enumPtr);
            if (folderPtr != IntPtr.Zero) Marshal.Release(folderPtr);
            if (pidlApps != IntPtr.Zero) CoTaskMemFree(pidlApps);
        }
        return result;
    }

    private static string? GetDisplayName(IShellItem item, uint sigdn)
    {
        if (item.GetDisplayName(sigdn, out IntPtr ptr) != 0 || ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(ptr); }
        finally { CoTaskMemFree(ptr); }
    }

    private static string ComputeStableId(string key)
    {
        uint hash = 2166136261u;
        foreach (char c in key.ToLowerInvariant())
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return hash.ToString("x8");
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IShellItem[] rgelt, out uint pceltFetched);
        [PreserveSig] int Skip(uint celt);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumShellItems ppenum);
    }

    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderIDList(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppidl);
    [DllImport("shell32.dll")] private static extern int SHCreateItemFromIDList(IntPtr pidl, ref Guid riid, out IntPtr ppv);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr pv);
}
