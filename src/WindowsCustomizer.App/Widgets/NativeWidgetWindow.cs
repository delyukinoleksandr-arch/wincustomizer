using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Widgets;

namespace WindowsCustomizer.App.Widgets;

/// <summary>
/// Rock-solid, crash-proof native Win32 taskbar widget window.
/// KEY FIXES (v1.0.0):
/// 1. Static pinned WndProcDelegate + single registered class + HWND map (permanently fixes
///    CallbackOnCollectedDelegate FailFast crash!).
/// 2. ZERO WDA_EXCLUDEFROMCAPTURE — uses genuine native Windows DWM Acrylic/Blur via
///    SetWindowCompositionAttribute + DwmExtendFrameIntoClientArea so widgets ARE 100% live,
///    blurred, AND visible on Discord / Zoom / OBS screen shares and screenshots!
/// 3. Dynamic Per-Monitor DPI sizing calculated from the real Shell_TrayWnd height so pills
///    ALWAYS sit centered cleanly inside the Windows 11 taskbar.
/// 4. In-place style/size/opacity updates without tearing down or flashing windows.
/// </summary>
public sealed class NativeWidgetWindow : IDisposable
{
    private const int TIMER_ANIM = 2;

    private const uint CMD_OPEN_CFG = 2001;
    private const uint CMD_RESET_POS = 2002;
    private const uint CMD_TOGGLE_LOCK = 2003;
    private const uint CMD_HIDE = 2004;
    private const uint CMD_RESET_TIMER = 2005;
    private const uint CMD_NEXT_DRIVE = 2006;

    // Static pinned delegate & shared class — NEVER garbage collected!
    private static readonly WndProcDelegate StaticWndProc = StaticWindowProc;
    private static readonly ConcurrentDictionary<IntPtr, NativeWidgetWindow> Instances = new();
    private static readonly object ClassLock = new();
    private static string? _registeredClassName;

    private readonly TaskbarWidgetConfig _config;
    private readonly WidgetManagerService _manager;
    private readonly IntPtr _fontFamily;
    private IntPtr _hwnd;
    private bool _disposed;
    private bool _isDark = true;
    private bool _usingDwmGlass;
    private bool _animTimerActive;
    private bool _hiddenForFullscreen;
    private bool _windowVisible;

    private double _dpiScale = 1.0;
    private double _taskbarHeightDip = 48.0;
    private int _winX, _winY, _winW, _winH;
    private bool _dragging;
    private POINT _dragStartCursor;
    private int _dragStartWinX, _dragStartWinY;
    private int _hoveredBtn = -1; // 0=prev, 1=play, 2=next, 3=like

    // Focus Timer state
    private int _focusRemainingSec;
    private bool _focusRunning;
    private long _lastFocusTickMs;

    // Frame cache & GDI handles
    private byte[]? _frameBgra;
    private IntPtr _memDc, _dibBmp, _dibOldBmp, _dibBits;
    private int _dibW, _dibH;

    // Media providers (allocated only when Type == PhotoFrame or VideoWidget)
    private ImageFrameProvider? _imageProvider;
    private VideoFrameProvider? _videoProvider;

    // GDI+ fonts & formats
    private readonly IntPtr _fontTitle, _fontSub, _fontBig, _fontSmall, _fontClockLarge, _fontClockPill;
    private readonly IntPtr _sfLeft, _sfCenter, _sfRight;

    public string WidgetId => _config.Id;
    public TaskbarWidgetConfig Config => _config;
    public IntPtr Hwnd => _hwnd;
    public int WidthPx => _winW;
    public int HeightPx => _winH;

    public NativeWidgetWindow(TaskbarWidgetConfig config, WidgetManagerService manager, IntPtr fontFamily)
    {
        _config = config;
        _manager = manager;
        _fontFamily = fontFamily;
        _focusRemainingSec = Math.Max(1, config.FocusMinutes) * 60;

        GdipCreateFont(_fontFamily, 11.4f, 1, 2, out _fontTitle);
        GdipCreateFont(_fontFamily, 9.6f, 0, 2, out _fontSub);
        GdipCreateFont(_fontFamily, 15.8f, 1, 2, out _fontBig);
        GdipCreateFont(_fontFamily, 9.2f, 1, 2, out _fontSmall);
        GdipCreateFont(_fontFamily, 24f, 1, 2, out _fontClockLarge);
        GdipCreateFont(_fontFamily, 12.6f, 1, 2, out _fontClockPill);

        GdipCreateStringFormat(0, 0, out _sfLeft);
        GdipSetStringFormatLineAlign(_sfLeft, 1);
        GdipSetStringFormatTrimming(_sfLeft, 3);
        GdipSetStringFormatFlags(_sfLeft, 0x00001000 /* NoWrap */);

        GdipCreateStringFormat(0, 0, out _sfCenter);
        GdipSetStringFormatAlign(_sfCenter, 1);
        GdipSetStringFormatLineAlign(_sfCenter, 1);
        GdipSetStringFormatFlags(_sfCenter, 0x00001000);

        GdipCreateStringFormat(0, 0, out _sfRight);
        GdipSetStringFormatAlign(_sfRight, 2);
        GdipSetStringFormatLineAlign(_sfRight, 1);
        GdipSetStringFormatFlags(_sfRight, 0x00001000);

        _isDark = _manager.IsSystemDark();
        _usingDwmGlass = WantsDwmGlass();
        CreateNativeWindow();
        ApplyConfigChanges(taskbarDpiScale: 1.0, taskbarHeightDip: 48.0, forceRecreateSurface: false);
    }

    private bool WantsDwmGlass() =>
        _config.Type is not (TaskbarWidgetType.PhotoFrame or TaskbarWidgetType.VideoWidget)
        && _config.Style is TaskbarWidgetStyle.FrostedBlur or TaskbarWidgetStyle.LiquidGlass;

