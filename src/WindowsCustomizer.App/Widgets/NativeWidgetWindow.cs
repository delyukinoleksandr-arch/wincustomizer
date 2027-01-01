using System.Runtime.InteropServices;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Widgets;

namespace WindowsCustomizer.App.Widgets;

/// <summary>
/// Ultra-clean native Win32 layered taskbar widget window (WS_EX_LAYERED | WS_EX_NOACTIVATE).
/// - Zero grey box, pixel-perfect AA rounded corners &amp; capsule pills
/// - Never steals focus from games/browsers/editors when clicked
/// - Supports 5 visual styles matching ANY Windows taskbar:
///   VanillaFluent, Transparent (for TranslucentTB), FrostedBlur (live), LiquidGlass (live refraction), SolidMinimal
/// - Supports 5 sizes (CompactPill, WidePill, Square, Rectangle, Large)
/// - Draggable with right-click context menu &amp; live interactive controls
/// </summary>
public sealed class NativeWidgetWindow : IDisposable
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint WDA_NONE = 0x00000000;
    private const int TIMER_LIVE_BG = 1;
    private const int TIMER_ANIM = 2;

    private const uint CMD_OPEN_CFG = 2001;
    private const uint CMD_RESET_POS = 2002;
    private const uint CMD_TOGGLE_LOCK = 2003;
    private const uint CMD_HIDE = 2004;
    private const uint CMD_RESET_TIMER = 2005;
    private const uint CMD_NEXT_DRIVE = 2006;

    private readonly TaskbarWidgetConfig _config;
    private readonly WidgetManagerService _manager;
    private readonly WndProcDelegate _wndProc;
    private readonly IntPtr _gdipToken;
    private IntPtr _hwnd;
    private bool _disposed;
    private bool _isDark = true;
    private bool _excludeFromCaptureActive;
    private bool _liveBgTimerActive;
    private bool _animTimerActive;

    private double _dpiScale = 1.0;
    private int _winX, _winY, _winW, _winH;
    private bool _dragging;
    private POINT _dragStartCursor;
    private int _dragStartWinX, _dragStartWinY;
    private int _hoveredBtn = -1; // 0=prev, 1=play, 2=next, 3=like, 10=main

    // Focus Timer state
    private int _focusRemainingSec;
    private bool _focusRunning;
    private long _lastFocusTickMs;

    // Live backdrop capture buffers (only allocated for FrostedBlur / LiquidGlass!)
    private byte[]? _capRaw;
    private byte[]? _prevCapRaw;
    private float[]? _sharpBg;
    private float[]? _smallBg;
    private float[]? _blurredBg;
    private int _bgBufW, _bgBufH;
    private float _avgBgLum = 0.25f;
    private int _lastCapX = int.MinValue, _lastCapY = int.MinValue;

    // Frame cache & GDI handles
    private byte[]? _frameBgra;
    private IntPtr _memDc, _dibBmp, _dibOldBmp, _dibBits;
    private int _dibW, _dibH;
    private IntPtr _capDc, _capBmp, _capOldBmp;
    private int _capBmpW, _capBmpH;

    // Media providers (allocated only when Type == PhotoFrame or VideoWidget)
    private ImageFrameProvider? _imageProvider;
    private VideoFrameProvider? _videoProvider;

    // GDI+ fonts & formats
    private readonly IntPtr _fontFamily;
    private readonly IntPtr _fontTitle, _fontSub, _fontBig, _fontSmall, _fontClockLarge, _fontClockPill;
    private readonly IntPtr _sfLeft, _sfCenter, _sfRight;

    public string WidgetId => _config.Id;
    public TaskbarWidgetConfig Config => _config;
    public IntPtr Hwnd => _hwnd;
    public int WidthPx => _winW;
    public int HeightPx => _winH;

    public NativeWidgetWindow(TaskbarWidgetConfig config, WidgetManagerService manager, IntPtr gdipToken, IntPtr fontFamily)
    {
        _config = config;
        _manager = manager;
        _gdipToken = gdipToken;
        _fontFamily = fontFamily;
        _wndProc = WindowProc;
        _focusRemainingSec = Math.Max(1, config.FocusMinutes) * 60;

        GdipCreateFont(_fontFamily, 12.2f, 1, 2, out _fontTitle);
        GdipCreateFont(_fontFamily, 10.2f, 0, 2, out _fontSub);
        GdipCreateFont(_fontFamily, 16.5f, 1, 2, out _fontBig);
        GdipCreateFont(_fontFamily, 9.4f, 1, 2, out _fontSmall);
        GdipCreateFont(_fontFamily, 26f, 1, 2, out _fontClockLarge);
        GdipCreateFont(_fontFamily, 13.5f, 1, 2, out _fontClockPill);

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
        CreateNativeWindow();
        ApplyConfigChanges(positionOnly: false);
    }

    private void CreateNativeWindow()
    {
        string className = $"WCWidget_{_config.Id}_{Environment.ProcessId}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
            lpszClassName = className
        };
        RegisterClassEx(ref wc);

        int exStyle = WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (_manager.AlwaysOnTop) exStyle |= WS_EX_TOPMOST;

        _hwnd = CreateWindowEx(
            exStyle, className, $"WCWidget_{_config.Type}", WS_POPUP,
            0, 0, 100, 36,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    public void UpdateAlwaysOnTop(bool topMost)
    {
        if (_hwnd == IntPtr.Zero) return;
        SetWindowPos(_hwnd, topMost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void RaiseAboveTaskbarIfNeeded()
    {
        if (_hwnd == IntPtr.Zero || !_manager.AlwaysOnTop || !IsWindowVisible(_hwnd)) return;
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void SetPosition(int x, int y)
    {
        _winX = x;
        _winY = y;
        if (_hwnd == IntPtr.Zero) return;
        if (NeedsLiveBackdrop())
        {
            CaptureLiveBackdrop(force: true);
        }
        RenderAndCommit();
    }

    public void ApplyConfigChanges(bool positionOnly = false)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        _dpiScale = GetSystemDpiScale();
        var (wd, hd) = TaskbarWidgetConfig.GetDimensionsDip(_config.Type, _config.Size);
        _winW = Math.Max(28, (int)Math.Round(wd * _dpiScale));
        _winH = Math.Max(28, (int)Math.Round(hd * _dpiScale));

        if (!positionOnly)
        {
            if (_config.Type == TaskbarWidgetType.FocusTimer && !_focusRunning)
                _focusRemainingSec = Math.Max(1, _config.FocusMinutes) * 60;

            bool needsWda = NeedsLiveBackdrop();
            if (needsWda != _excludeFromCaptureActive)
            {
                _excludeFromCaptureActive = SetWindowDisplayAffinity(_hwnd, needsWda ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE) && needsWda;
            }
            if (!needsWda)
            {
                StopLiveBgTimer();
                ReleaseBackdropBuffers();
                ReleaseCaptureGdi();
            }
            else if (_excludeFromCaptureActive)
            {
                StartLiveBgTimer();
            }

            SetupMediaProviders();
            UpdateAnimTimer();
        }

        UpdateAlwaysOnTop(_manager.AlwaysOnTop);
        if (NeedsLiveBackdrop()) CaptureLiveBackdrop(force: true);
        RenderAndCommit();
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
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
                    if (!_disposed && !_dragging) RenderAndCommit();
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
        bool needAnim = (_config.Type == TaskbarWidgetType.PhotoFrame && _imageProvider?.IsAnimated == true);
        if (needAnim && !_animTimerActive)
        {
            _animTimerActive = true;
            SetTimer(_hwnd, TIMER_ANIM, 40, IntPtr.Zero);
        }
        else if (!needAnim && _animTimerActive)
        {
            _animTimerActive = false;
            KillTimer(_hwnd, TIMER_ANIM);
        }
    }

    private void StartLiveBgTimer()
    {
        if (_liveBgTimerActive || _hwnd == IntPtr.Zero) return;
        _liveBgTimerActive = true;
        SetTimer(_hwnd, TIMER_LIVE_BG, 66 /* ~15 fps smart-diffed */, IntPtr.Zero);
    }

    private void StopLiveBgTimer()
    {
        if (!_liveBgTimerActive) return;
        _liveBgTimerActive = false;
        if (_hwnd != IntPtr.Zero) KillTimer(_hwnd, TIMER_LIVE_BG);
    }

    private bool NeedsLiveBackdrop() =>
        _config.Style is TaskbarWidgetStyle.FrostedBlur or TaskbarWidgetStyle.LiquidGlass;

    public void OnTelemetryOrClockTick()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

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
        if (_disposed || _config.Type != TaskbarWidgetType.MediaPlayer) return;
        RenderAndCommit();
    }

    public void OnSystemThemeChanged(bool isDark)
    {
        _isDark = isDark;
        if (!_disposed && !NeedsLiveBackdrop()) RenderAndCommit();
    }

    public void RenderAndCommit()
    {
        if (_disposed || _hwnd == IntPtr.Zero || _winW <= 0 || _winH <= 0) return;

        int w = _winW, h = _winH;
        float s = (float)_dpiScale;
        int byteLen = w * h * 4;
        if (_frameBgra is null || _frameBgra.Length != byteLen)
            _frameBgra = new byte[byteLen];
        else
            Array.Clear(_frameBgra, 0, byteLen);

        bool isPill = _config.Size is TaskbarWidgetSize.CompactPill or TaskbarWidgetSize.WidePill;
        float radius = isPill ? MathF.Min(10f * s, h * 0.5f) : 16f * s;
        if (_config.Style == TaskbarWidgetStyle.LiquidGlass && isPill)
            radius = h * 0.5f;

        bool isFullBleedMedia = _config.Type is TaskbarWidgetType.PhotoFrame or TaskbarWidgetType.VideoWidget;
        if (isFullBleedMedia)
        {
            RenderMediaFrameBackground(_frameBgra, w, h, radius, s);
        }
        else
        {
            PaintCardSurface(_frameBgra, w, h, radius, s);
        }

        GCHandle pin = GCHandle.Alloc(_frameBgra, GCHandleType.Pinned);
        IntPtr bmp = IntPtr.Zero;
        try
        {
            GdipCreateBitmapFromScan0(w, h, w * 4, 0x000E200B, pin.AddrOfPinnedObject(), out bmp);
            GdipGetImageGraphicsContext(bmp, out IntPtr g);
            try
            {
                GdipSetSmoothingMode(g, 4);
                GdipSetTextRenderingHint(g, 4);
                GdipSetPixelOffsetMode(g, 4);

                bool darkText = !_isDark && _config.Style is TaskbarWidgetStyle.VanillaFluent or TaskbarWidgetStyle.SolidMinimal;
                if (NeedsLiveBackdrop() && _excludeFromCaptureActive)
                    darkText = _avgBgLum > 0.58f;
                if (_config.Style == TaskbarWidgetStyle.Transparent)
                    darkText = !_manager.IsSystemDark();

                uint colPrim = darkText ? 0xEC181A1Fu : 0xF5FFFFFFu;
                uint colSec = darkText ? 0xB84A4E58u : 0xBCD8E0ECu;
                uint colAccent = _manager.GetAccentArgb();
                uint colSubtle = darkText ? 0x1A000000u : 0x24FFFFFFu;

                switch (_config.Type)
                {
                    case TaskbarWidgetType.MediaPlayer: DrawMediaPlayer(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                    case TaskbarWidgetType.SystemMonitor: DrawSystemMonitor(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                    case TaskbarWidgetType.DiskMonitor: DrawDiskMonitor(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                    case TaskbarWidgetType.NetworkMonitor: DrawNetworkMonitor(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                    case TaskbarWidgetType.ClockWidget: DrawClock(g, w, h, s, isPill, colPrim, colSec); break;
                    case TaskbarWidgetType.FocusTimer: DrawFocusTimer(g, w, h, s, isPill, colPrim, colSec, colAccent, colSubtle); break;
                    case TaskbarWidgetType.PhotoFrame:
                        if (_imageProvider?.HasImage != true) DrawMediaPlaceholder(g, w, h, s, Localizer.T("wid_pick_photo"), colPrim, colSec);
                        break;
                    case TaskbarWidgetType.VideoWidget:
                        if (_videoProvider?.HasVideo != true) DrawMediaPlaceholder(g, w, h, s, Localizer.T("wid_pick_video"), colPrim, colSec);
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

        byte globalAlpha = (byte)Math.Clamp((int)Math.Round(_config.Opacity * 255.0), 38, 255);
        IntPtr screenDc = GetDC(IntPtr.Zero);
        try
        {
            EnsureDib(screenDc, w, h);
            if (_dibBmp == IntPtr.Zero || _dibBits == IntPtr.Zero) return;
            Marshal.Copy(_frameBgra, 0, _dibBits, byteLen);
            var ptDst = new POINT { X = _winX, Y = _winY };
            var size = new SIZE { cx = w, cy = h };
            var ptSrc = new POINT();
            var blend = new BLENDFUNCTION { SourceConstantAlpha = globalAlpha, AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, 2);
        }
        finally { ReleaseDC(IntPtr.Zero, screenDc); }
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

        // Cover-crop scaling with pixel-perfect rounded SDF clip + subtle glass rim
        float cx = w * 0.5f, cy = h * 0.5f;
        float hx = w * 0.5f - radius, hy = h * 0.5f - radius;
        float scale = Math.Max((float)w / sw, (float)h / sh);
        float cropW = w / scale;
        float cropH = h / scale;
        float offX = (sw - cropW) * 0.5f;
        float offY = (sh - cropH) * 0.5f;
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

                if (glassRim && -sdf < 2.2f * s)
                {
                    float rim = (1f - (-sdf) / (2.2f * s)) * 0.34f;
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
        float baseR, baseG, baseB, baseA;
        float rimAlpha;
        bool useLive = NeedsLiveBackdrop() && _blurredBg is not null && _bgBufW == w && _bgBufH == h;
        bool isLiquid = _config.Style == TaskbarWidgetStyle.LiquidGlass;

        switch (_config.Style)
        {
            case TaskbarWidgetStyle.Transparent:
                baseR = dark ? 0.08f : 1f; baseG = dark ? 0.09f : 1f; baseB = dark ? 0.12f : 1f;
                baseA = 0.08f; // practically invisible, subtle hover sheen & legible text
                rimAlpha = 0.10f;
                break;
            case TaskbarWidgetStyle.SolidMinimal:
                baseR = dark ? 0.11f : 0.96f; baseG = dark ? 0.12f : 0.965f; baseB = dark ? 0.14f : 0.975f;
                baseA = 0.96f;
                rimAlpha = dark ? 0.16f : 0.12f;
                break;
            case TaskbarWidgetStyle.FrostedBlur:
                baseR = dark ? 0.08f : 0.96f; baseG = dark ? 0.09f : 0.97f; baseB = dark ? 0.13f : 0.99f;
                baseA = dark ? 0.42f : 0.54f;
                rimAlpha = dark ? 0.24f : 0.30f;
                break;
            case TaskbarWidgetStyle.LiquidGlass:
                baseR = dark ? 0.06f : 1.0f; baseG = dark ? 0.08f : 0.99f; baseB = dark ? 0.13f : 0.98f;
                baseA = dark ? 0.24f : 0.40f;
                rimAlpha = dark ? 0.46f : 0.50f;
                break;
            default: // VanillaFluent
                baseR = dark ? 0.14f : 0.94f; baseG = dark ? 0.15f : 0.95f; baseB = dark ? 0.17f : 0.97f;
                baseA = dark ? 0.80f : 0.82f;
                rimAlpha = dark ? 0.16f : 0.18f;
                break;
        }

        // Optional custom tint blend
        if (!string.IsNullOrWhiteSpace(_config.CustomTintHex) && ColorMath.TryParseHex(_config.CustomTintHex, out byte tr, out byte tg, out byte tb))
        {
            baseR = baseR * 0.55f + (tr / 255f) * 0.45f;
            baseG = baseG * 0.55f + (tg / 255f) * 0.45f;
            baseB = baseB * 0.55f + (tb / 255f) * 0.45f;
        }

        float bevelW = 8f * s;
        float refrPx = isLiquid ? 4.8f * s : 0f;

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

                float dIn = -sdf;
                float cr, cg, cb, outA;

                if (useLive)
                {
                    float nx = 0f, ny = 0f;
                    if (isLiquid)
                    {
                        if (ox > 0f || oy > 0f) { float len = MathF.Sqrt(ox * ox + oy * oy); nx = MathF.Sign(x - cx) * (ox / len); ny = MathF.Sign(y - cy) * (oy / len); }
                        else if (dx > dy) nx = MathF.Sign(x - cx);
                        else ny = MathF.Sign(y - cy);
                    }
                    float u = ColorMath.Clamp01(1f - dIn / bevelW);
                    float lens = u * u;
                    int sx = Math.Clamp((int)MathF.Round(x - nx * refrPx * lens), 0, w - 1);
                    int sy = Math.Clamp((int)MathF.Round(y - ny * refrPx * lens), 0, h - 1);
                    int bi = (sy * w + sx) * 4;

                    float bgR = _blurredBg![bi], bgG = _blurredBg[bi + 1], bgB = _blurredBg[bi + 2];
                    if (isLiquid && _sharpBg is not null)
                    {
                        float mix = lens * 0.30f;
                        bgR = bgR * (1f - mix) + _sharpBg[bi] * mix;
                        bgG = bgG * (1f - mix) + _sharpBg[bi + 1] * mix;
                        bgB = bgB * (1f - mix) + _sharpBg[bi + 2] * mix;
                    }

                    cr = bgR * (1f - baseA) + baseR * baseA;
                    cg = bgG * (1f - baseA) + baseG * baseA;
                    cb = bgB * (1f - baseA) + baseB * baseA;
                    outA = cov;
                }
                else
                {
                    cr = baseR; cg = baseG; cb = baseB;
                    outA = baseA * cov;
                }

                // Hairline specular / border rim
                float edgeBand = ColorMath.Clamp01(1f - dIn / (1.15f * s));
                if (edgeBand > 0.01f)
                {
                    float rimBoost = edgeBand * rimAlpha;
                    if (!dark && _config.Style is TaskbarWidgetStyle.VanillaFluent or TaskbarWidgetStyle.SolidMinimal)
                    {
                        cr = Math.Max(0, cr - rimBoost * 0.55f);
                        cg = Math.Max(0, cg - rimBoost * 0.55f);
                        cb = Math.Max(0, cb - rimBoost * 0.55f);
                    }
                    else
                    {
                        cr = ColorMath.Clamp01(cr + rimBoost);
                        cg = ColorMath.Clamp01(cg + rimBoost);
                        cb = ColorMath.Clamp01(cb + rimBoost);
                    }
                    outA = Math.Max(outA, edgeBand * rimAlpha * cov);
                }

                // Subtle top sheen on Liquid Glass
                if (isLiquid && useLive)
                {
                    float sheen = (1f - (float)y / h) * 0.06f;
                    cr = ColorMath.Clamp01(cr + sheen);
                    cg = ColorMath.Clamp01(cg + sheen);
                    cb = ColorMath.Clamp01(cb + sheen);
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
        string artist = m.HasSession ? (string.IsNullOrWhiteSpace(m.Artist) ? "Playing" : m.Artist) : "Spotify · YouTube · Media";

        if (isPill)
        {
            float pad = 5f * s;
            float artSize = h - pad * 2;
            DrawThumbnailOrMusicGlyph(g, m, pad, pad, artSize, 6f * s, colAccent);

            bool showLike = m.IsSpotify && _config.Size == TaskbarWidgetSize.WidePill;
            int btnCount = showLike ? 4 : 3;
            float btnSz = 22f * s;
            float rightZoneW = btnCount * btnSz + 6f * s;
            float textX = pad + artSize + 8f * s;
            float textW = Math.Max(20f, w - textX - rightZoneW);

            if (_config.Size == TaskbarWidgetSize.CompactPill)
            {
                DrawText(g, title, _fontSub, new RECTF(textX, 0, textW, h), colPrim, _sfLeft);
            }
            else
            {
                DrawText(g, title, _fontTitle, new RECTF(textX, 3f * s, textW, h * 0.50f), colPrim, _sfLeft);
                DrawText(g, artist, _fontSub, new RECTF(textX, h * 0.48f, textW, h * 0.42f), colSec, _sfLeft);
            }

            float bx = w - rightZoneW;
            float by = (h - btnSz) * 0.5f;
            DrawIconBtn(g, bx, by, btnSz, 0, colPrim, colSubtle, s); bx += btnSz;
            DrawPlayPauseBtn(g, bx, by, btnSz, m.IsPlaying, 1, colPrim, colSubtle, s); bx += btnSz;
            DrawIconBtn(g, bx, by, btnSz, 2, colPrim, colSubtle, s); bx += btnSz;
            if (showLike) DrawHeartBtn(g, bx, by, btnSz, 3, colAccent, colSubtle, s);
            return;
        }

        // Square / Rectangle / Large cards
        if (_config.Size == TaskbarWidgetSize.Square)
        {
            float pad = 10f * s;
            float artSz = w - pad * 2;
            DrawThumbnailOrMusicGlyph(g, m, pad, pad, artSz, 11f * s, colAccent);
            // Bottom frosted strip with play/pause + title
            FillRoundRect(g, pad, h - 36f * s, artSz, 28f * s, 9f * s, 0xA812141Au);
            DrawText(g, title, _fontSmall, new RECTF(pad + 8f * s, h - 36f * s, artSz - 36f * s, 28f * s), 0xFFFFFFFFu, _sfLeft);
            DrawPlayPauseBtn(g, w - pad - 26f * s, h - 33f * s, 22f * s, m.IsPlaying, 1, 0xFFFFFFFFu, 0x33FFFFFFu, s);
            return;
        }

        float p = 12f * s;
        float artS = h - p * 2;
        DrawThumbnailOrMusicGlyph(g, m, p, p, artS, 12f * s, colAccent);
        float tx = p + artS + 12f * s;
        float tw = w - tx - p;
        DrawText(g, title, _fontTitle, new RECTF(tx, p + 4f * s, tw, 22f * s), colPrim, _sfLeft);
        DrawText(g, artist, _fontSub, new RECTF(tx, p + 25f * s, tw, 18f * s), colSec, _sfLeft);

        float ctrlY = h - p - 28f * s;
        float cSz = 26f * s;
        DrawIconBtn(g, tx, ctrlY, cSz, 0, colPrim, colSubtle, s);
        DrawPlayPauseBtn(g, tx + 32f * s, ctrlY, cSz, m.IsPlaying, 1, colPrim, colSubtle, s);
        DrawIconBtn(g, tx + 64f * s, ctrlY, cSz, 2, colPrim, colSubtle, s);
        if (m.IsSpotify) DrawHeartBtn(g, tx + 96f * s, ctrlY, cSz, 3, colAccent, colSubtle, s);
    }

    private void DrawSystemMonitor(IntPtr g, int w, int h, float s, bool isPill, uint colPrim, uint colSec, uint colAccent, uint colSubtle)
    {
        var t = _manager.Telemetry.Latest;
        if (isPill)
        {
            if (_config.Size == TaskbarWidgetSize.CompactPill)
            {
                DrawText(g, $"CPU {t.CpuPercent:0}%  ·  {t.RamPercent:0}%", _fontSmall, new RECTF(10f * s, 0, w - 20f * s, h), colPrim, _sfCenter);
            }
            else
            {
                DrawText(g, $"CPU {t.CpuPercent:0}%", _fontSmall, new RECTF(10f * s, 2f * s, w * 0.44f, 16f * s), colPrim, _sfLeft);
                DrawBar(g, 10f * s, 21f * s, w * 0.40f, 5f * s, t.CpuPercent / 100f, colAccent, colSubtle);
                DrawText(g, $"RAM {t.RamPercent:0}%", _fontSmall, new RECTF(w * 0.52f, 2f * s, w * 0.44f, 16f * s), colPrim, _sfLeft);
                DrawBar(g, w * 0.52f, 21f * s, w * 0.40f, 5f * s, t.RamPercent / 100f, 0xFF34C759u, colSubtle);
            }
            return;
        }

        float p = 12f * s;
        DrawText(g, "SYSTEM", _fontSmall, new RECTF(p, p - 2f * s, w - p * 2, 14f * s), colSec, _sfLeft);
        DrawText(g, $"{t.CpuPercent:0}%", _fontBig, new RECTF(p, p + 12f * s, w * 0.5f, 26f * s), colPrim, _sfLeft);
        DrawText(g, $"CPU", _fontSmall, new RECTF(p + 52f * s, p + 19f * s, 40f * s, 16f * s), colSec, _sfLeft);

        if (_config.Size != TaskbarWidgetSize.Square)
        {
            DrawSparkline(g, p, p + 42f * s, w - p * 2, 24f * s, t.CpuHistory, colAccent);
            DrawText(g, $"RAM  {t.RamUsedGb:0.0} / {t.RamTotalGb:0.0} GB ({t.RamPercent:0}%)", _fontSmall, new RECTF(p, h - p - 22f * s, w - p * 2, 14f * s), colSec, _sfLeft);
            DrawBar(g, p, h - p - 6f * s, w - p * 2, 5f * s, t.RamPercent / 100f, 0xFF34C759u, colSubtle);
        }
        else
        {
            DrawText(g, $"RAM {t.RamPercent:0}%", _fontSmall, new RECTF(p, h - p - 22f * s, w - p * 2, 14f * s), colSec, _sfLeft);
            DrawBar(g, p, h - p - 6f * s, w - p * 2, 6f * s, t.RamPercent / 100f, 0xFF34C759u, colSubtle);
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
            if (_config.Size == TaskbarWidgetSize.CompactPill)
            {
                DrawText(g, $"{driveLbl} {d.FreeGb:0} GB free", _fontSmall, new RECTF(10f * s, 2f * s, w - 20f * s, 16f * s), colPrim, _sfLeft);
                DrawBar(g, 10f * s, 21f * s, w - 20f * s, 5f * s, d.UsedRatio, d.UsedRatio > 0.88f ? 0xFFFF453Au : colAccent, colSubtle);
            }
            else
            {
                DrawText(g, $"{driveLbl}  {d.UsedGb:0}/{d.TotalGb:0} GB ({d.FreeGb:0} free)", _fontSmall, new RECTF(10f * s, 2f * s, w - 20f * s, 16f * s), colPrim, _sfLeft);
                DrawBar(g, 10f * s, 21f * s, w - 20f * s, 5f * s, d.UsedRatio, d.UsedRatio > 0.88f ? 0xFFFF453Au : colAccent, colSubtle);
            }
            return;
        }

        float p = 12f * s;
        DrawText(g, "STORAGE", _fontSmall, new RECTF(p, p - 2f * s, w - p * 2, 14f * s), colSec, _sfLeft);
        if (_config.Size == TaskbarWidgetSize.Square)
        {
            DrawText(g, driveLbl, _fontBig, new RECTF(p, p + 16f * s, w - p * 2, 26f * s), colPrim, _sfLeft);
            DrawText(g, $"{d.FreeGb:0} GB free", _fontSub, new RECTF(p, p + 44f * s, w - p * 2, 16f * s), colSec, _sfLeft);
            DrawBar(g, p, h - p - 8f * s, w - p * 2, 7f * s, d.UsedRatio, d.UsedRatio > 0.88f ? 0xFFFF453Au : colAccent, colSubtle);
            return;
        }

        int showCount = Math.Min(disks.Count, _config.Size == TaskbarWidgetSize.Large ? 3 : 2);
        if (showCount == 0) return;
        float rowY = p + 18f * s;
        float rowH = (h - p * 2 - 18f * s) / showCount;
        for (int i = 0; i < showCount; i++)
        {
            var di = disks[i];
            DrawText(g, $"{di.Name.TrimEnd('\\')}  —  {di.FreeGb:0} GB free of {di.TotalGb:0} GB", _fontSmall, new RECTF(p, rowY, w - p * 2, 16f * s), colPrim, _sfLeft);
            DrawBar(g, p, rowY + 18f * s, w - p * 2, 6f * s, di.UsedRatio, di.UsedRatio > 0.88f ? 0xFFFF453Au : colAccent, colSubtle);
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
                : $"{down}  {up}" + (t.HasBattery ? $" · {t.BatteryPercent}%" : "");
            DrawText(g, line, _fontSmall, new RECTF(10f * s, 0, w - 20f * s, h), colPrim, _sfCenter);
            return;
        }

        float p = 12f * s;
        DrawText(g, "NETWORK", _fontSmall, new RECTF(p, p - 2f * s, w - p * 2, 14f * s), colSec, _sfLeft);
        DrawText(g, down, _fontBig, new RECTF(p, p + 16f * s, w - p * 2, 24f * s), colAccent, _sfLeft);
        DrawText(g, up, _fontTitle, new RECTF(p, p + 42f * s, w - p * 2, 20f * s), colPrim, _sfLeft);
        if (t.HasBattery)
        {
            string bat = $"Battery {t.BatteryPercent}%" + (t.IsCharging ? " ⚡" : "");
            DrawText(g, bat, _fontSmall, new RECTF(p, h - p - 22f * s, w - p * 2, 14f * s), colSec, _sfLeft);
            DrawBar(g, p, h - p - 6f * s, w - p * 2, 5f * s, t.BatteryPercent / 100f, t.BatteryPercent < 20 ? 0xFFFF453Au : 0xFF34C759u, colSubtle);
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
                DrawText(g, time, _fontClockPill, new RECTF(8f * s, 0, w - 16f * s, h), colPrim, _sfCenter);
            else
                DrawText(g, $"{time}  ·  {date}", _fontTitle, new RECTF(10f * s, 0, w - 20f * s, h), colPrim, _sfCenter);
            return;
        }

        DrawText(g, time, _fontClockLarge, new RECTF(10f * s, h * 0.22f, w - 20f * s, 38f * s), colPrim, _sfCenter);
        DrawText(g, date, _fontSub, new RECTF(10f * s, h * 0.62f, w - 20f * s, 20f * s), colSec, _sfCenter);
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
            FillRoundRect(g, 11f * s, (h - 7f * s) * 0.5f, 7f * s, 7f * s, 3.5f * s, dotCol);
            string display = _config.Size == TaskbarWidgetSize.CompactPill ? txt : $"{txt}  ·  {state}";
            DrawText(g, display, _fontTitle, new RECTF(22f * s, 0, w - 30f * s, h), colPrim, _sfLeft);
            return;
        }

        float p = 12f * s;
        DrawText(g, state, _fontSmall, new RECTF(p, p, w - p * 2, 16f * s), dotCol, _sfCenter);
        DrawText(g, txt, _fontClockLarge, new RECTF(p, h * 0.30f, w - p * 2, 38f * s), colPrim, _sfCenter);
        float progress = 1f - (_focusRemainingSec / MathF.Max(1f, _config.FocusMinutes * 60f));
        DrawBar(g, p + 8f * s, h - p - 8f * s, w - p * 2 - 16f * s, 5f * s, progress, dotCol, colSubtle);
    }

    private void DrawMediaPlaceholder(IntPtr g, int w, int h, float s, string label, uint colPrim, uint colSec)
    {
        DrawText(g, label, _fontSmall, new RECTF(8f * s, 0, w - 16f * s, h), colSec, _sfCenter);
    }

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
        GdipCreatePen1(col, 1.8f, 2, out IntPtr pen);
        GdipSetPenLineJoin(pen, 2);
        GdipDrawPath(g, pen, path);
        GdipDeletePen(pen);
        GdipDeletePath(path);
    }

    private void DrawIconBtn(IntPtr g, float x, float y, float sz, int id, uint col, uint hoverBg, float s)
    {
        if (_hoveredBtn == id) FillRoundRect(g, x, y, sz, sz, sz * 0.5f, hoverBg);
        float cx = x + sz * 0.5f, cy = y + sz * 0.5f, d = 3.8f * s;
        GdipCreateSolidFill(col, out IntPtr br);
        if (id == 0) // Prev
        {
            var pts = new[] { new POINTF(cx + d, cy - d), new POINTF(cx - d * 0.5f, cy), new POINTF(cx + d, cy + d) };
            GdipFillPolygon2(g, br, pts, 3);
            FillRoundRect(g, cx - d * 1.15f, cy - d, 1.6f * s, d * 2, 0.8f * s, col);
        }
        else // Next
        {
            var pts = new[] { new POINTF(cx - d, cy - d), new POINTF(cx + d * 0.5f, cy), new POINTF(cx - d, cy + d) };
            GdipFillPolygon2(g, br, pts, 3);
            FillRoundRect(g, cx + d * 0.55f, cy - d, 1.6f * s, d * 2, 0.8f * s, col);
        }
        GdipDeleteBrush(br);
    }

    private void DrawPlayPauseBtn(IntPtr g, float x, float y, float sz, bool playing, int id, uint col, uint hoverBg, float s)
    {
        if (_hoveredBtn == id) FillRoundRect(g, x, y, sz, sz, sz * 0.5f, hoverBg);
        float cx = x + sz * 0.5f, cy = y + sz * 0.5f, d = 4.4f * s;
        if (playing)
        {
            FillRoundRect(g, cx - d * 0.72f, cy - d, 2.2f * s, d * 2, 1f * s, col);
            FillRoundRect(g, cx + d * 0.24f, cy - d, 2.2f * s, d * 2, 1f * s, col);
        }
        else
        {
            GdipCreateSolidFill(col, out IntPtr br);
            var pts = new[] { new POINTF(cx - d * 0.6f, cy - d), new POINTF(cx + d * 0.95f, cy), new POINTF(cx - d * 0.6f, cy + d) };
            GdipFillPolygon2(g, br, pts, 3);
            GdipDeleteBrush(br);
        }
    }

    private void DrawHeartBtn(IntPtr g, float x, float y, float sz, int id, uint colAccent, uint hoverBg, float s)
    {
        if (_hoveredBtn == id) FillRoundRect(g, x, y, sz, sz, sz * 0.5f, hoverBg);
        float cx = x + sz * 0.5f, cy = y + sz * 0.5f;
        GdipCreatePen1(0xFFE94B6Au, 1.55f * s, 2, out IntPtr pen);
        GdipDrawEllipse(g, pen, cx - 4.2f * s, cy - 3.6f * s, 4.4f * s, 4.2f * s);
        GdipDrawEllipse(g, pen, cx - 0.2f * s, cy - 3.6f * s, 4.4f * s, 4.2f * s);
        GdipDrawLine(g, pen, cx - 3.6f * s, cy + 0.4f * s, cx, cy + 4.4f * s);
        GdipDrawLine(g, pen, cx + 3.6f * s, cy + 0.4f * s, cx, cy + 4.4f * s);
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

    #region Live Backdrop Capture (Zero-Alloc Smart Diff)

    private bool CaptureLiveBackdrop(bool force)
    {
        int w = _winW, h = _winH;
        if (w <= 0 || h <= 0 || !NeedsLiveBackdrop()) return false;
        try
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            try
            {
                EnsureCaptureGdi(screenDc, w, h);
                if (_capBmp == IntPtr.Zero) return false;
                BitBlt(_capDc, 0, 0, w, h, screenDc, _winX, _winY, SRCCOPY);

                int byteLen = w * h * 4;
                if (_capRaw is null || _capRaw.Length != byteLen) _capRaw = new byte[byteLen];
                if (_prevCapRaw is null || _prevCapRaw.Length != byteLen) _prevCapRaw = new byte[byteLen];

                var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
                GetDIBits(_capDc, _capBmp, 0, (uint)h, _capRaw, ref bmi, 0);

                if (!force && _winX == _lastCapX && _winY == _lastCapY && w == _bgBufW && h == _bgBufH && _capRaw.AsSpan().SequenceEqual(_prevCapRaw.AsSpan()))
                    return false;

                (_prevCapRaw, _capRaw) = (_capRaw, _prevCapRaw);
                byte[] bytes = _prevCapRaw;
                _lastCapX = _winX; _lastCapY = _winY;
                _bgBufW = w; _bgBufH = h;

                int bw = Math.Max(1, w / 3), bh = Math.Max(1, h / 3);
                if (_sharpBg is null || _sharpBg.Length != byteLen) _sharpBg = new float[byteLen];
                if (_blurredBg is null || _blurredBg.Length != byteLen) _blurredBg = new float[byteLen];
                if (_smallBg is null || _smallBg.Length != bw * bh * 4) _smallBg = new float[bw * bh * 4];

                double lumSum = 0; int lumCnt = 0;
                for (int y = 0; y < h; y++)
                {
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = (row + x) * 4;
                        float b = bytes[i] / 255f, g = bytes[i + 1] / 255f, r = bytes[i + 2] / 255f;
                        _sharpBg[i] = r; _sharpBg[i + 1] = g; _sharpBg[i + 2] = b; _sharpBg[i + 3] = 1f;
                        if ((x & 7) == 0 && (y & 7) == 0) { lumSum += r * 0.2126 + g * 0.7152 + b * 0.0722; lumCnt++; }
                    }
                }
                for (int y = 0; y < bh; y++)
                {
                    int sy = Math.Min(h - 1, y * 3);
                    for (int x = 0; x < bw; x++)
                    {
                        int si = (sy * w + Math.Min(w - 1, x * 3)) * 4;
                        int di = (y * bw + x) * 4;
                        _smallBg[di] = _sharpBg[si]; _smallBg[di + 1] = _sharpBg[si + 1]; _smallBg[di + 2] = _sharpBg[si + 2]; _smallBg[di + 3] = 1f;
                    }
                }
                float sigma = _config.Style == TaskbarWidgetStyle.FrostedBlur ? 5.2f : 4.2f;
                float[] bs = SignedDistanceField.GaussianBlurRgbaPremul(_smallBg, bw, bh, sigma);
                for (int y = 0; y < h; y++)
                {
                    float fy = (y * (bh - 1f)) / Math.Max(1, h - 1);
                    int y0 = (int)fy, y1 = Math.Min(bh - 1, y0 + 1);
                    float ty = fy - y0;
                    for (int x = 0; x < w; x++)
                    {
                        float fx = (x * (bw - 1f)) / Math.Max(1, w - 1);
                        int x0 = (int)fx, x1 = Math.Min(bw - 1, x0 + 1);
                        float tx = fx - x0;
                        int i00 = (y0 * bw + x0) * 4, i10 = (y0 * bw + x1) * 4, i01 = (y1 * bw + x0) * 4, i11 = (y1 * bw + x1) * 4;
                        int di = (y * w + x) * 4;
                        for (int c = 0; c < 3; c++)
                        {
                            float top = bs[i00 + c] + (bs[i10 + c] - bs[i00 + c]) * tx;
                            float bot = bs[i01 + c] + (bs[i11 + c] - bs[i01 + c]) * tx;
                            _blurredBg[di + c] = top + (bot - top) * ty;
                        }
                        _blurredBg[di + 3] = 1f;
                    }
                }
                _avgBgLum = lumCnt > 0 ? (float)(lumSum / lumCnt) : 0.25f;
                return true;
            }
            finally { ReleaseDC(IntPtr.Zero, screenDc); }
        }
        catch { return false; }
    }

    #endregion

    #region Input & Context Menu

    private int HitTestMediaButton(int mx, int my)
    {
        if (_config.Type != TaskbarWidgetType.MediaPlayer) return -1;
        float s = (float)_dpiScale;
        var m = _manager.Media.Current;
        bool isPill = _config.Size is TaskbarWidgetSize.CompactPill or TaskbarWidgetSize.WidePill;
        if (isPill)
        {
            bool showLike = m.IsSpotify && _config.Size == TaskbarWidgetSize.WidePill;
            int cnt = showLike ? 4 : 3;
            float btnSz = 22f * s;
            float startX = _winW - (cnt * btnSz + 6f * s);
            float by = (_winH - btnSz) * 0.5f;
            if (my < by - 4 || my > by + btnSz + 4 || mx < startX) return -1;
            int idx = (int)((mx - startX) / btnSz);
            return idx >= 0 && idx < cnt ? idx : -1;
        }
        if (_config.Size == TaskbarWidgetSize.Square)
        {
            float pad = 10f * s;
            if (mx >= _winW - pad - 28f * s && my >= _winH - 36f * s) return 1;
            return -1;
        }
        float p = 12f * s, artS = _winH - p * 2, tx = p + artS + 12f * s, ctrlY = _winH - p - 28f * s, cSz = 26f * s;
        if (my < ctrlY - 2 || my > ctrlY + cSz + 2) return -1;
        if (mx >= tx && mx < tx + cSz) return 0;
        if (mx >= tx + 32f * s && mx < tx + 32f * s + cSz) return 1;
        if (mx >= tx + 64f * s && mx < tx + 64f * s + cSz) return 2;
        if (m.IsSpotify && mx >= tx + 96f * s && mx < tx + 96f * s + cSz) return 3;
        return -1;
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_TIMER:
                int id = wParam.ToInt32();
                if (id == TIMER_LIVE_BG && !_dragging && CaptureLiveBackdrop(force: false))
                    RenderAndCommit();
                else if (id == TIMER_ANIM && _imageProvider?.AdvanceIfNeeded() == true)
                    RenderAndCommit();
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                if (_dragging)
                {
                    GetCursorPos(out var cur);
                    _winX = _dragStartWinX + (cur.X - _dragStartCursor.X);
                    _winY = _dragStartWinY + (cur.Y - _dragStartCursor.Y);
                    if (NeedsLiveBackdrop()) CaptureLiveBackdrop(force: true);
                    RenderAndCommit();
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
                    _config.Anchor = _config.Size is TaskbarWidgetSize.CompactPill or TaskbarWidgetSize.WidePill
                        ? TaskbarWidgetAnchor.TaskbarLeft : TaskbarWidgetAnchor.AboveRight;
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

    private void EnsureDib(IntPtr screenDc, int w, int h)
    {
        if (_memDc == IntPtr.Zero) _memDc = CreateCompatibleDC(screenDc);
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

    private void EnsureCaptureGdi(IntPtr screenDc, int w, int h)
    {
        if (_capDc == IntPtr.Zero) _capDc = CreateCompatibleDC(screenDc);
        if (_capBmp != IntPtr.Zero && _capBmpW == w && _capBmpH == h) return;
        ReleaseCaptureBitmapOnly();
        _capBmp = CreateCompatibleBitmap(screenDc, w, h);
        if (_capBmp != IntPtr.Zero) { _capOldBmp = SelectObject(_capDc, _capBmp); _capBmpW = w; _capBmpH = h; }
    }

    private void ReleaseCaptureBitmapOnly()
    {
        if (_capOldBmp != IntPtr.Zero && _capDc != IntPtr.Zero) SelectObject(_capDc, _capOldBmp);
        if (_capBmp != IntPtr.Zero) DeleteObject(_capBmp);
        _capOldBmp = _capBmp = IntPtr.Zero; _capBmpW = _capBmpH = 0;
    }

    private void ReleaseCaptureGdi()
    {
        ReleaseCaptureBitmapOnly();
        if (_capDc != IntPtr.Zero) { DeleteDC(_capDc); _capDc = IntPtr.Zero; }
    }

    private void ReleaseBackdropBuffers()
    {
        _capRaw = _prevCapRaw = null;
        _sharpBg = _smallBg = _blurredBg = null;
        _bgBufW = _bgBufH = 0;
    }

    private static double GetSystemDpiScale()
    {
        try { return GetDpiForSystem() / 96.0; } catch { return 1.0; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopLiveBgTimer();
        if (_animTimerActive && _hwnd != IntPtr.Zero) { KillTimer(_hwnd, TIMER_ANIM); _animTimerActive = false; }
        _imageProvider?.Dispose();
        _videoProvider?.Dispose();
        ReleaseBackdropBuffers();
        ReleaseCaptureGdi();
        ReleaseDibBitmapOnly();
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        foreach (var f in new[] { _fontTitle, _fontSub, _fontBig, _fontSmall, _fontClockLarge, _fontClockPill })
            if (f != IntPtr.Zero) GdipDeleteFont(f);
        foreach (var sf in new[] { _sfLeft, _sfCenter, _sfRight })
            if (sf != IntPtr.Zero) GdipDeleteStringFormat(sf);
    }

    #endregion

    #region Win32 / GDI+ Interop

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SRCCOPY = 0x00CC0020;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = (IntPtr)(-1);
    private static readonly IntPtr HWND_NOTOPMOST = (IntPtr)(-2);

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
    [StructLayout(LayoutKind.Sequential)] private struct RECTF(float x, float y, float w, float h) { public float X = x, Y = y, Width = w, Height = h; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr i, IntPtr n);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, nint id, uint ms, IntPtr fn);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr h, nint id);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT ptDst, ref SIZE sz, IntPtr src, ref POINT ptSrc, uint key, ref BLENDFUNCTION bf, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr m, uint f, uint id, string? t);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(IntPtr m, uint f, int x, int y, int r, IntPtr h, IntPtr pr);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint u, out IntPtr bits, IntPtr s, uint o);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr d, int x, int y, int cx, int cy, IntPtr s, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint st, uint cl, byte[] b, ref BITMAPINFOHEADER bmi, uint u);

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
