using System.Diagnostics;
using System.Runtime.InteropServices;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Launchpad;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Performance;

namespace WindowsCustomizer.App.Launchpad;

/// <summary>
/// Full-screen macOS-style Launchpad with silky 60fps animations:
/// - Smooth zoom-in open (1.09 -> 1.00) &amp; blurred desktop backdrop
/// - Crisp high-resolution 128px native Windows app icons (IShellItemImageFactory)
/// - Smooth horizontal page gliding (wheel / arrows / drag-swipe / page dots)
/// - Drag-and-drop reordering &amp; drag-on-icon folder creation with frosted 3x3 preview
/// - Smooth folder open/close zoom modal
/// - Instant top-center search bar (type anywhere to filter!)
/// - Static pinned WndProc delegate (zero GC crash risk)
/// - 0% CPU &amp; releases frame buffers immediately when closed
/// </summary>
public sealed class NativeLaunchpadWindow : IDisposable
{
    private const int TIMER_ANIM = 1;
    private const int TIMER_CARET = 2;
    private const int ANIM_MS = 16;

    private const uint CMD_OPEN = 3001;
    private const uint CMD_ADMIN = 3002;
    private const uint CMD_REVEAL = 3003;
    private const uint CMD_REMOVE_FROM_FOLDER = 3004;
    private const uint CMD_HIDE_APP = 3005;
    private const uint CMD_UNGROUP_FOLDER = 3006;

    private static readonly WndProcDelegate StaticProc = StaticWindowProc;
    private static NativeLaunchpadWindow? _active;

    private readonly AppServices _services;
    private readonly LaunchpadLayoutStore _store;
    private readonly IntPtr _gdipToken;
    private readonly IntPtr _fontFamily;
    private readonly IntPtr _fontSearch, _fontLabel, _fontFolderTitle, _fontEmpty;
    private readonly IntPtr _sfLeft, _sfCenter, _sfLabel;

    private IntPtr _hwnd;
    private bool _disposed;
    private bool _visible;
    private bool _closing;
    private bool _animActive;
    private bool _caretVisible = true;
    private long _phaseStartMs;
    private long _lastTickMs;

    private int _scrX, _scrY, _scrW, _scrH;
    private float _dpiScale = 1f;
    private int _cols = 7, _rows = 5;

    // Animation state
    private float _openAlpha;
    private float _openScale = 1.08f;
    private float _pageOffset; // smooth current page index (float for gliding!)
    private int _targetPage;
    private float _folderOpenT; // 0 = closed, 1 = open
    private LaunchpadEntry? _openFolder;
    private LaunchpadEntry? _closingFolder; // kept during close animation so it smoothly zooms out!
    private LaunchpadAppEntry? _dragFromFolderKid;
    private long _lastAsyncBatchRedrawMs;
    private string _hoveredId = string.Empty;
    private bool _dirty = true;

    // Data
    private LaunchpadLayout _layout = new();
    private string _query = string.Empty;
    private List<LaunchpadEntry> _searchResults = new();
    private readonly Dictionary<string, RawImage?> _icons = new(StringComparer.OrdinalIgnoreCase);

    // Drag & drop state
    private bool _pointerDown;
    private bool _dragging;
    private LaunchpadEntry? _dragItem;
    private int _dragFromPage = -1;
    private int _dragFromIndex = -1;
    private int _downX, _downY, _curX, _curY;
    private bool _swipingBg;
    private float _swipeStartPage;

    // Buffers
    private byte[]? _blurredWallpaperBgra;
    private byte[]? _folderBgCacheBgra;
    private bool _folderBgValid;
    private byte[]? _frameBgra;
    private IntPtr _memDc, _dibBmp, _dibOldBmp, _dibBits;
    private int _dibW, _dibH;

    public bool IsVisible => _visible;

