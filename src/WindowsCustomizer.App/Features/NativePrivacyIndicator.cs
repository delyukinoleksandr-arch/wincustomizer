using System.Diagnostics;
using System.Runtime.InteropServices;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Privacy;

namespace WindowsCustomizer.App.Features;

/// <summary>
/// Compact macOS Control Center-style Privacy Indicator in the top-right corner of the display:
/// - Orange dot = Microphone actively recording
/// - Green dot = Camera actively capturing
/// - Clicking the pill expands a sleek dark frosted popover listing the EXACT active apps!
/// - Real-time monitoring via Windows CapabilityAccessManager (not just permissions).
/// - Zero CPU/RAM when disabled; static pinned WndProc delegate.
/// </summary>
public sealed class NativePrivacyIndicator : IDisposable
{
    private static readonly WndProcDelegate StaticProc = StaticWindowProc;
    private static NativePrivacyIndicator? _instance;

    private readonly IntPtr _gdipToken;
    private readonly IntPtr _fontFamily, _fontTitle, _fontApp, _fontSub;
    private readonly IntPtr _sfLeft, _sfCenter;
    private IntPtr _hwnd;
    private bool _disposed;
    private bool _popupOpen;
    private PrivacyStatus _status = PrivacyStatus.Empty;
    private float _dpi = 1f;
    private int _winX, _winY, _winW, _winH;

    private byte[]? _frameBgra;
    private IntPtr _memDc, _dibBmp, _dibOldBmp, _dibBits;
    private int _dibW, _dibH;

