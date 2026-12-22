using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.ApplicationModel.DataTransfer;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Spotlight;

namespace WindowsCustomizer.App;

/// <summary>
/// True per-pixel alpha (WS_EX_LAYERED + UpdateLayeredWindow) macOS Tahoe 26 Liquid Glass Spotlight.
/// ZERO WinUI grey rectangle bugs, ZERO jagged SetWindowRgn clipping!
/// - Captures the REAL desktop behind Spotlight via BitBlt right before showing
/// - Applies genuine Gaussian blur + SDF lens edge refraction + Fresnel specular rim + soft drop shadows
/// - Idle state: 5 genuinely SEPARATE floating glass islands (search pill + 4 circles) with 100% open gaps
/// - Expanded state: single unified frosted Liquid Glass card with dynamic header icon, ghost pill,
///   real native SHGetFileInfoW icons, inline Calculator card, and full Unicode (Ukrainian/English) typing!
/// </summary>
public sealed class NativeGlassSpotlight : IDisposable
{
    private const int MarginDip = 18;           // transparent padding for soft natural drop shadows
    private const int ContentWidthDip = 674;
    private const int IdleHeightDip = 56;
    private const int PillWidthDip = 410;
    private const int CircleSizeDip = 56;
    private const int CircleGapDip = 10;
    private const int HeaderHeightDip = 58;
    private const int RowHeightDip = 54;
    private const int MaxVisibleRows = 6;
    private const int CalcBannerHeightDip = 68;

    private readonly AppServices _services;
    private readonly WndProcDelegate _wndProc;
    private readonly IntPtr _gdipToken;
    private IntPtr _hwnd;
    private bool _disposed;
    private bool _isVisible;
    private bool _isExpanded;
    private bool _isDark;
    private bool _caretVisible = true;
    private long _shownAtMs;
    private int _hoveredCircle = -1;
    private int _hoveredRow = -1;
    private int _selectedIndex = -1;
    private int _searchVersion;

    private string _query = string.Empty;
    private SpotlightCategory _filter = SpotlightCategory.All;
    private SpotlightResult? _calcResult;
    private List<SpotlightResult> _results = new();
    private List<RawImage?> _resultIcons = new();

    // Screen capture cache for genuine live desktop blur & refraction
    private double _dpiScale = 1.0;
    private int _winX, _winY, _winPxW, _winPxH;
    private int _capPxW, _capPxH;
    private float[]? _blurredBg;   // premultiplied RGBA float [0..1] (width=_capPxW, height=_capPxH)
    private float[]? _sharpBg;     // premultiplied RGBA float [0..1]
    private float _avgBgLum = 0.5f;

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

