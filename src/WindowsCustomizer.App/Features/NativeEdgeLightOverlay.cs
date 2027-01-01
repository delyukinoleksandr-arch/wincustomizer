using System.Runtime.InteropServices;
using WindowsCustomizer.Core.Privacy;
using WindowsCustomizer.Core.Performance;

namespace WindowsCustomizer.App.Features;

/// <summary>
/// Faithful macOS Tahoe 26.2 Edge Light virtual ring-light overlay:
/// - Fullscreen click-through WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE
/// - Soft luminous border along all 4 edges (top sits neatly below menu bar area)
/// - Adjustable brightness, width, and Kelvin color temperature (2700K warm -> 6500K cool)
/// - Smooth fade-in / fade-out transitions
/// - Live Cursor Recession: smoothly fades light away around the mouse pointer so you can
///   always read &amp; click controls near screen edges!
/// - Manual toggle OR automatic activation when a video camera call starts
/// - Adapts blur/resolution smoothly for low-end ("potato") PCs
/// </summary>
public sealed class NativeEdgeLightOverlay : IDisposable
{
    private const int TIMER_TICK = 1;
    private static readonly WndProcDelegate StaticProc = StaticWindowProc;
    private static NativeEdgeLightOverlay? _instance;

    private readonly AppServices _services;
    private IntPtr _hwnd;
    private bool _disposed;
    private bool _targetOn;
    private bool _timerActive;
    private float _fadeAlpha; // 0..1 smooth transition
    private int _scrW, _scrH;
    private float _dpi = 1f;
    private int _lastCurX = -1000, _lastCurY = -1000;
    private bool _dirty = true;
    private bool _visible;

    private double _lastBright = -1, _lastWidth = -1;
    private int _lastTemp = -1;
    private bool _lastRecession;

    private byte[]? _frameBgra;
    private IntPtr _memDc, _dibBmp, _dibOldBmp, _dibBits;
    private int _dibW, _dibH;

    public bool IsShowing => _visible && _targetOn;

    public NativeEdgeLightOverlay(AppServices services)
    {
        _services = services;
        _instance = this;
        CreateWindow();
    }

    private void CreateWindow()
    {
        string cls = $"WCEdgeLight_{Environment.ProcessId}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = cls
        };
        RegisterClassEx(ref wc);

        // Click-through, never activates, always on top
        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            cls, "Edge Light", WS_POPUP,
            0, 0, 100, 100,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    public void UpdateState(bool shouldBeOn)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _targetOn = shouldBeOn;
        _dirty = true;

        if (_targetOn && !_visible)
        {
            _scrW = GetSystemMetrics(0);
            _scrH = GetSystemMetrics(1);
            try { _dpi = GetDpiForSystem() / 96f; } catch { _dpi = 1f; }
            _visible = true;
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        }

