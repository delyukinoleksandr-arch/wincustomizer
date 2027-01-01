using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Rendering;

namespace WindowsCustomizer.App.Features;

/// <summary>
/// macOS Quick Look for Windows File Explorer &amp; Desktop:
/// - Select any file or folder in Explorer/Desktop and press Spacebar
/// - Instantly opens a sleek frosted floating preview with smooth zoom animation:
///   * Images (PNG/JPG/WEBP/BMP/GIF/ICO) — aspect-fit high-res preview + dimensions
///   * Folders — instant contents list, item count, and size summary (without opening Explorer!)
///   * Text / Code / Markdown / JSON / XML / CSV / Logs — crisp monospace preview
///   * Videos / PDF / Archives / Other — crisp 256px shell thumbnail + metadata + Open button
/// - Space or Esc closes cleanly; Enter opens with default app; ignores text edit/rename boxes!
/// - Static pinned delegates; 0% CPU when disabled.
/// </summary>
public sealed class NativeQuickLookWindow : IDisposable
{
    private const int TIMER_ANIM = 1;
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int VK_SPACE = 0x20;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_RETURN = 0x0D;
    private static readonly IntPtr SYNTHETIC_SPACE_TAG = new(0x5743514C); // "WCQL"

    private static readonly LowLevelKeyboardProc StaticHookProc = KeyboardHookCallback;
    private static readonly WndProcDelegate StaticWndProc = StaticWindowProc;
    private static NativeQuickLookWindow? _instance;

    private readonly IntPtr _gdipToken;
    private readonly IntPtr _fontFamily, _monoFamily;
    private readonly IntPtr _fontTitle, _fontMeta, _fontBody, _fontMono, _fontBtn;
    private readonly IntPtr _sfLeft, _sfCenter, _sfTopLeft;

    private IntPtr _hookHandle;
    private IntPtr _hwnd;
    private bool _disposed;
    private bool _enabled;
    private bool _visible;
    private bool _closing;
    private bool _animActive;
    private float _alpha;
    private float _scale = 0.92f;
    private long _phaseStartMs;

    private string? _currentPath;
    private bool _isFolder;
    private string _title = string.Empty;
    private string _meta = string.Empty;
    private string _textPreview = string.Empty;
    private List<(string Name, bool IsDir, string SizeText)> _folderItems = new();
    private RawImage? _previewImage;