    public NativePrivacyIndicator()
    {
        _instance = this;
        var si = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out _gdipToken, ref si, IntPtr.Zero);
        if (GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out _fontFamily) != 0)
            GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out _fontFamily);

        GdipCreateFont(_fontFamily, 11.5f, 1, 2, out _fontTitle);
        GdipCreateFont(_fontFamily, 12f, 0, 2, out _fontApp);
        GdipCreateFont(_fontFamily, 10f, 0, 2, out _fontSub);

        GdipCreateStringFormat(0, 0, out _sfLeft);
        GdipSetStringFormatLineAlign(_sfLeft, 1);
        GdipSetStringFormatTrimming(_sfLeft, 3);
        GdipSetStringFormatFlags(_sfLeft, 0x1000);

        GdipCreateStringFormat(0, 0, out _sfCenter);
        GdipSetStringFormatAlign(_sfCenter, 1);
        GdipSetStringFormatLineAlign(_sfCenter, 1);
        GdipSetStringFormatFlags(_sfCenter, 0x1000);

        string cls = $"WCPrivacyInd_{Environment.ProcessId}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProc),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
            lpszClassName = cls
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            cls, "Privacy Indicator", WS_POPUP,
            0, 0, 48, 24,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    public void UpdateStatus(PrivacyStatus status, bool enabled)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _status = status;
        if (!enabled || !status.AnyActive)
        {
            _popupOpen = false;
            ShowWindow(_hwnd, SW_HIDE);
            return;
        }
        RenderAndCommit();
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
    }

    private void RenderAndCommit()
    {
        try { _dpi = GetDpiForSystem() / 96f; } catch { _dpi = 1f; }
        int scrW = GetSystemMetrics(0);

        int dotCount = (_status.MicActive ? 1 : 0) + (_status.CameraActive ? 1 : 0);
        if (!_popupOpen)
        {
            _winW = (int)Math.Round((dotCount == 2 ? 40 : 24) * _dpi);
            _winH = (int)Math.Round(22 * _dpi);
        }
        else
        {
            _winW = (int)Math.Round(248 * _dpi);
            int rows = Math.Max(1, _status.Apps.Count);
            _winH = (int)Math.Round((46 + rows * 30 + 34) * _dpi);
        }

        _winX = scrW - _winW - (int)Math.Round(16 * _dpi);
        _winY = (int)Math.Round(12 * _dpi);

        int w = _winW, h = _winH, len = w * h * 4;
        if (_frameBgra is null || _frameBgra.Length != len) _frameBgra = new byte[len];
        else Array.Clear(_frameBgra, 0, len);

        GCHandle pin = GCHandle.Alloc(_frameBgra, GCHandleType.Pinned);
        try
        {
            GdipCreateBitmapFromScan0(w, h, w * 4, 0x000E200B, pin.AddrOfPinnedObject(), out IntPtr bmp);
            GdipGetImageGraphicsContext(bmp, out IntPtr g);
            try
            {
                GdipSetSmoothingMode(g, 4);
                GdipSetTextRenderingHint(g, 4);
                GdipSetPixelOffsetMode(g, 4);

                float s = _dpi;
                if (!_popupOpen)
                {
                    FillRoundRect(g, 0, 0, w, h, h * 0.5f, 0xB8181A20u);
                    StrokeRoundRect(g, 0.5f, 0.5f, w - 1f, h - 1f, h * 0.5f, 0x36FFFFFFu, 1f);
                    float dSz = 8f * s;
                    float dx = (w - (dotCount * dSz + (dotCount - 1) * 6f * s)) * 0.5f;
                    float dy = (h - dSz) * 0.5f;
                    if (_status.CameraActive)
                    {
                        FillEllipse(g, dx, dy, dSz, dSz, 0xFF30D158u); // macOS green camera dot
                        dx += dSz + 6f * s;
                    }
                    if (_status.MicActive)
                    {
                        FillEllipse(g, dx, dy, dSz, dSz, 0xFFFF9F0Au); // macOS orange mic dot
                    }
                }
                else
                {
                    FillRoundRect(g, 0, 0, w, h, 14f * s, 0xE61C1E24u);
                    StrokeRoundRect(g, 0.5f, 0.5f, w - 1f, h - 1f, 14f * s, 0x42FFFFFFu, 1f);

                    DrawText(g, Localizer.T("priv_popup_title"), _fontTitle, new RECTF(14f * s, 10f * s, w - 28f * s, 20f * s), 0xF5FFFFFFu, _sfLeft);

                    float ry = 38f * s;
                    foreach (var app in _status.Apps)
                    {
                        float dotX = 14f * s;
                        if (app.UsesCamera)
                        {
                            FillEllipse(g, dotX, ry + 8f * s, 7.5f * s, 7.5f * s, 0xFF30D158u);
                            dotX += 11f * s;
                        }
                        if (app.UsesMic)
                        {
                            FillEllipse(g, dotX, ry + 8f * s, 7.5f * s, 7.5f * s, 0xFFFF9F0Au);
                            dotX += 11f * s;
                        }
                        string kind = (app.UsesCamera && app.UsesMic)
                            ? Localizer.T("priv_cam_mic")
                            : (app.UsesCamera ? Localizer.T("priv_cam") : Localizer.T("priv_mic"));
                        DrawText(g, app.DisplayName, _fontApp, new RECTF(dotX + 4f * s, ry, w - dotX - 88f * s, 24f * s), 0xF0FFFFFFu, _sfLeft);
                        DrawText(g, kind, _fontSub, new RECTF(w - 86f * s, ry, 72f * s, 24f * s), 0x99DCE4F0u, _sfCenter);
                        ry += 30f * s;
                    }

                    // Footer button to open Windows Privacy Settings
                    float by = h - 30f * s;
                    FillRoundRect(g, 10f * s, by, w - 20f * s, 22f * s, 7f * s, 0x22FFFFFFu);
                    DrawText(g, Localizer.T("priv_open_settings"), _fontSub, new RECTF(10f * s, by, w - 20f * s, 22f * s), 0xE6FFFFFFu, _sfCenter);
                }
            }
            finally { GdipDeleteGraphics(g); }
            GdipDisposeImage(bmp);
        }
        finally { pin.Free(); }

        IntPtr sdc = GetDC(IntPtr.Zero);
        if (sdc == IntPtr.Zero) return;
        try
        {
            EnsureDib(sdc, w, h);
            if (_dibBmp == IntPtr.Zero || _dibBits == IntPtr.Zero) return;
            Marshal.Copy(_frameBgra, 0, _dibBits, len);
            var ptDst = new POINT { X = _winX, Y = _winY };
            var size = new SIZE { cx = w, cy = h };
            var ptSrc = new POINT();
            var bf = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, sdc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref bf, 2);
        }
        finally { ReleaseDC(IntPtr.Zero, sdc); }
    }

    private static IntPtr StaticWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_instance is not null && !_instance._disposed && hWnd == _instance._hwnd)
            {
                if (msg == WM_LBUTTONDOWN)
                {
                    int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    if (_instance._popupOpen && my >= _instance._winH - (int)(32 * _instance._dpi))
                    {
                        _instance._popupOpen = false;
                        _instance.RenderAndCommit();
                        string page = _instance._status.CameraActive ? "ms-settings:privacy-webcam" : "ms-settings:privacy-microphone";
                        try { Process.Start(new ProcessStartInfo(page) { UseShellExecute = true }); } catch { }
                    }
                    else
                    {
                        _instance._popupOpen = !_instance._popupOpen;
                        _instance.RenderAndCommit();
                    }
                    return IntPtr.Zero;
                }
            }
        }
        catch { }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static void FillEllipse(IntPtr g, float x, float y, float w, float h, uint argb)
    {
        GdipCreateSolidFill(argb, out IntPtr br);
        GdipFillEllipse(g, br, x, y, w, h);
        GdipDeleteBrush(br);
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
        IntPtr p = CreateRoundPath(x, y, w, h, r);
        GdipCreateSolidFill(argb, out IntPtr br);
        GdipFillPath(g, br, p);
        GdipDeleteBrush(br);
        GdipDeletePath(p);
    }

    private static void StrokeRoundRect(IntPtr g, float x, float y, float w, float h, float r, uint argb, float width)
    {
        IntPtr p = CreateRoundPath(x, y, w, h, r);
        GdipCreatePen1(argb, width, 2, out IntPtr pen);
        GdipDrawPath(g, pen, p);
        GdipDeletePen(pen);
        GdipDeletePath(p);
    }

    private static void DrawText(IntPtr g, string text, IntPtr font, RECTF rect, uint argb, IntPtr format)
    {
        if (string.IsNullOrEmpty(text)) return;
        GdipCreateSolidFill(argb, out IntPtr br);
        GdipDrawString(g, text, text.Length, font, ref rect, format, br);
        GdipDeleteBrush(br);
    }

    private void EnsureDib(IntPtr sdc, int w, int h)
    {
        if (_memDc == IntPtr.Zero) _memDc = CreateCompatibleDC(sdc);
        if (_dibBmp != IntPtr.Zero && _dibW == w && _dibH == h) return;
        if (_dibOldBmp != IntPtr.Zero) SelectObject(_memDc, _dibOldBmp);
        if (_dibBmp != IntPtr.Zero) DeleteObject(_dibBmp);
        var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        _dibBmp = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
        if (_dibBmp != IntPtr.Zero) { _dibOldBmp = SelectObject(_memDc, _dibBmp); _dibW = w; _dibH = h; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        if (_dibOldBmp != IntPtr.Zero && _memDc != IntPtr.Zero) SelectObject(_memDc, _dibOldBmp);
        if (_dibBmp != IntPtr.Zero) DeleteObject(_dibBmp);
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        foreach (var f in new[] { _fontTitle, _fontApp, _fontSub }) if (f != IntPtr.Zero) GdipDeleteFont(f);
        if (_fontFamily != IntPtr.Zero) GdipDeleteFontFamily(_fontFamily);
        foreach (var sf in new[] { _sfLeft, _sfCenter }) if (sf != IntPtr.Zero) GdipDeleteStringFormat(sf);
        if (_gdipToken != IntPtr.Zero) GdiplusShutdown(_gdipToken);
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint WM_LBUTTONDOWN = 0x0201;

    private delegate IntPtr WndProcDelegate(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASSEX { public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName, lpszClassName; public IntPtr hIconSm; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct RECTF(float x, float y, float w, float h) { public float X = x, Y = y, Width = w, Height = h; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint GdiplusVersion; public IntPtr DebugEventCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr i, IntPtr n);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int idx);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT ptDst, ref SIZE sz, IntPtr src, ref POINT ptSrc, uint key, ref BLENDFUNCTION bf, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint u, out IntPtr bits, IntPtr s, uint o);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(IntPtr token);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipCreateFontFamilyFromName(string name, IntPtr fc, out IntPtr ff);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFontFamily(IntPtr ff);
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
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint c, out IntPtr br);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(IntPtr br);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint c, float w, int u, out IntPtr p);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(IntPtr p);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int f, out IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(IntPtr path, float x, float y, float w, float h, float s, float sw);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(IntPtr g, IntPtr p, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(IntPtr g, IntPtr br, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillEllipse(IntPtr g, IntPtr br, float x, float y, float w, float h);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(IntPtr g, string s, int len, IntPtr f, ref RECTF r, IntPtr sf, IntPtr br);
}