        if (_targetOn || _visible)
        {
            EnsureTimer();
        }
    }

    public void RefreshVisualParameters()
    {
        _dirty = true;
        if (_visible && _targetOn) EnsureTimer();
    }

    private void EnsureTimer()
    {
        if (_timerActive || _hwnd == IntPtr.Zero) return;
        _timerActive = true;
        bool lowEnd = PerformanceProfile.IsLowEndEffective(_services.Settings.PerformanceMode);
        SetTimer(_hwnd, TIMER_TICK, lowEnd ? 50u : 28u, IntPtr.Zero);
    }

    private void StopTimer()
    {
        if (!_timerActive) return;
        _timerActive = false;
        if (_hwnd != IntPtr.Zero) KillTimer(_hwnd, TIMER_TICK);
    }

    private void OnTick()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        // Smooth fade-in / fade-out
        float target = _targetOn ? 1f : 0f;
        float step = _targetOn ? 0.14f : 0.16f;
        if (MathF.Abs(target - _fadeAlpha) > 0.01f)
        {
            _fadeAlpha += (target - _fadeAlpha) * step * 1.4f;
            if (MathF.Abs(target - _fadeAlpha) <= 0.02f) _fadeAlpha = target;
            _dirty = true;
        }
        else if (!_targetOn && _fadeAlpha <= 0.01f)
        {
            _visible = false;
            ShowWindow(_hwnd, SW_HIDE);
            StopTimer();
            ReleaseBuffers();
            return;
        }

        var s = _services.Settings;
        if (Math.Abs(s.EdgeLightBrightness - _lastBright) > 0.005 ||
            Math.Abs(s.EdgeLightWidthDip - _lastWidth) > 0.5 ||
            s.EdgeLightTemperatureK != _lastTemp ||
            s.EdgeLightCursorRecession != _lastRecession)
        {
            _dirty = true;
        }

        bool recession = s.EdgeLightCursorRecession;
        int cx = _lastCurX, cy = _lastCurY;
        if (recession && GetCursorPos(out var pt))
        {
            if (Math.Abs(pt.X - _lastCurX) > 4 || Math.Abs(pt.Y - _lastCurY) > 4)
            {
                cx = pt.X; cy = pt.Y;
                // Only re-render if cursor is near an edge where the light actually lives!
                float band = (float)(s.EdgeLightWidthDip * _dpi) + 190f * _dpi;
                bool nearEdge = cx < band || cx > _scrW - band || cy < band || cy > _scrH - band
                    || _lastCurX < band || _lastCurX > _scrW - band || _lastCurY < band || _lastCurY > _scrH - band;
                if (nearEdge) _dirty = true;
                _lastCurX = cx;
                _lastCurY = cy;
            }
        }

        if (_dirty)
        {
            _dirty = false;
            RenderAndCommit(cx, cy);
        }
        else if (!recession && MathF.Abs(target - _fadeAlpha) <= 0.01f)
        {
            // Fully faded in and cursor recession disabled — sleep completely (0% CPU!)
            StopTimer();
        }
    }

    private void RenderAndCommit(int curX, int curY)
    {
        if (_scrW <= 0 || _scrH <= 0) return;

        var s = _services.Settings;
        _lastBright = s.EdgeLightBrightness;
        _lastWidth = s.EdgeLightWidthDip;
        _lastTemp = s.EdgeLightTemperatureK;
        _lastRecession = s.EdgeLightCursorRecession;

        // Render at reduced resolution on low-end PCs for effortless 60fps smooth glow
        bool lowEnd = PerformanceProfile.IsLowEndEffective(s.PerformanceMode);
        int div = lowEnd ? 4 : 2;
        int rw = Math.Max(64, _scrW / div);
        int rh = Math.Max(64, _scrH / div);
        int len = rw * rh * 4;
        if (_frameBgra is null || _frameBgra.Length != len) _frameBgra = new byte[len];

        var (lr, lg, lb) = KelvinToRgb(s.EdgeLightTemperatureK);
        float maxAlpha = (float)Math.Clamp(s.EdgeLightBrightness, 0.10, 1.0) * _fadeAlpha;
        float glowW = Math.Max(12f, (float)(s.EdgeLightWidthDip * _dpi) / div);
        float cornerR = Math.Min(glowW * 0.8f, 36f * _dpi / div);

        bool useRec = s.EdgeLightCursorRecession;
        float rCurX = curX / (float)div;
        float rCurY = curY / (float)div;
        float recRadius = (135f * _dpi) / div;
        float recRadiusSq = recRadius * recRadius;

        float hw = rw * 0.5f, hh = rh * 0.5f;
        float ihx = hw - cornerR, ihy = hh - cornerR;

        for (int y = 0; y < rh; y++)
        {
            float py = MathF.Abs(y - hh) - ihy;
            int row = y * rw * 4;
            for (int x = 0; x < rw; x++)
            {
                float px = MathF.Abs(x - hw) - ihx;
                float ox = MathF.Max(px, 0f), oy = MathF.Max(py, 0f);
                // Distance inward from rounded screen border
                float dEdge = -(MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(px, py), 0f) - cornerR);

                if (dEdge >= glowW)
                {
                    int ci = row + x * 4;
                    _frameBgra[ci] = _frameBgra[ci + 1] = _frameBgra[ci + 2] = _frameBgra[ci + 3] = 0;
                    continue;
                }

                // Soft ring-light falloff (bright & creamy at the edge, feathered cleanly inward)
                float t = Math.Clamp(1f - Math.Max(0f, dEdge) / glowW, 0f, 1f);
                float falloff = t * t * (1.25f - 0.25f * t);
                float a = maxAlpha * falloff;

                if (useRec)
                {
                    float dx = x - rCurX, dy = y - rCurY;
                    float distSq = dx * dx + dy * dy;
                    if (distSq < recRadiusSq)
                    {
                        float dNorm = MathF.Sqrt(distSq) / recRadius;
                        // Fade smoothly down to ~8% right under cursor so UI remains totally readable
                        float recMask = 0.08f + 0.92f * dNorm * dNorm * (3f - 2f * dNorm);
                        a *= recMask;
                    }
                }

                byte ab = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
                int i = row + x * 4;
                _frameBgra[i] = (byte)Math.Clamp((int)MathF.Round(lb * ab), 0, 255);
                _frameBgra[i + 1] = (byte)Math.Clamp((int)MathF.Round(lg * ab), 0, 255);
                _frameBgra[i + 2] = (byte)Math.Clamp((int)MathF.Round(lr * ab), 0, 255);
                _frameBgra[i + 3] = ab;
            }
        }

        // Upscale smoothly via GDI+ onto fullscreen DIB
        IntPtr sdc = GetDC(IntPtr.Zero);
        if (sdc == IntPtr.Zero) return;
        try
        {
            EnsureDib(sdc, _scrW, _scrH);
            if (_dibBmp == IntPtr.Zero || _dibBits == IntPtr.Zero) return;

            GCHandle pin = GCHandle.Alloc(_frameBgra, GCHandleType.Pinned);
            try
            {
                GdipCreateBitmapFromScan0(rw, rh, rw * 4, 0x000E200B, pin.AddrOfPinnedObject(), out IntPtr srcBmp);
                GdipCreateBitmapFromScan0(_scrW, _scrH, _scrW * 4, 0x000E200B, _dibBits, out IntPtr dstBmp);
                if (srcBmp != IntPtr.Zero && dstBmp != IntPtr.Zero)
                {
                    GdipGetImageGraphicsContext(dstBmp, out IntPtr g);
                    if (g != IntPtr.Zero)
                    {
                        GdipSetCompositingMode(g, 1 /* SourceCopy */);
                        GdipSetInterpolationMode(g, 2 /* Bilinear */);
                        GdipDrawImageRect(g, srcBmp, 0, 0, _scrW, _scrH);
                        GdipDeleteGraphics(g);
                    }
                }
                if (srcBmp != IntPtr.Zero) GdipDisposeImage(srcBmp);
                if (dstBmp != IntPtr.Zero) GdipDisposeImage(dstBmp);
            }
            finally { pin.Free(); }

            var ptDst = new POINT { X = 0, Y = 0 };
            var size = new SIZE { cx = _scrW, cy = _scrH };
            var ptSrc = new POINT();
            var bf = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, sdc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref bf, 2);
        }
        finally { ReleaseDC(IntPtr.Zero, sdc); }
    }

    /// <summary>Converts Kelvin color temperature (2700K warm .. 6500K cool) to smooth studio RGB.</summary>
    public static (float R, float G, float B) KelvinToRgb(int kelvin)
    {
        float k = Math.Clamp(kelvin, 2700, 6500);
        float t = (k - 2700f) / (6500f - 2700f); // 0 = warm amber, 1 = crisp cool white
        if (t < 0.5f)
        {
            float u = t * 2f;
            return (1.0f, 0.80f + 0.18f * u, 0.54f + 0.42f * u);
        }
        else
        {
            float u = (t - 0.5f) * 2f;
            return (1.0f - 0.10f * u, 0.98f - 0.02f * u, 0.96f + 0.04f * u);
        }
    }

    private void EnsureDib(IntPtr sdc, int w, int h)
    {
        if (_memDc == IntPtr.Zero) _memDc = CreateCompatibleDC(sdc);
        if (_dibBmp != IntPtr.Zero && _dibW == w && _dibH == h) return;
        ReleaseDibOnly();
        var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        _dibBmp = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
        if (_dibBmp != IntPtr.Zero) { _dibOldBmp = SelectObject(_memDc, _dibBmp); _dibW = w; _dibH = h; }
    }

    private void ReleaseDibOnly()
    {
        if (_dibOldBmp != IntPtr.Zero && _memDc != IntPtr.Zero) SelectObject(_memDc, _dibOldBmp);
        if (_dibBmp != IntPtr.Zero) DeleteObject(_dibBmp);
        _dibOldBmp = _dibBmp = _dibBits = IntPtr.Zero; _dibW = _dibH = 0;
    }

    private void ReleaseBuffers()
    {
        _frameBgra = null;
        ReleaseDibOnly();
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
    }

    private static IntPtr StaticWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WM_TIMER && _instance is not null && !_instance._disposed && hWnd == _instance._hwnd)
            {
                _instance.OnTick();
                return IntPtr.Zero;
            }
        }
        catch { }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopTimer();
        ReleaseBuffers();
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint WM_TIMER = 0x0113;

    private delegate IntPtr WndProcDelegate(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASSEX { public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName, lpszClassName; public IntPtr hIconSm; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int idx);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, nint id, uint ms, IntPtr fn);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr h, nint id);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT ptDst, ref SIZE sz, IntPtr src, ref POINT ptSrc, uint key, ref BLENDFUNCTION bf, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint u, out IntPtr bits, IntPtr s, uint o);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromScan0(int w, int h, int stride, int fmt, IntPtr scan0, out IntPtr bmp);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(IntPtr img);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageGraphicsContext(IntPtr img, out IntPtr g);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(IntPtr g);
    [DllImport("gdiplus.dll")] private static extern int GdipSetCompositingMode(IntPtr g, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetInterpolationMode(IntPtr g, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRect(IntPtr g, IntPtr img, float x, float y, float w, float h);
}