    private static string EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (_registeredClassName is not null) return _registeredClassName;
            string cls = $"WCWidgetSurfaceV2_{Environment.ProcessId}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
                hInstance = GetModuleHandle(null),
                hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
                lpszClassName = cls
            };
            RegisterClassEx(ref wc);
            _registeredClassName = cls;
            return cls;
        }
    }

    private void CreateNativeWindow()
    {
        DestroyNativeWindow();

        string cls = EnsureWindowClass();
        _usingDwmGlass = WantsDwmGlass();

        // IMPORTANT:
        // - DWM Acrylic/Blur windows MUST NOT have WS_EX_LAYERED (otherwise Windows disables acrylic!)
        // - Non-glass / Photo / Video / Transparent windows use WS_EX_LAYERED + UpdateLayeredWindow
        //   for crisp pixel-perfect SDF alpha rounded corners.
        // - NEITHER mode uses WDA_EXCLUDEFROMCAPTURE, so ALL widgets show cleanly on screen share & screenshots!
        int exStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (!_usingDwmGlass) exStyle |= WS_EX_LAYERED;
        if (_manager.AlwaysOnTop) exStyle |= WS_EX_TOPMOST;

        _hwnd = CreateWindowEx(
            exStyle, cls, $"WCWidget_{_config.Type}", WS_POPUP,
            _winX, _winY, Math.Max(40, _winW), Math.Max(28, _winH),
            IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

        if (_hwnd != IntPtr.Zero)
        {
            Instances[_hwnd] = this;
            if (_usingDwmGlass)
            {
                ApplyDwmAcrylicEffect();
            }
        }
    }

    private void DestroyNativeWindow()
    {
        if (_hwnd == IntPtr.Zero) return;
        IntPtr h = _hwnd;
        _hwnd = IntPtr.Zero;
        _windowVisible = false;
        Instances.TryRemove(h, out _);
        try
        {
            if (_animTimerActive) { KillTimer(h, TIMER_ANIM); _animTimerActive = false; }
            DestroyWindow(h);
        }
        catch { }
    }

    private void ApplyDwmAcrylicEffect()
    {
        if (_hwnd == IntPtr.Zero || !_usingDwmGlass) return;
        try
        {
            // Extend glass frame into entire client area so alpha channel blends straight over desktop/taskbar
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(_hwnd, ref margins);

            // Native Windows 11 rounded corners (smooth GPU AA, zero grey box!)
            int cornerPref = _config.IsPillSize ? 2 /* DWMWCP_ROUND */ : 2 /* DWMWCP_ROUND */;
            DwmSetWindowAttribute(_hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref cornerPref, sizeof(int));

            bool isLiquid = _config.Style == TaskbarWidgetStyle.LiquidGlass;
            // Suppress harsh DWM border on Frosted Blur; keep subtle luminous rim on Liquid Glass
            uint borderCol = isLiquid
                ? (_isDark ? 0x55FFFFFFu : 0x66FFFFFFu)
                : (_isDark ? 0x22FFFFFFu : 0x22000000u);
            DwmSetWindowAttribute(_hwnd, 34 /* DWMWA_BORDER_COLOR */, ref borderCol, sizeof(uint));

            // GradientColor format is AABBGGRR
            byte r = _isDark ? (byte)16 : (byte)245;
            byte g = _isDark ? (byte)18 : (byte)247;
            byte b = _isDark ? (byte)24 : (byte)252;
            if (!string.IsNullOrWhiteSpace(_config.CustomTintHex) && ColorMath.TryParseHex(_config.CustomTintHex, out byte tr, out byte tg, out byte tb))
            {
                r = (byte)(r * 0.55 + tr * 0.45);
                g = (byte)(g * 0.55 + tg * 0.45);
                b = (byte)(b * 0.55 + tb * 0.45);
            }

            double op = Math.Clamp(_config.Opacity, 0.25, 1.0);
            byte a = (byte)Math.Clamp((int)Math.Round((isLiquid ? (_isDark ? 72 : 108) : (_isDark ? 112 : 148)) * op), 16, 230);
            uint abgr = ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;

            var accent = new ACCENT_POLICY
            {
                AccentState = isLiquid ? 4 /* ACRYLIC */ : 3 /* BLURBEHIND */,
                AccentFlags = 2,
                GradientColor = abgr
            };
            // On Windows 11 Build 22621+, ACCENT_ENABLE_ACRYLICBLURBEHIND gives rich creamy blur for both styles!
            accent.AccentState = 4;

            int sz = Marshal.SizeOf<ACCENT_POLICY>();
            IntPtr ptr = Marshal.AllocHGlobal(sz);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WCA_DATA { Attribute = 19 /* WCA_ACCENT_POLICY */, Data = ptr, SizeOfData = sz };
                SetWindowCompositionAttribute(_hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }

    public void UpdateAlwaysOnTop(bool topMost)
    {
        if (_hwnd == IntPtr.Zero || _hiddenForFullscreen) return;
        SetWindowPos(_hwnd, topMost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void SetFullscreenHidden(bool hidden)
    {
        if (_hiddenForFullscreen == hidden || _hwnd == IntPtr.Zero) return;
        _hiddenForFullscreen = hidden;
        if (hidden)
        {
            ShowWindow(_hwnd, SW_HIDE);
            _windowVisible = false;
        }
        else
        {
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _windowVisible = true;
            RaiseAboveTaskbarIfNeeded();
            RenderAndCommit();
        }
    }

    public void RaiseAboveTaskbarIfNeeded()
    {
        if (_hwnd == IntPtr.Zero || !_manager.AlwaysOnTop || _hiddenForFullscreen) return;
        if (!_windowVisible)
        {
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _windowVisible = true;
        }
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void SetPosition(int x, int y)
    {
        _winX = x;
        _winY = y;
        if (_hwnd == IntPtr.Zero) return;
        if (_usingDwmGlass)
        {
            SetWindowPos(_hwnd, _manager.AlwaysOnTop ? HWND_TOPMOST : HWND_NOTOPMOST,
                _winX, _winY, _winW, _winH, SWP_NOACTIVATE);
        }
        RenderAndCommit();
    }

    public void ApplyMetricsAndStyle(double taskbarDpiScale, double taskbarHeightDip)
    {
        ApplyConfigChanges(taskbarDpiScale, taskbarHeightDip, forceRecreateSurface: false);
    }

    public void ApplyConfigChanges(double taskbarDpiScale, double taskbarHeightDip, bool forceRecreateSurface = false)
    {
        if (_disposed) return;

        _dpiScale = Math.Clamp(taskbarDpiScale, 0.75, 4.0);
        _taskbarHeightDip = Math.Clamp(taskbarHeightDip, 32.0, 96.0);

        var (wd, hd) = TaskbarWidgetConfig.GetDimensionsDip(_config.Type, _config.Size, _taskbarHeightDip);
        _winW = Math.Max(32, (int)Math.Round(wd * _dpiScale));
        _winH = Math.Max(26, (int)Math.Round(hd * _dpiScale));

        if (_config.Type == TaskbarWidgetType.FocusTimer && !_focusRunning)
            _focusRemainingSec = Math.Max(1, _config.FocusMinutes) * 60;

        bool needGlass = WantsDwmGlass();
        if (forceRecreateSurface || _hwnd == IntPtr.Zero || needGlass != _usingDwmGlass)
        {
            CreateNativeWindow();
        }
        else if (_usingDwmGlass)
        {
            ApplyDwmAcrylicEffect();
        }

        if (_hwnd == IntPtr.Zero) return;

        SetupMediaProviders();
        UpdateAnimTimer();
        UpdateAlwaysOnTop(_manager.AlwaysOnTop);

        if (_usingDwmGlass)
        {
            SetWindowPos(_hwnd, _manager.AlwaysOnTop ? HWND_TOPMOST : HWND_NOTOPMOST,
                _winX, _winY, _winW, _winH, SWP_NOACTIVATE);
        }

        if (!_hiddenForFullscreen)
        {
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _windowVisible = true;
        }
        RenderAndCommit();
    }

    private void SetupMediaProviders()
    {
        if (_config.Type == TaskbarWidgetType.PhotoFrame)
        {
            _videoProvider?.Dispose();
            _videoProvider = null;
            _imageProvider ??= new ImageFrameProvider();
            string? path = _config.MediaPath;
            int maxSide = Math.Max(_winW, _winH) + 32;
            _ = Task.Run(async () =>
            {
                await _imageProvider.LoadAsync(path, Math.Clamp(maxSide, 128, 360));
                _manager.Dispatch(() =>
                {
                    if (!_disposed)
                    {
                        UpdateAnimTimer();
                        RenderAndCommit();
                    }
                });
            });
        }
        else if (_config.Type == TaskbarWidgetType.VideoWidget)
        {
            _imageProvider?.Dispose();
            _imageProvider = null;
            if (_videoProvider is null)
            {
                _videoProvider = new VideoFrameProvider();
                _videoProvider.FrameReady += (_, _) => _manager.Dispatch(() =>
                {
                    if (!_disposed && !_dragging && !_hiddenForFullscreen) RenderAndCommit();
                });
            }
            _videoProvider.Load(_config.MediaPath, _winW, _winH);
        }
        else
        {
            _imageProvider?.Dispose(); _imageProvider = null;
            _videoProvider?.Dispose(); _videoProvider = null;
        }
    }

    private void UpdateAnimTimer()
    {
        if (_hwnd == IntPtr.Zero) return;
        bool needAnim = _config.Type == TaskbarWidgetType.PhotoFrame && _imageProvider?.IsAnimated == true;
        if (needAnim && !_animTimerActive)
        {
            _animTimerActive = true;
            SetTimer(_hwnd, TIMER_ANIM, 45, IntPtr.Zero);
        }
        else if (!needAnim && _animTimerActive)
        {
            _animTimerActive = false;
            KillTimer(_hwnd, TIMER_ANIM);
        }
    }

    public void OnTelemetryOrClockTick()
    {
        if (_disposed || _hwnd == IntPtr.Zero || _hiddenForFullscreen) return;

        if (_config.Type == TaskbarWidgetType.FocusTimer && _focusRunning)
        {
            long now = Environment.TickCount64;
            if (now - _lastFocusTickMs >= 950)
            {
                _lastFocusTickMs = now;
                _focusRemainingSec = Math.Max(0, _focusRemainingSec - 1);
                if (_focusRemainingSec == 0)
                {
                    _focusRunning = false;
                    MessageBeep(0x40);
                }
                RenderAndCommit();
            }
            return;
        }

        if (_config.Type is TaskbarWidgetType.SystemMonitor or TaskbarWidgetType.DiskMonitor
            or TaskbarWidgetType.NetworkMonitor or TaskbarWidgetType.ClockWidget)
        {
            RenderAndCommit();
        }
    }

    public void OnMediaChanged()
    {
        if (_disposed || _hiddenForFullscreen || _config.Type != TaskbarWidgetType.MediaPlayer) return;
        RenderAndCommit();
    }

    public void OnSystemThemeChanged(bool isDark)
    {
        if (_isDark == isDark) return;
        _isDark = isDark;
        if (_disposed || _hwnd == IntPtr.Zero) return;
        if (_usingDwmGlass) ApplyDwmAcrylicEffect();
        RenderAndCommit();
    }

    public void RenderAndCommit()
    {
        if (_disposed || _hwnd == IntPtr.Zero || _winW <= 0 || _winH <= 0 || _hiddenForFullscreen) return;

        try
        {
            int w = _winW, h = _winH;
            float s = (float)_dpiScale;
            int byteLen = w * h * 4;
            if (_frameBgra is null || _frameBgra.Length != byteLen)
                _frameBgra = new byte[byteLen];
            else
                Array.Clear(_frameBgra, 0, byteLen);

            bool isPill = _config.IsPillSize;
            float radius = isPill ? MathF.Min(9f * s, h * 0.5f) : 12f * s;
            bool isFullBleedMedia = _config.Type is TaskbarWidgetType.PhotoFrame or TaskbarWidgetType.VideoWidget;

            if (isFullBleedMedia)
            {
                RenderMediaFrameBackground(_frameBgra, w, h, radius, s);
            }
            else if (!_usingDwmGlass)
            {
                PaintCardSurface(_frameBgra, w, h, radius, s);
            }
            else if (_config.Style == TaskbarWidgetStyle.LiquidGlass)
            {
                // Paint delicate top Liquid Glass specular sheen on top of native DWM Acrylic!
                PaintLiquidGlassSheen(_frameBgra, w, h);
            }

            GCHandle pin = GCHandle.Alloc(_frameBgra, GCHandleType.Pinned);
            IntPtr bmp = IntPtr.Zero;
            try
            {
                GdipCreateBitmapFromScan0(w, h, w * 4, 0x000E200B /* 32bppPARGB */, pin.AddrOfPinnedObject(), out bmp);
                GdipGetImageGraphicsContext(bmp, out IntPtr g);
                try
                {
                    GdipSetSmoothingMode(g, 4);
                    GdipSetTextRenderingHint(g, 4);
                    GdipSetPixelOffsetMode(g, 4);

                    bool darkText = !_isDark && _config.Style != TaskbarWidgetStyle.Transparent;
                    if (_config.Style == TaskbarWidgetStyle.Transparent)
                        darkText = !_isDark;

                    uint colPrim = darkText ? 0xEC181A1Fu : 0xF5FFFFFFu;
                    uint colSec = darkText ? 0xB84A4E58u : 0xBCD8E0ECu;
                    uint colAccent = _manager.GetAccentArgb();
                    uint colSubtle = darkText ? 0x1A000000u : 0x26FFFFFFu;

                    switch (_config.Type)
                    {
                        case TaskbarWidgetType.MediaPlayer: DrawMediaPlayer(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                        case TaskbarWidgetType.SystemMonitor: DrawSystemMonitor(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                        case TaskbarWidgetType.DiskMonitor: DrawDiskMonitor(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                        case TaskbarWidgetType.NetworkMonitor: DrawNetworkMonitor(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                        case TaskbarWidgetType.ClockWidget: DrawClock(g, w, h, s, isPill, colPrim, colSec); break;
                        case TaskbarWidgetType.FocusTimer: DrawFocusTimer(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                        case TaskbarWidgetType.PhotoFrame:
                            if (_imageProvider?.HasImage != true) DrawMediaPlaceholder(g, w, h, s, Localizer.T("wid_pick_photo"), colSec);
                            break;
                        case TaskbarWidgetType.VideoWidget:
                            if (_videoProvider?.HasVideo != true) DrawMediaPlaceholder(g, w, h, s, Localizer.T("wid_pick_video"), colSec);
                            break;
                    }
                }
                finally { GdipDeleteGraphics(g); }
            }
            finally
            {
                if (bmp != IntPtr.Zero) GdipDisposeImage(bmp);
                pin.Free();
            }

            if (_usingDwmGlass)
            {
                CommitToDwmWindow(w, h, byteLen);
            }
            else
            {
                CommitToLayeredWindow(w, h, byteLen);
            }
        }
        catch { }
    }

    private void CommitToDwmWindow(int w, int h, int byteLen)
    {
        IntPtr hdc = GetDC(_hwnd);
        if (hdc == IntPtr.Zero) return;
        try
        {
            EnsureDib(hdc, w, h);
            if (_dibBmp == IntPtr.Zero || _dibBits == IntPtr.Zero) return;
            Marshal.Copy(_frameBgra!, 0, _dibBits, byteLen);
            BitBlt(hdc, 0, 0, w, h, _memDc, 0, 0, SRCCOPY);
        }
        finally { ReleaseDC(_hwnd, hdc); }
    }

    private void CommitToLayeredWindow(int w, int h, int byteLen)
    {
        byte globalAlpha = (byte)Math.Clamp((int)Math.Round(_config.Opacity * 255.0), 38, 255);
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return;
        try
        {
            EnsureDib(screenDc, w, h);
            if (_dibBmp == IntPtr.Zero || _dibBits == IntPtr.Zero) return;
            Marshal.Copy(_frameBgra!, 0, _dibBits, byteLen);
            var ptDst = new POINT { X = _winX, Y = _winY };
            var size = new SIZE { cx = w, cy = h };
            var ptSrc = new POINT();
            var blend = new BLENDFUNCTION { SourceConstantAlpha = globalAlpha, AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, 2);
        }
        finally { ReleaseDC(IntPtr.Zero, screenDc); }
    }

    private static void PaintLiquidGlassSheen(byte[] dst, int w, int h)
    {
        int topBand = Math.Max(4, h / 2);
        for (int y = 0; y < topBand; y++)
        {
            float t = 1f - (float)y / topBand;
            byte a = (byte)Math.Clamp((int)MathF.Round(t * t * 34f), 0, 48);
            if (a == 0) continue;
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int i = row + x * 4;
                dst[i] = a; dst[i + 1] = a; dst[i + 2] = a; dst[i + 3] = a;
            }
        }
    }

    private void RenderMediaFrameBackground(byte[] dst, int w, int h, float radius, float s)
    {
        byte[]? src = null;
        int sw = 0, sh = 0;

        if (_config.Type == TaskbarWidgetType.PhotoFrame && _imageProvider?.CurrentFrame is { } f)
        {
            src = f.Bgra; sw = f.Width; sh = f.Height;
        }
        else if (_config.Type == TaskbarWidgetType.VideoWidget && _videoProvider is not null)
        {
            var vf = _videoProvider.GetLatestFrame();
            src = vf.Bgra; sw = vf.W; sh = vf.H;
        }

        if (src is null || sw <= 0 || sh <= 0)
        {
            PaintCardSurface(dst, w, h, radius, s);
            return;
        }

        float cx = w * 0.5f, cy = h * 0.5f;
        float hx = w * 0.5f - radius, hy = h * 0.5f - radius;
        float scale = Math.Max((float)w / sw, (float)h / sh);
        float cropW = w / scale, cropH = h / scale;
        float offX = (sw - cropW) * 0.5f, offY = (sh - cropH) * 0.5f;
        bool glassRim = _config.Style is TaskbarWidgetStyle.LiquidGlass or TaskbarWidgetStyle.FrostedBlur;

        for (int y = 0; y < h; y++)
        {
            int sy = Math.Clamp((int)(offY + (y + 0.5f) / h * cropH), 0, sh - 1);
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                float dx = MathF.Abs(x - cx) - hx;
                float dy = MathF.Abs(y - cy) - hy;
                float ox = MathF.Max(dx, 0f), oy = MathF.Max(dy, 0f);
                float sdf = MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(dx, dy), 0f) - radius;
                if (sdf > 0.7f) continue;
                float cov = ColorMath.Clamp01(0.5f - sdf / 1.15f);
                if (cov <= 0.002f) continue;

                int sx = Math.Clamp((int)(offX + (x + 0.5f) / w * cropW), 0, sw - 1);
                int si = (sy * sw + sx) * 4;
                float b = src[si] / 255f, g = src[si + 1] / 255f, r = src[si + 2] / 255f;

                if (glassRim && -sdf < 2.0f * s)
                {
                    float rim = (1f - (-sdf) / (2.0f * s)) * 0.32f;
                    r = ColorMath.Clamp01(r + rim);
                    g = ColorMath.Clamp01(g + rim);
                    b = ColorMath.Clamp01(b + rim);
                }

                int di = (row + x) * 4;
                dst[di] = (byte)Math.Clamp((int)(b * cov * 255f), 0, 255);
                dst[di + 1] = (byte)Math.Clamp((int)(g * cov * 255f), 0, 255);
                dst[di + 2] = (byte)Math.Clamp((int)(r * cov * 255f), 0, 255);
                dst[di + 3] = (byte)Math.Clamp((int)(cov * 255f), 0, 255);
            }
        }
    }

    private void PaintCardSurface(byte[] dst, int w, int h, float radius, float s)
    {
        float cx = w * 0.5f, cy = h * 0.5f;
        float hx = w * 0.5f - radius, hy = h * 0.5f - radius;
        bool dark = _isDark;
        float baseR, baseG, baseB, baseA, rimAlpha;

        switch (_config.Style)
        {
            case TaskbarWidgetStyle.Transparent:
                baseR = dark ? 0.08f : 1f; baseG = dark ? 0.09f : 1f; baseB = dark ? 0.12f : 1f;
                baseA = 0.06f;
                rimAlpha = 0.12f;
                break;
            case TaskbarWidgetStyle.SolidMinimal:
                baseR = dark ? 0.11f : 0.96f; baseG = dark ? 0.12f : 0.965f; baseB = dark ? 0.14f : 0.975f;
                baseA = 0.96f;
                rimAlpha = dark ? 0.16f : 0.12f;
                break;
            default: // VanillaFluent
                baseR = dark ? 0.14f : 0.94f; baseG = dark ? 0.15f : 0.95f; baseB = dark ? 0.17f : 0.97f;
                baseA = dark ? 0.80f : 0.84f;
                rimAlpha = dark ? 0.16f : 0.18f;
                break;
        }

        if (!string.IsNullOrWhiteSpace(_config.CustomTintHex) && ColorMath.TryParseHex(_config.CustomTintHex, out byte tr, out byte tg, out byte tb))
        {
            baseR = baseR * 0.55f + (tr / 255f) * 0.45f;
            baseG = baseG * 0.55f + (tg / 255f) * 0.45f;
            baseB = baseB * 0.55f + (tb / 255f) * 0.45f;
        }

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                float dx = MathF.Abs(x - cx) - hx;
                float dy = MathF.Abs(y - cy) - hy;
                float ox = MathF.Max(dx, 0f), oy = MathF.Max(dy, 0f);
                float sdf = MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(dx, dy), 0f) - radius;
                if (sdf > 0.7f) continue;
                float cov = ColorMath.Clamp01(0.5f - sdf / 1.15f);
                if (cov <= 0.002f) continue;

                float cr = baseR, cg = baseG, cb = baseB;
                float outA = baseA * cov;
                float edgeBand = ColorMath.Clamp01(1f - (-sdf) / (1.15f * s));
                if (edgeBand > 0.01f)
                {
                    float rimBoost = edgeBand * rimAlpha;
                    if (!dark && _config.Style != TaskbarWidgetStyle.Transparent)
                    {
                        cr = Math.Max(0, cr - rimBoost * 0.5f);
                        cg = Math.Max(0, cg - rimBoost * 0.5f);
                        cb = Math.Max(0, cb - rimBoost * 0.5f);
                    }
                    else
                    {
                        cr = ColorMath.Clamp01(cr + rimBoost);
                        cg = ColorMath.Clamp01(cg + rimBoost);
                        cb = ColorMath.Clamp01(cb + rimBoost);
                    }
                    outA = Math.Max(outA, edgeBand * rimAlpha * cov);
                }

                int pi = (row + x) * 4;
                dst[pi] = (byte)Math.Clamp((int)MathF.Round(cb * outA * 255f), 0, 255);
                dst[pi + 1] = (byte)Math.Clamp((int)MathF.Round(cg * outA * 255f), 0, 255);
                dst[pi + 2] = (byte)Math.Clamp((int)MathF.Round(cr * outA * 255f), 0, 255);
                dst[pi + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
            }
        }
    }

    #region Widget Painters

    private void DrawMediaPlayer(IntPtr g, int w, int h, float s, bool isPill, uint colPrim, uint colSec, uint colAccent, uint colSubtle)
    {
        var m = _manager.Media.Current;
        string title = m.HasSession ? m.Title : Localizer.T("wid_no_media");
        string artist = m.HasSession ? (string.IsNullOrWhiteSpace(m.Artist) ? "Playing" : m.Artist) : "Spotify · YouTube";

        if (isPill)
        {
            float pad = 4f * s;
            float artSize = Math.Max(18f, h - pad * 2);
            DrawThumbnailOrMusicGlyph(g, m, pad, pad, artSize, 5f * s, colAccent);

            bool showLike = m.IsSpotify && _config.Size == TaskbarWidgetSize.WidePill;
            int btnCount = showLike ? 4 : 3;
            float btnSz = Math.Min(21f * s, h - 6f * s);
            float rightZoneW = btnCount * btnSz + 4f * s;
            float textX = pad + artSize + 7f * s;
            float textW = Math.Max(18f, w - textX - rightZoneW);

            if (_config.Size == TaskbarWidgetSize.CompactPill || h < 34f * s)
            {
                DrawText(g, title, _fontSub, new RECTF(textX, 0, textW, h), colPrim, _sfLeft);
            }
            else
            {
                DrawText(g, title, _fontTitle, new RECTF(textX, 2f * s, textW, h * 0.50f), colPrim, _sfLeft);
                DrawText(g, artist, _fontSub, new RECTF(textX, h * 0.46f, textW, h * 0.44f), colSec, _sfLeft);
            }

            float bx = w - rightZoneW;
            float by = (h - btnSz) * 0.5f;
            DrawIconBtn(g, bx, by, btnSz, 0, colPrim, colSubtle, s); bx += btnSz;
            DrawPlayPauseBtn(g, bx, by, btnSz, m.IsPlaying, 1, colPrim, colSubtle, s); bx += btnSz;
            DrawIconBtn(g, bx, by, btnSz, 2, colPrim, colSubtle, s); bx += btnSz;
            if (showLike) DrawHeartBtn(g, bx, by, btnSz, 3, colSubtle, s);
            return;
        }

        if (_config.Size == TaskbarWidgetSize.Square)
        {
            float pad = 8f * s;
            float artSz = w - pad * 2;
            DrawThumbnailOrMusicGlyph(g, m, pad, pad, artSz, 10f * s, colAccent);
            FillRoundRect(g, pad, h - 34f * s, artSz, 26f * s, 8f * s, 0xB812141Au);
            DrawText(g, title, _fontSmall, new RECTF(pad + 7f * s, h - 34f * s, artSz - 34f * s, 26f * s), 0xFFFFFFFFu, _sfLeft);
            DrawPlayPauseBtn(g, w - pad - 24f * s, h - 31f * s, 20f * s, m.IsPlaying, 1, 0xFFFFFFFFu, 0x33FFFFFFu, s);
            return;
        }

        float p = 10f * s;
        float artS = h - p * 2;
        DrawThumbnailOrMusicGlyph(g, m, p, p, artS, 10f * s, colAccent);
        float tx = p + artS + 10f * s;
        float tw = w - tx - p;
        DrawText(g, title, _fontTitle, new RECTF(tx, p + 2f * s, tw, 20f * s), colPrim, _sfLeft);
        DrawText(g, artist, _fontSub, new RECTF(tx, p + 21f * s, tw, 17f * s), colSec, _sfLeft);

        float ctrlY = h - p - 26f * s;
        float cSz = 24f * s;
        DrawIconBtn(g, tx, ctrlY, cSz, 0, colPrim, colSubtle, s);
        DrawPlayPauseBtn(g, tx + 30f * s, ctrlY, cSz, m.IsPlaying, 1, colPrim, colSubtle, s);
        DrawIconBtn(g, tx + 60f * s, ctrlY, cSz, 2, colPrim, colSubtle, s);
        if (m.IsSpotify) DrawHeartBtn(g, tx + 90f * s, ctrlY, cSz, 3, colSubtle, s);
    }

    private void DrawSystemMonitor(IntPtr g, int w, int h, float s, bool isPill, uint colPrim, uint colSec, uint colAccent, uint colSubtle)
    {
        var t = _manager.Telemetry.Latest;
        if (isPill)
        {
            if (_config.Size == TaskbarWidgetSize.CompactPill)
            {
                DrawText(g, $"CPU {t.CpuPercent:0}% · {t.RamPercent:0}%", _fontSmall, new RECTF(8f * s, 0, w - 16f * s, h), colPrim, _sfCenter);
            }
            else
            {
                float barY = h * 0.62f;
                DrawText(g, $"CPU {t.CpuPercent:0}%", _fontSmall, new RECTF(9f * s, h * 0.12f, w * 0.44f, h * 0.42f), colPrim, _sfLeft);
                DrawBar(g, 9f * s, barY, w * 0.39f, 4.5f * s, t.CpuPercent / 100f, colAccent, colSubtle);
                DrawText(g, $"RAM {t.RamPercent:0}%", _fontSmall, new RECTF(w * 0.52f, h * 0.12f, w * 0.44f, h * 0.42f), colPrim, _sfLeft);
                DrawBar(g, w * 0.52f, barY, w * 0.39f, 4.5f * s, t.RamPercent / 100f, 0xFF34C759u, colSubtle);
            }
            return;
        }

        float p = 10f * s;
        DrawText(g, "SYSTEM", _fontSmall, new RECTF(p, p - 2f * s, w - p * 2, 14f * s), colSec, _sfLeft);
        DrawText(g, $"{t.CpuPercent:0}%", _fontBig, new RECTF(p, p + 12f * s, w * 0.5f, 24f * s), colPrim, _sfLeft);
        DrawText(g, "CPU", _fontSmall, new RECTF(p + 48f * s, p + 18f * s, 36f * s, 16f * s), colSec, _sfLeft);

        if (_config.Size != TaskbarWidgetSize.Square)
        {
            DrawSparkline(g, p, p + 38f * s, w - p * 2, 20f * s, t.CpuHistory, colAccent);
            DrawText(g, $"RAM {t.RamUsedGb:0.0}/{t.RamTotalGb:0.0} GB ({t.RamPercent:0}%)", _fontSmall, new RECTF(p, h - p - 20f * s, w - p * 2, 14f * s), colSec, _sfLeft);
            DrawBar(g, p, h - p - 5f * s, w - p * 2, 5f * s, t.RamPercent / 100f, 0xFF34C759u, colSubtle);
        }
        else
        {
            DrawText(g, $"RAM {t.RamPercent:0}%", _fontSmall, new RECTF(p, h - p - 20f * s, w - p * 2, 14f * s), colSec, _sfLeft);
            DrawBar(g, p, h - p - 5f * s, w - p * 2, 5.5f * s, t.RamPercent / 100f, 0xFF34C759u, colSubtle);
        }
    }

    private void DrawDiskMonitor(IntPtr g, int w, int h, float s, bool isPill, uint colPrim, uint colSec, uint colAccent, uint colSubtle)
    {
        var disks = _manager.Telemetry.Latest.Disks;
        var d = disks.FirstOrDefault(x => string.Equals(x.Name, _config.DriveLetter, StringComparison.OrdinalIgnoreCase))
            ?? disks.FirstOrDefault()
            ?? new DiskEntry(_config.DriveLetter, 0, 100, 100, 0);

        string driveLbl = d.Name.TrimEnd('\\');
        if (isPill)
        {
            float barY = h * 0.62f;
            string lbl = _config.Size == TaskbarWidgetSize.CompactPill
                ? $"{driveLbl} {d.FreeGb:0} GB free"
                : $"{driveLbl} {d.UsedGb:0}/{d.TotalGb:0} GB ({d.FreeGb:0} free)";
            DrawText(g, lbl, _fontSmall, new RECTF(9f * s, h * 0.12f, w - 18f * s, h * 0.42f), colPrim, _sfLeft);
            DrawBar(g, 9f * s, barY, w - 18f * s, 4.5f * s, d.UsedRatio, d.UsedRatio > 0.88f ? 0xFFFF453Au : colAccent, colSubtle);
            return;
        }

        float p = 10f * s;
        DrawText(g, "STORAGE", _fontSmall, new RECTF(p, p - 2f * s, w - p * 2, 14f * s), colSec, _sfLeft);
        if (_config.Size == TaskbarWidgetSize.Square)
        {
            DrawText(g, driveLbl, _fontBig, new RECTF(p, p + 15f * s, w - p * 2, 24f * s), colPrim, _sfLeft);
            DrawText(g, $"{d.FreeGb:0} GB free", _fontSub, new RECTF(p, p + 42f * s, w - p * 2, 16f * s), colSec, _sfLeft);
            DrawBar(g, p, h - p - 7f * s, w - p * 2, 6f * s, d.UsedRatio, d.UsedRatio > 0.88f ? 0xFFFF453Au : colAccent, colSubtle);
            return;
        }

        int showCount = Math.Min(disks.Count, _config.Size == TaskbarWidgetSize.Large ? 3 : 2);
        if (showCount == 0) return;
        float rowY = p + 16f * s;
        float rowH = (h - p * 2 - 16f * s) / showCount;
        for (int i = 0; i < showCount; i++)
        {
            var di = disks[i];
            DrawText(g, $"{di.Name.TrimEnd('\\')} — {di.FreeGb:0} GB free / {di.TotalGb:0} GB", _fontSmall, new RECTF(p, rowY, w - p * 2, 15f * s), colPrim, _sfLeft);
            DrawBar(g, p, rowY + 17f * s, w - p * 2, 5.5f * s, di.UsedRatio, di.UsedRatio > 0.88f ? 0xFFFF453Au : colAccent, colSubtle);
            rowY += rowH;
        }
    }

    private void DrawNetworkMonitor(IntPtr g, int w, int h, float s, bool isPill, uint colPrim, uint colSec, uint colAccent, uint colSubtle)
    {
        var t = _manager.Telemetry.Latest;
        string down = $"↓ {SystemTelemetryService.FormatSpeed(t.NetDownBps)}";
        string up = $"↑ {SystemTelemetryService.FormatSpeed(t.NetUpBps)}";

        if (isPill)
        {
            string line = _config.Size == TaskbarWidgetSize.CompactPill
                ? (t.HasBattery ? $"↓{SystemTelemetryService.FormatSpeed(t.NetDownBps).Replace(" ", "")} · {t.BatteryPercent}%" : down)
                : $"{down} {up}" + (t.HasBattery ? $" · {t.BatteryPercent}%" : "");
            DrawText(g, line, _fontSmall, new RECTF(8f * s, 0, w - 16f * s, h), colPrim, _sfCenter);
            return;
        }

        float p = 10f * s;
        DrawText(g, "NETWORK", _fontSmall, new RECTF(p, p - 2f * s, w - p * 2, 14f * s), colSec, _sfLeft);
        DrawText(g, down, _fontBig, new RECTF(p, p + 15f * s, w - p * 2, 22f * s), colAccent, _sfLeft);
        DrawText(g, up, _fontTitle, new RECTF(p, p + 38f * s, w - p * 2, 18f * s), colPrim, _sfLeft);
        if (t.HasBattery)
        {
            string bat = $"Battery {t.BatteryPercent}%" + (t.IsCharging ? " ⚡" : "");
            DrawText(g, bat, _fontSmall, new RECTF(p, h - p - 20f * s, w - p * 2, 14f * s), colSec, _sfLeft);
            DrawBar(g, p, h - p - 5f * s, w - p * 2, 5f * s, t.BatteryPercent / 100f, t.BatteryPercent < 20 ? 0xFFFF453Au : 0xFF34C759u, colSubtle);
        }
    }

    private void DrawClock(IntPtr g, int w, int h, float s, bool isPill, uint colPrim, uint colSec)
    {
        var now = DateTime.Now;
        string time = now.ToString(_config.ShowSeconds ? "HH:mm:ss" : "HH:mm");
        string date = now.ToString("ddd, dd MMM");

        if (isPill)
        {
            if (_config.Size == TaskbarWidgetSize.CompactPill)
                DrawText(g, time, _fontClockPill, new RECTF(6f * s, 0, w - 12f * s, h), colPrim, _sfCenter);
            else
                DrawText(g, $"{time} · {date}", _fontTitle, new RECTF(8f * s, 0, w - 16f * s, h), colPrim, _sfCenter);
            return;
        }

        DrawText(g, time, _fontClockLarge, new RECTF(8f * s, h * 0.22f, w - 16f * s, 34f * s), colPrim, _sfCenter);
        DrawText(g, date, _fontSub, new RECTF(8f * s, h * 0.62f, w - 16f * s, 18f * s), colSec, _sfCenter);
    }

    private void DrawFocusTimer(IntPtr g, int w, int h, float s, bool isPill, uint colPrim, uint colSec, uint colAccent, uint colSubtle)
    {
        int mins = _focusRemainingSec / 60;
        int secs = _focusRemainingSec % 60;
        string txt = $"{mins:00}:{secs:00}";
        string state = _focusRunning ? "FOCUS" : "PAUSED";
        uint dotCol = _focusRunning ? 0xFF34C759u : colAccent;

        if (isPill)
        {
            FillRoundRect(g, 10f * s, (h - 6.5f * s) * 0.5f, 6.5f * s, 6.5f * s, 3.25f * s, dotCol);
            string display = _config.Size == TaskbarWidgetSize.CompactPill ? txt : $"{txt} · {state}";
            DrawText(g, display, _fontTitle, new RECTF(21f * s, 0, w - 28f * s, h), colPrim, _sfLeft);
            return;
        }

        float p = 10f * s;
        DrawText(g, state, _fontSmall, new RECTF(p, p, w - p * 2, 15f * s), dotCol, _sfCenter);
        DrawText(g, txt, _fontClockLarge, new RECTF(p, h * 0.30f, w - p * 2, 34f * s), colPrim, _sfCenter);
        float progress = 1f - (_focusRemainingSec / MathF.Max(1f, _config.FocusMinutes * 60f));
        DrawBar(g, p + 6f * s, h - p - 7f * s, w - p * 2 - 12f * s, 5f * s, progress, dotCol, colSubtle);
    }

    private void DrawMediaPlaceholder(IntPtr g, int w, int h, float s, string label, uint colSec) =>
        DrawText(g, label, _fontSmall, new RECTF(6f * s, 0, w - 12f * s, h), colSec, _sfCenter);

    #endregion

    #region Drawing Primitives

    private void DrawThumbnailOrMusicGlyph(IntPtr g, MediaSnapshot m, float x, float y, float size, float radius, uint colAccent)
    {
        if (m.ThumbnailBgra is not null && m.ThumbnailWidth > 0 && m.ThumbnailHeight > 0)
        {
            GCHandle pin = GCHandle.Alloc(m.ThumbnailBgra, GCHandleType.Pinned);
            try
            {
                GdipCreateBitmapFromScan0(m.ThumbnailWidth, m.ThumbnailHeight, m.ThumbnailWidth * 4, 0x000E200B, pin.AddrOfPinnedObject(), out IntPtr bmp);
                if (bmp != IntPtr.Zero)
                {
                    IntPtr clip = CreateRoundPath(x, y, size, size, radius);
                    GdipSetClipPath(g, clip, 0);
                    GdipDrawImageRect(g, bmp, x, y, size, size);
                    GdipResetClip(g);
                    GdipDeletePath(clip);
                    GdipDisposeImage(bmp);
                    return;
                }
            }
            finally { pin.Free(); }
        }
        FillRoundRect(g, x, y, size, size, radius, colAccent);
        DrawText(g, "♪", size >= 44 ? _fontBig : _fontTitle, new RECTF(x, y, size, size), 0xFFFFFFFFu, _sfCenter);
    }

    private static void DrawBar(IntPtr g, float x, float y, float w, float h, float ratio, uint fillCol, uint trackCol)
    {
        float r = h * 0.5f;
        FillRoundRect(g, x, y, w, h, r, trackCol);
        float fw = Math.Max(h, w * ColorMath.Clamp01(ratio));
        if (ratio > 0.01f) FillRoundRect(g, x, y, Math.Min(w, fw), h, r, fillCol);
    }

    private static void DrawSparkline(IntPtr g, float x, float y, float w, float h, float[] values, uint col)
    {
        if (values is null || values.Length < 2) return;
        GdipCreatePath(0, out IntPtr path);
        float step = w / (values.Length - 1);
        for (int i = 0; i < values.Length - 1; i++)
        {
            float x1 = x + i * step, y1 = y + h - ColorMath.Clamp01(values[i] / 100f) * h;
            float x2 = x + (i + 1) * step, y2 = y + h - ColorMath.Clamp01(values[i + 1] / 100f) * h;
            GdipAddPathLine(path, x1, y1, x2, y2);
        }
        GdipCreatePen1(col, 1.7f, 2, out IntPtr pen);
        GdipSetPenLineJoin(pen, 2);
        GdipDrawPath(g, pen, path);
        GdipDeletePen(pen);
        GdipDeletePath(path);
    }

    private void DrawIconBtn(IntPtr g, float x, float y, float sz, int id, uint col, uint hoverBg, float s)
    {
        if (_hoveredBtn == id) FillRoundRect(g, x, y, sz, sz, sz * 0.5f, hoverBg);
        float cx = x + sz * 0.5f, cy = y + sz * 0.5f, d = 3.6f * s;
        GdipCreateSolidFill(col, out IntPtr br);
        if (id == 0)
        {
            var pts = new[] { new POINTF(cx + d, cy - d), new POINTF(cx - d * 0.5f, cy), new POINTF(cx + d, cy + d) };
            GdipFillPolygon2(g, br, pts, 3);
            FillRoundRect(g, cx - d * 1.15f, cy - d, 1.5f * s, d * 2, 0.75f * s, col);
        }
        else
        {
            var pts = new[] { new POINTF(cx - d, cy - d), new POINTF(cx + d * 0.5f, cy), new POINTF(cx - d, cy + d) };
            GdipFillPolygon2(g, br, pts, 3);
            FillRoundRect(g, cx + d * 0.55f, cy - d, 1.5f * s, d * 2, 0.75f * s, col);
        }
        GdipDeleteBrush(br);
    }

    private void DrawPlayPauseBtn(IntPtr g, float x, float y, float sz, bool playing, int id, uint col, uint hoverBg, float s)
    {
        if (_hoveredBtn == id) FillRoundRect(g, x, y, sz, sz, sz * 0.5f, hoverBg);
        float cx = x + sz * 0.5f, cy = y + sz * 0.5f, d = 4.1f * s;
        if (playing)
        {
            FillRoundRect(g, cx - d * 0.72f, cy - d, 2.1f * s, d * 2, 1f * s, col);
            FillRoundRect(g, cx + d * 0.24f, cy - d, 2.1f * s, d * 2, 1f * s, col);
        }
        else
        {
            GdipCreateSolidFill(col, out IntPtr br);
            var pts = new[] { new POINTF(cx - d * 0.6f, cy - d), new POINTF(cx + d * 0.95f, cy), new POINTF(cx - d * 0.6f, cy + d) };
            GdipFillPolygon2(g, br, pts, 3);
            GdipDeleteBrush(br);
        }
    }

    private void DrawHeartBtn(IntPtr g, float x, float y, float sz, int id, uint hoverBg, float s)
    {
        if (_hoveredBtn == id) FillRoundRect(g, x, y, sz, sz, sz * 0.5f, hoverBg);
        float cx = x + sz * 0.5f, cy = y + sz * 0.5f;
        GdipCreatePen1(0xFFE94B6Au, 1.5f * s, 2, out IntPtr pen);
        GdipDrawEllipse(g, pen, cx - 4.0f * s, cy - 3.4f * s, 4.2f * s, 4.0f * s);
        GdipDrawEllipse(g, pen, cx - 0.2f * s, cy - 3.4f * s, 4.2f * s, 4.0f * s);
        GdipDrawLine(g, pen, cx - 3.4f * s, cy + 0.4f * s, cx, cy + 4.1f * s);
        GdipDrawLine(g, pen, cx + 3.4f * s, cy + 0.4f * s, cx, cy + 4.1f * s);
        GdipDeletePen(pen);
    }

    private static IntPtr CreateRoundPath(float x, float y, float w, float h, float r)
    {
        r = Math.Min(r, Math.Min(w, h) * 0.5f);
        float d = r * 2f;
        GdipCreatePath(0, out IntPtr path);
        GdipAddPathArc(path, x, y, d, d, 180f, 90f);
        GdipAddPathArc(path, x + w - d, y, d, d, 270f, 90f);
        GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0f, 90f);
        GdipAddPathArc(path, x, y + h - d, d, d, 90f, 90f);
        GdipClosePathFigure(path);
        return path;
    }

    private static void FillRoundRect(IntPtr g, float x, float y, float w, float h, float r, uint argb)
    {
        if (w <= 0 || h <= 0) return;
        IntPtr path = CreateRoundPath(x, y, w, h, r);
        GdipCreateSolidFill(argb, out IntPtr brush);
        GdipFillPath(g, brush, path);
        GdipDeleteBrush(brush);
        GdipDeletePath(path);
    }

    private static void DrawText(IntPtr g, string text, IntPtr font, RECTF rect, uint argb, IntPtr format)
    {
        if (string.IsNullOrEmpty(text) || font == IntPtr.Zero) return;
        GdipCreateSolidFill(argb, out IntPtr brush);
        GdipDrawString(g, text, text.Length, font, ref rect, format, brush);
        GdipDeleteBrush(brush);
    }

    #endregion

    #region Input, Static WndProc & Context Menu

    private int HitTestMediaButton(int mx, int my)
    {
        if (_config.Type != TaskbarWidgetType.MediaPlayer) return -1;
        float s = (float)_dpiScale;
        var m = _manager.Media.Current;
        if (_config.IsPillSize)
        {
            bool showLike = m.IsSpotify && _config.Size == TaskbarWidgetSize.WidePill;
            int cnt = showLike ? 4 : 3;
            float btnSz = Math.Min(21f * s, _winH - 6f * s);
            float startX = _winW - (cnt * btnSz + 4f * s);
            float by = (_winH - btnSz) * 0.5f;
            if (my < by - 4 || my > by + btnSz + 4 || mx < startX) return -1;
            int idx = (int)((mx - startX) / btnSz);
            return idx >= 0 && idx < cnt ? idx : -1;
        }
        if (_config.Size == TaskbarWidgetSize.Square)
        {
            float pad = 8f * s;
            if (mx >= _winW - pad - 28f * s && my >= _winH - 36f * s) return 1;
            return -1;
        }
        float p = 10f * s, artS = _winH - p * 2, tx = p + artS + 10f * s, ctrlY = _winH - p - 26f * s, cSz = 24f * s;
        if (my < ctrlY - 2 || my > ctrlY + cSz + 2) return -1;
        if (mx >= tx && mx < tx + cSz) return 0;
        if (mx >= tx + 30f * s && mx < tx + 30f * s + cSz) return 1;
        if (mx >= tx + 60f * s && mx < tx + 60f * s + cSz) return 2;
        if (m.IsSpotify && mx >= tx + 90f * s && mx < tx + 90f * s + cSz) return 3;
        return -1;
    }

    private static IntPtr StaticWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (Instances.TryGetValue(hWnd, out var win) && !win._disposed)
            {
                return win.InstanceWindowProc(hWnd, msg, wParam, lParam);
            }
        }
        catch { }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private IntPtr InstanceWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_PAINT:
                if (_usingDwmGlass)
                {
                    BeginPaint(hWnd, out var ps);
                    if (_frameBgra is not null && _dibBmp != IntPtr.Zero && _memDc != IntPtr.Zero)
                    {
                        IntPtr hdc = ps.hdc;
                        if (hdc != IntPtr.Zero) BitBlt(hdc, 0, 0, _winW, _winH, _memDc, 0, 0, SRCCOPY);
                    }
                    EndPaint(hWnd, ref ps);
                    return IntPtr.Zero;
                }
                break;

            case WM_ERASEBKGND:
                return (IntPtr)1;

            case WM_TIMER:
                if (wParam.ToInt32() == TIMER_ANIM && _imageProvider?.AdvanceIfNeeded() == true)
                    RenderAndCommit();
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                if (_dragging)
                {
                    GetCursorPos(out var cur);
                    _winX = _dragStartWinX + (cur.X - _dragStartCursor.X);
                    _winY = _dragStartWinY + (cur.Y - _dragStartCursor.Y);
                    if (_usingDwmGlass)
                        SetWindowPos(_hwnd, _manager.AlwaysOnTop ? HWND_TOPMOST : HWND_NOTOPMOST, _winX, _winY, _winW, _winH, SWP_NOACTIVATE);
                    else
                        CommitToLayeredWindow(_winW, _winH, _winW * _winH * 4);
                }
                else
                {
                    int mx = (short)(lParam.ToInt64() & 0xFFFF);
                    int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    int b = HitTestMediaButton(mx, my);
                    if (b != _hoveredBtn) { _hoveredBtn = b; RenderAndCommit(); }
                }
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                int lx = (short)(lParam.ToInt64() & 0xFFFF);
                int ly = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                int btn = HitTestMediaButton(lx, ly);
                if (btn >= 0)
                {
                    HandleMediaButtonClick(btn);
                    return IntPtr.Zero;
                }
                if (_config.Type == TaskbarWidgetType.FocusTimer)
                {
                    _focusRunning = !_focusRunning;
                    _lastFocusTickMs = Environment.TickCount64;
                    RenderAndCommit();
                    return IntPtr.Zero;
                }
                if (!_manager.LockPositions)
                {
                    _dragging = true;
                    GetCursorPos(out _dragStartCursor);
                    _dragStartWinX = _winX;
                    _dragStartWinY = _winY;
                    SetCapture(hWnd);
                }
                return IntPtr.Zero;

            case WM_LBUTTONUP:
                if (_dragging)
                {
                    _dragging = false;
                    ReleaseCapture();
                    _config.Anchor = TaskbarWidgetAnchor.Free;
                    _config.FreeX = _winX;
                    _config.FreeY = _winY;
                    _manager.SaveQuiet();
                }
                return IntPtr.Zero;

            case WM_RBUTTONUP:
                ShowContextMenu();
                return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleMediaButtonClick(int btn)
    {
        switch (btn)
        {
            case 0: _ = _manager.Media.PreviousAsync(); break;
            case 1: _ = _manager.Media.TogglePlayPauseAsync(); break;
            case 2: _ = _manager.Media.NextAsync(); break;
            case 3:
                bool ok = _manager.Media.TryToggleSpotifyLike();
                _manager.Notify(ok ? "Spotify: Liked / toggled track!" : "Spotify window not found.");
                break;
        }
    }

    private void ShowContextMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, 0, CMD_OPEN_CFG, Localizer.T("wid_ctx_configure"));
            if (_config.Type == TaskbarWidgetType.FocusTimer)
                AppendMenu(menu, 0, CMD_RESET_TIMER, Localizer.T("wid_ctx_reset_timer"));
            if (_config.Type == TaskbarWidgetType.DiskMonitor)
                AppendMenu(menu, 0, CMD_NEXT_DRIVE, Localizer.T("wid_ctx_next_drive"));
            AppendMenu(menu, 0, CMD_RESET_POS, Localizer.T("wid_ctx_reset_pos"));
            AppendMenu(menu, _manager.LockPositions ? 8u : 0u, CMD_TOGGLE_LOCK, Localizer.T("wid_lock_positions"));
            AppendMenu(menu, 0x0800, 0, null);
            AppendMenu(menu, 0, CMD_HIDE, Localizer.T("wid_ctx_hide"));

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenu(menu, 0x0002 | 0x0080 | 0x0100, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CMD_OPEN_CFG: App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("widgets"); break;
                case CMD_RESET_TIMER: _focusRunning = false; _focusRemainingSec = Math.Max(1, _config.FocusMinutes) * 60; RenderAndCommit(); break;
                case CMD_NEXT_DRIVE:
                    var drives = SystemTelemetryService.GetAvailableDrives();
                    int idx = drives.FindIndex(d => string.Equals(d, _config.DriveLetter, StringComparison.OrdinalIgnoreCase));
                    _config.DriveLetter = drives[(idx + 1) % drives.Count];
                    _manager.SaveQuiet();
                    RenderAndCommit();
                    break;
                case CMD_RESET_POS:
                    _config.Anchor = _config.IsPillSize ? TaskbarWidgetAnchor.TaskbarLeft : TaskbarWidgetAnchor.AboveRight;
                    _manager.SaveQuiet();
                    _manager.RepositionAll();
                    break;
                case CMD_TOGGLE_LOCK: _manager.ToggleLockAll(); break;
                case CMD_HIDE:
                    _config.Enabled = false;
                    _manager.SaveAndRebuild();
                    break;
            }
        }
        finally { DestroyMenu(menu); }
    }

    #endregion

    #region GDI & Dispose

    private void EnsureDib(IntPtr hdc, int w, int h)
    {
        if (_memDc == IntPtr.Zero) _memDc = CreateCompatibleDC(hdc);
        if (_dibBmp != IntPtr.Zero && _dibW == w && _dibH == h) return;
        ReleaseDibBitmapOnly();
        var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        _dibBmp = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
        if (_dibBmp != IntPtr.Zero) { _dibOldBmp = SelectObject(_memDc, _dibBmp); _dibW = w; _dibH = h; }
    }

    private void ReleaseDibBitmapOnly()
    {
        if (_dibOldBmp != IntPtr.Zero && _memDc != IntPtr.Zero) SelectObject(_memDc, _dibOldBmp);
        if (_dibBmp != IntPtr.Zero) DeleteObject(_dibBmp);
        _dibOldBmp = _dibBmp = _dibBits = IntPtr.Zero; _dibW = _dibH = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _imageProvider?.Dispose();
        _videoProvider?.Dispose();
        DestroyNativeWindow();
        ReleaseDibBitmapOnly();
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
        foreach (var f in new[] { _fontTitle, _fontSub, _fontBig, _fontSmall, _fontClockLarge, _fontClockPill })
            if (f != IntPtr.Zero) GdipDeleteFont(f);
        foreach (var sf in new[] { _sfLeft, _sfCenter, _sfRight })
            if (sf != IntPtr.Zero) GdipDeleteStringFormat(sf);
    }

    #endregion

    #region Win32 / DWM / GDI+ Interop

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SRCCOPY = 0x00CC0020;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = (IntPtr)(-1);
    private static readonly IntPtr HWND_NOTOPMOST = (IntPtr)(-2);

    private const uint WM_PAINT = 0x000F;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX { public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName, lpszClassName; public IntPtr hIconSm; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct POINTF(float x, float y) { public float X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct RECTF(float x, float y, float w, float h) { public float X = x, Y = y, Width = w, Height = h; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct MARGINS { public int Left, Right, Top, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct ACCENT_POLICY { public int AccentState, AccentFlags; public uint GradientColor; public int AnimationId; }
    [StructLayout(LayoutKind.Sequential)] private struct WCA_DATA { public int Attribute; public IntPtr Data; public int SizeOfData; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr i, IntPtr n);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, nint id, uint ms, IntPtr fn);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr h, nint id);
    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr h, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT ptDst, ref SIZE sz, IntPtr src, ref POINT ptSrc, uint key, ref BLENDFUNCTION bf, uint flags);
    [DllImport("user32.dll")] private static extern int SetWindowCompositionAttribute(IntPtr h, ref WCA_DATA data);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS m);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int sz);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref uint val, int sz);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr m, uint f, uint id, string? t);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(IntPtr m, uint f, int x, int y, int r, IntPtr h, IntPtr pr);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint u, out IntPtr bits, IntPtr s, uint o);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr d, int x, int y, int cx, int cy, IntPtr s, int sx, int sy, int rop);

    [DllImport("gdiplus.dll")] private static extern int GdipCreateFont(IntPtr ff, float sz, int st, int unit, out IntPtr f);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFont(IntPtr f);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateStringFormat(int a, int l, out IntPtr sf);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatAlign(IntPtr sf, int a);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatLineAlign(IntPtr sf, int a);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatTrimming(IntPtr sf, int t);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatFlags(IntPtr sf, int f);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteStringFormat(IntPtr sf);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromScan0(int w, int h, int stride, int fmt, IntPtr scan0, out IntPtr bmp);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(IntPtr img);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageGraphicsContext(IntPtr img, out IntPtr g);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(IntPtr g);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(IntPtr g, int m);
    [DllImport("gdiplus.dll")] private static extern int GdipSetTextRenderingHint(IntPtr g, int m);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPixelOffsetMode(IntPtr g, int m);
    [DllImport("gdiplus.dll")] private static extern int GdipSetClipPath(IntPtr g, IntPtr path, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipResetClip(IntPtr g);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint c, out IntPtr br);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(IntPtr br);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint c, float w, int u, out IntPtr p);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(IntPtr p);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPenLineJoin(IntPtr p, int j);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawLine(IntPtr g, IntPtr p, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawEllipse(IntPtr g, IntPtr p, float x, float y, float w, float h);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int f, out IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathLine(IntPtr path, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(IntPtr path, float x, float y, float w, float h, float s, float sw);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(IntPtr g, IntPtr p, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(IntPtr g, IntPtr br, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPolygon2(IntPtr g, IntPtr br, POINTF[] pts, int count);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRect(IntPtr g, IntPtr img, float x, float y, float w, float h);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(IntPtr g, string s, int len, IntPtr f, ref RECTF r, IntPtr sf, IntPtr br);

    #endregion
}
