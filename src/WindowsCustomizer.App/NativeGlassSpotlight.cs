using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Spotlight;

namespace WindowsCustomizer.App;

/// <summary>
/// Ultra-clean macOS Tahoe Liquid Glass Spotlight (v0.8.0):
/// - Single centered floating capsule pill (NO side buttons, NO drop shadow!)
/// - TRUE LIVE real-time transparency (~30 fps) powered by WDA_EXCLUDEFROMCAPTURE +
///   zero-allocation BitBlt &amp; 3x-downscaled Gaussian blur with smart frame diffing:
///   * Videos, scrolling pages, and moving windows refract &amp; blur behind the pill LIVE
///   * Static screen skips re-blurring &amp; re-rendering (~0% CPU even while open)
///   * 0% CPU when hidden (all timers stop immediately)
/// - Silky 60fps open/close glide, height morphing, content cross-fade &amp; gliding row pill
/// - Hidden Ctrl+1..4 shortcuts still filter Apps / Files / Actions / Clipboard anytime
/// </summary>
public sealed class NativeGlassSpotlight : IDisposable
{
    private const int MarginDip = 2;              // zero drop shadow! only 2px AA edge safety
    private const int ContentWidthDip = 540;      // clean sleek centered pill width
    private const int IdleHeightDip = 48;         // compact pill height (r = 24px)
    private const int HeaderHeightDip = 48;
    private const int RowHeightDip = 48;
    private const int MaxVisibleRows = 6;
    private const int CalcBannerHeightDip = 60;

    private const int TIMER_CARET = 1;
    private const int TIMER_ANIM = 2;
    private const int TIMER_LIVE_BG = 3;
    private const int ANIM_FRAME_MS = 16;         // ~60 fps UI animations
    private const int LIVE_BG_MS = 33;            // ~30 fps live desktop refraction

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    private readonly AppServices _services;
    private readonly WndProcDelegate _wndProc;
    private readonly IntPtr _gdipToken;
    private IntPtr _hwnd;
    private bool _excludeFromCaptureOk;
    private bool _disposed;
    private bool _isVisible;
    private bool _isClosing;
    private bool _isExpanded;
    private bool _isDark;
    private bool _caretVisible = true;
    private bool _animTimerActive;
    private bool _liveBgTimerActive;
    private long _shownAtMs;
    private long _lastAnimTickMs;
    private long _phaseStartMs;
    private int _hoveredRow = -1;
    private int _selectedIndex = -1;
    private int _searchVersion;

    // Smooth animation state
    private float _openAlpha;
    private float _openOffsetDip;
    private float _animHeightDip = IdleHeightDip;
    private float _targetHeightDip = IdleHeightDip;
    private float _contentFade = 1f;
    private float _selHighlightY = -1f;
    private float _selHighlightAlpha;

    private string _query = string.Empty;
    private SpotlightCategory _filter = SpotlightCategory.All;
    private SpotlightResult? _calcResult;
    private List<SpotlightResult> _results = new();
    private List<RawImage?> _resultIcons = new();

    // Live screen capture state & reusable buffers (zero GC churn at 30 fps!)
    private double _dpiScale = 1.0;
    private int _winX, _winY, _winPxW, _winPxH;
    private int _bgBufW, _bgBufH;
    private byte[]? _capRaw;
    private byte[]? _prevCapRaw;
    private float[]? _sharpBg;
    private float[]? _smallBg;
    private float[]? _blurredBg;
    private float _avgBgLum = 0.5f;
    private int _lastCapDstX = int.MinValue, _lastCapDstY = int.MinValue;

    // Cached last rendered DIB
    private byte[]? _cachedFrameBgra;
    private int _cachedFrameW, _cachedFrameH;
    private bool _frameDirty = true;

    // Reusable GDI memory DC & DIB section for fast zero-churn commits
    private IntPtr _memDc;
    private IntPtr _dibBmp;
    private IntPtr _dibOldBmp;
    private IntPtr _dibBits;
    private int _dibW, _dibH;

    // Reusable GDI capture bitmap for live BitBlt
    private IntPtr _capDc;
    private IntPtr _capBmp;
    private IntPtr _capOldBmp;
    private int _capBmpW, _capBmpH;

    // GDI+ handles
    private readonly IntPtr _fontFamilyUi;
    private readonly IntPtr _fontSearch;
    private readonly IntPtr _fontTitle;
    private readonly IntPtr _fontSub;
    private readonly IntPtr _fontTag;
    private readonly IntPtr _fontCalcExpr;
    private readonly IntPtr _fontCalcBig;
    private readonly IntPtr _sfLeft;
    private readonly IntPtr _sfCenter;
    private readonly IntPtr _sfRight;

    public NativeGlassSpotlight(AppServices services)
    {
        _services = services;
        _wndProc = WindowProc;

        var startup = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out _gdipToken, ref startup, IntPtr.Zero);

