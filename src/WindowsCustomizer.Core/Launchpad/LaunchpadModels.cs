using System.Text.Json;

namespace WindowsCustomizer.Core.Launchpad;

public sealed class LaunchpadAppEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Category { get; set; } = "App";
}

public sealed class LaunchpadEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public bool IsFolder { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public List<LaunchpadAppEntry> Children { get; set; } = new();
}

public sealed class LaunchpadLayout
{
    public List<List<LaunchpadEntry>> Pages { get; set; } = new();
}

/// <summary>
/// Discovers all installed apps (Start Menu + optional Desktop shortcuts) and persists
/// user's custom macOS Launchpad pages, drag-and-drop ordering, and folders to JSON.
/// </summary>
public sealed class LaunchpadLayoutStore
{
    private readonly string _layoutPath;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static readonly string[] IgnoredKeywords =
    [
        "uninstall", "деінсталяц", "видалит", "readme", "help", "manual",
        "documentation", "license", "release notes", "website", "changelog"
    ];

    public LaunchpadLayoutStore(string dataDirectory)
    {
        _layoutPath = Path.Combine(dataDirectory, "launchpad-layout.json");
    }

    public LaunchpadLayout LoadOrBuild(bool includeDesktop, int cols, int rows)
    {
        int perPage = Math.Max(6, cols * rows);
        var discovered = DiscoverApps(includeDesktop);
        var byPath = new Dictionary<string, LaunchpadAppEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in discovered)
        {
            if (!byPath.ContainsKey(app.Path))
                byPath[app.Path] = app;
        }

        LaunchpadLayout? layout = null;
        try
        {
            if (File.Exists(_layoutPath))
            {
                string json = File.ReadAllText(_layoutPath);
                layout = JsonSerializer.Deserialize<LaunchpadLayout>(json);
            }
        }
        catch { layout = null; }

        if (layout is null || layout.Pages.Count == 0)
        {
            layout = new LaunchpadLayout();
            var sorted = discovered.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            for (int i = 0; i < sorted.Count; i += perPage)
            {
                var page = new List<LaunchpadEntry>();
                foreach (var app in sorted.Skip(i).Take(perPage))
                {
                    page.Add(new LaunchpadEntry
                    {
                        Id = app.Id,
                        IsFolder = false,
                        Name = app.Name,
                        Path = app.Path
                    });
                }
                layout.Pages.Add(page);
            }
            if (layout.Pages.Count == 0) layout.Pages.Add(new List<LaunchpadEntry>());
            Save(layout);
            return layout;
        }

        // Reconcile existing layout: drop missing shortcuts, keep user's folders & order, append new apps
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanedPages = new List<List<LaunchpadEntry>>();

        foreach (var page in layout.Pages)
        {
            var cp = new List<LaunchpadEntry>();
            foreach (var entry in page)
            {
                if (entry.IsFolder)
                {
                    var aliveKids = entry.Children.Where(c => !string.IsNullOrWhiteSpace(c.Path) && File.Exists(c.Path)).ToList();
                    foreach (var k in aliveKids) seen.Add(k.Path);
                    if (aliveKids.Count == 1)
                    {
                        var lone = aliveKids[0];
                        cp.Add(new LaunchpadEntry { Id = lone.Id, Name = lone.Name, Path = lone.Path });
                    }
                    else if (aliveKids.Count > 1)
                    {
                        entry.Children = aliveKids;
                        cp.Add(entry);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(entry.Path) && File.Exists(entry.Path))
                {
                    if (seen.Add(entry.Path))
                        cp.Add(entry);
                }
            }
            if (cp.Count > 0) cleanedPages.Add(cp);
        }

        var newlyAdded = discovered
            .Where(a => !seen.Contains(a.Path))
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (cleanedPages.Count == 0) cleanedPages.Add(new List<LaunchpadEntry>());
        foreach (var app in newlyAdded)
        {
            var lastPage = cleanedPages[^1];
            if (lastPage.Count >= perPage)
            {
                lastPage = new List<LaunchpadEntry>();
                cleanedPages.Add(lastPage);
            }
            lastPage.Add(new LaunchpadEntry { Id = app.Id, Name = app.Name, Path = app.Path });
        }

        layout.Pages = cleanedPages;
        return layout;
    }

    public void Save(LaunchpadLayout layout)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_layoutPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string tmp = _layoutPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(layout, JsonOpts));
            File.Move(tmp, _layoutPath, overwrite: true);
        }
        catch { }
    }

    public void ResetLayout()
    {
        try
        {
            if (File.Exists(_layoutPath)) File.Delete(_layoutPath);
        }
        catch { }
    }

    public static List<LaunchpadAppEntry> DiscoverApps(bool includeDesktop)
    {
        var list = new List<LaunchpadAppEntry>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Scan(string? root, string category)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    try
                    {
                        string name = Path.GetFileNameWithoutExtension(lnk).Trim();
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        string lower = name.ToLowerInvariant();
                        if (IgnoredKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal))) continue;
                        if (!seenNames.Add(name)) continue;

                        list.Add(new LaunchpadAppEntry
                        {
                            Id = Math.Abs(lnk.ToLowerInvariant().GetHashCode()).ToString("x8"),
                            Name = name,
                            Path = lnk,
                            Category = category
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }

        Scan(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Start Menu");
        Scan(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Start Menu");
        if (includeDesktop)
        {
            Scan(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Desktop");
        }

        return list;
    }
}