    private int _winX, _winY, _winW, _winH;
    private float _dpi = 1f;
    private byte[]? _frameBgra;
    private IntPtr _memDc, _dibBmp, _dibOldBmp, _dibBits;
    private int _dibW, _dibH;

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".ico", ".tif", ".tiff" };
    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".json", ".xml", ".cs", ".xaml", ".js", ".ts", ".py", ".html", ".css", ".csv", ".log", ".ini", ".cfg", ".yml", ".yaml", ".ps1", ".bat", ".sh", ".sql", ".cpp", ".h", ".rs", ".go", ".java" };

    public NativeQuickLookWindow()
    {
        _instance = this;

        var si = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out _gdipToken, ref si, IntPtr.Zero);
        if (GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out _fontFamily) != 0)
            GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out _fontFamily);
        if (GdipCreateFontFamilyFromName("Cascadia Mono", IntPtr.Zero, out _monoFamily) != 0)
            if (GdipCreateFontFamilyFromName("Consolas", IntPtr.Zero, out _monoFamily) != 0)
                _monoFamily = _fontFamily;

        GdipCreateFont(_fontFamily, 14f, 1, 2, out _fontTitle);
        GdipCreateFont(_fontFamily, 11f, 0, 2, out _fontMeta);
        GdipCreateFont(_fontFamily, 12.2f, 0, 2, out _fontBody);
        GdipCreateFont(_monoFamily, 11f, 0, 2, out _fontMono);
        GdipCreateFont(_fontFamily, 11.5f, 1, 2, out _fontBtn);

        GdipCreateStringFormat(0, 0, out _sfLeft);
        GdipSetStringFormatLineAlign(_sfLeft, 1);
        GdipSetStringFormatTrimming(_sfLeft, 3);
        GdipSetStringFormatFlags(_sfLeft, 0x1000);

        GdipCreateStringFormat(0, 0, out _sfCenter);
        GdipSetStringFormatAlign(_sfCenter, 1);
        GdipSetStringFormatLineAlign(_sfCenter, 1);
        GdipSetStringFormatFlags(_sfCenter, 0x1000);

        GdipCreateStringFormat(0, 0, out _sfTopLeft);
        GdipSetStringFormatTrimming(_sfTopLeft, 3);

        string cls = $"WCQuickLook_{Environment.ProcessId}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
            lpszClassName = cls
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
            cls, "Quick Look", WS_POPUP,
            0, 0, 100, 100,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed || _enabled == enabled) return;
        _enabled = enabled;
        if (enabled)
        {
            _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, StaticHookProc, GetModuleHandle(null), 0);
        }
        else
        {
            if (_hookHandle != IntPtr.Zero) { UnhookWindowsHookEx(_hookHandle); _hookHandle = IntPtr.Zero; }
            HidePreview(immediate: true);
        }
    }

    private static IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && wParam.ToInt32() == WM_KEYDOWN && _instance is not null && _instance._enabled && !_instance._disposed)
            {
                int vk = Marshal.ReadInt32(lParam);
                if (vk == VK_SPACE)
                {
                    // Ignore Space keys re-injected by Quick Look itself!
                    IntPtr extra = Marshal.ReadIntPtr(lParam, 16);
                    if (extra == SYNTHETIC_SPACE_TAG)
                        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

                    if (_instance._visible && !_instance._closing)
                    {
                        App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() => _instance.HidePreview());
                        return (IntPtr)1;
                    }

                    // Ignore Space when modifiers are held (e.g. Alt+Space Spotlight!)
                    bool alt = (GetKeyState(0x12) & 0x8000) != 0;
                    bool ctrl = (GetKeyState(0x11) & 0x8000) != 0;
                    bool shift = (GetKeyState(0x10) & 0x8000) != 0;
                    bool win = (GetKeyState(0x5B) & 0x8000) != 0 || (GetKeyState(0x5C) & 0x8000) != 0;

                    IntPtr fg = GetForegroundWindow();
                    if (!alt && !ctrl && !shift && !win && IsExplorerOrDesktopActiveAndNotEditing(fg, out bool isDesktop))
                    {
                        // CRITICAL FIX: NEVER make out-of-process Shell COM calls inside WH_KEYBOARD_LL!
                        // Windows 11 rejects them with RPC_E_CANTCALLOUT_ININPUTSYNCCALL.
                        // Query selection safely on the UI STA thread and replay Space if nothing is selected.
                        App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() =>
                        {
                            string? sel = GetSelectedExplorerPath(fg, isDesktop);
                            if (!string.IsNullOrWhiteSpace(sel))
                                _instance.ShowPreview(sel);
                            else
                                ReplaySpaceKey();
                        });
                        return (IntPtr)1;
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool IsExplorerOrDesktopActiveAndNotEditing(IntPtr fg, out bool isDesktop)
    {
        isDesktop = false;
        if (fg == IntPtr.Zero) return false;
        var sb = new StringBuilder(128);
        GetClassName(fg, sb, 128);
        string cls = sb.ToString();
        if (cls is "Progman" or "WorkerW")
            isDesktop = true;
        else if (cls is not ("CabinetWClass" or "ExploreWClass"))
            return false;

        // Check focused control isn't a text rename/search/address box
        var gui = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        uint tid = GetWindowThreadProcessId(fg, out _);
        if (GetGUIThreadInfo(tid, ref gui) && gui.hwndFocus != IntPtr.Zero)
        {
            var fsb = new StringBuilder(128);
            GetClassName(gui.hwndFocus, fsb, 128);
            string fcls = fsb.ToString();
            if (fcls.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
                fcls.Contains("TextBox", StringComparison.OrdinalIgnoreCase) ||
                fcls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase) ||
                fcls.Contains("Search", StringComparison.OrdinalIgnoreCase) ||
                fcls.Contains("ComboBox", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string? GetSelectedExplorerPath(IntPtr fg, bool isDesktop)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return null;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            dynamic? windows = shell.Windows();
            if (windows is null) return null;

            if (isDesktop)
            {
                // Desktop isn't enumerated in windows foreach — query SWC_DESKTOP (8) directly!
                try
                {
                    object loc = 0; // CSIDL_DESKTOP
                    object empty = Type.Missing;
                    int deskHwnd = 0;
                    dynamic? deskWin = windows.FindWindowSW(ref loc, ref empty, 8 /* SWC_DESKTOP */, ref deskHwnd, 1 /* SWFO_NEEDDISPATCH */);
                    dynamic? dDoc = deskWin?.Document;
                    dynamic? dItems = dDoc?.SelectedItems();
                    if (dItems is not null && dItems.Count > 0)
                    {
#pragma warning disable CS8602
                        string? p = dItems.Item(0)?.Path;
#pragma warning restore CS8602
                        if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                            return p;
                    }
                }
                catch { }
                return null;
            }

            foreach (dynamic win in windows)
            {
                try
                {
                    IntPtr hwnd = new IntPtr((long)win.HWND);
                    if (hwnd != fg) continue;
                    dynamic? doc = win.Document;
                    dynamic? items = doc?.SelectedItems();
                    if (items is not null && items.Count > 0)
                    {
#pragma warning disable CS8602
                        string? p = items.Item(0)?.Path;
#pragma warning restore CS8602
                        if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                            return p;
                    }
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    private static void ReplaySpaceKey()
    {
        try
        {
            var inputs = new INPUT[2];
            inputs[0] = new INPUT { type = 1, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_SPACE, dwExtraInfo = SYNTHETIC_SPACE_TAG } } };
            inputs[1] = new INPUT { type = 1, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_SPACE, dwFlags = 2 /* KEYUP */, dwExtraInfo = SYNTHETIC_SPACE_TAG } } };
            SendInput(2, inputs, Marshal.SizeOf<INPUT>());
        }
        catch { }
    }

    public async void ShowPreview(string path)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _currentPath = path;
        _isFolder = Directory.Exists(path);
        _title = Path.GetFileName(path.TrimEnd('\\'));
        if (string.IsNullOrEmpty(_title)) _title = path;
        _previewImage = null;
        _textPreview = string.Empty;
        _folderItems.Clear();

        try { _dpi = GetDpiForSystem() / 96f; } catch { _dpi = 1f; }
        int scrW = GetSystemMetrics(0), scrH = GetSystemMetrics(1);
        _winW = (int)Math.Round(Math.Min(720 * _dpi, scrW * 0.72));
        _winH = (int)Math.Round(Math.Min(500 * _dpi, scrH * 0.72));
        _winX = (scrW - _winW) / 2;
        _winY = (scrH - _winH) / 2;

        if (_isFolder)
        {
            LoadFolderPreview(path);
        }
        else if (File.Exists(path))
        {
            var fi = new FileInfo(path);
            string ext = fi.Extension.ToLowerInvariant();
            _meta = $"{ext.TrimStart('.').ToUpperInvariant()} · {FormatSize(fi.Length)} · {fi.LastWriteTime:g}";

            if (ImageExts.Contains(ext))
            {
                _previewImage = await DecodeImageAsync(path, 760);
                if (_previewImage is not null)
                    _meta = $"{ext.TrimStart('.').ToUpperInvariant()} · {_previewImage.Width}×{_previewImage.Height} · {FormatSize(fi.Length)}";
            }
            else if (TextExts.Contains(ext) && fi.Length <= 512 * 1024)
            {
                try
                {
                    string txt = await File.ReadAllTextAsync(path);
                    _textPreview = txt.Length > 3600 ? txt[..3600] + "\n…" : txt;
                }
                catch { }
            }
            else
            {
                _previewImage = HighResIconExtractor.GetIcon(path, 256);
            }
        }

        _closing = false;
        _visible = true;
        _alpha = 0f;
        _scale = 0.93f;
        _phaseStartMs = Environment.TickCount64;
        RenderAndCommit();
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        SetFocus(_hwnd);
        StartAnim();
    }

    private void LoadFolderPreview(string path)
    {
        try
        {
            var di = new DirectoryInfo(path);
            var entries = di.EnumerateFileSystemInfos().Take(80).ToList();
            int dirs = entries.Count(e => e is DirectoryInfo);
            int files = entries.Count - dirs;
            _meta = $"{Localizer.T("ql_folder")} · {dirs} folders, {files} files{(entries.Count >= 80 ? "+" : "")} · {di.LastWriteTime:g}";

            foreach (var e in entries.OrderByDescending(x => x is DirectoryInfo).ThenBy(x => x.Name).Take(14))
            {
                string sz = e is FileInfo f ? FormatSize(f.Length) : "—";
                _folderItems.Add((e.Name, e is DirectoryInfo, sz));
            }
        }
        catch { _meta = Localizer.T("ql_folder"); }
    }

    public void HidePreview(bool immediate = false)
    {
        if (!_visible) return;
        if (immediate) { FinishHide(); return; }
        if (_closing) return;
        _closing = true;
        _phaseStartMs = Environment.TickCount64;
        StartAnim();
    }

    private void FinishHide()
    {
        _visible = false;
        _closing = false;
        StopAnim();
        ShowWindow(_hwnd, SW_HIDE);
        _previewImage = null;
        _frameBgra = null;
        if (_dibOldBmp != IntPtr.Zero && _memDc != IntPtr.Zero) SelectObject(_memDc, _dibOldBmp);
        if (_dibBmp != IntPtr.Zero) { DeleteObject(_dibBmp); _dibBmp = _dibOldBmp = _dibBits = IntPtr.Zero; }
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
    }

    private void StartAnim()
    {
        if (_animActive || _hwnd == IntPtr.Zero) return;
        _animActive = true;
        SetTimer(_hwnd, TIMER_ANIM, 16, IntPtr.Zero);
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
        if (_closing)
        {
            float t = Math.Clamp((now - _phaseStartMs) / 140f, 0f, 1f);
            float e = t * t * t;
            _alpha = 1f - e;
            _scale = 1f - e * 0.06f;
            if (t >= 1f) { FinishHide(); return; }
        }
        else
        {
            float t = Math.Clamp((now - _phaseStartMs) / 180f, 0f, 1f);
            float e = 1f - MathF.Pow(1f - t, 3.2f);
            _alpha = e;
            _scale = 0.93f + e * 0.07f;
            if (t >= 1f) { _alpha = 1f; _scale = 1f; StopAnim(); }
        }
        RenderAndCommit();
    }

    private void RenderAndCommit()
    {
        int w = _winW, h = _winH, len = w * h * 4;
        if (w <= 0 || h <= 0) return;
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
                float s = _dpi;

                // Clean macOS dark frosted Quick Look card
                FillRoundRect(g, 0, 0, w, h, 18f * s, 0xEA1C1E26u);
                StrokeRoundRect(g, 0.5f, 0.5f, w - 1f, h - 1f, 18f * s, 0x42FFFFFFu, 1f);

                // Header bar
                FillRoundRect(g, 0, 0, w, 46f * s, 18f * s, 0x16FFFFFFu);
                DrawText(g, _title, _fontTitle, new RECTF(18f * s, 6f * s, w - 170f * s, 22f * s), 0xF5FFFFFFu, _sfLeft);
                DrawText(g, _meta, _fontMeta, new RECTF(18f * s, 25f * s, w - 170f * s, 16f * s), 0xA8DCE4F0u, _sfLeft);

                // "Open" pill button in top-right
                float bx = w - 134f * s, by = 10f * s, bw = 88f * s, bh = 26f * s;
                FillRoundRect(g, bx, by, bw, bh, 8f * s, 0xFF0A84FFu);
                DrawText(g, Localizer.T("ql_open"), _fontBtn, new RECTF(bx, by, bw, bh), 0xFFFFFFFFu, _sfCenter);

                // Close "×" button
                float cx = w - 38f * s;
                FillRoundRect(g, cx, by, 26f * s, 26f * s, 13f * s, 0x28FFFFFFu);
                DrawText(g, "×", _fontTitle, new RECTF(cx, by, 26f * s, 26f * s), 0xE6FFFFFFu, _sfCenter);

                // Content area
                float bodyX = 18f * s, bodyY = 58f * s, bodyW = w - 36f * s, bodyH = h - 76f * s;
                if (_isFolder)
                {
                    float ry = bodyY;
                    if (_folderItems.Count == 0)
                    {
                        DrawText(g, Localizer.T("ql_empty_folder"), _fontBody, new RECTF(bodyX, bodyY, bodyW, bodyH), 0xA0FFFFFFu, _sfCenter);
                    }
                    else
                    {
                        foreach (var (name, isDir, sz) in _folderItems)
                        {
                            if (ry + 24f * s > bodyY + bodyH) break;
                            string icon = isDir ? "▸ " : "  ";
                            DrawText(g, icon + name, _fontBody, new RECTF(bodyX, ry, bodyW - 88f * s, 22f * s), 0xECFFFFFFu, _sfLeft);
                            DrawText(g, sz, _fontMeta, new RECTF(bodyX + bodyW - 84f * s, ry, 80f * s, 22f * s), 0x98DCE4F0u, _sfCenter);
                            ry += 25f * s;
                        }
                    }
                }
                else if (!string.IsNullOrEmpty(_textPreview))
                {
                    FillRoundRect(g, bodyX, bodyY, bodyW, bodyH, 10f * s, 0x24000000u);
                    DrawText(g, _textPreview, _fontMono, new RECTF(bodyX + 12f * s, bodyY + 10f * s, bodyW - 24f * s, bodyH - 20f * s), 0xE8EAF0FAu, _sfTopLeft);
                }
                else if (_previewImage is not null)
                {
                    float sc = Math.Min(bodyW / Math.Max(1f, _previewImage.Width), bodyH / Math.Max(1f, _previewImage.Height));
                    float iw = _previewImage.Width * sc;
                    float ih = _previewImage.Height * sc;
                    float ix = bodyX + (bodyW - iw) * 0.5f;
                    float iy = bodyY + (bodyH - ih) * 0.5f;
                    GCHandle ipin = GCHandle.Alloc(_previewImage.Bgra, GCHandleType.Pinned);
                    try
                    {
                        GdipCreateBitmapFromScan0(_previewImage.Width, _previewImage.Height, _previewImage.Width * 4, 0x000E200B, ipin.AddrOfPinnedObject(), out IntPtr ibmp);
                        if (ibmp != IntPtr.Zero) { GdipDrawImageRect(g, ibmp, ix, iy, iw, ih); GdipDisposeImage(ibmp); }
                    }
                    finally { ipin.Free(); }
                }
                else
                {
                    DrawText(g, _title, _fontTitle, new RECTF(bodyX, bodyY, bodyW, bodyH), 0xB8FFFFFFu, _sfCenter);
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
            if (_memDc == IntPtr.Zero) _memDc = CreateCompatibleDC(sdc);
            if (_dibBmp == IntPtr.Zero || _dibW != w || _dibH != h)
            {
                if (_dibOldBmp != IntPtr.Zero) SelectObject(_memDc, _dibOldBmp);
                if (_dibBmp != IntPtr.Zero) DeleteObject(_dibBmp);
                var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
                _dibBmp = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
                if (_dibBmp != IntPtr.Zero) { _dibOldBmp = SelectObject(_memDc, _dibBmp); _dibW = w; _dibH = h; }
            }
            Marshal.Copy(_frameBgra, 0, _dibBits, len);
            byte ca = (byte)Math.Clamp((int)MathF.Round(_alpha * 255f), 0, 255);
            int yOff = (int)Math.Round((1f - _scale) * 28f * _dpi);
            var ptDst = new POINT { X = _winX, Y = _winY + yOff };
            var size = new SIZE { cx = w, cy = h };
            var ptSrc = new POINT();
            var bf = new BLENDFUNCTION { SourceConstantAlpha = ca, AlphaFormat = 1 };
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
                switch (msg)
                {
                    case 0x0006: // WM_ACTIVATE — close cleanly when clicking outside
                        if ((wParam.ToInt64() & 0xFFFF) == 0 && _instance._visible && !_instance._closing)
                            _instance.HidePreview();
                        return IntPtr.Zero;
                    case 0x0113: // WM_TIMER
                        if (wParam.ToInt32() == TIMER_ANIM) _instance.OnAnimTick();
                        return IntPtr.Zero;
                    case WM_KEYDOWN:
                        int vk = wParam.ToInt32();
                        if (vk is VK_ESCAPE or VK_SPACE) _instance.HidePreview();
                        else if (vk == VK_RETURN && !string.IsNullOrWhiteSpace(_instance._currentPath))
                        {
                            string p = _instance._currentPath;
                            _instance.HidePreview();
                            try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); } catch { }
                        }
                        return IntPtr.Zero;
                    case 0x0201: // WM_LBUTTONDOWN
                        int mx = (short)(lParam.ToInt64() & 0xFFFF);
                        int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                        float s = _instance._dpi;
                        if (my >= 6 * s && my <= 42 * s)
                        {
                            if (mx >= _instance._winW - 44 * s) { _instance.HidePreview(); return IntPtr.Zero; }
                            if (mx >= _instance._winW - 140 * s && mx <= _instance._winW - 44 * s && !string.IsNullOrWhiteSpace(_instance._currentPath))
                            {
                                string p = _instance._currentPath;
                                _instance.HidePreview();
                                try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); } catch { }
                                return IntPtr.Zero;
                            }
                        }
                        return IntPtr.Zero;
                }
            }
        }
        catch { }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static async Task<RawImage?> DecodeImageAsync(string path, int maxSide)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using IRandomAccessStream stream = await file.OpenReadAsync();
            var dec = await BitmapDecoder.CreateAsync(stream);
            double sc = Math.Min(1.0, (double)maxSide / Math.Max(dec.PixelWidth, dec.PixelHeight));
            uint dw = Math.Max(1, (uint)Math.Round(dec.PixelWidth * sc));
            uint dh = Math.Max(1, (uint)Math.Round(dec.PixelHeight * sc));
            var tr = new BitmapTransform { ScaledWidth = dw, ScaledHeight = dh, InterpolationMode = BitmapInterpolationMode.Linear };
            var data = await dec.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, tr, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            return new RawImage((int)dw, (int)dh, data.DetachPixelData());
        }
        catch { return null; }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        return $"{mb / 1024.0:0.00} GB";
    }

    private static IntPtr CreateRoundPath(float x, float y, float w, float h, float r)
    {
        r = Math.Min(r, Math.Min(w, h) * 0.5f);
        float d = r * 2f;
        GdipCreatePath(0, out IntPtr p);
        GdipAddPathArc(p, x, y, d, d, 180f, 90f);
        GdipAddPathArc(p, x + w - d, y, d, d, 270f, 90f);
        GdipAddPathArc(p, x + w - d, y + h - d, d, d, 0f, 90f);
        GdipAddPathArc(p, x, y + h - d, d, d, 90f, 90f);
        GdipClosePathFigure(p);
        return p;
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetEnabled(false);
        FinishHide();
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        foreach (var f in new[] { _fontTitle, _fontMeta, _fontBody, _fontMono, _fontBtn }) if (f != IntPtr.Zero) GdipDeleteFont(f);
        if (_monoFamily != IntPtr.Zero && _monoFamily != _fontFamily) GdipDeleteFontFamily(_monoFamily);
        if (_fontFamily != IntPtr.Zero) GdipDeleteFontFamily(_fontFamily);
        foreach (var sf in new[] { _sfLeft, _sfCenter, _sfTopLeft }) if (sf != IntPtr.Zero) GdipDeleteStringFormat(sf);
        if (_gdipToken != IntPtr.Zero) GdiplusShutdown(_gdipToken);
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr WndProcDelegate(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASSEX { public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName, lpszClassName; public IntPtr hIconSm; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct RECTF(float x, float y, float w, float h) { public float X = x, Y = y, Width = w, Height = h; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint GdiplusVersion; public IntPtr DebugEventCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }
    [StructLayout(LayoutKind.Sequential)] private struct GUITHREADINFO { public uint cbSize, flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public RECT rcCaret; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public INPUTUNION u; }
    [StructLayout(LayoutKind.Explicit)] private struct INPUTUNION { [FieldOffset(0)] public KEYBDINPUT ki; [FieldOffset(0)] public MOUSEINPUT mi; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO gti);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern short GetKeyState(int vk);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr i, IntPtr n);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int idx);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, nint id, uint ms, IntPtr fn);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr h, nint id);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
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
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRect(IntPtr g, IntPtr img, float x, float y, float w, float h);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(IntPtr g, string s, int len, IntPtr f, ref RECTF r, IntPtr sf, IntPtr br);
}
