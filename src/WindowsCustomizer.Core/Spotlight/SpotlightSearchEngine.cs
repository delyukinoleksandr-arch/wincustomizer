using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Spotlight;

/// <summary>
/// Fast, low-RAM Spotlight search engine covering:
/// Apps (.lnk Start Menu &amp; Desktop), Files &amp; Folders, Inline Calculator &amp; Unit Conversions,
/// macOS-style Quick Actions, Clipboard History, and Web Search fallback.
/// </summary>
public sealed class SpotlightSearchEngine
{
    private readonly object _cacheLock = new();
    private List<(string Name, string Path, string Source)> _cachedApps = new();
    private DateTime _lastAppScanUtc = DateTime.MinValue;

    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _cachedApps.Clear();
            _lastAppScanUtc = DateTime.MinValue;
        }
    }

    public List<SpotlightResult> Search(
        string query,
        SpotlightCategory filter,
        AppSettings settings,
        IReadOnlyList<ClipboardHistoryItem> clipboardItems,
        int maxResults = 24)
    {
        string q = (query ?? string.Empty).Trim();
        var results = new List<SpotlightResult>();

        // 1. Inline Calculator / Unit Converter (highest priority when valid expression)
        if (settings.SpotlightCalculator && filter is SpotlightCategory.All or SpotlightCategory.Calculator)
        {
            if (SpotlightMathEvaluator.TryEvaluate(q, out string display, out string raw, out string detail))
            {
                results.Add(new SpotlightResult
                {
                    Id = "calc_result",
                    Title = display,
                    Subtitle = Localizer.T("spot_calc_sub"),
                    Category = SpotlightCategory.Calculator,
                    IconGlyph = "\uE8EF",
                    BadgeColorHex = "#FF9F0A",
                    CopyValue = raw,
                    PreviewDetail = detail,
                    MetaLine = Localizer.T("spot_calc_meta"),
                    Score = 1000
                });
            }
        }

        // 2. Quick Actions (macOS Tahoe Spotlight Actions)
        if (settings.SpotlightActions && filter is SpotlightCategory.All or SpotlightCategory.Actions)
        {
            foreach (var action in GetBuiltInActions())
            {
                double score = string.IsNullOrEmpty(q) ? (filter == SpotlightCategory.Actions ? 50 : 18) : ScoreMatch(action.Title, action.Keywords, q);
                if (score <= 0) continue;
                results.Add(new SpotlightResult
                {
                    Id = $"act_{action.ActionId}",
                    Title = action.Title,
                    Subtitle = action.Subtitle,
                    Category = SpotlightCategory.Actions,
                    IconGlyph = action.Glyph,
                    BadgeColorHex = action.Color,
                    ActionId = action.ActionId,
                    PreviewDetail = action.Subtitle,
                    MetaLine = Localizer.T("spot_action_meta"),
                    Score = score + (filter == SpotlightCategory.Actions ? 10 : 0)
                });
            }
        }

        // 3. Clipboard History (Cmd+4 / Ctrl+4)
        if (settings.SpotlightClipboardHistory && filter is SpotlightCategory.All or SpotlightCategory.Clipboard)
        {
            if (filter == SpotlightCategory.Clipboard || !string.IsNullOrEmpty(q))
            {
                int idx = 0;
                foreach (var item in clipboardItems)
                {
                    string oneLine = item.Text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
                    if (oneLine.Length > 90) oneLine = oneLine[..90] + "…";
                    double score = string.IsNullOrEmpty(q) ? 80 - idx * 0.5 : ScoreMatch(item.Text, string.Empty, q);
                    if (score <= 0) continue;
                    results.Add(new SpotlightResult
                    {
                        Id = $"clip_{idx}",
                        Title = oneLine,
                        Subtitle = item.CapturedUtc.ToLocalTime().ToString("HH:mm") + " · " + Localizer.T("spot_clip_sub"),
                        Category = SpotlightCategory.Clipboard,
                        IconGlyph = "\uE77F",
                        BadgeColorHex = "#30D158",
                        CopyValue = item.Text,
                        PreviewDetail = item.Text,
                        MetaLine = $"{item.Text.Length} chars · {item.CapturedUtc.ToLocalTime():g}",
                        Score = score + (filter == SpotlightCategory.Clipboard ? 20 : -5)
                    });
                    idx++;
                    if (idx >= 15) break;
                }
            }
        }

        // 4. Applications (Start Menu + Desktop .lnk)
        if (settings.SpotlightSearchApps && filter is SpotlightCategory.All or SpotlightCategory.Apps)
        {
            var apps = GetAppsCached();
            int addedApps = 0;
            foreach (var app in apps)
            {
                double score = string.IsNullOrEmpty(q) ? (filter == SpotlightCategory.Apps ? 60 : 12) : ScoreMatch(app.Name, string.Empty, q);
                if (score <= 0) continue;
                results.Add(new SpotlightResult
                {
                    Id = $"app_{app.Path}",
                    Title = app.Name,
                    Subtitle = app.Source,
                    Category = SpotlightCategory.Apps,
                    IconGlyph = "\uE7F4",
                    BadgeColorHex = "#0A84FF",
                    Path = app.Path,
                    PreviewDetail = app.Path,
                    MetaLine = app.Source,
                    Score = score + 8
                });
                addedApps++;
                if (string.IsNullOrEmpty(q) && addedApps >= 12) break;
            }
        }

        // 5. Files & Folders (Desktop, Documents, Downloads, Pictures + customized folders)
        if (settings.SpotlightSearchFiles && filter is SpotlightCategory.All or SpotlightCategory.Files)
        {
            if (filter == SpotlightCategory.Files || q.Length >= 2)
            {
                var files = SearchUserFilesAndFolders(q, settings, maxItems: filter == SpotlightCategory.Files ? 20 : 10);
                results.AddRange(files);
            }
        }

        // 6. Web Search fallback
        if (settings.SpotlightWebSearch && filter == SpotlightCategory.All && !string.IsNullOrEmpty(q))
        {
            results.Add(new SpotlightResult
            {
                Id = "web_search",
                Title = Localizer.T("spot_web_title", q),
                Subtitle = "https://www.google.com/search",
                Category = SpotlightCategory.Web,
                IconGlyph = "\uE774",
                BadgeColorHex = "#5E5CE6",
                ActionId = $"WEB:{q}",
                PreviewDetail = q,
                MetaLine = Localizer.T("spot_web_meta"),
                Score = 1
            });
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    private List<(string Name, string Path, string Source)> GetAppsCached()
    {
        lock (_cacheLock)
        {
            if (_cachedApps.Count > 0 && (DateTime.UtcNow - _lastAppScanUtc).TotalMinutes < 5)
                return _cachedApps;

            var list = new List<(string Name, string Path, string Source)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var roots = new (string Dir, string Label)[]
            {
                (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Start Menu"),
                (Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Start Menu"),
                (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Desktop"),
                (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Desktop")
            };

            foreach (var (root, label) in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                try
                {
                    var opts = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        MaxRecursionDepth = 4
                    };
                    foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", opts))
                    {
                        string name = Path.GetFileNameWithoutExtension(lnk);
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                        if (seen.Add(name))
                        {
                            list.Add((name, lnk, label));
                        }
                    }
                }
                catch { }
            }

            _cachedApps = list.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            _lastAppScanUtc = DateTime.UtcNow;
            return _cachedApps;
        }
    }

    private static List<SpotlightResult> SearchUserFilesAndFolders(string q, AppSettings settings, int maxItems)
    {
        var results = new List<SpotlightResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Customized folders first
        foreach (var f in settings.Folders)
        {
            if (!Directory.Exists(f.FolderPath)) continue;
            string name = Path.GetFileName(f.FolderPath.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) name = f.FolderPath;
            double score = string.IsNullOrEmpty(q) ? 26 : ScoreMatch(name, f.FolderPath, q);
            if (score <= 0) continue;
            if (seen.Add(f.FolderPath))
            {
                results.Add(new SpotlightResult
                {
                    Id = $"fld_{f.FolderPath}",
                    Title = name,
                    Subtitle = f.FolderPath,
                    Category = SpotlightCategory.Files,
                    IconGlyph = "\uE8B7",
                    BadgeColorHex = f.ColorHex,
                    Path = f.FolderPath,
                    PreviewDetail = f.FolderPath,
                    MetaLine = "Customized Folder",
                    Score = score + 12
                });
            }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] dirs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(userProfile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        ];

        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 2,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };

        foreach (string dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(dir, "*", enumOpts))
                {
                    if (results.Count >= maxItems) break;
                    if (!seen.Add(entry)) continue;
                    string name = Path.GetFileName(entry);
                    if (string.IsNullOrWhiteSpace(name) || name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;

                    double score = string.IsNullOrEmpty(q) ? 15 : ScoreMatch(name, string.Empty, q);
                    if (score <= 0) continue;

                    bool isDir = Directory.Exists(entry);
                    results.Add(new SpotlightResult
                    {
                        Id = $"fs_{entry}",
                        Title = name,
                        Subtitle = entry,
                        Category = SpotlightCategory.Files,
                        IconGlyph = isDir ? "\uE8B7" : "\uE8A5",
                        BadgeColorHex = isDir ? "#0A84FF" : "#8E8E93",
                        Path = entry,
                        PreviewDetail = entry,
                        MetaLine = isDir ? "Folder" : Path.GetExtension(entry).TrimStart('.').ToUpperInvariant() + " File",
                        Score = score
                    });
                }
            }
            catch { }
            if (results.Count >= maxItems) break;
        }

        return results;
    }

    private static double ScoreMatch(string title, string keywords, string query)
    {
        if (string.Equals(title, query, StringComparison.OrdinalIgnoreCase)) return 200;
        if (title.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 140;
        if (title.Contains($" {query}", StringComparison.OrdinalIgnoreCase)) return 110;
        if (title.Contains(query, StringComparison.OrdinalIgnoreCase)) return 80;
        if (!string.IsNullOrEmpty(keywords) && keywords.Contains(query, StringComparison.OrdinalIgnoreCase)) return 50;
        return 0;
    }

    private static (string ActionId, string Title, string Subtitle, string Keywords, string Glyph, string Color)[] GetBuiltInActions() =>
    [
        ("NAV_FOLDERS", Localizer.T("act_folders"), "Windows Customizer", "folders icons color liquid glass папки іконки", "\uE8B7", "#0A84FF"),
        ("NAV_SYSTEM", Localizer.T("act_system"), "Windows Customizer", "system zip recycle bin word apps система кошик", "\uE7F4", "#6366F1"),
        ("NAV_APPEARANCE", Localizer.T("act_appearance"), "Windows Customizer", "appearance theme dark light accent вигляд тема", "\uE790", "#1E293B"),
        ("NAV_FONTS", Localizer.T("act_fonts"), "Windows Customizer", "fonts label shadow шрифти", "\uE8D2", "#EC4899"),
        ("NAV_UPDATES", Localizer.T("act_updates"), "Windows Customizer", "updates version github оновлення", "\uE895", "#10B981"),
        ("NAV_SETTINGS", Localizer.T("act_settings"), "Windows Customizer", "settings language tray startup налаштування мова", "\uE713", "#64748B"),
        ("REFRESH_EXPLORER", Localizer.T("act_refresh"), "Shell Action", "refresh reload explorer desktop icons оновити", "\uE72C", "#06B6D4"),
        ("OPEN_WIN_SETTINGS", Localizer.T("act_win_settings"), "Windows System", "windows settings ms-settings параметри", "\uE713", "#64748B"),
        ("OPEN_TASK_MANAGER", Localizer.T("act_taskmgr"), "Windows System", "task manager cpu ram диспетчер завдань", "\uE9D9", "#30D158"),
        ("OPEN_TERMINAL", Localizer.T("act_terminal"), "Windows System", "terminal powershell cmd console термінал", "\uE756", "#1E293B"),
        ("EMPTY_RECYCLE_BIN", Localizer.T("act_empty_bin"), "Windows System", "empty recycle bin trash clear очистити кошик", "\uE74D", "#FF453A"),
        ("LOCK_PC", Localizer.T("act_lock"), "Windows System", "lock pc screen заблокувати", "\uE72E", "#FF9F0A")
    ];
}