    public NativeLaunchpadWindow(AppServices services)
    {
        _services = services;
        _store = new LaunchpadLayoutStore(services.ConfigManager.DataDirectory);
        HighResIconExtractor.SetDiskCacheDirectory(_store.IconCacheDirectory);

        var startup = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out _gdipToken, ref startup, IntPtr.Zero);
        if (GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out _fontFamily) != 0)
            GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out _fontFamily);

        GdipCreateFont(_fontFamily, 15.5f, 0, 2, out _fontSearch);
        GdipCreateFont(_fontFamily, 12.2f, 0, 2, out _fontLabel);
        GdipCreateFont(_fontFamily, 26f, 1, 2, out _fontFolderTitle);
        GdipCreateFont(_fontFamily, 16f, 0, 2, out _fontEmpty);

        GdipCreateStringFormat(0, 0, out _sfLeft);
        GdipSetStringFormatLineAlign(_sfLeft, 1);
        GdipSetStringFormatTrimming(_sfLeft, 3);
        GdipSetStringFormatFlags(_sfLeft, 0x00001000);

        GdipCreateStringFormat(0, 0, out _sfCenter);
        GdipSetStringFormatAlign(_sfCenter, 1);
        GdipSetStringFormatLineAlign(_sfCenter, 1);
        GdipSetStringFormatFlags(_sfCenter, 0x00001000);

        GdipCreateStringFormat(0, 0, out _sfLabel);
        GdipSetStringFormatAlign(_sfLabel, 1);
        GdipSetStringFormatLineAlign(_sfLabel, 0);
        GdipSetStringFormatTrimming(_sfLabel, 3);

        CreateWindow();
    }

    private void CreateWindow()
    {
        string cls = $"WCLaunchpad_{Environment.ProcessId}";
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
            WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
            cls, "Launchpad", WS_POPUP,
            0, 0, 100, 100,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        _active = this;
    }

    public void Toggle()
    {
        if (_visible && !_closing) HideLaunchpad();
        else ShowLaunchpad();
    }

    public void ResetLayout()
    {
        _store.ResetLayout();
        if (_visible)
        {
            _layout = _store.BuildLayoutInstant(
                _services.Settings.LaunchpadShowDesktopShortcuts,
                _services.Settings.LaunchpadIncludeStoreApps,
                _cols, _rows,
                _services.Settings.LaunchpadSortMode,
                _services.Settings.LaunchpadHiddenIds,
                out _);
            _targetPage = 0;
            _pageOffset = 0f;
            _openFolder = null;
            _folderOpenT = 0f;
            _dirty = true;
            StartAnim();
        }
    }

    public void ReloadLayoutSettings()
    {
        if (!_visible) return;
        _layout = _store.BuildLayoutInstant(
            _services.Settings.LaunchpadShowDesktopShortcuts,
            _services.Settings.LaunchpadIncludeStoreApps,
            _cols, _rows,
            _services.Settings.LaunchpadSortMode,
            _services.Settings.LaunchpadHiddenIds,
            out _);
        _targetPage = Math.Clamp(_targetPage, 0, Math.Max(0, _layout.Pages.Count - 1));
        _pageOffset = _targetPage;
        PreloadVisibleIconsAsync();
        _dirty = true;
        RenderAndCommit();
    }

    public void ShowLaunchpad()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        _dpiScale = Math.Clamp(GetSystemDpiScale(), 1f, 3f);
        _scrX = 0;
        _scrY = 0;
        _scrW = GetSystemMetrics(0);
        _scrH = GetSystemMetrics(1);

        _cols = Math.Clamp(_services.Settings.LaunchpadColumns, 5, 9);
        _rows = Math.Clamp(_services.Settings.LaunchpadRows, 3, 6);
        if (_scrW / _dpiScale < 1200) { _cols = Math.Min(_cols, 6); _rows = Math.Min(_rows, 4); }

        _query = string.Empty;
        _searchResults.Clear();
        _openFolder = null;
        _folderOpenT = 0f;
        _hoveredId = string.Empty;
        _dragging = false;
        _pointerDown = false;
        _swipingBg = false;
        _closing = false;
        _caretVisible = true;

        // INSTANT open from local DB + cached icons (zero disk scan blocking UI!)
        _layout = _store.BuildLayoutInstant(
            _services.Settings.LaunchpadShowDesktopShortcuts,
            _services.Settings.LaunchpadIncludeStoreApps,
            _cols, _rows,
            _services.Settings.LaunchpadSortMode,
            _services.Settings.LaunchpadHiddenIds,
            out _);
        if (_targetPage >= _layout.Pages.Count) _targetPage = Math.Max(0, _layout.Pages.Count - 1);
        _pageOffset = _targetPage;

        CaptureBlurredDesktop();
        PreloadVisibleIconsAsync();

        // Refresh installed Win32 + Store app database silently in background
        bool incDesk = _services.Settings.LaunchpadShowDesktopShortcuts;
        bool incStore = _services.Settings.LaunchpadIncludeStoreApps;
        string sortMode = _services.Settings.LaunchpadSortMode;
        var hiddenSnap = _services.Settings.LaunchpadHiddenIds.ToList();
        int cSnap = _cols, rSnap = _rows;
        Task.Run(() =>
        {
            var fresh = _store.RefreshFromDisk(incDesk, incStore, cSnap, rSnap, sortMode, hiddenSnap);
            if (!_visible || _disposed) return;
            App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() =>
            {
                if (!_visible || _disposed || _dragging || _openFolder is not null || !string.IsNullOrEmpty(_query)) return;
                _layout = fresh;
                PreloadVisibleIconsAsync();
                _dirty = true;
                RenderAndCommit();
            });
        });

        _openAlpha = 0f;
        _openScale = PerformanceProfile.IsLowEndEffective(_services.Settings.PerformanceMode) ? 1.04f : 1.09f;
        _dirty = true;
        _visible = true;
        _phaseStartMs = Environment.TickCount64;
        _lastTickMs = _phaseStartMs;

        RenderAndCommit();
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        SetFocus(_hwnd);
        SetTimer(_hwnd, TIMER_CARET, 530, IntPtr.Zero);
        StartAnim();
    }

    public void HideLaunchpad(bool immediate = false)
    {
        if (!_visible) return;
        if (immediate)
        {
            FinishHide();
            return;
        }
        if (_closing) return;
        _closing = true;
        _phaseStartMs = Environment.TickCount64;
        _lastTickMs = _phaseStartMs;
        KillTimer(_hwnd, TIMER_CARET);
        StartAnim();
    }

    private void FinishHide()
    {
        _visible = false;
        _closing = false;
        StopAnim();
        KillTimer(_hwnd, TIMER_CARET);
        ShowWindow(_hwnd, SW_HIDE);
        _blurredWallpaperBgra = null;
        _folderBgCacheBgra = null;
        _folderBgValid = false;
        _frameBgra = null;
        ReleaseDibBitmapOnly();
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
    }

    private void PreloadVisibleIconsAsync()
    {
        var paths = new List<string>();
        foreach (var page in _layout.Pages)
        {
            foreach (var e in page)
            {
                if (e.IsFolder)
                {
                    foreach (var c in e.Children.Take(9))
                        if (!string.IsNullOrWhiteSpace(c.Path) && !_icons.ContainsKey(c.Path)) paths.Add(c.Path);
                }
                else if (!string.IsNullOrWhiteSpace(e.Path) && !_icons.ContainsKey(e.Path))
                {
                    paths.Add(e.Path);
                }
            }
        }
        if (paths.Count == 0) return;

        Task.Run(() =>
        {
            int batch = 0;
            foreach (string p in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_disposed) break;
                var img = HighResIconExtractor.GetIcon(p, 128);
                lock (_icons) _icons[p] = img;
                long now = Environment.TickCount64;
                if (++batch % 12 == 0 && _visible && now - _lastAsyncBatchRedrawMs > 260)
                {
                    _lastAsyncBatchRedrawMs = now;
                    _dirty = true;
                    App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_visible && !_disposed && !_animActive) RenderAndCommit();
                    });
                }
            }
            if (_visible)
            {
                _dirty = true;
                App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_visible && !_disposed) RenderAndCommit();
                });
            }
        });
    }

    private RawImage? GetIconCached(string path)
    {
        lock (_icons)
        {
            if (_icons.TryGetValue(path, out var img)) return img;
        }
        return null;
    }

    private void CaptureBlurredDesktop()
    {
        int w = _scrW, h = _scrH;
        if (w <= 0 || h <= 0) return;
        try
        {
            IntPtr sdc = GetDC(IntPtr.Zero);
            IntPtr cdc = CreateCompatibleDC(sdc);
            IntPtr bmp = CreateCompatibleBitmap(sdc, w, h);
            IntPtr old = SelectObject(cdc, bmp);
            BitBlt(cdc, 0, 0, w, h, sdc, _scrX, _scrY, SRCCOPY);

            byte[] raw = new byte[w * h * 4];
            var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            GetDIBits(cdc, bmp, 0, (uint)h, raw, ref bmi, 0);

            SelectObject(cdc, old); DeleteObject(bmp); DeleteDC(cdc); ReleaseDC(IntPtr.Zero, sdc);

            // Adaptive blur downscale: 10x on potato PCs (instant!), 6x on normal PCs (ultra-creamy macOS frosted wallpaper!)
            int div = PerformanceProfile.IsLowEndEffective(_services.Settings.PerformanceMode) ? 10 : 6;
            int dw = Math.Max(1, w / div), dh = Math.Max(1, h / div);
            float[] small = new float[dw * dh * 4];
            for (int y = 0; y < dh; y++)
            {
                int sy = Math.Min(h - 1, y * div);
                for (int x = 0; x < dw; x++)
                {
                    int si = (sy * w + Math.Min(w - 1, x * div)) * 4;
                    int di = (y * dw + x) * 4;
                    small[di] = raw[si + 2] / 255f;
                    small[di + 1] = raw[si + 1] / 255f;
                    small[di + 2] = raw[si] / 255f;
                    small[di + 3] = 1f;
                }
            }

            float[] blurred = SignedDistanceField.GaussianBlurRgbaPremul(small, dw, dh, div == 10 ? 5.2f : 8.5f);
            byte[] outBgra = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                float fy = (y * (dh - 1f)) / Math.Max(1, h - 1);
                int y0 = (int)fy, y1 = Math.Min(dh - 1, y0 + 1);
                float ty = fy - y0;
                float vigY = ((float)y / h - 0.5f) * 2f;
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    float fx = (x * (dw - 1f)) / Math.Max(1, w - 1);
                    int x0 = (int)fx, x1 = Math.Min(dw - 1, x0 + 1);
                    float tx = fx - x0;
                    int i00 = (y0 * dw + x0) * 4, i10 = (y0 * dw + x1) * 4;
                    int i01 = (y1 * dw + x0) * 4, i11 = (y1 * dw + x1) * 4;

                    float r = (blurred[i00] + (blurred[i10] - blurred[i00]) * tx) * (1 - ty) + (blurred[i01] + (blurred[i11] - blurred[i01]) * tx) * ty;
                    float g = (blurred[i00 + 1] + (blurred[i10 + 1] - blurred[i00 + 1]) * tx) * (1 - ty) + (blurred[i01 + 1] + (blurred[i11 + 1] - blurred[i01 + 1]) * tx) * ty;
                    float b = (blurred[i00 + 2] + (blurred[i10 + 2] - blurred[i00 + 2]) * tx) * (1 - ty) + (blurred[i01 + 2] + (blurred[i11 + 2] - blurred[i01 + 2]) * tx) * ty;

                    // Classic macOS Launchpad dim tint + gentle vignette for crisp icon contrast
                    float vigX = ((float)x / w - 0.5f) * 2f;
                    float dim = Math.Clamp(0.36f + (vigX * vigX + vigY * vigY) * 0.14f, 0.34f, 0.62f);
                    float keep = 1f - dim;

                    int di = (row + x) * 4;
                    outBgra[di] = (byte)Math.Clamp((int)(b * keep * 255f), 0, 255);
                    outBgra[di + 1] = (byte)Math.Clamp((int)(g * keep * 255f), 0, 255);
                    outBgra[di + 2] = (byte)Math.Clamp((int)(r * keep * 255f), 0, 255);
                    outBgra[di + 3] = 255;
                }
            }
            _blurredWallpaperBgra = outBgra;
        }
        catch { _blurredWallpaperBgra = null; }
    }

    private void StartAnim()
    {
        if (_animActive || _hwnd == IntPtr.Zero) return;
        _animActive = true;
        _lastTickMs = Environment.TickCount64;
        SetTimer(_hwnd, TIMER_ANIM, ANIM_MS, IntPtr.Zero);
    }

    private void StopAnim()
    {
        if (!_animActive) return;
        _animActive = false;
        if (_hwnd != IntPtr.Zero) KillTimer(_hwnd, TIMER_ANIM);
    }

    private void OnAnimTick()
    {
        long now = Environment.TickCount64;
        float dt = Math.Clamp((now - _lastTickMs) / 1000f, 0.004f, 0.05f);
        _lastTickMs = now;
        bool needMore = false;

        if (_closing)
        {
            float t = ColorMath.Clamp01((now - _phaseStartMs) / 165f);
            float ease = t * t * t;
            _openAlpha = 1f - ease;
            _openScale = 1f + ease * 0.07f;
            if (t >= 1f) { FinishHide(); return; }
            _dirty = true;
            needMore = true;
        }
        else if (_openAlpha < 0.999f || _openScale > 1.001f)
        {
            float t = ColorMath.Clamp01((now - _phaseStartMs) / 225f);
            float ease = 1f - MathF.Pow(1f - t, 3.2f);
            _openAlpha = ease;
            _openScale = 1f + (1f - ease) * 0.09f;
            if (t < 1f) needMore = true;
            else { _openAlpha = 1f; _openScale = 1f; }
            _dirty = true;
        }

        // Smooth page glide
        if (!_swipingBg && MathF.Abs(_targetPage - _pageOffset) > 0.002f)
        {
            float k = 1f - MathF.Exp(-14f * dt);
            _pageOffset += (_targetPage - _pageOffset) * k;
            _dirty = true;
            needMore = true;
        }
        else if (!_swipingBg && _pageOffset != _targetPage)
        {
            _pageOffset = _targetPage;
            _dirty = true;
        }

        // Smooth folder open/close zoom (keeps _closingFolder alive until t hits 0!)
        float targetF = _openFolder is not null ? 1f : 0f;
        if (MathF.Abs(targetF - _folderOpenT) > 0.005f)
        {
            float k = 1f - MathF.Exp(-15f * dt);
            _folderOpenT += (targetF - _folderOpenT) * k;
            _dirty = true;
            needMore = true;
        }
        else if (_folderOpenT != targetF)
        {
            _folderOpenT = targetF;
            if (targetF == 0f) { _closingFolder = null; _folderBgValid = false; }
            _dirty = true;
        }

        if (_dirty) RenderAndCommit();
        if (!needMore) StopAnim();
    }

    private void RenderAndCommit()
    {
        if (_disposed || _hwnd == IntPtr.Zero || _scrW <= 0 || _scrH <= 0) return;
        _dirty = false;

        int w = _scrW, h = _scrH;
        int len = w * h * 4;
        if (_frameBgra is null || _frameBgra.Length != len) _frameBgra = new byte[len];

        var modalFolder = _openFolder ?? _closingFolder;
        bool useFolderBgCache = _folderOpenT > 0.01f && modalFolder is not null && !_dragging && _folderBgValid
            && _folderBgCacheBgra is not null && _folderBgCacheBgra.Length == len;

        if (useFolderBgCache)
        {
            Buffer.BlockCopy(_folderBgCacheBgra!, 0, _frameBgra, 0, len);
        }
        else if (_blurredWallpaperBgra is not null && _blurredWallpaperBgra.Length == len)
            Buffer.BlockCopy(_blurredWallpaperBgra, 0, _frameBgra, 0, len);
        else
            Array.Fill(_frameBgra, (byte)20);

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

                float s = _dpiScale;

                if (!useFolderBgCache)
                {
                    // 1. Top-center macOS frosted Search Bar
                    DrawSearchBar(g, w, s);

                    // 2. Icon grid (zooms gently during open/close!)
                    var gridRect = GetGridBounds(w, h, s);
                    float cx = w * 0.5f, cy = h * 0.5f;
                    GdipSaveGraphics(g, out uint saved);
                    if (MathF.Abs(_openScale - 1f) > 0.001f)
                    {
                        GdipTranslateWorldTransform(g, cx, cy, 0);
                        GdipScaleWorldTransform(g, _openScale, _openScale, 0);
                        GdipTranslateWorldTransform(g, -cx, -cy, 0);
                    }

                    bool searching = !string.IsNullOrEmpty(_query);
                    if (searching)
                    {
                        DrawPageEntries(g, _searchResults, gridRect, offsetX: 0f, pageIdx: -1, s);
                        if (_searchResults.Count == 0)
                            DrawText(g, Localizer.T("lp_no_results"), _fontEmpty, new RECTF(0, h * 0.44f, w, 40f * s), 0xB0FFFFFFu, _sfCenter);
                    }
                    else
                    {
                        for (int p = 0; p < _layout.Pages.Count; p++)
                        {
                            float offX = (p - _pageOffset) * w;
                            if (offX < -w * 1.1f || offX > w * 1.1f) continue;
                            DrawPageEntries(g, _layout.Pages[p], gridRect, offX, p, s);
                        }
                        DrawPageDots(g, w, h, s);
                    }

                    GdipRestoreGraphics(g, saved);

                    // Cache clean background grid while folder modal is animating -> silky 60fps even on weak laptops!
                    if (modalFolder is not null && !_dragging)
                    {
                        if (_folderBgCacheBgra is null || _folderBgCacheBgra.Length != len)
                            _folderBgCacheBgra = new byte[len];
                        Buffer.BlockCopy(_frameBgra, 0, _folderBgCacheBgra, 0, len);
                        _folderBgValid = true;
                    }
                }

                // 3. Expanded Liquid Glass Folder modal (animates smoothly both opening AND closing!)
                if (_folderOpenT > 0.01f && modalFolder is not null)
                {
                    DrawOpenFolderModal(g, w, h, s, modalFolder, _folderOpenT);
                }

                // 4. Dragged floating icon on top
                if (_dragging && _dragItem is not null)
                {
                    float dSz = 78f * s;
                    DrawEntryVisual(g, _dragItem, _curX - dSz * 0.5f, _curY - dSz * 0.5f, dSz, s, 1.0f, showLabel: false);
                }
                else if (_dragging && _dragFromFolderKid is not null)
                {
                    float dSz = 78f * s;
                    DrawAppIcon(g, _dragFromFolderKid.Path, _dragFromFolderKid.Name, _curX - dSz * 0.5f, _curY - dSz * 0.5f, dSz, s, 1.0f);
                }
            }
            finally { GdipDeleteGraphics(g); }
        }
        finally
        {
            if (bmp != IntPtr.Zero) GdipDisposeImage(bmp);
            pin.Free();
        }

        byte constAlpha = (byte)Math.Clamp((int)MathF.Round(_openAlpha * 255f), 0, 255);
        IntPtr sdc = GetDC(IntPtr.Zero);
        try
        {
            EnsureDib(sdc, w, h);
            if (_dibBmp == IntPtr.Zero || _dibBits == IntPtr.Zero) return;
            Marshal.Copy(_frameBgra, 0, _dibBits, len);
            var ptDst = new POINT { X = _scrX, Y = _scrY };
            var size = new SIZE { cx = w, cy = h };
            var ptSrc = new POINT();
            var blend = new BLENDFUNCTION { SourceConstantAlpha = constAlpha, AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, sdc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, 2);
        }
        finally { ReleaseDC(IntPtr.Zero, sdc); }
    }

    private void DrawSearchBar(IntPtr g, int w, float s)
    {
        float bw = 276f * s, bh = 36f * s;
        float bx = (w - bw) * 0.5f, by = 34f * s;
        FillRoundRect(g, bx, by, bw, bh, bh * 0.5f, 0x38FFFFFFu);
        StrokeRoundRect(g, bx, by, bw, bh, bh * 0.5f, 0x48FFFFFFu, 1f);

        // Minimal magnifier icon
        float mx = bx + 18f * s, my = by + bh * 0.5f, r = 5.2f * s;
        GdipCreatePen1(0xC8FFFFFFu, 1.5f * s, 2, out IntPtr pen);
        GdipDrawEllipse(g, pen, mx - r, my - r - 1f * s, r * 2f, r * 2f);
        GdipDrawLine(g, pen, mx + r * 0.65f, my + r * 0.65f - 1f * s, mx + r * 1.4f, my + r * 1.4f);
        GdipDeletePen(pen);

        if (string.IsNullOrEmpty(_query))
        {
            DrawText(g, Localizer.T("lp_search"), _fontSearch, new RECTF(bx + 34f * s, by, bw - 48f * s, bh), 0xB8FFFFFFu, _sfLeft);
            if (_caretVisible)
            {
                GdipCreatePen1(0xE8FFFFFFu, 1.5f * s, 2, out IntPtr cp);
                GdipDrawLine(g, cp, bx + 34f * s, by + 9f * s, bx + 34f * s, by + bh - 9f * s);
                GdipDeletePen(cp);
            }
        }
        else
        {
            DrawText(g, _query, _fontSearch, new RECTF(bx + 34f * s, by, bw - 48f * s, bh), 0xFFFFFFFFu, _sfLeft);
        }
    }

    private RECTF GetGridBounds(int w, int h, float s)
    {
        float padX = Math.Max(64f * s, w * 0.085f);
        float topY = 98f * s;
        float botPad = 76f * s;
        return new RECTF(padX, topY, w - padX * 2, h - topY - botPad);
    }

    private (float CellW, float CellH, float IconSz) GetCellMetrics(RECTF grid, float s)
    {
        float cw = grid.Width / _cols;
        float ch = grid.Height / _rows;
        float iconSz = Math.Clamp(Math.Min(cw, ch) * 0.56f, 52f * s, 82f * s);
        return (cw, ch, iconSz);
    }

    private void DrawPageEntries(IntPtr g, List<LaunchpadEntry> entries, RECTF grid, float offsetX, int pageIdx, float s)
    {
        var (cw, ch, iconSz) = GetCellMetrics(grid, s);
        int maxCount = _cols * _rows;
        int n = Math.Min(entries.Count, maxCount);

        for (int i = 0; i < n; i++)
        {
            var e = entries[i];
            if (_dragging && ReferenceEquals(e, _dragItem)) continue;

            int col = i % _cols, row = i / _cols;
            float cx = grid.X + offsetX + col * cw + cw * 0.5f;
            float cy = grid.Y + row * ch + ch * 0.44f;

            bool isHover = !_dragging && _openFolder is null && string.Equals(_hoveredId, e.Id, StringComparison.Ordinal);
            float scale = isHover ? 1.09f : 1.0f;
            float sz = iconSz * scale;

            if (isHover)
            {
                FillRoundRect(g, cx - cw * 0.40f, grid.Y + row * ch + 4f * s, cw * 0.80f, ch - 8f * s, 16f * s, 0x1AFFFFFFu);
            }

            float dim = 1f;
            DrawEntryVisual(g, e, cx - sz * 0.5f, cy - sz * 0.5f, sz, s, dim, showLabel: true, labelY: cy + iconSz * 0.5f + 8f * s, cellW: cw - 12f * s);
        }
    }

    private void DrawEntryVisual(IntPtr g, LaunchpadEntry e, float x, float y, float sz, float s, float alpha, bool showLabel, float labelY = 0f, float cellW = 100f)
    {
        if (e.IsFolder)
        {
            // macOS frosted-glass squircle folder with 3x3 mini app icon preview!
            float r = sz * 0.24f;
            uint bg = (uint)((int)(alpha * 86) << 24) | 0xFFFFFFu;
            uint border = (uint)((int)(alpha * 110) << 24) | 0xFFFFFFu;
            FillRoundRect(g, x, y, sz, sz, r, bg);
            StrokeRoundRect(g, x, y, sz, sz, r, border, 1.2f);

            float pad = sz * 0.14f;
            float gap = sz * 0.06f;
            float mini = (sz - pad * 2 - gap * 2) / 3f;
            for (int k = 0; k < Math.Min(9, e.Children.Count); k++)
            {
                int kc = k % 3, kr = k / 3;
                float mx = x + pad + kc * (mini + gap);
                float my = y + pad + kr * (mini + gap);
                DrawAppIcon(g, e.Children[k].Path, e.Children[k].Name, mx, my, mini, s, alpha);
            }
        }
        else
        {
            DrawAppIcon(g, e.Path, e.Name, x, y, sz, s, alpha);
        }

        if (showLabel)
        {
            float cx = x + sz * 0.5f;
            uint shCol = (uint)((int)(alpha * 130) << 24);
            uint txCol = (uint)((int)(alpha * 245) << 24) | 0xFFFFFFu;
            var shRect = new RECTF(cx - cellW * 0.5f, labelY + 1f * s, cellW, 34f * s);
            var txRect = new RECTF(cx - cellW * 0.5f, labelY, cellW, 34f * s);
            DrawText(g, e.Name, _fontLabel, shRect, shCol, _sfLabel);
            DrawText(g, e.Name, _fontLabel, txRect, txCol, _sfLabel);
        }
    }

    private void DrawAppIcon(IntPtr g, string path, string name, float x, float y, float sz, float s, float alpha)
    {
        var img = GetIconCached(path);
        if (img is not null)
        {
            GCHandle pin = GCHandle.Alloc(img.Bgra, GCHandleType.Pinned);
            try
            {
                GdipCreateBitmapFromScan0(img.Width, img.Height, img.Width * 4, 0x000E200B, pin.AddrOfPinnedObject(), out IntPtr bmp);
                if (bmp != IntPtr.Zero)
                {
                    GdipDrawImageRect(g, bmp, x, y, sz, sz);
                    GdipDisposeImage(bmp);
                    return;
                }
            }
            finally { pin.Free(); }
        }
        uint fallback = (uint)((int)(alpha * 220) << 24) | 0x0A84FFu;
        FillRoundRect(g, x, y, sz, sz, sz * 0.22f, fallback);
        string init = string.IsNullOrWhiteSpace(name) ? "A" : name[..1].ToUpperInvariant();
        DrawText(g, init, _fontFolderTitle, new RECTF(x, y, sz, sz), 0xFFFFFFFFu, _sfCenter);
    }

    private void DrawPageDots(IntPtr g, int w, int h, float s)
    {
        int count = _layout.Pages.Count;
        if (count <= 1) return;
        float dot = 7.5f * s, gap = 11f * s;
        float totalW = count * dot + (count - 1) * gap;
        float x0 = (w - totalW) * 0.5f;
        float y = h - 42f * s;
        for (int i = 0; i < count; i++)
        {
            bool active = i == _targetPage;
            uint col = active ? 0xF5FFFFFFu : 0x58FFFFFFu;
            FillRoundRect(g, x0 + i * (dot + gap), y, dot, dot, dot * 0.5f, col);
        }
    }

    private readonly record struct FolderModalMetrics(
        float CardX, float CardY, float CardW, float CardH,
        int Cols, int Rows, float PadX, float TopOff, float BotOff,
        float CellW, float CellH, float IconSz,
        float UgX, float UgY, float UgW, float UgH);

    /// <summary>Single source of truth for open-folder drawing AND hit-testing — zero misalignment ever!</summary>
    private FolderModalMetrics GetOpenFolderMetrics(int childCount, int w, int h, float s)
    {
        int cols = childCount <= 3 ? Math.Max(2, childCount) : 4;
        int rows = Math.Max(1, (int)Math.Ceiling(Math.Max(1, childCount) / (double)cols));

        float padX = 34f * s;
        float topOff = 54f * s;
        float botOff = 38f * s;
        float maxW = Math.Min(w * 0.78f, 700f * s);
        float maxH = Math.Min(h * 0.68f, 560f * s);

        float cellW = Math.Clamp((maxW - padX * 2f) / cols, 118f * s, 152f * s);
        float cardW = Math.Min(maxW, cellW * cols + padX * 2f);
        cellW = (cardW - padX * 2f) / cols;

        float desiredCellH = 112f * s;
        float desiredCardH = topOff + rows * desiredCellH + botOff;
        float cardH = Math.Min(maxH, Math.Max(topOff + desiredCellH + botOff, desiredCardH));
        float cellH = (cardH - topOff - botOff) / rows;
        float iconSz = Math.Clamp(Math.Min(cellW * 0.52f, cellH * 0.56f), 46f * s, 66f * s);

        float cardX = (w - cardW) * 0.5f;
        float cardY = (h - cardH) * 0.5f + 12f * s;

        float ugW = 108f * s, ugH = 26f * s;
        float ugX = cardX + cardW - ugW - 18f * s;
        float ugY = cardY + 15f * s;

        return new FolderModalMetrics(cardX, cardY, cardW, cardH, cols, rows, padX, topOff, botOff, cellW, cellH, iconSz, ugX, ugY, ugW, ugH);
    }

    private void DrawOpenFolderModal(IntPtr g, int w, int h, float s, LaunchpadEntry folder, float t)
    {
        float clampedT = Math.Clamp(t, 0f, 1f);
        // Smooth Apple frosted scrim dim
        uint scrim = (uint)((int)(clampedT * 158) << 24) | 0x070910u;
        GdipCreateSolidFill(scrim, out IntPtr sb);
        GdipFillRectangle(g, sb, 0, 0, w, h);
        GdipDeleteBrush(sb);

        var m = GetOpenFolderMetrics(folder.Children.Count, w, h, s);

        // Transform the ENTIRE folder modal uniformly around its center -> ZERO drifting or overlap!
        float ease = 1f - MathF.Pow(1f - clampedT, 3.0f);
        float scale = 0.84f + 0.16f * ease;
        float pivotX = m.CardX + m.CardW * 0.5f;
        float pivotY = m.CardY + m.CardH * 0.5f;

        GdipSaveGraphics(g, out uint saved);
        GdipTranslateWorldTransform(g, pivotX, pivotY, 0);
        GdipScaleWorldTransform(g, scale, scale, 0);
        GdipTranslateWorldTransform(g, -pivotX, -pivotY, 0);

        // Centered folder title above glass card
        DrawText(g, folder.Name, _fontFolderTitle, new RECTF(m.CardX, m.CardY - 58f * s, m.CardW, 44f * s), ((uint)((int)(clampedT * 252) << 24) | 0xFFFFFFu), _sfCenter);

        // Multi-layer Apple Liquid Glass folder surface
        FillRoundRect(g, m.CardX + 2f * s, m.CardY + 14f * s, m.CardW - 4f * s, m.CardH - 4f * s, 34f * s, ((uint)((int)(clampedT * 96) << 24) | 0x000000u));
        FillRoundRect(g, m.CardX, m.CardY, m.CardW, m.CardH, 32f * s, ((uint)((int)(clampedT * 196) << 24) | 0x1A1E28u));
        FillRoundRect(g, m.CardX + 1.5f * s, m.CardY + 1.5f * s, m.CardW - 3f * s, m.CardH - 3f * s, 31f * s, ((uint)((int)(clampedT * 42) << 24) | 0xFFFFFFu));
        FillRoundRect(g, m.CardX + 22f * s, m.CardY + 2f * s, m.CardW - 44f * s, Math.Max(14f * s, m.CardH * 0.14f), 20f * s, ((uint)((int)(clampedT * 28) << 24) | 0xFFFFFFu));
        StrokeRoundRect(g, m.CardX + 0.5f, m.CardY + 0.5f, m.CardW - 1f, m.CardH - 1f, 32f * s, ((uint)((int)(clampedT * 145) << 24) | 0xFFFFFFu), 1.3f);

        // Centered "Ungroup" pill button inside header
        FillRoundRect(g, m.UgX, m.UgY, m.UgW, m.UgH, m.UgH * 0.5f, ((uint)((int)(clampedT * 52) << 24) | 0xFFFFFFu));
        StrokeRoundRect(g, m.UgX, m.UgY, m.UgW, m.UgH, m.UgH * 0.5f, ((uint)((int)(clampedT * 88) << 24) | 0xFFFFFFu), 1f);
        DrawText(g, Localizer.T("lp_ungroup"), _fontLabel, new RECTF(m.UgX, m.UgY, m.UgW, m.UgH), ((uint)((int)(clampedT * 242) << 24) | 0xFFFFFFu), _sfCenter);

        // Grid of children — strictly aligned inside card bounds!
        for (int i = 0; i < folder.Children.Count; i++)
        {
            var kid = folder.Children[i];
            if (_dragging && ReferenceEquals(kid, _dragFromFolderKid)) continue;
            int c = i % m.Cols, r = i / m.Cols;
            if (r >= m.Rows) break;
            float kx = m.CardX + m.PadX + c * m.CellW + m.CellW * 0.5f;
            float cellTop = m.CardY + m.TopOff + r * m.CellH;
            float iy = cellTop + Math.Max(4f * s, (m.CellH - m.IconSz - 30f * s) * 0.5f);
            DrawAppIcon(g, kid.Path, kid.Name, kx - m.IconSz * 0.5f, iy, m.IconSz, s, clampedT);
            DrawText(g, kid.Name, _fontLabel, new RECTF(kx - m.CellW * 0.46f, iy + m.IconSz + 6f * s, m.CellW * 0.92f, 28f * s), ((uint)((int)(clampedT * 245) << 24) | 0xFFFFFFu), _sfLabel);
        }

        // Bottom hint strictly centered inside footer margin
        DrawText(g, Localizer.T("lp_folder_hint"), _fontLabel, new RECTF(m.CardX + 16f * s, m.CardY + m.CardH - 28f * s, m.CardW - 32f * s, 20f * s), ((uint)((int)(clampedT * 145) << 24) | 0xDCE6F5u), _sfCenter);

        GdipRestoreGraphics(g, saved);
    }

    private void UngroupFolder(LaunchpadEntry folder)
    {
        if (_targetPage >= 0 && _targetPage < _layout.Pages.Count)
        {
            var page = _layout.Pages[_targetPage];
            int idx = page.IndexOf(folder);
            if (idx >= 0) page.RemoveAt(idx);
            int insertAt = idx >= 0 ? idx : page.Count;
            foreach (var kid in folder.Children)
            {
                page.Insert(Math.Min(insertAt++, page.Count), new LaunchpadEntry
                {
                    Id = kid.Id, Name = kid.Name, Path = kid.Path,
                    IsStoreApp = kid.IsStoreApp, LaunchUri = kid.LaunchUri, Category = kid.Category
                });
            }
        }
        _folderBgValid = false;
        _closingFolder = null;
        _openFolder = null;
        _folderOpenT = 0f;
        _store.Save(_layout);
        _dirty = true;
        RenderAndCommit();
    }

    #region Hit Testing & Input

    private (int Index, LaunchpadEntry? Entry, RECTF Rect) HitTestGrid(int mx, int my)
    {
        var grid = GetGridBounds(_scrW, _scrH, _dpiScale);
        var (cw, ch, _) = GetCellMetrics(grid, _dpiScale);
        var list = !string.IsNullOrEmpty(_query)
            ? _searchResults
            : (_targetPage >= 0 && _targetPage < _layout.Pages.Count ? _layout.Pages[_targetPage] : new());

        if (mx < grid.X || mx > grid.X + grid.Width || my < grid.Y || my > grid.Y + grid.Height)
            return (-1, null, default);

        int col = (int)((mx - grid.X) / cw);
        int row = (int)((my - grid.Y) / ch);
        if (col < 0 || col >= _cols || row < 0 || row >= _rows) return (-1, null, default);
        int idx = row * _cols + col;
        var rect = new RECTF(grid.X + col * cw, grid.Y + row * ch, cw, ch);
        return idx < list.Count ? (idx, list[idx], rect) : (-1, null, rect);
    }

    private LaunchpadAppEntry? HitTestOpenFolderChild(int mx, int my)
    {
        if (_openFolder is null) return null;
        var m = GetOpenFolderMetrics(_openFolder.Children.Count, _scrW, _scrH, _dpiScale);
        if (mx < m.CardX + m.PadX || mx > m.CardX + m.CardW - m.PadX || my < m.CardY + m.TopOff || my > m.CardY + m.CardH - m.BotOff)
            return null;

        int col = (int)((mx - (m.CardX + m.PadX)) / m.CellW);
        int row = (int)((my - (m.CardY + m.TopOff)) / m.CellH);
        if (col < 0 || col >= m.Cols || row < 0 || row >= m.Rows) return null;
        int idx = row * m.Cols + col;
        return idx >= 0 && idx < _openFolder.Children.Count ? _openFolder.Children[idx] : null;
    }

    private bool HitTestOpenFolderUngroupBtn(int mx, int my)
    {
        if (_openFolder is null) return false;
        var m = GetOpenFolderMetrics(_openFolder.Children.Count, _scrW, _scrH, _dpiScale);
        return mx >= m.UgX && mx <= m.UgX + m.UgW && my >= m.UgY && my <= m.UgY + m.UgH;
    }

    private bool IsInsideOpenFolderCard(int mx, int my)
    {
        if (_openFolder is null) return false;
        var m = GetOpenFolderMetrics(_openFolder.Children.Count, _scrW, _scrH, _dpiScale);
        return mx >= m.CardX && mx <= m.CardX + m.CardW && my >= m.CardY && my <= m.CardY + m.CardH;
    }

    private int HitTestPageDot(int mx, int my)
    {
        int count = _layout.Pages.Count;
        if (count <= 1 || !string.IsNullOrEmpty(_query)) return -1;
        float s = _dpiScale;
        float dot = 7.5f * s, gap = 11f * s;
        float totalW = count * dot + (count - 1) * gap;
        float x0 = (_scrW - totalW) * 0.5f;
        float y = _scrH - 42f * s;
        if (my < y - 12f * s || my > y + dot + 12f * s) return -1;
        for (int i = 0; i < count; i++)
        {
            float dx = x0 + i * (dot + gap);
            if (mx >= dx - 6f * s && mx <= dx + dot + 6f * s) return i;
        }
        return -1;
    }

    private static IntPtr StaticWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_active is not null && !_active._disposed && hWnd == _active._hwnd)
                return _active.HandleMessage(hWnd, msg, wParam, lParam);
        }
        catch { }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private IntPtr HandleMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_TIMER:
                int tid = wParam.ToInt32();
                if (tid == TIMER_ANIM) OnAnimTick();
                else if (tid == TIMER_CARET && _visible && !_closing)
                {
                    _caretVisible = !_caretVisible;
                    _dirty = true;
                    RenderAndCommit();
                }
                return IntPtr.Zero;

            case WM_MOUSEWHEEL:
                if (_openFolder is null && string.IsNullOrEmpty(_query) && _layout.Pages.Count > 1)
                {
                    short delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                    _targetPage = Math.Clamp(_targetPage + (delta < 0 ? 1 : -1), 0, _layout.Pages.Count - 1);
                    StartAnim();
                }
                return IntPtr.Zero;

            case WM_KEYDOWN:
                HandleKeyDown(wParam.ToInt32());
                return IntPtr.Zero;

            case WM_CHAR:
                HandleChar((char)wParam.ToInt32());
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                int mx = (short)(lParam.ToInt64() & 0xFFFF);
                int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                _curX = mx; _curY = my;
                if (_pointerDown && !_dragging && !_swipingBg)
                {
                    if (Math.Abs(mx - _downX) > 10 || Math.Abs(my - _downY) > 10)
                    {
                        if (_dragFromFolderKid is not null && _openFolder is not null)
                            _dragging = true;
                        else if (_dragItem is not null && string.IsNullOrEmpty(_query) && _openFolder is null)
                            _dragging = true;
                        else if (_openFolder is null && string.IsNullOrEmpty(_query))
                            _swipingBg = true;
                    }
                }
                if (_dragging)
                {
                    _dirty = true;
                    RenderAndCommit();
                }
                else if (_swipingBg)
                {
                    _pageOffset = Math.Clamp(_swipeStartPage - (mx - _downX) / (float)Math.Max(1, _scrW), -0.2f, _layout.Pages.Count - 0.8f);
                    _dirty = true;
                    RenderAndCommit();
                }
                else if (_openFolder is null)
                {
                    var (_, entry, _) = HitTestGrid(mx, my);
                    string id = entry?.Id ?? string.Empty;
                    if (id != _hoveredId) { _hoveredId = id; _dirty = true; RenderAndCommit(); }
                }
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                _downX = _curX = (short)(lParam.ToInt64() & 0xFFFF);
                _downY = _curY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                _pointerDown = true;
                _dragging = false;
                _swipingBg = false;
                _swipeStartPage = _pageOffset;
                _dragItem = null;
                _dragFromFolderKid = null;
                if (_openFolder is not null)
                {
                    _dragFromFolderKid = HitTestOpenFolderChild(_downX, _downY);
                }
                else
                {
                    var (idx, entry, _) = HitTestGrid(_downX, _downY);
                    _dragItem = entry;
                    _dragFromPage = _targetPage;
                    _dragFromIndex = idx;
                }
                SetCapture(hWnd);
                return IntPtr.Zero;

            case WM_LBUTTONUP:
                int ux = (short)(lParam.ToInt64() & 0xFFFF);
                int uy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                ReleaseCapture();
                HandleLeftUp(ux, uy);
                _pointerDown = false;
                _dragging = false;
                _swipingBg = false;
                _dragItem = null;
                _dragFromFolderKid = null;
                return IntPtr.Zero;

            case WM_RBUTTONUP:
                int rx = (short)(lParam.ToInt64() & 0xFFFF);
                int ry = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                HandleRightClick(rx, ry);
                return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleLeftUp(int x, int y)
    {
        if (_swipingBg)
        {
            _targetPage = Math.Clamp((int)MathF.Round(_pageOffset), 0, Math.Max(0, _layout.Pages.Count - 1));
            StartAnim();
            return;
        }

        if (_dragging && _dragItem is not null && _dragFromPage >= 0 && _dragFromIndex >= 0)
        {
            var (dropIdx, dropEntry, dropRect) = HitTestGrid(x, y);
            var page = _layout.Pages[_dragFromPage];
            if (dropEntry is not null && !ReferenceEquals(dropEntry, _dragItem))
            {
                // Check if dropped near center of target icon -> create folder or add to folder!
                float dx = MathF.Abs(x - (dropRect.X + dropRect.Width * 0.5f));
                float dy = MathF.Abs(y - (dropRect.Y + dropRect.Height * 0.44f));
                if (dx < dropRect.Width * 0.28f && dy < dropRect.Height * 0.28f && !_dragItem.IsFolder)
                {
                    if (dropEntry.IsFolder)
                    {
                        dropEntry.Children.Add(new LaunchpadAppEntry
                        {
                            Id = _dragItem.Id, Name = _dragItem.Name, Path = _dragItem.Path,
                            IsStoreApp = _dragItem.IsStoreApp, LaunchUri = _dragItem.LaunchUri, Category = _dragItem.Category
                        });
                    }
                    else
                    {
                        var folder = new LaunchpadEntry
                        {
                            IsFolder = true,
                            Name = Localizer.T("lp_new_folder"),
                            Children =
                            [
                                new LaunchpadAppEntry
                                {
                                    Id = dropEntry.Id, Name = dropEntry.Name, Path = dropEntry.Path,
                                    IsStoreApp = dropEntry.IsStoreApp, LaunchUri = dropEntry.LaunchUri, Category = dropEntry.Category
                                },
                                new LaunchpadAppEntry
                                {
                                    Id = _dragItem.Id, Name = _dragItem.Name, Path = _dragItem.Path,
                                    IsStoreApp = _dragItem.IsStoreApp, LaunchUri = _dragItem.LaunchUri, Category = _dragItem.Category
                                }
                            ]
                        };
                        page[dropIdx] = folder;
                    }
                    page.Remove(_dragItem);
                    _folderBgValid = false;
                    _store.Save(_layout);
                    _dirty = true; RenderAndCommit();
                    return;
                }
            }

            // Reorder within page
            if (dropIdx >= 0 && dropIdx != _dragFromIndex && dropIdx < page.Count)
            {
                page.Remove(_dragItem);
                page.Insert(Math.Min(dropIdx, page.Count), _dragItem);
                _store.Save(_layout);
            }
            _dirty = true; RenderAndCommit();
            return;
        }

        // Dragging an app OUT of an open folder moves it back onto the Launchpad grid!
        if (_dragging && _dragFromFolderKid is not null && _openFolder is not null)
        {
            if (!IsInsideOpenFolderCard(x, y))
            {
                var kid = _dragFromFolderKid;
                _openFolder.Children.Remove(kid);
                if (_targetPage >= 0 && _targetPage < _layout.Pages.Count)
                {
                    _layout.Pages[_targetPage].Add(new LaunchpadEntry
                    {
                        Id = kid.Id, Name = kid.Name, Path = kid.Path,
                        IsStoreApp = kid.IsStoreApp, LaunchUri = kid.LaunchUri, Category = kid.Category
                    });
                    if (_openFolder.Children.Count <= 1)
                    {
                        foreach (var lastKid in _openFolder.Children)
                        {
                            _layout.Pages[_targetPage].Add(new LaunchpadEntry
                            {
                                Id = lastKid.Id, Name = lastKid.Name, Path = lastKid.Path,
                                IsStoreApp = lastKid.IsStoreApp, LaunchUri = lastKid.LaunchUri, Category = lastKid.Category
                            });
                        }
                        _layout.Pages[_targetPage].Remove(_openFolder);
                        _closingFolder = null;
                        _openFolder = null;
                        _folderOpenT = 0f;
                    }
                }
                _store.Save(_layout);
            }
            _dirty = true;
            RenderAndCommit();
            return;
        }

        // Open folder modal active?
        if (_openFolder is not null)
        {
            if (HitTestOpenFolderUngroupBtn(x, y))
            {
                UngroupFolder(_openFolder);
                return;
            }
            var kid = HitTestOpenFolderChild(x, y);
            if (kid is not null) LaunchPath(kid.Path);
            else if (!IsInsideOpenFolderCard(x, y))
            {
                // Close ONLY the folder smoothly (do NOT close Launchpad!)
                _closingFolder = _openFolder;
                _openFolder = null;
                StartAnim();
            }
            return;
        }

        // Page dot click
        int dotIdx = HitTestPageDot(x, y);
        if (dotIdx >= 0) { _targetPage = dotIdx; StartAnim(); return; }

        // Icon click
        var (_, entry, _) = HitTestGrid(x, y);
        if (entry is not null)
        {
            if (entry.IsFolder) { _closingFolder = null; _openFolder = entry; StartAnim(); }
            else LaunchPath(entry.Path);
            return;
        }

        // Clicked inside search bar -> keep open
        float s = _dpiScale;
        float bw = 276f * s, bh = 36f * s, bx = (_scrW - bw) * 0.5f, by = 34f * s;
        if (x >= bx && x <= bx + bw && y >= by && y <= by + bh) return;

        // Only close when clicking the far outer margins (above/below the grid), never accidental clicks between icons!
        var grid = GetGridBounds(_scrW, _scrH, s);
        if (x < grid.X || x > grid.X + grid.Width || y > grid.Y + grid.Height + 16f * s)
            HideLaunchpad();
    }

    private void HandleRightClick(int x, int y)
    {
        LaunchpadAppEntry? kid = null;
        LaunchpadEntry? topEntry = null;
        string? targetPath = null;
        string? targetId = null;
        bool isStore = false;
        if (_openFolder is not null)
        {
            kid = HitTestOpenFolderChild(x, y);
            targetPath = kid?.Path;
            targetId = kid?.Id;
            isStore = kid?.IsStoreApp == true;
        }
        else
        {
            var (_, entry, _) = HitTestGrid(x, y);
            if (entry is not null && entry.IsFolder)
            {
                IntPtr fmenu = CreatePopupMenu();
                if (fmenu != IntPtr.Zero)
                {
                    try
                    {
                        AppendMenu(fmenu, 0, CMD_UNGROUP_FOLDER, Localizer.T("lp_ungroup"));
                        GetCursorPos(out var fpt);
                        SetForegroundWindow(_hwnd);
                        uint fcmd = TrackPopupMenu(fmenu, 0x0002 | 0x0080 | 0x0100, fpt.X, fpt.Y, 0, _hwnd, IntPtr.Zero);
                        PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);
                        if (fcmd == CMD_UNGROUP_FOLDER) UngroupFolder(entry);
                    }
                    finally { DestroyMenu(fmenu); }
                }
                return;
            }
            if (entry is not null && !entry.IsFolder)
            {
                topEntry = entry;
                targetPath = entry.Path;
                targetId = entry.Id;
                isStore = entry.IsStoreApp;
            }
        }
        if (string.IsNullOrWhiteSpace(targetPath)) return;

        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, 0, CMD_OPEN, Localizer.T("btn_open"));
            if (!isStore)
            {
                AppendMenu(menu, 0, CMD_ADMIN, Localizer.T("lp_run_admin"));
                AppendMenu(menu, 0, CMD_REVEAL, Localizer.T("lp_reveal"));
            }
            AppendMenu(menu, 0x0800, 0, null);
            AppendMenu(menu, 0, CMD_HIDE_APP, Localizer.T("lp_hide_app"));
            if (kid is not null && _openFolder is not null)
            {
                AppendMenu(menu, 0, CMD_REMOVE_FROM_FOLDER, Localizer.T("lp_remove_from_folder"));
            }
            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenu(menu, 0x0002 | 0x0080 | 0x0100, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CMD_OPEN: LaunchPath(targetPath); break;
                case CMD_ADMIN: LaunchPath(targetPath, runAsAdmin: true); break;
                case CMD_REVEAL:
                    HideLaunchpad();
                    try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{targetPath}\"") { UseShellExecute = true }); } catch { }
                    break;
                case CMD_HIDE_APP when !string.IsNullOrWhiteSpace(targetId):
                    if (!_services.Settings.LaunchpadHiddenIds.Contains(targetId, StringComparer.OrdinalIgnoreCase))
                    {
                        _services.Settings.LaunchpadHiddenIds.Add(targetId);
                        _services.SaveSettingsQuiet();
                    }
                    if (kid is not null && _openFolder is not null) _openFolder.Children.Remove(kid);
                    else if (topEntry is not null && _targetPage >= 0 && _targetPage < _layout.Pages.Count)
                        _layout.Pages[_targetPage].Remove(topEntry);
                    _store.Save(_layout);
                    _dirty = true; RenderAndCommit();
                    break;
                case CMD_REMOVE_FROM_FOLDER when kid is not null && _openFolder is not null:
                    _openFolder.Children.Remove(kid);
                    if (_targetPage >= 0 && _targetPage < _layout.Pages.Count)
                        _layout.Pages[_targetPage].Add(new LaunchpadEntry { Id = kid.Id, Name = kid.Name, Path = kid.Path, IsStoreApp = kid.IsStoreApp, LaunchUri = kid.LaunchUri, Category = kid.Category });
                    if (_openFolder.Children.Count <= 1)
                    {
                        if (_openFolder.Children.Count == 1 && _targetPage >= 0 && _targetPage < _layout.Pages.Count)
                        {
                            var lone = _openFolder.Children[0];
                            _layout.Pages[_targetPage].Add(new LaunchpadEntry { Id = lone.Id, Name = lone.Name, Path = lone.Path, IsStoreApp = lone.IsStoreApp, LaunchUri = lone.LaunchUri, Category = lone.Category });
                        }
                        if (_targetPage >= 0 && _targetPage < _layout.Pages.Count)
                            _layout.Pages[_targetPage].Remove(_openFolder);
                        _openFolder = null;
                        _folderOpenT = 0f;
                    }
                    _store.Save(_layout);
                    _dirty = true; RenderAndCommit();
                    break;
            }
        }
        finally { DestroyMenu(menu); }
    }

    private void HandleKeyDown(int vk)
    {
        if (vk == 0x1B) // Esc
        {
            if (_openFolder is not null) { _closingFolder = _openFolder; _openFolder = null; StartAnim(); }
            else if (!string.IsNullOrEmpty(_query)) { _query = string.Empty; _searchResults.Clear(); _dirty = true; RenderAndCommit(); }
            else HideLaunchpad();
            return;
        }
        if (vk == 0x25 && _openFolder is null && string.IsNullOrEmpty(_query) && _targetPage > 0)
        {
            _targetPage--; StartAnim(); return;
        }
        if (vk == 0x27 && _openFolder is null && string.IsNullOrEmpty(_query) && _targetPage < _layout.Pages.Count - 1)
        {
            _targetPage++; StartAnim(); return;
        }
        if (vk == 0x0D) // Enter
        {
            var target = !string.IsNullOrEmpty(_query)
                ? _searchResults.FirstOrDefault()
                : (_openFolder?.Children.FirstOrDefault() is { } k ? new LaunchpadEntry { Path = k.Path } : null);
            if (target is not null && !string.IsNullOrWhiteSpace(target.Path))
                LaunchPath(target.Path);
        }
    }

    private void HandleChar(char ch)
    {
        if (_openFolder is not null || ch == '\r' || ch == '\n' || ch == '\x1b' || ch == '\t') return;
        if (ch == '\b')
        {
            if (_query.Length > 0) _query = _query[..^1];
        }
        else if (!char.IsControl(ch))
        {
            _query += ch;
        }
        UpdateSearch();
        _dirty = true;
        RenderAndCommit();
    }

    private void UpdateSearch()
    {
        _searchResults.Clear();
        if (string.IsNullOrWhiteSpace(_query)) return;
        string q = _query.Trim();
        var all = new List<LaunchpadEntry>();
        foreach (var page in _layout.Pages)
        {
            foreach (var e in page)
            {
                if (e.IsFolder)
                {
                    foreach (var c in e.Children)
                        if (c.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                            all.Add(new LaunchpadEntry { Id = c.Id, Name = c.Name, Path = c.Path });
                }
                else if (e.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    all.Add(e);
                }
            }
        }
        _searchResults = all
            .OrderByDescending(e => e.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(_cols * _rows)
            .ToList();
    }

    private void LaunchPath(string path, bool runAsAdmin = false)
    {
        HideLaunchpad();
        try
        {
            if (path.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
                return;
            }
            var psi = new ProcessStartInfo(path) { UseShellExecute = true };
            if (runAsAdmin) psi.Verb = "runas";
            Process.Start(psi);
        }
        catch { }
    }

    #endregion

    #region Drawing Helpers & Interop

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
        IntPtr p = CreateRoundPath(x, y, w, h, r);
        GdipCreateSolidFill(argb, out IntPtr br);
        GdipFillPath(g, br, p);
        GdipDeleteBrush(br);
        GdipDeletePath(p);
    }

    private static void StrokeRoundRect(IntPtr g, float x, float y, float w, float h, float r, uint argb, float width)
    {
        if (w <= 0 || h <= 0) return;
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

    private static float GetSystemDpiScale()
    {
        try { return GetDpiForSystem() / 96f; } catch { return 1f; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FinishHide();
        if (ReferenceEquals(_active, this)) _active = null;
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        foreach (var f in new[] { _fontSearch, _fontLabel, _fontFolderTitle, _fontEmpty })
            if (f != IntPtr.Zero) GdipDeleteFont(f);
        if (_fontFamily != IntPtr.Zero) GdipDeleteFontFamily(_fontFamily);
        foreach (var sf in new[] { _sfLeft, _sfCenter, _sfLabel })
            if (sf != IntPtr.Zero) GdipDeleteStringFormat(sf);
        if (_gdipToken != IntPtr.Zero) GdiplusShutdown(_gdipToken);
    }

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SRCCOPY = 0x00CC0020;

    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MOUSEWHEEL = 0x020A;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX { public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName, lpszClassName; public IntPtr hIconSm; }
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
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int idx);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr i, IntPtr n);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, nint id, uint ms, IntPtr fn);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr h, nint id);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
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
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] b, ref BITMAPINFOHEADER bmi, uint u);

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
    [DllImport("gdiplus.dll")] private static extern int GdipSaveGraphics(IntPtr g, out uint state);
    [DllImport("gdiplus.dll")] private static extern int GdipRestoreGraphics(IntPtr g, uint state);
    [DllImport("gdiplus.dll")] private static extern int GdipTranslateWorldTransform(IntPtr g, float dx, float dy, int order);
    [DllImport("gdiplus.dll")] private static extern int GdipScaleWorldTransform(IntPtr g, float sx, float sy, int order);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(IntPtr g, int m);
    [DllImport("gdiplus.dll")] private static extern int GdipSetTextRenderingHint(IntPtr g, int m);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPixelOffsetMode(IntPtr g, int m);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint c, out IntPtr br);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(IntPtr br);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint c, float w, int u, out IntPtr p);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(IntPtr p);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawLine(IntPtr g, IntPtr p, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawEllipse(IntPtr g, IntPtr p, float x, float y, float w, float h);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int f, out IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(IntPtr path, float x, float y, float w, float h, float s, float sw);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(IntPtr g, IntPtr p, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(IntPtr g, IntPtr br, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillRectangle(IntPtr g, IntPtr br, float x, float y, float w, float h);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRect(IntPtr g, IntPtr img, float x, float y, float w, float h);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(IntPtr g, string s, int len, IntPtr f, ref RECTF r, IntPtr sf, IntPtr br);

    #endregion
}
