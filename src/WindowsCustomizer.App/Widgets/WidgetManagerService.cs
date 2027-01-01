using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Widgets;

namespace WindowsCustomizer.App.Widgets;

/// <summary>
/// Central coordinator managing all active taskbar widget windows:
/// - Reads REAL Shell_TrayWnd, ReBarWindow32, and TrayNotifyWnd rects with Per-Monitor DPI
///   so pills ALWAYS fit cleanly inside empty taskbar space without overlapping icons or tray!
/// - Automatically hides widgets when a fullscreen game/video runs (SHQueryUserNotificationState).
/// - Performs in-place updates instead of destroying/recreating HWNDs on every tweak.
/// - Shares a single 1s telemetry timer and a single event-driven SMTC media service.
/// </summary>
public sealed class WidgetManagerService : IDisposable
{
    private readonly AppServices _services;
    private readonly DispatcherQueue _dispatcher;
    private readonly List<NativeWidgetWindow> _windows = new();
    private DispatcherQueueTimer? _tickTimer;
    private IntPtr _gdipToken;
    private IntPtr _fontFamily;
    private bool _disposed;
    private int _zCheckCounter;
    private TaskbarGeometry _lastGeo;
    private bool _isFullscreenHidden;

    public SystemTelemetryService Telemetry { get; } = new();
    public MediaSessionService Media { get; } = new();
    public bool LockPositions => _services.Settings.WidgetsLockPositions;
    public bool AlwaysOnTop => _services.Settings.WidgetsAlwaysOnTop;

    public event EventHandler? ConfigChanged;

    private readonly struct TaskbarGeometry : IEquatable<TaskbarGeometry>
    {
        public readonly RECT Taskbar;
        public readonly RECT Rebar;
        public readonly RECT Tray;
        public readonly double DpiScale;
        public readonly double HeightDip;
        public bool HasRebar => Rebar.Right > Rebar.Left;
        public bool HasTray => Tray.Right > Tray.Left;

        public TaskbarGeometry(RECT tb, RECT rebar, RECT tray, double dpi)
        {
            Taskbar = tb; Rebar = rebar; Tray = tray; DpiScale = dpi;
            HeightDip = Math.Max(32.0, (tb.Bottom - tb.Top) / Math.Max(0.75, dpi));
        }

        public bool Equals(TaskbarGeometry other) =>
            Taskbar.Left == other.Taskbar.Left && Taskbar.Top == other.Taskbar.Top &&
            Taskbar.Right == other.Taskbar.Right && Taskbar.Bottom == other.Taskbar.Bottom &&
            Rebar.Left == other.Rebar.Left && Rebar.Right == other.Rebar.Right &&
            Tray.Left == other.Tray.Left && Math.Abs(DpiScale - other.DpiScale) < 0.01;
    }

    public WidgetManagerService(AppServices services, DispatcherQueue dispatcher)
    {
        _services = services;
        _dispatcher = dispatcher;
        Media.MediaChanged += (_, _) => Dispatch(() =>
        {
            foreach (var w in _windows) w.OnMediaChanged();
        });
    }

    public void Dispatch(Action action)
    {
        if (_disposed) return;
        try
        {
            _dispatcher.TryEnqueue(() => { if (!_disposed) action(); });
        }
        catch { }
    }

    public void Initialize()
    {
        if (!_services.Settings.EnableTaskbarWidgets) return;
        EnsureGdiPlus();
        SyncWindows();
        StartTimersIfNeeded();
    }

