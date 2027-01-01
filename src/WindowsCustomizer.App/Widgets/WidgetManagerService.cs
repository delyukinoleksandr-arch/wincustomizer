using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Widgets;

namespace WindowsCustomizer.App.Widgets;

/// <summary>
/// Central coordinator managing all active taskbar widget windows, sharing a single
/// lightweight telemetry timer (1s) and a single event-driven SMTC media session service.
/// Uses 0% CPU and zero extra RAM when widgets are disabled.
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
    private RECT _lastTaskbarRect;

    public SystemTelemetryService Telemetry { get; } = new();
    public MediaSessionService Media { get; } = new();
    public bool LockPositions => _services.Settings.WidgetsLockPositions;
    public bool AlwaysOnTop => _services.Settings.WidgetsAlwaysOnTop;

    public event EventHandler? ConfigChanged;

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
        _dispatcher.TryEnqueue(() => { if (!_disposed) action(); });
    }

    public void Initialize()
    {
        if (!_services.Settings.EnableTaskbarWidgets) return;

        EnsureGdiPlus();
        RebuildWindows();
        StartTimersIfNeeded();
    }

    public void SetEnabled(bool enabled)
    {
        _services.Settings.EnableTaskbarWidgets = enabled;
        _services.SaveSettingsQuiet();
        if (enabled)
        {
            EnsureGdiPlus();
            // Seed friendly defaults the very first time user enables Widgets
            if (_services.Settings.Widgets.Count == 0)
            {
                _services.Settings.Widgets.Add(TaskbarWidgetConfig.CreateDefault(TaskbarWidgetType.MediaPlayer));
                _services.Settings.Widgets.Add(TaskbarWidgetConfig.CreateDefault(TaskbarWidgetType.SystemMonitor));
                _services.SaveSettingsQuiet();
            }
            RebuildWindows();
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
            RebuildWindows();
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

    public void SaveQuiet() => _services.SaveSettingsQuiet();

    public void RedrawWidget(string id)
    {
        var w = _windows.FirstOrDefault(x => x.WidgetId == id);
        w?.RenderAndCommit();
        _services.SaveSettingsQuiet();
    }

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

    public void RebuildWindows()
    {
        if (_gdipToken == IntPtr.Zero) EnsureGdiPlus();
        DisposeAllWindows();

        if (!_services.Settings.EnableTaskbarWidgets) return;

        var enabledConfigs = _services.Settings.Widgets.Where(c => c.Enabled).ToList();
        bool needsMedia = enabledConfigs.Any(c => c.Type == TaskbarWidgetType.MediaPlayer);
        if (needsMedia) _ = Media.StartAsync();
        else Media.Stop();

        if (enabledConfigs.Any(c => c.Type is TaskbarWidgetType.SystemMonitor or TaskbarWidgetType.DiskMonitor or TaskbarWidgetType.NetworkMonitor))
            Telemetry.Sample();

        foreach (var cfg in enabledConfigs)
        {
            try
            {
                _windows.Add(new NativeWidgetWindow(cfg, this, _gdipToken, _fontFamily));
            }
            catch { }
        }
        RepositionAll();
    }

    public void RepositionAll()
    {
        var tb = GetTaskbarRect();
        _lastTaskbarRect = tb;
        double s = GetSystemDpiScale();
        int gap = (int)Math.Round(8 * s);
        int marginX = (int)Math.Round(10 * s);
        int aboveGap = (int)Math.Round(8 * s);

        int cursorTbLeft = tb.Left + marginX;
        int cursorTbRight = tb.Right - (int)Math.Round(176 * s); // leave room for Windows clock/tray
        int cursorAboveLeft = tb.Left + marginX;
        int cursorAboveRight = tb.Right - marginX;

        foreach (var w in _windows)
        {
            int x, y;
            switch (w.Config.Anchor)
            {
                case TaskbarWidgetAnchor.TaskbarLeft:
                    x = cursorTbLeft;
                    y = tb.Top + Math.Max(2, (tb.Bottom - tb.Top - w.HeightPx) / 2);
                    cursorTbLeft += w.WidthPx + gap;
                    break;

                case TaskbarWidgetAnchor.TaskbarRight:
                    x = cursorTbRight - w.WidthPx;
                    y = tb.Top + Math.Max(2, (tb.Bottom - tb.Top - w.HeightPx) / 2);
                    cursorTbRight -= (w.WidthPx + gap);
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

        bool needsTelemetry = _windows.Any(w => w.Config.Type is TaskbarWidgetType.SystemMonitor
            or TaskbarWidgetType.DiskMonitor or TaskbarWidgetType.NetworkMonitor);
        if (needsTelemetry) Telemetry.Sample();

        bool dark = IsSystemDark();
        foreach (var w in _windows)
        {
            w.OnSystemThemeChanged(dark);
            w.OnTelemetryOrClockTick();
        }

        // Check if taskbar moved/resized or needs gentle z-order refresh every 2s
        if ((++_zCheckCounter % 2) == 0)
        {
            var tb = GetTaskbarRect();
            if (tb.Left != _lastTaskbarRect.Left || tb.Top != _lastTaskbarRect.Top
                || tb.Right != _lastTaskbarRect.Right || tb.Bottom != _lastTaskbarRect.Bottom)
            {
                RepositionAll();
            }
            else if (AlwaysOnTop)
            {
                foreach (var w in _windows) w.RaiseAboveTaskbarIfNeeded();
            }
        }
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

    private static RECT GetTaskbarRect()
    {
        IntPtr tb = FindWindow("Shell_TrayWnd", null);
        if (tb != IntPtr.Zero && GetWindowRect(tb, out var r) && r.Bottom > r.Top && r.Right > r.Left)
            return r;

        var wa = new RECT();
        SystemParametersInfo(0x0030, 0, ref wa, 0);
        int h = (int)Math.Round(48 * GetSystemDpiScale());
        return new RECT { Left = wa.Left, Top = wa.Bottom, Right = wa.Right, Bottom = wa.Bottom + h };
    }

    private static double GetSystemDpiScale()
    {
        try { return GetDpiForSystem() / 96.0; } catch { return 1.0; }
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

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint GdiplusVersion; public IntPtr DebugEventCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint a, uint p, ref RECT r, uint wi);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(IntPtr token);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipCreateFontFamilyFromName(string name, IntPtr fc, out IntPtr ff);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFontFamily(IntPtr ff);
}