        if (GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out _fontFamilyUi) != 0)
            GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out _fontFamilyUi);

        GdipCreateFont(_fontFamilyUi, 17f, 0, 2, out _fontSearch);
        GdipCreateFont(_fontFamilyUi, 13f, 0, 2, out _fontTitle);
        GdipCreateFont(_fontFamilyUi, 10.8f, 0, 2, out _fontSub);
        GdipCreateFont(_fontFamilyUi, 10.2f, 0, 2, out _fontTag);
        GdipCreateFont(_fontFamilyUi, 12f, 0, 2, out _fontCalcExpr);
        GdipCreateFont(_fontFamilyUi, 25f, 1, 2, out _fontCalcBig);

        GdipCreateStringFormat(0, 0, out _sfLeft);
        GdipSetStringFormatLineAlign(_sfLeft, 1);
        GdipSetStringFormatTrimming(_sfLeft, 3);

        GdipCreateStringFormat(0, 0, out _sfCenter);
        GdipSetStringFormatAlign(_sfCenter, 1);
        GdipSetStringFormatLineAlign(_sfCenter, 1);

        GdipCreateStringFormat(0, 0, out _sfRight);
        GdipSetStringFormatAlign(_sfRight, 2);
        GdipSetStringFormatLineAlign(_sfRight, 1);

        CreateNativeWindow();
    }

    private void CreateNativeWindow()
    {
        string className = $"WCLiquidGlassSpotlight_{Environment.ProcessId}_{Environment.TickCount}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
            lpszClassName = className
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
            className,
            "Spotlight",
            WS_POPUP,
            0, 0, 100, 100,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

        if (_hwnd != IntPtr.Zero)
        {
            // Enables true LIVE real-time BitBlt transparency behind our window without self-capture!
            _excludeFromCaptureOk = SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);
        }
    }

    public void Toggle()
    {
        if (_isVisible && !_isClosing) HideSpotlight();
        else ShowSpotlight();
    }

    public void ShowSpotlight()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        var mon = GetPrimaryWorkArea();
        _dpiScale = GetSystemDpiScale();

        _winPxW = (int)Math.Round((ContentWidthDip + MarginDip * 2) * _dpiScale);
        _winPxH = (int)Math.Round((IdleHeightDip + MarginDip * 2) * _dpiScale);
        _winX = mon.Left + (mon.Right - mon.Left - _winPxW) / 2;
        _winY = mon.Top + (int)((mon.Bottom - mon.Top) * 0.21) - (int)Math.Round(MarginDip * _dpiScale);

        _query = string.Empty;
        _filter = SpotlightCategory.All;
        _isExpanded = false;
        _isClosing = false;
        _calcResult = null;
        _results.Clear();
        _resultIcons.Clear();
        _hoveredRow = -1;
        _selectedIndex = -1;
        _caretVisible = true;

        _animHeightDip = IdleHeightDip;
        _targetHeightDip = IdleHeightDip;
        _selHighlightY = -1f;
        _selHighlightAlpha = 0f;
        _contentFade = 1f;

        _openAlpha = 0f;
        _openOffsetDip = 12f;
        _lastCapDstX = int.MinValue;
        _lastCapDstY = int.MinValue;
        _frameDirty = true;

        // Initial capture before showing
        CaptureAndBlurLiveBackdrop(_winX, _winY, _winPxW, _winPxH, force: true);

        _isDark = _services.Settings.Theme switch
        {
            AppThemePreference.Light => false,
            AppThemePreference.Dark => true,
            _ => _avgBgLum < 0.48f
        };

        CommitLayeredFrame();

        long now = Environment.TickCount64;
        _shownAtMs = now;
        _phaseStartMs = now;
        _lastAnimTickMs = now;
        _isVisible = true;

        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        SetFocus(_hwnd);
        SetTimer(_hwnd, TIMER_CARET, 530, IntPtr.Zero);
        StartAnimTimer();
        if (_excludeFromCaptureOk) StartLiveBgTimer();
    }

    public void HideSpotlight(bool immediate = false)
    {
        if (!_isVisible) return;
        StopLiveBgTimer();
        if (immediate)
        {
            FinishHide();
            return;
        }
        if (_isClosing) return;

        _isClosing = true;
        _phaseStartMs = Environment.TickCount64;
        _lastAnimTickMs = _phaseStartMs;
        KillTimer(_hwnd, TIMER_CARET);
        StartAnimTimer();
    }

    private void FinishHide()
    {
        _isVisible = false;
        _isClosing = false;
        StopAnimTimer();
        StopLiveBgTimer();
        KillTimer(_hwnd, TIMER_CARET);
        ShowWindow(_hwnd, SW_HIDE);
        ReleaseBackdropBuffers();
        ReleaseCaptureGdi();
        ReleaseDibGdi();
    }

    private void StartAnimTimer()
    {
        if (_animTimerActive || _hwnd == IntPtr.Zero) return;
        _animTimerActive = true;
        _lastAnimTickMs = Environment.TickCount64;
        SetTimer(_hwnd, TIMER_ANIM, ANIM_FRAME_MS, IntPtr.Zero);
    }

    private void StopAnimTimer()
    {
        if (!_animTimerActive) return;
        _animTimerActive = false;
        if (_hwnd != IntPtr.Zero) KillTimer(_hwnd, TIMER_ANIM);
    }

    private void StartLiveBgTimer()
    {
        if (_liveBgTimerActive || _hwnd == IntPtr.Zero || !_excludeFromCaptureOk) return;
        _liveBgTimerActive = true;
        SetTimer(_hwnd, TIMER_LIVE_BG, LIVE_BG_MS, IntPtr.Zero);
    }

    private void StopLiveBgTimer()
    {
        if (!_liveBgTimerActive) return;
        _liveBgTimerActive = false;
        if (_hwnd != IntPtr.Zero) KillTimer(_hwnd, TIMER_LIVE_BG);
    }

    private void OnLiveBgTick()
    {
        if (!_isVisible || _isClosing || !_excludeFromCaptureOk) return;
        int yDst = _winY + (int)Math.Round(_openOffsetDip * _dpiScale);
        bool changed = CaptureAndBlurLiveBackdrop(_winX, yDst, _winPxW, _winPxH, force: false);
        if (!changed) return;

        // Smooth hysteresis theme tracking in System mode (prevents flicker)
        if (_services.Settings.Theme == AppThemePreference.System)
        {
            if (_isDark && _avgBgLum > 0.60f) _isDark = false;
            else if (!_isDark && _avgBgLum < 0.36f) _isDark = true;
        }

        _frameDirty = true;
        if (!_animTimerActive)
        {
            CommitLayeredFrame();
        }
    }

    private void OnAnimTick()
    {
        long now = Environment.TickCount64;
        float dt = Math.Clamp((now - _lastAnimTickMs) / 1000f, 0.004f, 0.05f);
        _lastAnimTickMs = now;
        bool needMore = false;

        // 1. Open / Close opacity + gentle vertical slide
        if (_isClosing)
        {
            float t = ColorMath.Clamp01((now - _phaseStartMs) / 145f);
            float ease = t * t * t;
            _openAlpha = 1f - ease;
            _openOffsetDip = ease * 10f;
            if (t >= 1f)
            {
                FinishHide();
                return;
            }
            needMore = true;
        }
        else if (_openAlpha < 0.999f || _openOffsetDip > 0.1f)
        {
            float t = ColorMath.Clamp01((now - _phaseStartMs) / 185f);
            float ease = 1f - MathF.Pow(1f - t, 3.2f);
            _openAlpha = ease;
            _openOffsetDip = (1f - ease) * 12f;
            if (t < 1f) needMore = true;
            else { _openAlpha = 1f; _openOffsetDip = 0f; }
        }

        // 2. Smooth height morph
        if (MathF.Abs(_targetHeightDip - _animHeightDip) > 0.35f)
        {
            float k = 1f - MathF.Exp(-20f * dt);
            _animHeightDip += (_targetHeightDip - _animHeightDip) * k;
            _frameDirty = true;
            needMore = true;
        }
        else if (MathF.Abs(_targetHeightDip - _animHeightDip) > 0.01f)
        {
            _animHeightDip = _targetHeightDip;
            _frameDirty = true;
        }

        // 3. Smooth content cross-fade
        if (_contentFade < 0.995f)
        {
            float k = 1f - MathF.Exp(-18f * dt);
            _contentFade += (1f - _contentFade) * k;
            if (_contentFade > 0.995f) _contentFade = 1f;
            _frameDirty = true;
            needMore = true;
        }

        // 4. Gliding spring highlight pill across result rows
        int activeIdx = _hoveredRow >= 0 ? _hoveredRow : _selectedIndex;
        bool hasActiveRow = _isExpanded && activeIdx >= 0 && activeIdx < Math.Min(_results.Count, MaxVisibleRows);
        float targetSelAlpha = hasActiveRow ? 1f : 0f;
        if (hasActiveRow)
        {
            float targetY = MarginDip + HeaderHeightDip + 6f + (_calcResult is not null ? CalcBannerHeightDip : 0) + activeIdx * RowHeightDip;
            if (_selHighlightY < 0f) _selHighlightY = targetY;
            else if (MathF.Abs(targetY - _selHighlightY) > 0.35f)
            {
                float k = 1f - MathF.Exp(-24f * dt);
                _selHighlightY += (targetY - _selHighlightY) * k;
                _frameDirty = true;
                needMore = true;
            }
            else if (_selHighlightY != targetY)
            {
                _selHighlightY = targetY;
                _frameDirty = true;
            }
        }
        if (MathF.Abs(targetSelAlpha - _selHighlightAlpha) > 0.01f)
        {
            float k = 1f - MathF.Exp(-22f * dt);
            _selHighlightAlpha += (targetSelAlpha - _selHighlightAlpha) * k;
            _frameDirty = true;
            needMore = true;
        }
        else if (_selHighlightAlpha != targetSelAlpha)
        {
            _selHighlightAlpha = targetSelAlpha;
            _frameDirty = true;
        }

        int newH = Math.Max(1, (int)Math.Round((_animHeightDip + MarginDip * 2) * _dpiScale));
        if (newH != _winPxH)
        {
            _winPxH = newH;
            _frameDirty = true;
            // Immediately grab the expanded live region so newly exposed bottom area is never blank!
            if (_excludeFromCaptureOk && !_isClosing)
            {
                int yDst = _winY + (int)Math.Round(_openOffsetDip * _dpiScale);
                CaptureAndBlurLiveBackdrop(_winX, yDst, _winPxW, _winPxH, force: true);
            }
        }

        CommitLayeredFrame();

        if (!needMore)
        {
            StopAnimTimer();
        }
    }

    private void CommitLayeredFrame()
    {
        if (_frameDirty || _cachedFrameBgra is null || _cachedFrameW != _winPxW || _cachedFrameH != _winPxH)
        {
            _cachedFrameW = _winPxW;
            _cachedFrameH = _winPxH;
            _cachedFrameBgra = RenderFrameBgra(_winPxW, _winPxH, (float)_dpiScale, _sharpBg, _blurredBg, _bgBufW, _bgBufH);
            _frameDirty = false;
        }

        int w = _cachedFrameW;
        int h = _cachedFrameH;
        byte constAlpha = (byte)Math.Clamp((int)MathF.Round(_openAlpha * 255f), 0, 255);
        int yOffsetPx = (int)Math.Round(_openOffsetDip * _dpiScale);

        IntPtr screenDc = GetDC(IntPtr.Zero);
        try
        {
            EnsureDib(screenDc, w, h);
            if (_dibBmp == IntPtr.Zero || _dibBits == IntPtr.Zero) return;

            Marshal.Copy(_cachedFrameBgra, 0, _dibBits, w * h * 4);

            var ptDst = new POINT { X = _winX, Y = _winY + yOffsetPx };
            var size = new SIZE { cx = w, cy = h };
            var ptSrc = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = constAlpha, AlphaFormat = 1 };

            UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, 2);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private bool CaptureAndBlurLiveBackdrop(int sx, int sy, int w, int h, bool force)
    {
        if (w <= 0 || h <= 0) return false;
        try
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            try
            {
                EnsureCaptureGdi(screenDc, w, h);
                if (_capBmp == IntPtr.Zero) return false;

                BitBlt(_capDc, 0, 0, w, h, screenDc, sx, sy, SRCCOPY);

                int byteLen = w * h * 4;
                if (_capRaw is null || _capRaw.Length != byteLen) _capRaw = new byte[byteLen];
                if (_prevCapRaw is null || _prevCapRaw.Length != byteLen) _prevCapRaw = new byte[byteLen];

                var bmi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                };
                GetDIBits(_capDc, _capBmp, 0, (uint)h, _capRaw, ref bmi, 0);

                // Fast diff check: if desktop behind Spotlight hasn't changed, skip blur & render completely!
                if (!force && sx == _lastCapDstX && sy == _lastCapDstY && w == _bgBufW && h == _bgBufH)
                {
                    if (_capRaw.AsSpan().SequenceEqual(_prevCapRaw.AsSpan()))
                        return false;
                }

                // Swap buffers (zero allocation!)
                (_prevCapRaw, _capRaw) = (_capRaw, _prevCapRaw);
                byte[] bytes = _prevCapRaw;

                _lastCapDstX = sx;
                _lastCapDstY = sy;
                _bgBufW = w;
                _bgBufH = h;

                // 3x downscale for silky-smooth, ultra-fast creamy Tahoe blur
                int bw = Math.Max(1, w / 3);
                int bh = Math.Max(1, h / 3);
                int fullLen = w * h * 4;
                int smallLen = bw * bh * 4;
                if (_sharpBg is null || _sharpBg.Length != fullLen) _sharpBg = new float[fullLen];
                if (_blurredBg is null || _blurredBg.Length != fullLen) _blurredBg = new float[fullLen];
                if (_smallBg is null || _smallBg.Length != smallLen) _smallBg = new float[smallLen];

                float[] sharp = _sharpBg;
                float[] small = _smallBg;
                double lumSum = 0;
                int lumCount = 0;

                for (int y = 0; y < h; y++)
                {
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = (row + x) * 4;
                        float b = bytes[i] * (1f / 255f);
                        float g = bytes[i + 1] * (1f / 255f);
                        float r = bytes[i + 2] * (1f / 255f);
                        sharp[i] = r; sharp[i + 1] = g; sharp[i + 2] = b; sharp[i + 3] = 1f;
                        if ((x & 15) == 0 && (y & 7) == 0)
                        {
                            lumSum += r * 0.2126 + g * 0.7152 + b * 0.0722;
                            lumCount++;
                        }
                    }
                }

                for (int y = 0; y < bh; y++)
                {
                    int sy2 = Math.Min(h - 1, y * 3);
                    for (int x = 0; x < bw; x++)
                    {
                        int sx2 = Math.Min(w - 1, x * 3);
                        int si = (sy2 * w + sx2) * 4;
                        int di = (y * bw + x) * 4;
                        small[di] = sharp[si]; small[di + 1] = sharp[si + 1]; small[di + 2] = sharp[si + 2]; small[di + 3] = 1f;
                    }
                }

                float[] blurredSmall = SignedDistanceField.GaussianBlurRgbaPremul(small, bw, bh, 6.2f);
                float[] blurredFull = _blurredBg;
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
                        int i00 = (y0 * bw + x0) * 4, i10 = (y0 * bw + x1) * 4;
                        int i01 = (y1 * bw + x0) * 4, i11 = (y1 * bw + x1) * 4;
                        int di = (y * w + x) * 4;
                        for (int c = 0; c < 3; c++)
                        {
                            float top = blurredSmall[i00 + c] + (blurredSmall[i10 + c] - blurredSmall[i00 + c]) * tx;
                            float bot = blurredSmall[i01 + c] + (blurredSmall[i11 + c] - blurredSmall[i01 + c]) * tx;
                            blurredFull[di + c] = top + (bot - top) * ty;
                        }
                        blurredFull[di + 3] = 1f;
                    }
                }

                _avgBgLum = lumCount > 0 ? (float)(lumSum / lumCount) : 0.5f;
                return true;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
        catch { return false; }
    }

    internal byte[] RenderFrameBgra(int w, int h, float s, float[]? sharpBg, float[]? blurredBg, int bgW, int bgH)
    {
        int neededLen = w * h * 4;
        if (_cachedFrameBgra is null || _cachedFrameBgra.Length != neededLen)
            _cachedFrameBgra = new byte[neededLen];
        else
            Array.Clear(_cachedFrameBgra, 0, neededLen);

        byte[] pixels = _cachedFrameBgra;
        float margin = MarginDip * s;

        // Single clean Liquid Glass pill (idle) morphing smoothly into a single card (expanded)
        // ZERO side buttons, ZERO heavy drop shadow!
        float cardW = ContentWidthDip * s;
        float cardH = Math.Max(IdleHeightDip * s, h - margin * 2);
        float radius = _isExpanded || cardH > (IdleHeightDip + 8f) * s
            ? MathF.Min(24f * s, cardH * 0.5f)
            : cardH * 0.5f;

        PaintGlassPill(pixels, w, h, margin, margin, cardW, cardH, radius, s, sharpBg, blurredBg, bgW, bgH);

        GCHandle pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            GdipCreateBitmapFromScan0(w, h, w * 4, 0x000E200B, pinned.AddrOfPinnedObject(), out hBitmap);
            GdipGetImageGraphicsContext(hBitmap, out IntPtr g);
            try
            {
                GdipSetSmoothingMode(g, 4);
                GdipSetTextRenderingHint(g, 4);
                GdipSetPixelOffsetMode(g, 4);

                uint colPrimary = _isDark ? 0xF5FFFFFFu : 0xEA20232Au;
                uint colSecondary = _isDark ? 0xB8DCE6F5u : 0xB0525662u;
                uint colPlaceholder = _isDark ? 0x8CD0DCF0u : 0x90646874u;
                uint colDivider = _isDark ? 0x2CFFFFFFu : 0x20000000u;
                uint colChipBg = _isDark ? 0x2EFFFFFFu : 0x18000000u;
                uint colSelBg = _isDark ? 0x2EFFFFFFu : 0x1A000000u;

                DrawContent(g, margin, cardW, cardH, s, colPrimary, colSecondary, colPlaceholder, colDivider, colChipBg, colSelBg);
            }
            finally { GdipDeleteGraphics(g); }
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) GdipDisposeImage(hBitmap);
            pinned.Free();
        }
        return pixels;
    }

    private void PaintGlassPill(
        byte[] dst, int dstW, int dstH,
        float x0, float y0, float rw, float rh, float radius, float s,
        float[]? sharpBg, float[]? blurredBg, int bgW, int bgH)
    {
        float cx = x0 + rw * 0.5f, cy = y0 + rh * 0.5f;
        float hx = rw * 0.5f - radius, hy = rh * 0.5f - radius;

        int minX = Math.Max(0, (int)MathF.Floor(x0 - 2f));
        int minY = Math.Max(0, (int)MathF.Floor(y0 - 2f));
        int maxX = Math.Min(dstW - 1, (int)MathF.Ceiling(x0 + rw + 2f));
        int maxY = Math.Min(dstH - 1, (int)MathF.Ceiling(y0 + rh + 2f));

        // Lighter, airier Liquid Glass tint so live video/wallpaper really breathes through!
        float tintR = _isDark ? 0.06f : 1.00f;
        float tintG = _isDark ? 0.08f : 0.99f;
        float tintB = _isDark ? 0.13f : 0.98f;
        float tintAmt = _isDark ? 0.22f : 0.42f;

        float bevelW = 10f * s;
        float refrPx = 6.0f * s;

        for (int y = minY; y <= maxY; y++)
        {
            int row = y * dstW;
            for (int x = minX; x <= maxX; x++)
            {
                float dx = MathF.Abs(x - cx) - hx;
                float dy = MathF.Abs(y - cy) - hy;
                float ox = MathF.Max(dx, 0f);
                float oy = MathF.Max(dy, 0f);
                float sdf = MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(dx, dy), 0f) - radius;

                // ZERO drop shadow — skip everything outside the smooth AA capsule!
                if (sdf > 0.65f) continue;

                float cov = ColorMath.Clamp01(0.5f - sdf / 1.15f);
                if (cov <= 0.002f) continue;

                float nx = 0f, ny = 0f;
                if (ox > 0f || oy > 0f) { float len = MathF.Sqrt(ox * ox + oy * oy); nx = MathF.Sign(x - cx) * (ox / len); ny = MathF.Sign(y - cy) * (oy / len); }
                else if (dx > dy) nx = MathF.Sign(x - cx);
                else ny = MathF.Sign(y - cy);

                float dIn = -sdf;
                float u = ColorMath.Clamp01(1f - dIn / bevelW);
                float lens = u * u;

                float rBg, gBg, bBg;
                if (blurredBg is not null && sharpBg is not null && x < bgW && y < bgH)
                {
                    float disp = refrPx * lens;
                    int sRx = Math.Clamp((int)MathF.Round(x - nx * disp * 1.12f), 0, bgW - 1);
                    int sRy = Math.Clamp((int)MathF.Round(y - ny * disp * 1.12f), 0, bgH - 1);
                    int sGx = Math.Clamp((int)MathF.Round(x - nx * disp), 0, bgW - 1);
                    int sGy = Math.Clamp((int)MathF.Round(y - ny * disp), 0, bgH - 1);
                    int sBx = Math.Clamp((int)MathF.Round(x - nx * disp * 0.88f), 0, bgW - 1);
                    int sBy = Math.Clamp((int)MathF.Round(y - ny * disp * 0.88f), 0, bgH - 1);
                    int biR = (sRy * bgW + sRx) * 4, biG = (sGy * bgW + sGx) * 4, biB = (sBy * bgW + sBx) * 4;
                    float edgeSharpMix = lens * 0.34f;
                    rBg = blurredBg[biR] * (1f - edgeSharpMix) + sharpBg[biR] * edgeSharpMix;
                    gBg = blurredBg[biG + 1] * (1f - edgeSharpMix) + sharpBg[biG + 1] * edgeSharpMix;
                    bBg = blurredBg[biB + 2] * (1f - edgeSharpMix) + sharpBg[biB + 2] * edgeSharpMix;
                }
                else { rBg = tintR; gBg = tintG; bBg = tintB; }

                float cr = rBg * (1f - tintAmt) + tintR * tintAmt;
                float cg = gBg * (1f - tintAmt) + tintG * tintAmt;
                float cb = bBg * (1f - tintAmt) + tintB * tintAmt;

                // Whisper-subtle top-to-bottom sheen + razor-thin Apple specular rim
                float vGrad = (y - y0) / MathF.Max(1f, rh);
                float sheen = (1f - vGrad) * (_isDark ? 0.055f : 0.075f);
                float edgeBand = ColorMath.Clamp01(1f - dIn / (1.15f * s));
                float lightDot = nx * (-0.55f) + ny * (-0.83f);
                float rimSpec = edgeBand * (_isDark
                    ? (0.14f + 0.38f * MathF.Max(lightDot, 0f) + 0.16f * MathF.Max(-lightDot, 0f))
                    : (0.22f + 0.38f * MathF.Max(lightDot, 0f) + 0.14f * MathF.Max(-lightDot, 0f)));
                float innerGlow = MathF.Exp(-MathF.Pow((dIn - 1.9f * s) / (2.0f * s), 2f)) * (_isDark ? 0.04f : 0.05f);

                cr = ColorMath.Clamp01(cr + sheen + rimSpec + innerGlow);
                cg = ColorMath.Clamp01(cg + sheen + rimSpec + innerGlow);
                cb = ColorMath.Clamp01(cb + sheen + rimSpec + innerGlow);

                int pi = (row + x) * 4;
                dst[pi] = (byte)Math.Clamp((int)MathF.Round(cb * cov * 255f), 0, 255);
                dst[pi + 1] = (byte)Math.Clamp((int)MathF.Round(cg * cov * 255f), 0, 255);
                dst[pi + 2] = (byte)Math.Clamp((int)MathF.Round(cr * cov * 255f), 0, 255);
                dst[pi + 3] = (byte)Math.Clamp((int)MathF.Round(cov * 255f), 0, 255);
            }
        }
    }

    private void DrawContent(
        IntPtr g, float m, float cardW, float cardH, float s,
        uint colPrimary, uint colSecondary, uint colPlaceholder, uint colDivider, uint colChipBg, uint colSelBg)
    {
        float hdrH = HeaderHeightDip * s;
        float cy = m + hdrH * 0.5f;
        float iconScale = s * 0.88f;

        // Leading icon adapts smoothly only when user triggers Ctrl+1..4 filter
        switch (_filter)
        {
            case SpotlightCategory.Apps: DrawAppsIcon(g, m + 25f * s, cy, iconScale, colSecondary); break;
            case SpotlightCategory.Files: DrawFolderIcon(g, m + 25f * s, cy, iconScale, colSecondary); break;
            case SpotlightCategory.Actions: DrawLayersIcon(g, m + 25f * s, cy, iconScale, colSecondary); break;
            case SpotlightCategory.Clipboard: DrawClipboardIcon(g, m + 25f * s, cy, iconScale, colSecondary); break;
            default: DrawMagnifierIcon(g, m + 25f * s, cy, 6.5f * s, s * 0.92f, colSecondary); break;
        }

        float textX = m + 44f * s;
        if (_filter != SpotlightCategory.All)
        {
            string chipLabel = _filter switch
            {
                SpotlightCategory.Apps => Localizer.T("spot_cat_apps"),
                SpotlightCategory.Files => Localizer.T("spot_cat_files"),
                SpotlightCategory.Actions => Localizer.T("spot_cat_actions"),
                _ => Localizer.T("spot_cat_clip")
            };
            float chipW = MeasureTextWidth(g, chipLabel, _fontTag) + 16f * s;
            float chipH = 22f * s;
            FillRoundRect(g, textX, cy - chipH * 0.5f, chipW, chipH, 7f * s, colChipBg);
            DrawText(g, chipLabel, _fontTag, new RECTF(textX, cy - chipH * 0.5f, chipW, chipH), colPrimary, _sfCenter);
            textX += chipW + 8f * s;
        }

        if (string.IsNullOrEmpty(_query))
        {
            string ph = Localizer.T("spot_placeholder").TrimEnd('…', '.');
            DrawText(g, ph, _fontSearch, new RECTF(textX + 2f * s, m, cardW - (textX - m) - 22f * s, hdrH), colPlaceholder, _sfLeft);
            if (_caretVisible)
            {
                GdipCreatePen1(colPrimary, 1.6f * s, 2, out IntPtr pen);
                GdipDrawLine(g, pen, textX, cy - 9.5f * s, textX, cy + 9.5f * s);
                GdipDeletePen(pen);
            }
        }
        else
        {
            float qW = MeasureTextWidth(g, _query, _fontSearch);
            DrawText(g, _query, _fontSearch, new RECTF(textX, m, Math.Min(qW + 12f * s, cardW * 0.56f), hdrH), colPrimary, _sfLeft);
            float caretX = textX + Math.Min(qW + 2f * s, cardW * 0.56f);
            if (_caretVisible)
            {
                GdipCreatePen1(colPrimary, 1.6f * s, 2, out IntPtr pen);
                GdipDrawLine(g, pen, caretX, cy - 9.5f * s, caretX, cy + 9.5f * s);
                GdipDeletePen(pen);
            }

            var top = _results.FirstOrDefault();
            if (top is not null && _calcResult is null)
            {
                string ghost = $"— {top.Title}";
                float gx = caretX + 9f * s;
                float availW = (m + cardW - 18f * s) - gx;
                if (availW > 64f * s)
                {
                    float gw = Math.Min(MeasureTextWidth(g, ghost, _fontSub) + 18f * s, availW);
                    float gh = 22f * s;
                    FillRoundRect(g, gx, cy - gh * 0.5f, gw, gh, 11f * s, colChipBg);
                    DrawText(g, ghost, _fontSub, new RECTF(gx + 7f * s, cy - gh * 0.5f, gw - 14f * s, gh), colSecondary, _sfLeft);
                }
            }
        }

        if (!_isExpanded && cardH < (HeaderHeightDip + 18) * s) return;
        if (cardH < (HeaderHeightDip + 22) * s) return;

        // Subtle divider hairline
        GdipCreatePen1(colDivider, 1f, 2, out IntPtr divPen);
        GdipDrawLine(g, divPen, m + 16f * s, m + hdrH, m + cardW - 16f * s, m + hdrH);
        GdipDeletePen(divPen);

        GdipSetClipRect(g, m, m + hdrH + 1f, cardW, Math.Max(0f, cardH - hdrH - 6f * s), 0);

        uint cPrim = ScaleAlpha(colPrimary, _contentFade);
        uint cSec = ScaleAlpha(colSecondary, _contentFade);
        uint cPh = ScaleAlpha(colPlaceholder, _contentFade);
        uint cChip = ScaleAlpha(colChipBg, _contentFade);
        uint cSel = ScaleAlpha(colSelBg, _contentFade * _selHighlightAlpha);

        float yCursor = m + hdrH + 6f * s;

        if (_selHighlightAlpha > 0.02f && _selHighlightY > 0f)
        {
            FillRoundRect(g, m + 8f * s, _selHighlightY * s, cardW - 16f * s, (RowHeightDip - 2f) * s, 11f * s, cSel);
        }

        if (_calcResult is not null)
        {
            float bx = m + 10f * s, bw = cardW - 20f * s, bh = (CalcBannerHeightDip - 8f) * s;
            FillRoundRect(g, bx, yCursor, bw, bh, 12f * s, ScaleAlpha(colSelBg, _contentFade));
            DrawText(g, _calcResult.PreviewDetail ?? _query, _fontCalcExpr, new RECTF(bx + 14f * s, yCursor + 6f * s, bw * 0.55f, 20f * s), cSec, _sfLeft);
            DrawText(g, Localizer.T("spot_calc_sub"), _fontTag, new RECTF(bx + 14f * s, yCursor + 26f * s, bw * 0.55f, 16f * s), cPh, _sfLeft);
            DrawText(g, _calcResult.Title, _fontCalcBig, new RECTF(bx + bw * 0.4f, yCursor, bw * 0.6f - 14f * s, bh), cPrim, _sfRight);
            yCursor += CalcBannerHeightDip * s;
        }

        int count = Math.Min(_results.Count, MaxVisibleRows);
        for (int i = 0; i < count; i++)
        {
            var r = _results[i];
            float rx = m + 8f * s;
            float rw = cardW - 16f * s;
            float rh = RowHeightDip * s;

            float iconSize = 26f * s;
            float ix = rx + 11f * s;
            float iy = yCursor + (rh - 2f * s - iconSize) * 0.5f;
            RawImage? native = i < _resultIcons.Count ? _resultIcons[i] : null;
            if (native is not null)
            {
                DrawRawImage(g, native, ix, iy, iconSize, iconSize);
            }
            else
            {
                uint badgeCol = ScaleAlpha(ParseArgb(r.BadgeColorHex, 0xFF0A84FFu), _contentFade);
                FillRoundRect(g, ix, iy, iconSize, iconSize, 7f * s, badgeCol);
                float icx = ix + iconSize * 0.5f, icy = iy + iconSize * 0.5f;
                uint white = ScaleAlpha(0xFFFFFFFFu, _contentFade);
                switch (r.Category)
                {
                    case SpotlightCategory.Apps: DrawAppsIcon(g, icx, icy, s * 0.62f, white); break;
                    case SpotlightCategory.Files: DrawFolderIcon(g, icx, icy, s * 0.62f, white); break;
                    case SpotlightCategory.Actions: DrawLayersIcon(g, icx, icy, s * 0.62f, white); break;
                    case SpotlightCategory.Clipboard: DrawClipboardIcon(g, icx, icy, s * 0.62f, white); break;
                    default: DrawMagnifierIcon(g, icx, icy, 4.8f * s, s * 0.75f, white); break;
                }
            }

            string tagText = r.Category switch
            {
                SpotlightCategory.Apps => "App",
                SpotlightCategory.Files => r.MetaLine ?? "File",
                SpotlightCategory.Actions => "Action",
                SpotlightCategory.Clipboard => "Copy",
                SpotlightCategory.Web => "Web",
                _ => string.Empty
            };
            float rightReserve = 12f * s;
            if (!string.IsNullOrEmpty(tagText))
            {
                float tw = MeasureTextWidth(g, tagText, _fontTag) + 14f * s;
                float th = 20f * s;
                float tx = rx + rw - tw - 10f * s;
                float ty = yCursor + (rh - 2f * s - th) * 0.5f;
                FillRoundRect(g, tx, ty, tw, th, 6f * s, cChip);
                DrawText(g, tagText, _fontTag, new RECTF(tx, ty, tw, th), cSec, _sfCenter);
                rightReserve = tw + 22f * s;
            }

            float tx0 = ix + iconSize + 10f * s;
            float tAvail = rw - (tx0 - rx) - rightReserve;
            DrawText(g, r.Title, _fontTitle, new RECTF(tx0, yCursor + 6f * s, tAvail, 18f * s), cPrim, _sfLeft);
            DrawText(g, r.Subtitle, _fontSub, new RECTF(tx0, yCursor + 24f * s, tAvail, 15f * s), cSec, _sfLeft);

            yCursor += rh;
        }
    }

    private static uint ScaleAlpha(uint argb, float factor)
    {
        uint a = (uint)Math.Clamp((int)MathF.Round(((argb >> 24) & 0xFF) * ColorMath.Clamp01(factor)), 0, 255);
        return (a << 24) | (argb & 0x00FFFFFFu);
    }

    #region GDI Resource Management

    private void EnsureDib(IntPtr screenDc, int w, int h)
    {
        if (_memDc == IntPtr.Zero) _memDc = CreateCompatibleDC(screenDc);
        if (_dibBmp != IntPtr.Zero && _dibW == w && _dibH == h) return;

        ReleaseDibBitmapOnly();
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = w,
            biHeight = -h,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0
        };
        _dibBmp = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
        if (_dibBmp != IntPtr.Zero)
        {
            _dibOldBmp = SelectObject(_memDc, _dibBmp);
            _dibW = w;
            _dibH = h;
        }
    }

    private void ReleaseDibBitmapOnly()
    {
        if (_dibOldBmp != IntPtr.Zero && _memDc != IntPtr.Zero) SelectObject(_memDc, _dibOldBmp);
        if (_dibBmp != IntPtr.Zero) DeleteObject(_dibBmp);
        _dibOldBmp = IntPtr.Zero;
        _dibBmp = IntPtr.Zero;
        _dibBits = IntPtr.Zero;
        _dibW = _dibH = 0;
    }

    private void ReleaseDibGdi()
    {
        ReleaseDibBitmapOnly();
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
    }

    private void EnsureCaptureGdi(IntPtr screenDc, int w, int h)
    {
        if (_capDc == IntPtr.Zero) _capDc = CreateCompatibleDC(screenDc);
        if (_capBmp != IntPtr.Zero && _capBmpW == w && _capBmpH == h) return;

        ReleaseCaptureBitmapOnly();
        _capBmp = CreateCompatibleBitmap(screenDc, w, h);
        if (_capBmp != IntPtr.Zero)
        {
            _capOldBmp = SelectObject(_capDc, _capBmp);
            _capBmpW = w;
            _capBmpH = h;
        }
    }

    private void ReleaseCaptureBitmapOnly()
    {
        if (_capOldBmp != IntPtr.Zero && _capDc != IntPtr.Zero) SelectObject(_capDc, _capOldBmp);
        if (_capBmp != IntPtr.Zero) DeleteObject(_capBmp);
        _capOldBmp = IntPtr.Zero;
        _capBmp = IntPtr.Zero;
        _capBmpW = _capBmpH = 0;
    }

    private void ReleaseCaptureGdi()
    {
        ReleaseCaptureBitmapOnly();
        if (_capDc != IntPtr.Zero) { DeleteDC(_capDc); _capDc = IntPtr.Zero; }
    }

    private void ReleaseBackdropBuffers()
    {
        _capRaw = null;
        _prevCapRaw = null;
        _sharpBg = null;
        _smallBg = null;
        _blurredBg = null;
        _cachedFrameBgra = null;
        _bgBufW = _bgBufH = 0;
    }

    #endregion

    #region Vector Icons

    private static void DrawMagnifierIcon(IntPtr g, float cx, float cy, float r, float s, uint color)
    {
        GdipCreatePen1(color, 1.75f * s, 2, out IntPtr pen);
        GdipSetPenStartCap(pen, 2); GdipSetPenEndCap(pen, 2);
        GdipDrawEllipse(g, pen, cx - r - 1f * s, cy - r - 1f * s, r * 2f, r * 2f);
        GdipDrawLine(g, pen, cx + r * 0.58f - 1f * s, cy + r * 0.58f - 1f * s, cx + r * 1.32f, cy + r * 1.32f);
        GdipDeletePen(pen);
    }

    private static void DrawAppsIcon(IntPtr g, float cx, float cy, float s, uint color)
    {
        GdipCreatePen1(color, 1.75f * s, 2, out IntPtr pen);
        GdipSetPenStartCap(pen, 2); GdipSetPenEndCap(pen, 2);
        GdipDrawLine(g, pen, cx - 7.5f * s, cy + 7.5f * s, cx + 1.5f * s, cy - 8.5f * s);
        GdipDrawLine(g, pen, cx + 7.5f * s, cy + 7.5f * s, cx - 1.5f * s, cy - 8.5f * s);
        GdipDrawLine(g, pen, cx - 9f * s, cy + 3.2f * s, cx + 9f * s, cy + 3.2f * s);
        GdipDeletePen(pen);
    }

    private static void DrawFolderIcon(IntPtr g, float cx, float cy, float s, uint color)
    {
        GdipCreatePen1(color, 1.65f * s, 2, out IntPtr pen);
        GdipSetPenLineJoin(pen, 2);
        float x0 = cx - 9.5f * s, y0 = cy - 7.2f * s, w = 19f * s, h = 14.4f * s;
        GdipCreatePath(0, out IntPtr path);
        GdipAddPathLine(path, x0, y0 + 2f * s, x0 + 6.5f * s, y0 + 2f * s);
        GdipAddPathLine(path, x0 + 6.5f * s, y0 + 2f * s, x0 + 8.5f * s, y0 + 4.3f * s);
        GdipAddPathLine(path, x0 + 8.5f * s, y0 + 4.3f * s, x0 + w, y0 + 4.3f * s);
        GdipAddPathLine(path, x0 + w, y0 + 4.3f * s, x0 + w, y0 + h);
        GdipAddPathLine(path, x0 + w, y0 + h, x0, y0 + h);
        GdipClosePathFigure(path);
        GdipDrawPath(g, pen, path);
        GdipDeletePath(path);
        GdipDeletePen(pen);
    }

    private static void DrawLayersIcon(IntPtr g, float cx, float cy, float s, uint color)
    {
        GdipCreatePen1(color, 1.65f * s, 2, out IntPtr pen);
        GdipSetPenLineJoin(pen, 2); GdipSetPenStartCap(pen, 2); GdipSetPenEndCap(pen, 2);
        GdipCreatePath(0, out IntPtr top);
        GdipAddPathLine(top, cx, cy - 8f * s, cx + 9f * s, cy - 3f * s);
        GdipAddPathLine(top, cx + 9f * s, cy - 3f * s, cx, cy + 2f * s);
        GdipAddPathLine(top, cx, cy + 2f * s, cx - 9f * s, cy - 3f * s);
        GdipClosePathFigure(top);
        GdipDrawPath(g, pen, top);
        GdipDeletePath(top);
        GdipDrawLine(g, pen, cx - 9f * s, cy + 2f * s, cx, cy + 7f * s);
        GdipDrawLine(g, pen, cx, cy + 7f * s, cx + 9f * s, cy + 2f * s);
        GdipDeletePen(pen);
    }

    private static void DrawClipboardIcon(IntPtr g, float cx, float cy, float s, uint color)
    {
        GdipCreatePen1(color, 1.6f * s, 2, out IntPtr pen);
        GdipSetPenLineJoin(pen, 2); GdipSetPenStartCap(pen, 2); GdipSetPenEndCap(pen, 2);
        GdipCreatePath(0, out IntPtr back);
        float bx = cx - 7.5f * s, by = cy - 8.5f * s, bw = 10f * s, bh = 12f * s;
        GdipAddPathLine(back, bx + bw, by + 3.2f * s, bx + bw, by);
        GdipAddPathLine(back, bx + bw, by, bx, by);
        GdipAddPathLine(back, bx, by, bx, by + bh);
        GdipAddPathLine(back, bx, by + bh, bx + 4.2f * s, by + bh);
        GdipDrawPath(g, pen, back);
        GdipDeletePath(back);
        GdipDrawRectangle(g, pen, cx - 2.6f * s, cy - 4.2f * s, 10f * s, 12.6f * s);
        GdipDeletePen(pen);
    }

    private static void DrawRawImage(IntPtr g, RawImage img, float x, float y, float w, float h)
    {
        GCHandle pin = GCHandle.Alloc(img.Bgra, GCHandleType.Pinned);
        try
        {
            GdipCreateBitmapFromScan0(img.Width, img.Height, img.Width * 4, 0x0026200A, pin.AddrOfPinnedObject(), out IntPtr bmp);
            if (bmp != IntPtr.Zero) { GdipDrawImageRect(g, bmp, x, y, w, h); GdipDisposeImage(bmp); }
        }
        finally { pin.Free(); }
    }

    private static void FillRoundRect(IntPtr g, float x, float y, float w, float h, float r, uint argb)
    {
        if (w <= 0 || h <= 0) return;
        r = Math.Min(r, Math.Min(w, h) * 0.5f);
        float d = r * 2f;
        GdipCreatePath(0, out IntPtr path);
        GdipAddPathArc(path, x, y, d, d, 180f, 90f);
        GdipAddPathArc(path, x + w - d, y, d, d, 270f, 90f);
        GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0f, 90f);
        GdipAddPathArc(path, x, y + h - d, d, d, 90f, 90f);
        GdipClosePathFigure(path);
        GdipCreateSolidFill(argb, out IntPtr brush);
        GdipFillPath(g, brush, path);
        GdipDeleteBrush(brush);
        GdipDeletePath(path);
    }

    private static void DrawText(IntPtr g, string text, IntPtr font, RECTF rect, uint argb, IntPtr format)
    {
        if (string.IsNullOrEmpty(text)) return;
        GdipCreateSolidFill(argb, out IntPtr brush);
        GdipDrawString(g, text, text.Length, font, ref rect, format, brush);
        GdipDeleteBrush(brush);
    }

    private static float MeasureTextWidth(IntPtr g, string text, IntPtr font)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        var layout = new RECTF(0, 0, 2000, 100);
        GdipMeasureString(g, text, text.Length, font, ref layout, IntPtr.Zero, out var box, out _, out _);
        return box.Width;
    }

    private static uint ParseArgb(string hex, uint fallback)
    {
        if (ColorMath.TryParseHex(hex, out byte r, out byte g, out byte b))
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        return fallback;
    }

    #endregion

    private void RunSearchAsync(string query, SpotlightCategory cat)
    {
        int ver = Interlocked.Increment(ref _searchVersion);
        var settings = _services.Settings;
        var clip = _services.ClipboardHistory.GetItems();

        Task.Run(() =>
        {
            var found = _services.SpotlightEngine.Search(query, cat, settings, clip, maxResults: 10);
            if (ver != Volatile.Read(ref _searchVersion)) return;

            var calc = found.FirstOrDefault(r => r.Category == SpotlightCategory.Calculator);
            var list = found.Where(r => r.Category != SpotlightCategory.Calculator).ToList();
            var icons = list.Select(r => !string.IsNullOrWhiteSpace(r.Path) ? ShellIconExtractor.GetIcon(r.Path) : null).ToList();

            if (ver != Volatile.Read(ref _searchVersion)) return;

            App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isVisible || _isClosing || !_isExpanded || ver != Volatile.Read(ref _searchVersion)) return;
                bool categoryOrEmptyChanged = _results.Count == 0 && list.Count > 0;
                _calcResult = calc;
                _results = list;
                _resultIcons = icons;
                _hoveredRow = -1;
                _selectedIndex = calc is null && list.Count > 0 ? 0 : -1;

                if (categoryOrEmptyChanged) _contentFade = 0.25f;

                int calcH = calc is not null ? CalcBannerHeightDip : 0;
                int rowsH = Math.Min(list.Count, MaxVisibleRows) * RowHeightDip;
                _targetHeightDip = HeaderHeightDip + 16 + calcH + (rowsH > 0 ? rowsH : (calc is null ? 40 : 0));
                _frameDirty = true;
                StartAnimTimer();
            });
        });
    }

    private void EnterExpanded(SpotlightCategory cat)
    {
        _isExpanded = true;
        _filter = cat;
        _contentFade = 0.15f;
        _selHighlightY = -1f;
        _targetHeightDip = Math.Max(_targetHeightDip, HeaderHeightDip + 108);
        _frameDirty = true;
        StartAnimTimer();
        RunSearchAsync(_query, _filter);
    }

    private void ReturnToIdle()
    {
        Interlocked.Increment(ref _searchVersion);
        _isExpanded = false;
        _filter = SpotlightCategory.All;
        _query = string.Empty;
        _calcResult = null;
        _results.Clear();
        _resultIcons.Clear();
        _selectedIndex = -1;
        _hoveredRow = -1;
        _selHighlightY = -1f;
        _selHighlightAlpha = 0f;
        _targetHeightDip = IdleHeightDip;
        _frameDirty = true;
        StartAnimTimer();
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_KILLFOCUS:
                if (_isVisible && !_isClosing && Environment.TickCount64 - _shownAtMs > 180)
                    HideSpotlight();
                return IntPtr.Zero;

            case WM_TIMER:
                int id = wParam.ToInt32();
                if (id == TIMER_CARET && _isVisible && !_isClosing)
                {
                    _caretVisible = !_caretVisible;
                    _frameDirty = true;
                    CommitLayeredFrame();
                }
                else if (id == TIMER_ANIM)
                {
                    OnAnimTick();
                }
                else if (id == TIMER_LIVE_BG)
                {
                    OnLiveBgTick();
                }
                return IntPtr.Zero;

            case WM_CHAR:
                if (!_isClosing) HandleChar((char)wParam.ToInt32());
                return IntPtr.Zero;

            case WM_KEYDOWN:
                if (!_isClosing) HandleKeyDown(wParam.ToInt32());
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                if (!_isClosing) HandleMouseMove((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                if (!_isClosing) HandleMouseDown((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleChar(char ch)
    {
        if (ch == '\r' || ch == '\n' || ch == '\x1b' || ch == '\t') return;

        if (ch == '\x16')
        {
            try
            {
                var dv = Clipboard.GetContent();
                if (dv.Contains(StandardDataFormats.Text))
                {
                    string txt = dv.GetTextAsync().AsTask().GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(txt))
                    {
                        _query += txt.Replace("\r", " ").Replace("\n", " ").Trim();
                        if (!_isExpanded) EnterExpanded(_filter);
                        else { _frameDirty = true; RunSearchAsync(_query, _filter); }
                    }
                }
            }
            catch { }
            return;
        }

        if (ch == '\b')
        {
            if (_query.Length > 0)
            {
                _query = _query[..^1];
                if (_query.Length == 0 && _filter == SpotlightCategory.All) ReturnToIdle();
                else { _frameDirty = true; CommitLayeredFrame(); RunSearchAsync(_query, _filter); }
            }
            else if (_filter != SpotlightCategory.All)
            {
                ReturnToIdle();
            }
            return;
        }

        if (!char.IsControl(ch))
        {
            _caretVisible = true;
            _query += ch;
            if (!_isExpanded) EnterExpanded(_filter);
            else { _frameDirty = true; CommitLayeredFrame(); RunSearchAsync(_query, _filter); }
        }
    }

    private void HandleKeyDown(int vk)
    {
        bool ctrl = (GetKeyState(0x11) & 0x8000) != 0;
        if (vk == 0x1B)
        {
            if (_isExpanded) ReturnToIdle();
            else HideSpotlight();
            return;
        }
        if (ctrl && vk is >= '1' and <= '4')
        {
            var cat = (SpotlightCategory)(vk - '0');
            if (_isExpanded && _filter == cat && string.IsNullOrEmpty(_query)) ReturnToIdle();
            else EnterExpanded(cat);
            return;
        }
        if (ctrl && vk == 'R' && _selectedIndex >= 0 && _selectedIndex < _results.Count)
        {
            string? path = _results[_selectedIndex].Path;
            if (!string.IsNullOrWhiteSpace(path))
            {
                HideSpotlight();
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); } catch { }
            }
            return;
        }
        if (vk == 0x28 && _isExpanded && _results.Count > 0)
        {
            _hoveredRow = -1;
            _selectedIndex = Math.Min(Math.Min(_results.Count, MaxVisibleRows) - 1, _selectedIndex + 1);
            StartAnimTimer();
            return;
        }
        if (vk == 0x26 && _isExpanded && _results.Count > 0)
        {
            _hoveredRow = -1;
            _selectedIndex = Math.Max(_calcResult is not null ? -1 : 0, _selectedIndex - 1);
            StartAnimTimer();
            return;
        }
        if (vk == 0x0D)
        {
            if (_selectedIndex >= 0 && _selectedIndex < _results.Count)
                ExecuteResult(_results[_selectedIndex]);
            else if (_calcResult is not null)
                ExecuteResult(_calcResult);
        }
    }

    private int HitTestRow(int mx, int my)
    {
        if (!_isExpanded) return -1;
        float s = (float)_dpiScale;
        float m = MarginDip * s;
        float yStart = m + (HeaderHeightDip + 6f + (_calcResult is not null ? CalcBannerHeightDip : 0)) * s;
        float rh = RowHeightDip * s;
        if (mx < m + 8f * s || mx > _winPxW - m - 8f * s || my < yStart) return -1;
        int idx = (int)((my - yStart) / rh);
        return idx >= 0 && idx < Math.Min(_results.Count, MaxVisibleRows) ? idx : -1;
    }

    private void HandleMouseMove(int mx, int my)
    {
        if (!_isExpanded) return;
        int r = HitTestRow(mx, my);
        if (r != _hoveredRow) { _hoveredRow = r; StartAnimTimer(); }
    }

    private void HandleMouseDown(int mx, int my)
    {
        if (!_isExpanded) return;
        float s = (float)_dpiScale;
        float m = MarginDip * s;
        if (_calcResult is not null && my >= m + (HeaderHeightDip + 6f) * s && my <= m + (HeaderHeightDip + 6f + CalcBannerHeightDip) * s)
        {
            ExecuteResult(_calcResult);
            return;
        }
        int r = HitTestRow(mx, my);
        if (r >= 0) ExecuteResult(_results[r]);
    }

    private void ExecuteResult(SpotlightResult r)
    {
        HideSpotlight();
        try
        {
            if (!string.IsNullOrWhiteSpace(r.CopyValue))
            {
                var dp = new DataPackage();
                dp.SetText(r.CopyValue);
                Clipboard.SetContent(dp);
                _services.RaiseStatus($"Copied: {r.Title}");
                return;
            }
            if (!string.IsNullOrWhiteSpace(r.Path))
            {
                Process.Start(new ProcessStartInfo(r.Path) { UseShellExecute = true });
                return;
            }
            if (!string.IsNullOrWhiteSpace(r.ActionId))
            {
                if (r.ActionId.StartsWith("WEB:", StringComparison.Ordinal))
                {
                    string q = Uri.EscapeDataString(r.ActionId["WEB:".Length..]);
                    Process.Start(new ProcessStartInfo($"https://www.google.com/search?q={q}") { UseShellExecute = true });
                    return;
                }
                switch (r.ActionId)
                {
                    case "NAV_FOLDERS": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("folders"); break;
                    case "NAV_SYSTEM": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("system"); break;
                    case "NAV_APPEARANCE": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("appearance"); break;
                    case "NAV_FONTS": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("fonts"); break;
                    case "NAV_UPDATES": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("updates"); break;
                    case "NAV_SETTINGS": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("settings"); break;
                    case "REFRESH_EXPLORER": Task.Run(() => _services.RefreshAllExplorerViews()); _services.RaiseStatus("Refreshed Explorer & Desktop."); break;
                    case "OPEN_WIN_SETTINGS": Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true }); break;
                    case "OPEN_TASK_MANAGER": Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); break;
                    case "OPEN_TERMINAL": Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true }); break;
                    case "EMPTY_RECYCLE_BIN": Task.Run(() => SHEmptyRecycleBin(IntPtr.Zero, null, 0x0001 | 0x0002 | 0x0004)); _services.RaiseStatus("Recycle Bin emptied."); break;
                    case "LOCK_PC": LockWorkStation(); break;
                }
            }
        }
        catch { }
    }

    private static RECT GetPrimaryWorkArea()
    {
        var r = new RECT();
        SystemParametersInfo(0x0030, 0, ref r, 0);
        return r;
    }

    private static double GetSystemDpiScale()
    {
        try { return GetDpiForSystem() / 96.0; }
        catch { return 1.0; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HideSpotlight(immediate: true);
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        foreach (var f in new[] { _fontSearch, _fontTitle, _fontSub, _fontTag, _fontCalcExpr, _fontCalcBig })
            if (f != IntPtr.Zero) GdipDeleteFont(f);
        if (_fontFamilyUi != IntPtr.Zero) GdipDeleteFontFamily(_fontFamilyUi);
        foreach (var sf in new[] { _sfLeft, _sfCenter, _sfRight })
            if (sf != IntPtr.Zero) GdipDeleteStringFormat(sf);
        if (_gdipToken != IntPtr.Zero) GdiplusShutdown(_gdipToken);
    }

    #region Win32 + GDI+ Interop

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SRCCOPY = 0x00CC0020;

    private const uint WM_KILLFOCUS = 0x0008;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct RECTF(float x, float y, float w, float h) { public float X = x, Y = y, Width = w, Height = h; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput { public uint GdiplusVersion; public IntPtr DebugEventCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr hInst, IntPtr lpCursorName);
    [DllImport("user32.dll")] private static extern short GetKeyState(int nVirtKey);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint act, uint p, ref RECT r, uint winIni);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hWnd, nint nIDEvent, uint uElapse, IntPtr lpTimerFunc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hWnd, nint uIDEvent);
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, int rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(IntPtr token);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipCreateFontFamilyFromName(string name, IntPtr fontCollection, out IntPtr fontFamily);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFontFamily(IntPtr fontFamily);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFont(IntPtr fontFamily, float emSize, int style, int unit, out IntPtr font);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFont(IntPtr font);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateStringFormat(int attr, int lang, out IntPtr format);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatAlign(IntPtr format, int align);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatLineAlign(IntPtr format, int align);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatTrimming(IntPtr format, int trimming);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteStringFormat(IntPtr format);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromScan0(int w, int h, int stride, int format, IntPtr scan0, out IntPtr bitmap);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(IntPtr image);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageGraphicsContext(IntPtr image, out IntPtr graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(IntPtr graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(IntPtr graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetTextRenderingHint(IntPtr graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPixelOffsetMode(IntPtr graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetClipRect(IntPtr graphics, float x, float y, float w, float h, int combineMode);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint color, out IntPtr brush);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(IntPtr brush);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint color, float width, int unit, out IntPtr pen);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(IntPtr pen);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPenStartCap(IntPtr pen, int cap);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPenEndCap(IntPtr pen, int cap);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPenLineJoin(IntPtr pen, int join);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawLine(IntPtr g, IntPtr pen, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawEllipse(IntPtr g, IntPtr pen, float x, float y, float w, float h);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawRectangle(IntPtr g, IntPtr pen, float x, float y, float w, float h);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int fillMode, out IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathLine(IntPtr path, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(IntPtr path, float x, float y, float w, float h, float startAngle, float sweepAngle);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(IntPtr g, IntPtr pen, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(IntPtr g, IntPtr brush, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRect(IntPtr g, IntPtr img, float x, float y, float w, float h);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(IntPtr g, string str, int len, IntPtr font, ref RECTF rect, IntPtr format, IntPtr brush);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipMeasureString(IntPtr g, string str, int len, IntPtr font, ref RECTF rect, IntPtr format, out RECTF box, out int chars, out int lines);

    #endregion
}