    public void SetEnabled(bool enabled)
    {
        _services.Settings.EnableTaskbarWidgets = enabled;
        _services.SaveSettingsQuiet();
        if (enabled)
        {
            EnsureGdiPlus();
            if (_services.Settings.Widgets.Count == 0)
            {
                _services.Settings.Widgets.Add(TaskbarWidgetConfig.CreateDefault(TaskbarWidgetType.MediaPlayer));
                _services.Settings.Widgets.Add(TaskbarWidgetConfig.CreateDefault(TaskbarWidgetType.SystemMonitor));
                _services.SaveSettingsQuiet();
            }
            SyncWindows();
            StartTimersIfNeeded();
        }
        else
        {
            StopTimers();
            Media.Stop();
            DisposeAllWindows();
        }
        ConfigChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SaveAndRebuild()
    {
        _services.SaveSettingsQuiet();
        if (_services.Settings.EnableTaskbarWidgets)
        {
            EnsureGdiPlus();
            SyncWindows();
            StartTimersIfNeeded();
        }
        else
        {
            StopTimers();
            Media.Stop();
            DisposeAllWindows();
        }
        ConfigChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Updates a single widget in-place with zero flicker and zero teardown.</summary>
    public void UpdateWidgetInPlace(string id)
    {
        _services.SaveSettingsQuiet();
        var w = _windows.FirstOrDefault(x => x.WidgetId == id);
        if (w is null)
        {
            SaveAndRebuild();
            return;
        }

        // Automatically move tall cards above the taskbar so they never clip off the bottom edge!
        if (!w.Config.IsPillSize && w.Config.Anchor is TaskbarWidgetAnchor.TaskbarLeft or TaskbarWidgetAnchor.TaskbarRight)
        {
            w.Config.Anchor = w.Config.Anchor == TaskbarWidgetAnchor.TaskbarLeft
                ? TaskbarWidgetAnchor.AboveLeft
                : TaskbarWidgetAnchor.AboveRight;
            _services.SaveSettingsQuiet();
        }

        var geo = QueryTaskbarGeometry();
        w.ApplyConfigChanges(geo.DpiScale, geo.HeightDip);
        RepositionAll(geo);
    }

    public void RedrawWidget(string id)
    {
        var w = _windows.FirstOrDefault(x => x.WidgetId == id);
        if (w is not null)
        {
            var geo = QueryTaskbarGeometry();
            w.ApplyMetricsAndStyle(geo.DpiScale, geo.HeightDip);
        }
        _services.SaveSettingsQuiet();
    }

    public void SaveQuiet() => _services.SaveSettingsQuiet();

    public void ToggleLockAll()
    {
        _services.Settings.WidgetsLockPositions = !_services.Settings.WidgetsLockPositions;
        _services.SaveSettingsQuiet();
        ConfigChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateAlwaysOnTop(bool topMost)
    {
        _services.Settings.WidgetsAlwaysOnTop = topMost;
        _services.SaveSettingsQuiet();
        foreach (var w in _windows) w.UpdateAlwaysOnTop(topMost);
        ConfigChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Notify(string message) => _services.RaiseStatus(message);

    public uint GetAccentArgb()
    {
        if (ColorMath.TryParseHex(_services.EffectiveGlobalColorHex, out byte r, out byte g, out byte b))
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        return 0xFF0A84FFu;
    }

    public bool IsSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? val = key?.GetValue("SystemUsesLightTheme");
            if (val is int i) return i == 0;
        }
        catch { }
        return true;
    }

    public void RebuildWindows() => SyncWindows();

    private void SyncWindows()
    {
        if (!_services.Settings.EnableTaskbarWidgets)
        {
            DisposeAllWindows();
            return;
        }

        if (_gdipToken == IntPtr.Zero) EnsureGdiPlus();

        var enabledConfigs = _services.Settings.Widgets.Where(c => c.Enabled).ToList();
        var enabledIds = enabledConfigs.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);

        // Remove only disabled/deleted widgets
        for (int i = _windows.Count - 1; i >= 0; i--)
        {
            if (!enabledIds.Contains(_windows[i].WidgetId))
            {
                try { _windows[i].Dispose(); } catch { }
                _windows.RemoveAt(i);
            }
        }

        bool needsMedia = enabledConfigs.Any(c => c.Type == TaskbarWidgetType.MediaPlayer);
        if (needsMedia) _ = Media.StartAsync();
        else Media.Stop();

        if (enabledConfigs.Any(c => c.Type is TaskbarWidgetType.SystemMonitor or TaskbarWidgetType.DiskMonitor or TaskbarWidgetType.NetworkMonitor))
            Telemetry.Sample();

        var geo = QueryTaskbarGeometry();

        // Add new or update existing in-place
        foreach (var cfg in enabledConfigs)
        {
            if (!cfg.IsPillSize && cfg.Anchor is TaskbarWidgetAnchor.TaskbarLeft or TaskbarWidgetAnchor.TaskbarRight)
            {
                cfg.Anchor = cfg.Anchor == TaskbarWidgetAnchor.TaskbarLeft
                    ? TaskbarWidgetAnchor.AboveLeft
                    : TaskbarWidgetAnchor.AboveRight;
            }

            var existing = _windows.FirstOrDefault(w => w.WidgetId == cfg.Id);
            if (existing is not null)
            {
                existing.ApplyConfigChanges(geo.DpiScale, geo.HeightDip);
            }
            else
            {
                try
                {
                    var nw = new NativeWidgetWindow(cfg, this, _fontFamily);
                    nw.ApplyConfigChanges(geo.DpiScale, geo.HeightDip);
                    _windows.Add(nw);
                }
                catch { }
            }
        }

        RepositionAll(geo);
    }

    public void RepositionAll() => RepositionAll(QueryTaskbarGeometry());

    private void RepositionAll(TaskbarGeometry geo)
    {
        _lastGeo = geo;
        var tb = geo.Taskbar;
        double s = geo.DpiScale;
        int tbH = tb.Bottom - tb.Top;
        int gap = (int)Math.Round(6 * s);
        int edgePad = (int)Math.Round(8 * s);
        int aboveGap = (int)Math.Round(8 * s);

        // Compute REAL free zones on Windows 11 taskbar!
        int leftZoneStart = tb.Left + edgePad;
        int leftZoneEnd = geo.HasRebar ? geo.Rebar.Left - edgePad : tb.Left + (tb.Right - tb.Left) / 2;
        int rightZoneStart = geo.HasRebar ? geo.Rebar.Right + edgePad : leftZoneEnd;
        int rightZoneEnd = geo.HasTray ? geo.Tray.Left - edgePad : tb.Right - (int)Math.Round(240 * s);

        int cursorTbLeft = leftZoneStart;
        int cursorTbRight = rightZoneEnd;
        int cursorAboveLeft = tb.Left + edgePad;
        int cursorAboveRight = tb.Right - edgePad;

        foreach (var w in _windows)
        {
            int x, y;
            var anchor = w.Config.Anchor;

            // If taskbar is left-aligned (no room on left), automatically flow TaskbarLeft pills into right free zone!
            if (anchor == TaskbarWidgetAnchor.TaskbarLeft && cursorTbLeft + w.WidthPx > leftZoneEnd && rightZoneEnd - rightZoneStart >= w.WidthPx)
            {
                anchor = TaskbarWidgetAnchor.TaskbarRight;
            }

            switch (anchor)
            {
                case TaskbarWidgetAnchor.TaskbarLeft:
                    x = cursorTbLeft;
                    y = tb.Top + Math.Max(1, (tbH - w.HeightPx) / 2);
                    cursorTbLeft += w.WidthPx + gap;
                    break;

                case TaskbarWidgetAnchor.TaskbarRight:
                    x = Math.Max(rightZoneStart, cursorTbRight - w.WidthPx);
                    y = tb.Top + Math.Max(1, (tbH - w.HeightPx) / 2);
                    cursorTbRight = x - gap;
                    break;

                case TaskbarWidgetAnchor.AboveLeft:
                    x = cursorAboveLeft;
                    y = tb.Top - aboveGap - w.HeightPx;
                    cursorAboveLeft += w.WidthPx + gap;
                    break;

                case TaskbarWidgetAnchor.AboveRight:
                    x = cursorAboveRight - w.WidthPx;
                    y = tb.Top - aboveGap - w.HeightPx;
                    cursorAboveRight -= (w.WidthPx + gap);
                    break;

                default: // Free drag
                    x = w.Config.FreeX;
                    y = w.Config.FreeY;
                    break;
            }

            w.SetPosition(x, y);
        }
    }

    private void StartTimersIfNeeded()
    {
        if (_windows.Count == 0) { StopTimers(); return; }
        if (_tickTimer is not null) return;
        _tickTimer = _dispatcher.CreateTimer();
        _tickTimer.Interval = TimeSpan.FromSeconds(1);
        _tickTimer.Tick += OnGlobalTick;
        _tickTimer.Start();
    }

    private void StopTimers()
    {
        if (_tickTimer is not null)
        {
            _tickTimer.Stop();
            _tickTimer.Tick -= OnGlobalTick;
            _tickTimer = null;
        }
    }

    private void OnGlobalTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _windows.Count == 0) return;