        // Prefer Segoe UI Variable Text, fallback to Segoe UI
        if (GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out _fontFamilyUi) != 0)
            GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out _fontFamilyUi);

        GdipCreateFont(_fontFamilyUi, 19f, 0 /* Regular */, 2 /* UnitPixel */, out _fontSearch);
        GdipCreateFont(_fontFamilyUi, 14f, 0 /* Regular */, 2, out _fontTitle);
        GdipCreateFont(_fontFamilyUi, 11.5f, 0, 2, out _fontSub);
        GdipCreateFont(_fontFamilyUi, 11f, 0, 2, out _fontTag);
        GdipCreateFont(_fontFamilyUi, 13f, 0, 2, out _fontCalcExpr);
        GdipCreateFont(_fontFamilyUi, 29f, 1 /* Bold/Semi */, 2, out _fontCalcBig);

        GdipCreateStringFormat(0, 0, out _sfLeft);
        GdipSetStringFormatLineAlign(_sfLeft, 1 /* Center */);
        GdipSetStringFormatTrimming(_sfLeft, 3 /* EllipsisCharacter */);

        GdipCreateStringFormat(0, 0, out _sfCenter);
        GdipSetStringFormatAlign(_sfCenter, 1 /* Center */);
        GdipSetStringFormatLineAlign(_sfCenter, 1 /* Center */);

        GdipCreateStringFormat(0, 0, out _sfRight);
        GdipSetStringFormatAlign(_sfRight, 2 /* Far */);
        GdipSetStringFormatLineAlign(_sfRight, 1 /* Center */);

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
            hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512 /* IDC_ARROW */),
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
    }

    public void Toggle()
    {
        if (_isVisible) HideSpotlight();
        else ShowSpotlight();
    }

    public void ShowSpotlight()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        // Compute monitor & DPI scale
        var mon = GetPrimaryWorkArea();
        _dpiScale = GetSystemDpiScale();

        int maxWinH = (int)Math.Round((HeaderHeightDip + 20 + CalcBannerHeightDip + MaxVisibleRows * RowHeightDip + MarginDip * 2) * _dpiScale);
        _capPxW = (int)Math.Round((ContentWidthDip + MarginDip * 2) * _dpiScale);
        _capPxH = maxWinH;

        _winX = mon.Left + (mon.Right - mon.Left - _capPxW) / 2;
        _winY = mon.Top + (int)((mon.Bottom - mon.Top) * 0.21) - (int)Math.Round(MarginDip * _dpiScale);

        // Capture real desktop wallpaper / windows behind Spotlight BEFORE showing!
        CaptureAndBlurBackdrop(_winX, _winY, _capPxW, _capPxH);

        // Match app theme preference (or auto-adapt to real wallpaper brightness on System!)
        _isDark = _services.Settings.Theme switch
        {
            AppThemePreference.Light => false,
            AppThemePreference.Dark => true,
            _ => _avgBgLum < 0.48f
        };

        _query = string.Empty;
        _filter = SpotlightCategory.All;
        _isExpanded = false;
        _calcResult = null;
        _results.Clear();
        _resultIcons.Clear();
        _hoveredCircle = -1;
        _hoveredRow = -1;
        _selectedIndex = -1;
        _caretVisible = true;

        _winPxW = _capPxW;
        _winPxH = (int)Math.Round((IdleHeightDip + MarginDip * 2) * _dpiScale);

        RenderAndCommitFrame();

        _shownAtMs = Environment.TickCount64;
        _isVisible = true;
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        SetFocus(_hwnd);
        SetTimer(_hwnd, 1 /* caret blink */, 530, IntPtr.Zero);
    }

    public void HideSpotlight()
    {
        if (!_isVisible) return;
        _isVisible = false;
        KillTimer(_hwnd, 1);
        ShowWindow(_hwnd, SW_HIDE);
        _sharpBg = null;
        _blurredBg = null;
    }

    private void CaptureAndBlurBackdrop(int sx, int sy, int w, int h)
    {
        try
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBmp = CreateCompatibleBitmap(screenDc, w, h);
            IntPtr oldBmp = SelectObject(memDc, hBmp);
            try
            {
                BitBlt(memDc, 0, 0, w, h, screenDc, sx, sy, SRCCOPY);

                var bmi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                };
                byte[] bytes = new byte[w * h * 4];
                GetDIBits(memDc, hBmp, 0, (uint)h, bytes, ref bmi, 0);

                // Downscale 2x for ultra-fast smooth Gaussian blur (~1.5 ms!)
                int bw = Math.Max(1, w / 2);
                int bh = Math.Max(1, h / 2);
                float[] sharp = new float[w * h * 4];
                float[] small = new float[bw * bh * 4];
                double lumSum = 0;
                int lumCount = 0;

                for (int y = 0; y < h; y++)
                {
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = (row + x) * 4;
                        float b = bytes[i] / 255f;
                        float g = bytes[i + 1] / 255f;
                        float r = bytes[i + 2] / 255f;
                        sharp[i] = r;
                        sharp[i + 1] = g;
                        sharp[i + 2] = b;
                        sharp[i + 3] = 1f;

                        if ((x & 7) == 0 && (y & 7) == 0 && y < h / 4)
                        {
                            lumSum += r * 0.2126 + g * 0.7152 + b * 0.0722;
                            lumCount++;
                        }
                    }
                }

                for (int y = 0; y < bh; y++)
                {
                    int sy2 = Math.Min(h - 1, y * 2);
                    for (int x = 0; x < bw; x++)
                    {
                        int sx2 = Math.Min(w - 1, x * 2);
                        int si = (sy2 * w + sx2) * 4;
                        int di = (y * bw + x) * 4;
                        small[di] = sharp[si];
                        small[di + 1] = sharp[si + 1];
                        small[di + 2] = sharp[si + 2];
                        small[di + 3] = 1f;
                    }
                }

                float[] blurredSmall = SignedDistanceField.GaussianBlurRgbaPremul(small, bw, bh, 9.5f);

                // Upsample back smoothly
                float[] blurredFull = new float[w * h * 4];
                for (int y = 0; y < h; y++)
                {
                    float fy = (y * (bh - 1f)) / Math.Max(1, h - 1);
                    int y0 = (int)fy;
                    int y1 = Math.Min(bh - 1, y0 + 1);
                    float ty = fy - y0;
                    for (int x = 0; x < w; x++)
                    {
                        float fx = (x * (bw - 1f)) / Math.Max(1, w - 1);
                        int x0 = (int)fx;
                        int x1 = Math.Min(bw - 1, x0 + 1);
                        float tx = fx - x0;

                        int i00 = (y0 * bw + x0) * 4;
                        int i10 = (y0 * bw + x1) * 4;
                        int i01 = (y1 * bw + x0) * 4;
                        int i11 = (y1 * bw + x1) * 4;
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

                _sharpBg = sharp;
                _blurredBg = blurredFull;
                _avgBgLum = lumCount > 0 ? (float)(lumSum / lumCount) : 0.5f;
            }
            finally
            {
                SelectObject(memDc, oldBmp);
                DeleteObject(hBmp);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
        catch
        {
            _sharpBg = null;
            _blurredBg = null;
        }
    }

    private void RenderAndCommitFrame()
    {
        int w = _winPxW;
        int h = _winPxH;
        float s = (float)_dpiScale;

        byte[] bgra = RenderFrameBgra(w, h, s, _sharpBg, _blurredBg, _capPxW, _capPxH);

        // Commit true 32-bit per-pixel premultiplied BGRA via UpdateLayeredWindow
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = IntPtr.Zero;
        IntPtr oldBmp = IntPtr.Zero;
        try
        {
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            hBmp = CreateDIBSection(memDc, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (hBmp == IntPtr.Zero || bitsPtr == IntPtr.Zero) return;

            Marshal.Copy(bgra, 0, bitsPtr, bgra.Length);
            oldBmp = SelectObject(memDc, hBmp);

            var ptDst = new POINT { X = _winX, Y = _winY };
            var size = new SIZE { cx = w, cy = h };
            var ptSrc = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION { BlendOp = 0 /* AC_SRC_OVER */, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };

            UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, memDc, ref ptSrc, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        finally
        {
            if (oldBmp != IntPtr.Zero) SelectObject(memDc, oldBmp);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// Renders the complete premultiplied BGRA frame (usable directly by UpdateLayeredWindow AND for PNG self-preview!).
    /// </summary>
    internal byte[] RenderFrameBgra(int w, int h, float s, float[]? sharpBg, float[]? blurredBg, int bgW, int bgH)
    {
        byte[] pixels = new byte[w * h * 4]; // premultiplied BGRA (initially 100% transparent!)
        float margin = MarginDip * s;

        if (!_isExpanded)
        {
            // ── IDLE: 5 genuinely SEPARATE floating Liquid Glass islands! ──
            float pillW = PillWidthDip * s;
            float pillH = IdleHeightDip * s;
            float r = pillH * 0.5f;
            PaintGlassRoundedRect(pixels, w, h, margin, margin, pillW, pillH, r, s, sharpBg, blurredBg, bgW, bgH, isHovered: false);

            float circ = CircleSizeDip * s;
            float gap = CircleGapDip * s;
            float curX = margin + pillW + gap;
            for (int i = 0; i < 4; i++)
            {
                PaintGlassRoundedRect(pixels, w, h, curX, margin, circ, circ, circ * 0.5f, s, sharpBg, blurredBg, bgW, bgH, isHovered: _hoveredCircle == i);
                curX += circ + gap;
            }
        }
        else
        {
            // ── EXPANDED: Single unified frosted Liquid Glass card! ──
            float cardW = ContentWidthDip * s;
            float cardH = h - margin * 2;
            PaintGlassRoundedRect(pixels, w, h, margin, margin, cardW, cardH, 26f * s, s, sharpBg, blurredBg, bgW, bgH, isHovered: false);
        }

        // Now paint ultra-crisp anti-aliased vector icons, text, ghost chip, caret & real native icons via GDI+!
        IntPtr hBitmap = IntPtr.Zero;
        GCHandle pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            int stride = w * 4;
            GdipCreateBitmapFromScan0(w, h, stride, 0x000E200B /* PixelFormat32bppPARGB */, pinned.AddrOfPinnedObject(), out hBitmap);
            GdipGetImageGraphicsContext(hBitmap, out IntPtr g);
            try
            {
                GdipSetSmoothingMode(g, 4 /* AntiAlias */);
                GdipSetTextRenderingHint(g, 4 /* AntiAliasGridFit */);
                GdipSetPixelOffsetMode(g, 4 /* Half */);

                uint colPrimary = _isDark ? 0xF5FFFFFFu : 0xEA20232Au;
                uint colSecondary = _isDark ? 0xB8DCE6F5u : 0xB0525662u;
                uint colPlaceholder = _isDark ? 0x8CD0DCF0u : 0x90646874u;
                uint colDivider = _isDark ? 0x2CFFFFFFu : 0x22000000u;
                uint colChipBg = _isDark ? 0x2EFFFFFFu : 0x1A000000u;
                uint colSelBg = _isDark ? 0x2EFFFFFFu : 0x1C000000u;

                if (!_isExpanded)
                {
                    DrawIdleContent(g, margin, s, colPrimary, colSecondary, colPlaceholder);
                }
                else
                {
                    DrawExpandedContent(g, margin, ContentWidthDip * s, h - margin * 2, s, colPrimary, colSecondary, colPlaceholder, colDivider, colChipBg, colSelBg);
                }
            }
            finally
            {
                GdipDeleteGraphics(g);
            }
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) GdipDisposeImage(hBitmap);
            pinned.Free();
        }

        return pixels;
    }

    private void PaintGlassRoundedRect(
        byte[] dst, int dstW, int dstH,
        float x0, float y0, float rw, float rh, float radius, float s,
        float[]? sharpBg, float[]? blurredBg, int bgW, int bgH, bool isHovered)
    {
        float cx = x0 + rw * 0.5f;
        float cy = y0 + rh * 0.5f;
        float hx = rw * 0.5f - radius;
        float hy = rh * 0.5f - radius;

        float shadowPad = 16f * s;
        int minX = Math.Max(0, (int)MathF.Floor(x0 - shadowPad));
        int minY = Math.Max(0, (int)MathF.Floor(y0 - shadowPad));
        int maxX = Math.Min(dstW - 1, (int)MathF.Ceiling(x0 + rw + shadowPad));
        int maxY = Math.Min(dstH - 1, (int)MathF.Ceiling(y0 + rh + shadowPad));

        float tintR = _isDark ? 0.06f : 1.00f;
        float tintG = _isDark ? 0.08f : 0.99f;
        float tintB = _isDark ? 0.13f : 0.98f;
        float tintAmt = _isDark ? (isHovered ? 0.34f : 0.24f) : (isHovered ? 0.64f : 0.50f);

        float bevelW = 11f * s;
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

                int pi = (row + x) * 4;

                // Seamless soft floating shadow outside & right under the anti-aliased glass rim
                if (sdf > -1.4f * s)
                {
                    float sdy = y - (cy + 4.5f * s);
                    float sdx = MathF.Abs(x - cx) - hx;
                    float sdy2 = MathF.Abs(sdy) - hy;
                    float sox = MathF.Max(sdx, 0f);
                    float soy = MathF.Max(sdy2, 0f);
                    float ssdf = MathF.Sqrt(sox * sox + soy * soy) + MathF.Min(MathF.Max(sdx, sdy2), 0f) - radius;
                    if (ssdf > -2f * s && ssdf < 15f * s)
                    {
                        float sdPos = MathF.Max(ssdf, 0f);
                        float sh = MathF.Exp(-sdPos * sdPos / (2f * (5.6f * s) * (5.6f * s))) * (_isDark ? 0.44f : 0.25f);
                        float oldA = dst[pi + 3] / 255f;
                        float newA = sh + oldA * (1f - sh);
                        if (newA > oldA)
                        {
                            dst[pi + 3] = (byte)Math.Clamp((int)MathF.Round(newA * 255f), 0, 255);
                        }
                    }
                }
                if (sdf > 0.6f) continue;

                // Crisp anti-aliased edge coverage
                float cov = ColorMath.Clamp01(0.5f - sdf / 1.15f);
                if (cov <= 0.002f) continue;

                // Unit outward SDF normal for authentic Liquid Glass rim refraction + specular highlight!
                float nx = 0f, ny = 0f;
                if (ox > 0f || oy > 0f)
                {
                    float len = MathF.Sqrt(ox * ox + oy * oy);
                    nx = MathF.Sign(x - cx) * (ox / len);
                    ny = MathF.Sign(y - cy) * (oy / len);
                }
                else if (dx > dy) nx = MathF.Sign(x - cx);
                else ny = MathF.Sign(y - cy);

                float dIn = -sdf;
                float u = ColorMath.Clamp01(1f - dIn / bevelW);
                float lens = u * u;

                float rBg, gBg, bBg;
                if (blurredBg is not null && sharpBg is not null && x < bgW && y < bgH)
                {
                    // Optical edge refraction + delicate chromatic dispersion along the glass lip
                    float disp = refrPx * lens;
                    int sRx = Math.Clamp((int)MathF.Round(x - nx * disp * 1.12f), 0, bgW - 1);
                    int sRy = Math.Clamp((int)MathF.Round(y - ny * disp * 1.12f), 0, bgH - 1);
                    int sGx = Math.Clamp((int)MathF.Round(x - nx * disp), 0, bgW - 1);
                    int sGy = Math.Clamp((int)MathF.Round(y - ny * disp), 0, bgH - 1);
                    int sBx = Math.Clamp((int)MathF.Round(x - nx * disp * 0.88f), 0, bgW - 1);
                    int sBy = Math.Clamp((int)MathF.Round(y - ny * disp * 0.88f), 0, bgH - 1);

                    int biR = (sRy * bgW + sRx) * 4;
                    int biG = (sGy * bgW + sGx) * 4;
                    int biB = (sBy * bgW + sBx) * 4;
                    float edgeSharpMix = lens * 0.30f;
                    rBg = blurredBg[biR] * (1f - edgeSharpMix) + sharpBg[biR] * edgeSharpMix;
                    gBg = blurredBg[biG + 1] * (1f - edgeSharpMix) + sharpBg[biG + 1] * edgeSharpMix;
                    bBg = blurredBg[biB + 2] * (1f - edgeSharpMix) + sharpBg[biB + 2] * edgeSharpMix;
                }
                else
                {
                    rBg = tintR; gBg = tintG; bBg = tintB;
                }

                // Luminous Apple Liquid Glass tint mix
                float cr = rBg * (1f - tintAmt) + tintR * tintAmt;
                float cg = gBg * (1f - tintAmt) + tintG * tintAmt;
                float cb = bBg * (1f - tintAmt) + tintB * tintAmt;

                // Subtle top-to-bottom internal sheen
                float vGrad = (y - y0) / MathF.Max(1f, rh);
                float sheen = (1f - vGrad) * (_isDark ? 0.06f : 0.08f);
                cr += sheen; cg += sheen; cb += sheen;

                // Razor-thin delicate Apple Liquid Glass specular rim (never thick white!)
                float edgeBand = ColorMath.Clamp01(1f - dIn / (1.25f * s));
                float lightDot = nx * (-0.55f) + ny * (-0.83f);
                float rimSpec = edgeBand * (_isDark
                    ? (0.14f + 0.42f * MathF.Max(lightDot, 0f) + 0.18f * MathF.Max(-lightDot, 0f))
                    : (0.24f + 0.40f * MathF.Max(lightDot, 0f) + 0.16f * MathF.Max(-lightDot, 0f)));

                // Whisper-soft internal meniscus glow along glass curve
                float innerGlow = MathF.Exp(-MathF.Pow((dIn - 2.2f * s) / (2.2f * s), 2f)) * (_isDark ? 0.045f : 0.055f);

                cr = ColorMath.Clamp01(cr + rimSpec + innerGlow);
                cg = ColorMath.Clamp01(cg + rimSpec + innerGlow);
                cb = ColorMath.Clamp01(cb + rimSpec + innerGlow);

                // Alpha composite premultiplied onto pixels buffer
                float outA = cov;
                float invA = 1f - outA;
                float dB = dst[pi] / 255f;
                float dG = dst[pi + 1] / 255f;
                float dR = dst[pi + 2] / 255f;
                float dA = dst[pi + 3] / 255f;

                dst[pi] = (byte)Math.Clamp((int)MathF.Round((cb * outA + dB * invA) * 255f), 0, 255);
                dst[pi + 1] = (byte)Math.Clamp((int)MathF.Round((cg * outA + dG * invA) * 255f), 0, 255);
                dst[pi + 2] = (byte)Math.Clamp((int)MathF.Round((cr * outA + dR * invA) * 255f), 0, 255);
                dst[pi + 3] = (byte)Math.Clamp((int)MathF.Round((outA + dA * invA) * 255f), 0, 255);
            }
        }
    }

    private void DrawIdleContent(IntPtr g, float m, float s, uint colPrimary, uint colSecondary, uint colPlaceholder)
    {
        float pillH = IdleHeightDip * s;
        float cy = m + pillH * 0.5f;

        // Clean thin vector magnifying glass
        DrawMagnifierIcon(g, m + 28f * s, cy, 7.5f * s, s, colSecondary);

        // Placeholder text "Spotlight Search" with crisp breathing room from caret
        string ph = Localizer.T("spot_placeholder").TrimEnd('…', '.');
        var textRect = new RECTF(m + 50f * s, m, (PillWidthDip - 66f) * s, pillH);
        DrawText(g, ph, _fontSearch, textRect, colPlaceholder, _sfLeft);

        // Blinking caret right before placeholder (exact match to Screenshots 1 & 2!)
        if (_caretVisible)
        {
            GdipCreatePen1(colPrimary, 1.8f * s, 2, out IntPtr pen);
            GdipDrawLine(g, pen, m + 46f * s, cy - 11f * s, m + 46f * s, cy + 11f * s);
            GdipDeletePen(pen);
        }

        // 4 Separate circular Tahoe icons: Apps, Files, Actions (layers), Clipboard (sheets)
        float circ = CircleSizeDip * s;
        float gap = CircleGapDip * s;
        float curX = m + PillWidthDip * s + gap;
        for (int i = 0; i < 4; i++)
        {
            float icx = curX + circ * 0.5f;
            float icy = m + circ * 0.5f;
            switch (i)
            {
                case 0: DrawAppsIcon(g, icx, icy, s, colSecondary); break;
                case 1: DrawFolderIcon(g, icx, icy, s, colSecondary); break;
                case 2: DrawLayersIcon(g, icx, icy, s, colSecondary); break;
                case 3: DrawClipboardIcon(g, icx, icy, s, colSecondary); break;
            }
            curX += circ + gap;
        }
    }

    private void DrawExpandedContent(
        IntPtr g, float m, float cardW, float cardH, float s,
        uint colPrimary, uint colSecondary, uint colPlaceholder, uint colDivider, uint colChipBg, uint colSelBg)
    {
        float hdrH = HeaderHeightDip * s;
        float cy = m + hdrH * 0.5f;

        // Dynamic leading icon matching active mode (Screenshot 5 = layers icon in header!)
        switch (_filter)
        {
            case SpotlightCategory.Apps: DrawAppsIcon(g, m + 29f * s, cy, s, colSecondary); break;
            case SpotlightCategory.Files: DrawFolderIcon(g, m + 29f * s, cy, s, colSecondary); break;
            case SpotlightCategory.Actions: DrawLayersIcon(g, m + 29f * s, cy, s, colSecondary); break;
            case SpotlightCategory.Clipboard: DrawClipboardIcon(g, m + 29f * s, cy, s, colSecondary); break;
            default: DrawMagnifierIcon(g, m + 29f * s, cy, 7.5f * s, s, colSecondary); break;
        }

        float textX = m + 50f * s;

        // Active category chip (mirrors "[Safari]" pill in Screenshot 4)
        if (_filter != SpotlightCategory.All)
        {
            string chipLabel = _filter switch
            {
                SpotlightCategory.Apps => Localizer.T("spot_cat_apps"),
                SpotlightCategory.Files => Localizer.T("spot_cat_files"),
                SpotlightCategory.Actions => Localizer.T("spot_cat_actions"),
                _ => Localizer.T("spot_cat_clip")
            };
            float chipW = MeasureTextWidth(g, chipLabel, _fontTag) + 18f * s;
            float chipH = 26f * s;
            FillRoundRect(g, textX, cy - chipH * 0.5f, chipW, chipH, 8f * s, colChipBg);
            DrawText(g, chipLabel, _fontTag, new RECTF(textX, cy - chipH * 0.5f, chipW, chipH), colPrimary, _sfCenter);
            textX += chipW + 10f * s;
        }

        // Typed query text + blinking caret
        string displayQuery = _query;
        if (string.IsNullOrEmpty(displayQuery))
        {
            string ph = Localizer.T("spot_placeholder").TrimEnd('…', '.');
            DrawText(g, ph, _fontSearch, new RECTF(textX, m, cardW - (textX - m) - 24f * s, hdrH), colPlaceholder, _sfLeft);
            if (_caretVisible)
            {
                GdipCreatePen1(colPrimary, 1.8f * s, 2, out IntPtr pen);
                GdipDrawLine(g, pen, textX, cy - 11f * s, textX, cy + 11f * s);
                GdipDeletePen(pen);
            }
        }
        else
        {
            float qW = MeasureTextWidth(g, displayQuery, _fontSearch);
            DrawText(g, displayQuery, _fontSearch, new RECTF(textX, m, Math.Min(qW + 14f * s, cardW * 0.58f), hdrH), colPrimary, _sfLeft);
            float caretX = textX + Math.Min(qW + 2f * s, cardW * 0.58f);
            if (_caretVisible)
            {
                GdipCreatePen1(colPrimary, 1.8f * s, 2, out IntPtr pen);
                GdipDrawLine(g, pen, caretX, cy - 11f * s, caretX, cy + 11f * s);
                GdipDeletePen(pen);
            }

            // Inline ghost suggestion pill (matches "— Make Archive" in Screenshot 5!)
            var top = _results.FirstOrDefault();
            if (top is not null && _calcResult is null)
            {
                string ghost = $"— {top.Title}";
                float gx = caretX + 10f * s;
                float availW = (m + cardW - 22f * s) - gx;
                if (availW > 70f * s)
                {
                    float gw = Math.Min(MeasureTextWidth(g, ghost, _fontSub) + 20f * s, availW);
                    float gh = 26f * s;
                    FillRoundRect(g, gx, cy - gh * 0.5f, gw, gh, 13f * s, colChipBg);
                    DrawText(g, ghost, _fontSub, new RECTF(gx + 8f * s, cy - gh * 0.5f, gw - 16f * s, gh), colSecondary, _sfLeft);
                }
            }
        }

        // Hairline divider
        GdipCreatePen1(colDivider, 1f, 2, out IntPtr divPen);
        GdipDrawLine(g, divPen, m + 18f * s, m + hdrH, m + cardW - 18f * s, m + hdrH);
        GdipDeletePen(divPen);

        float yCursor = m + hdrH + 8f * s;

        // Inline Apple Calculator card
        if (_calcResult is not null)
        {
            float bx = m + 12f * s;
            float bw = cardW - 24f * s;
            float bh = CalcBannerHeightDip * s - 8f * s;
            FillRoundRect(g, bx, yCursor, bw, bh, 14f * s, colSelBg);
            DrawText(g, _calcResult.PreviewDetail ?? _query, _fontCalcExpr, new RECTF(bx + 16f * s, yCursor + 8f * s, bw * 0.55f, 22f * s), colSecondary, _sfLeft);
            DrawText(g, Localizer.T("spot_calc_sub"), _fontTag, new RECTF(bx + 16f * s, yCursor + 30f * s, bw * 0.55f, 18f * s), colPlaceholder, _sfLeft);
            DrawText(g, _calcResult.Title, _fontCalcBig, new RECTF(bx + bw * 0.4f, yCursor, bw * 0.6f - 18f * s, bh), colPrimary, _sfRight);
            yCursor += CalcBannerHeightDip * s;
        }

        // Crisp 2-line result rows with real native icons + subtle right tag pill (Screenshots 4 & 5!)
        int count = Math.Min(_results.Count, MaxVisibleRows);
        for (int i = 0; i < count; i++)
        {
            var r = _results[i];
            float rx = m + 10f * s;
            float rw = cardW - 20f * s;
            float rh = RowHeightDip * s;

            if (i == _selectedIndex || i == _hoveredRow)
            {
                FillRoundRect(g, rx, yCursor, rw, rh - 2f * s, 12f * s, colSelBg);
            }

            // Icon (real SHGetFileInfoW icon when available, crisp colored rounded glyph otherwise)
            float iconSize = 30f * s;
            float ix = rx + 12f * s;
            float iy = yCursor + (rh - 2f * s - iconSize) * 0.5f;
            RawImage? native = i < _resultIcons.Count ? _resultIcons[i] : null;
            if (native is not null)
            {
                DrawRawImage(g, native, ix, iy, iconSize, iconSize);
            }
            else
            {
                uint badgeCol = ParseArgb(r.BadgeColorHex, 0xFF0A84FFu);
                FillRoundRect(g, ix, iy, iconSize, iconSize, 8f * s, badgeCol);
                float icx = ix + iconSize * 0.5f;
                float icy = iy + iconSize * 0.5f;
                switch (r.Category)
                {
                    case SpotlightCategory.Apps: DrawAppsIcon(g, icx, icy, s * 0.72f, 0xFFFFFFFFu); break;
                    case SpotlightCategory.Files: DrawFolderIcon(g, icx, icy, s * 0.72f, 0xFFFFFFFFu); break;
                    case SpotlightCategory.Actions: DrawLayersIcon(g, icx, icy, s * 0.72f, 0xFFFFFFFFu); break;
                    case SpotlightCategory.Clipboard: DrawClipboardIcon(g, icx, icy, s * 0.72f, 0xFFFFFFFFu); break;
                    default: DrawMagnifierIcon(g, icx, icy, 5.5f * s, s * 0.85f, 0xFFFFFFFFu); break;
                }
            }

            // Right-side subtle pill badge
            string tagText = r.Category switch
            {
                SpotlightCategory.Apps => "App",
                SpotlightCategory.Files => r.MetaLine ?? "File",
                SpotlightCategory.Actions => "Action",
                SpotlightCategory.Clipboard => "Copy",
                SpotlightCategory.Web => "Web",
                _ => string.Empty
            };
            float rightReserve = 16f * s;
            if (!string.IsNullOrEmpty(tagText))
            {
                float tw = MeasureTextWidth(g, tagText, _fontTag) + 16f * s;
                float th = 22f * s;
                float tx = rx + rw - tw - 12f * s;
                float ty = yCursor + (rh - 2f * s - th) * 0.5f;
                FillRoundRect(g, tx, ty, tw, th, 7f * s, colChipBg);
                DrawText(g, tagText, _fontTag, new RECTF(tx, ty, tw, th), colSecondary, _sfCenter);
                rightReserve = tw + 26f * s;
            }

            float tx0 = ix + iconSize + 12f * s;
            float tAvail = rw - (tx0 - rx) - rightReserve;
            DrawText(g, r.Title, _fontTitle, new RECTF(tx0, yCursor + 7f * s, tAvail, 20f * s), colPrimary, _sfLeft);
            DrawText(g, r.Subtitle, _fontSub, new RECTF(tx0, yCursor + 27f * s, tAvail, 17f * s), colSecondary, _sfLeft);

            yCursor += rh;
        }
    }

    #region Crisp Vector Icons (matching macOS Tahoe 26 SF Symbols line weight)

    private static void DrawMagnifierIcon(IntPtr g, float cx, float cy, float r, float s, uint color)
    {
        GdipCreatePen1(color, 1.85f * s, 2, out IntPtr pen);
        GdipSetPenStartCap(pen, 2 /* Round */);
        GdipSetPenEndCap(pen, 2);
        GdipDrawEllipse(g, pen, cx - r - 1f * s, cy - r - 1f * s, r * 2f, r * 2f);
        GdipDrawLine(g, pen, cx + r * 0.58f - 1f * s, cy + r * 0.58f - 1f * s, cx + r * 1.32f, cy + r * 1.32f);
        GdipDeletePen(pen);
    }

    private static void DrawAppsIcon(IntPtr g, float cx, float cy, float s, uint color)
    {
        // Stylized App Store / Applications "A" triad matching Screenshots 1 & 2!
        GdipCreatePen1(color, 1.75f * s, 2, out IntPtr pen);
        GdipSetPenStartCap(pen, 2);
        GdipSetPenEndCap(pen, 2);
        GdipDrawLine(g, pen, cx - 7.5f * s, cy + 7.5f * s, cx + 1.5f * s, cy - 8.5f * s);
        GdipDrawLine(g, pen, cx + 7.5f * s, cy + 7.5f * s, cx - 1.5f * s, cy - 8.5f * s);
        GdipDrawLine(g, pen, cx - 9f * s, cy + 3.2f * s, cx + 9f * s, cy + 3.2f * s);
        GdipDeletePen(pen);
    }

    private static void DrawFolderIcon(IntPtr g, float cx, float cy, float s, uint color)
    {
        GdipCreatePen1(color, 1.65f * s, 2, out IntPtr pen);
        GdipSetPenLineJoin(pen, 2 /* Round */);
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
        // Stacked diamond layers matching Tahoe Actions icon (Screenshots 1, 2, 5!)
        GdipCreatePen1(color, 1.65f * s, 2, out IntPtr pen);
        GdipSetPenLineJoin(pen, 2);
        GdipSetPenStartCap(pen, 2);
        GdipSetPenEndCap(pen, 2);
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
        // Clean stacked sheets matching Tahoe Clipboard icon (non-overlapping back corner!)
        GdipCreatePen1(color, 1.6f * s, 2, out IntPtr pen);
        GdipSetPenLineJoin(pen, 2);
        GdipSetPenStartCap(pen, 2);
        GdipSetPenEndCap(pen, 2);
        // Back sheet (open right/bottom where front sheet overlaps)
        GdipCreatePath(0, out IntPtr back);
        float bx = cx - 7.5f * s, by = cy - 8.5f * s, bw = 10f * s, bh = 12f * s;
        GdipAddPathLine(back, bx + bw, by + 3.2f * s, bx + bw, by);
        GdipAddPathLine(back, bx + bw, by, bx, by);
        GdipAddPathLine(back, bx, by, bx, by + bh);
        GdipAddPathLine(back, bx, by + bh, bx + 4.2f * s, by + bh);
        GdipDrawPath(g, pen, back);
        GdipDeletePath(back);
        // Front sheet
        GdipDrawRectangle(g, pen, cx - 2.6f * s, cy - 4.2f * s, 10f * s, 12.6f * s);
        GdipDeletePen(pen);
    }

    private static void DrawRawImage(IntPtr g, RawImage img, float x, float y, float w, float h)
    {
        GCHandle pin = GCHandle.Alloc(img.Bgra, GCHandleType.Pinned);
        try
        {
            GdipCreateBitmapFromScan0(img.Width, img.Height, img.Width * 4, 0x0026200A /* PixelFormat32bppARGB */, pin.AddrOfPinnedObject(), out IntPtr bmp);
            if (bmp != IntPtr.Zero)
            {
                GdipDrawImageRect(g, bmp, x, y, w, h);
                GdipDisposeImage(bmp);
            }
        }
        finally { pin.Free(); }
    }

    private static void FillRoundRect(IntPtr g, float x, float y, float w, float h, float r, uint argb)
    {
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
                if (!_isVisible || !_isExpanded || ver != Volatile.Read(ref _searchVersion)) return;
                _calcResult = calc;
                _results = list;
                _resultIcons = icons;
                _hoveredRow = -1;
                _selectedIndex = calc is null && list.Count > 0 ? 0 : -1;

                int calcH = calc is not null ? CalcBannerHeightDip : 0;
                int rowsH = Math.Min(list.Count, MaxVisibleRows) * RowHeightDip;
                int contentH = HeaderHeightDip + 18 + calcH + (rowsH > 0 ? rowsH : (calc is null ? 44 : 0));
                _winPxH = (int)Math.Round((contentH + MarginDip * 2) * _dpiScale);
                RenderAndCommitFrame();
            });
        });
    }

    private void EnterExpanded(SpotlightCategory cat)
    {
        _isExpanded = true;
        _filter = cat;
        int initH = HeaderHeightDip + 18 + 120;
        _winPxH = (int)Math.Round((initH + MarginDip * 2) * _dpiScale);
        RenderAndCommitFrame();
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
        _winPxH = (int)Math.Round((IdleHeightDip + MarginDip * 2) * _dpiScale);
        RenderAndCommitFrame();
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_KILLFOCUS:
                if (_isVisible && Environment.TickCount64 - _shownAtMs > 180)
                    HideSpotlight();
                return IntPtr.Zero;

            case WM_TIMER:
                if (_isVisible)
                {
                    _caretVisible = !_caretVisible;
                    RenderAndCommitFrame();
                }
                return IntPtr.Zero;

            case WM_CHAR:
                HandleChar((char)wParam.ToInt32());
                return IntPtr.Zero;

            case WM_KEYDOWN:
                HandleKeyDown(wParam.ToInt32());
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                HandleMouseMove((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                HandleMouseDown((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleChar(char ch)
    {
        if (ch == '\r' || ch == '\n' || ch == '\x1b' || ch == '\t') return;

        // Ctrl+V paste (0x16)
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
                        else RunSearchAsync(_query, _filter);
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
                else RunSearchAsync(_query, _filter);
                RenderAndCommitFrame();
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
            else { RenderAndCommitFrame(); RunSearchAsync(_query, _filter); }
        }
    }

    private void HandleKeyDown(int vk)
    {
        bool ctrl = (GetKeyState(0x11 /* VK_CONTROL */) & 0x8000) != 0;
        if (vk == 0x1B /* ESC */)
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
        if (vk == 0x28 /* DOWN */ && _isExpanded && _results.Count > 0)
        {
            _selectedIndex = Math.Min(Math.Min(_results.Count, MaxVisibleRows) - 1, _selectedIndex + 1);
            RenderAndCommitFrame();
            return;
        }
        if (vk == 0x26 /* UP */ && _isExpanded && _results.Count > 0)
        {
            _selectedIndex = Math.Max(_calcResult is not null ? -1 : 0, _selectedIndex - 1);
            RenderAndCommitFrame();
            return;
        }
        if (vk == 0x0D /* ENTER */)
        {
            if (_selectedIndex >= 0 && _selectedIndex < _results.Count)
                ExecuteResult(_results[_selectedIndex]);
            else if (_calcResult is not null)
                ExecuteResult(_calcResult);
        }
    }

    private int HitTestCircle(int mx, int my)
    {
        float m = MarginDip * (float)_dpiScale;
        float s = (float)_dpiScale;
        float circ = CircleSizeDip * s;
        float gap = CircleGapDip * s;
        float curX = m + PillWidthDip * s + gap;
        if (my < m || my > m + circ) return -1;
        for (int i = 0; i < 4; i++)
        {
            if (mx >= curX && mx <= curX + circ) return i;
            curX += circ + gap;
        }
        return -1;
    }

    private int HitTestRow(int mx, int my)
    {
        if (!_isExpanded) return -1;
        float s = (float)_dpiScale;
        float m = MarginDip * s;
        float yStart = m + (HeaderHeightDip + 8f + (_calcResult is not null ? CalcBannerHeightDip : 0)) * s;
        float rh = RowHeightDip * s;
        if (mx < m + 8f * s || mx > _winPxW - m - 8f * s || my < yStart) return -1;
        int idx = (int)((my - yStart) / rh);
        return idx >= 0 && idx < Math.Min(_results.Count, MaxVisibleRows) ? idx : -1;
    }

    private void HandleMouseMove(int mx, int my)
    {
        if (!_isExpanded)
        {
            int c = HitTestCircle(mx, my);
            if (c != _hoveredCircle)
            {
                _hoveredCircle = c;
                RenderAndCommitFrame();
            }
        }
        else
        {
            int r = HitTestRow(mx, my);
            if (r != _hoveredRow)
            {
                _hoveredRow = r;
                RenderAndCommitFrame();
            }
        }
    }

    private void HandleMouseDown(int mx, int my)
    {
        if (!_isExpanded)
        {
            int c = HitTestCircle(mx, my);
            if (c >= 0)
            {
                EnterExpanded((SpotlightCategory)(c + 1));
            }
        }
        else
        {
            // Check calc banner click
            float s = (float)_dpiScale;
            float m = MarginDip * s;
            if (_calcResult is not null && my >= m + (HeaderHeightDip + 8f) * s && my <= m + (HeaderHeightDip + 8f + CalcBannerHeightDip) * s)
            {
                ExecuteResult(_calcResult);
                return;
            }
            int r = HitTestRow(mx, my);
            if (r >= 0) ExecuteResult(_results[r]);
        }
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
        SystemParametersInfo(0x0030 /* SPI_GETWORKAREA */, 0, ref r, 0);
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
        HideSpotlight();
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