        // Auto-hide gracefully during fullscreen games / fullscreen YouTube videos
        bool fs = IsFullscreenAppActive();
        if (fs != _isFullscreenHidden)
        {
            _isFullscreenHidden = fs;
            foreach (var w in _windows) w.SetFullscreenHidden(fs);
        }
        if (fs) return;

        bool needsTelemetry = _windows.Any(w => w.Config.Type is TaskbarWidgetType.SystemMonitor
            or TaskbarWidgetType.DiskMonitor or TaskbarWidgetType.NetworkMonitor);
        if (needsTelemetry) Telemetry.Sample();

        bool dark = IsSystemDark();
        foreach (var w in _windows)
        {
            w.OnSystemThemeChanged(dark);
            w.OnTelemetryOrClockTick();
        }

        // Gentle taskbar geometry & z-order sync every 2s
        if ((++_zCheckCounter % 2) == 0)
        {
            var geo = QueryTaskbarGeometry();
            if (!geo.Equals(_lastGeo))
            {
                foreach (var w in _windows)
                    w.ApplyMetricsAndStyle(geo.DpiScale, geo.HeightDip);
                RepositionAll(geo);
            }
            else if (AlwaysOnTop)
            {
                foreach (var w in _windows) w.RaiseAboveTaskbarIfNeeded();
            }
        }
    }

    private static bool IsFullscreenAppActive()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0)
            {
                // 2 = QUNS_BUSY (fullscreen), 3 = QUNS_RUNNING_D3D_FULL_SCREEN, 4 = QUNS_PRESENTATION_MODE
                return state is 2 or 3 or 4;
            }
        }
        catch { }
        return false;
    }

    private void DisposeAllWindows()
    {
        foreach (var w in _windows) { try { w.Dispose(); } catch { } }
        _windows.Clear();
    }

    private void EnsureGdiPlus()
    {
        if (_gdipToken != IntPtr.Zero) return;
        var startup = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out _gdipToken, ref startup, IntPtr.Zero);
        if (GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out _fontFamily) != 0)
            GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out _fontFamily);
    }

    private static TaskbarGeometry QueryTaskbarGeometry()
    {
        IntPtr tb = FindWindow("Shell_TrayWnd", null);
        if (tb != IntPtr.Zero && GetWindowRect(tb, out var tbRect) && tbRect.Bottom > tbRect.Top && tbRect.Right > tbRect.Left)
        {
            double dpiScale = 1.0;
            try
            {
                uint dpi = GetDpiForWindow(tb);
                if (dpi >= 72) dpiScale = dpi / 96.0;
            }
            catch { }

            RECT rebar = default, tray = default;
            EnumChildWindows(tb, (child, _) =>
            {
                var sb = new StringBuilder(64);
                GetClassName(child, sb, 64);
                string cls = sb.ToString();
                if (cls == "ReBarWindow32" && GetWindowRect(child, out var rr) && rr.Right > rr.Left)
                    rebar = rr;
                else if (cls == "TrayNotifyWnd" && GetWindowRect(child, out var tr) && tr.Right > tr.Left)
                    tray = tr;
                return true;
            }, IntPtr.Zero);

            return new TaskbarGeometry(tbRect, rebar, tray, dpiScale);
        }

        var wa = new RECT();
        SystemParametersInfo(0x0030, 0, ref wa, 0);
        double scale = 1.0;
        try { scale = GetDpiForSystem() / 96.0; } catch { }
        int h = (int)Math.Round(48 * scale);
        return new TaskbarGeometry(new RECT { Left = wa.Left, Top = wa.Bottom, Right = wa.Right, Bottom = wa.Bottom + h }, default, default, scale);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopTimers();
        DisposeAllWindows();
        Media.Dispose();
        if (_fontFamily != IntPtr.Zero) { GdipDeleteFontFamily(_fontFamily); _fontFamily = IntPtr.Zero; }
        if (_gdipToken != IntPtr.Zero) { GdiplusShutdown(_gdipToken); _gdipToken = IntPtr.Zero; }
    }

    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint GdiplusVersion; public IntPtr DebugEventCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc fn, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint a, uint p, ref RECT r, uint wi);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(IntPtr token);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipCreateFontFamilyFromName(string name, IntPtr fc, out IntPtr ff);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFontFamily(IntPtr ff);
}
