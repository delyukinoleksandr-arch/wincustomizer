using System.Diagnostics;
using System.Runtime.InteropServices;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Privacy;

namespace WindowsCustomizer.App.Features;

/// <summary>
/// macOS Control Center-style top-right Privacy Indicator + live Edge Light popover:
/// - Orange dot = Microphone active; Green dot = Camera active.
/// - Clicking the pill expands a sleek frosted Liquid Glass popover showing:
///     1. Exact active apps using Mic / Camera
///     2. Built-in Edge Light controls (On/Off, Auto on Camera, Brightness, Width, Color Temp warm↔cool)
///        — live updates Edge Light immediately without opening Windows Customizer!
///     3. Footer shortcuts: Privacy Settings &amp; Open Customizer.
/// - Clicking outside closes only the popover; the dot stays visible while mic/camera is active.
/// </summary>
public sealed class NativePrivacyIndicator : IDisposable
{
    private static readonly WndProcDelegate StaticProc = StaticWindowProc;
    private static NativePrivacyIndicator? _instance;

    private readonly AppServices _services;
    private readonly IntPtr _gdipToken;
    private readonly IntPtr _fontFamily, _fontTitle, _fontApp, _fontSub, _fontSection, _fontVal;
    private readonly IntPtr _sfLeft, _sfCenter, _sfRight;

    private IntPtr _hwnd;
    private bool _disposed;
    private bool _enabled;
    private bool _popupOpen;
    private bool _pinnedPreview;
    private PrivacyStatus _status = PrivacyStatus.Empty;
    private float _dpi = 1f;
    private int _winX, _winY, _winW, _winH;

    // Slider drag state (0=none, 1=brightness, 2=width, 3=temp)
    private int _dragSlider;

    private byte[]? _frameBgra;
    private IntPtr _memDc, _dibBmp, _dibOldBmp, _dibBits;
    private int _dibW, _dibH;

    // Cached interactive rects inside popover (client coords)
    private RECTF _rcEdgeToggle, _rcAutoToggle;
    private RECTF _rcBrightTrack, _rcWidthTrack, _rcTempTrack;
    private RECTF _rcFooterPrivacy, _rcFooterOpen;

    public NativePrivacyIndicator(AppServices services)
    {
        _services = services;
        _instance = this;

        var si = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out _gdipToken, ref si, IntPtr.Zero);
        if (GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out _fontFamily) != 0)
            GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out _fontFamily);

        GdipCreateFont(_fontFamily, 12.5f, 1, 2, out _fontTitle);
        GdipCreateFont(_fontFamily, 10f, 1, 2, out _fontSection);
        GdipCreateFont(_fontFamily, 11.8f, 0, 2, out _fontApp);
        GdipCreateFont(_fontFamily, 10.2f, 0, 2, out _fontSub);
        GdipCreateFont(_fontFamily, 10.6f, 1, 2, out _fontVal);

        GdipCreateStringFormat(0, 0, out _sfLeft);
        GdipSetStringFormatLineAlign(_sfLeft, 1);
        GdipSetStringFormatTrimming(_sfLeft, 3);
        GdipSetStringFormatFlags(_sfLeft, 0x1000);

        GdipCreateStringFormat(0, 0, out _sfCenter);
        GdipSetStringFormatAlign(_sfCenter, 1);
        GdipSetStringFormatLineAlign(_sfCenter, 1);
        GdipSetStringFormatFlags(_sfCenter, 0x1000);

        GdipCreateStringFormat(0, 0, out _sfRight);
        GdipSetStringFormatAlign(_sfRight, 2);
        GdipSetStringFormatLineAlign(_sfRight, 1);
        GdipSetStringFormatFlags(_sfRight, 0x1000);

        string cls = $"WCPrivacyCC_{Environment.ProcessId}";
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
            cls, "Privacy & Edge Light", WS_POPUP,
            0, 0, 48, 24,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    public void UpdateStatus(PrivacyStatus status, bool enabled)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _enabled = enabled;
        _status = status;

        if (!_pinnedPreview && (!_enabled || !status.AnyActive))
        {
            if (!_popupOpen)
            {
                ShowWindow(_hwnd, SW_HIDE);
            }
            else
            {
                _popupOpen = false;
                ShowWindow(_hwnd, SW_HIDE);
            }
            return;
        }

        RenderAndCommit();
        ShowWindow(_hwnd, _popupOpen ? SW_SHOW : SW_SHOWNOACTIVATE);
    }

    /// <summary>Opens the Control Center Edge Light popover on demand (even when camera is off).</summary>
    public void ShowControlPopover()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _pinnedPreview = true;
        _popupOpen = true;
        _status = _services.PrivacyMonitor.Sample();
        RenderAndCommit();
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        SetFocus(_hwnd);
    }

    private void ClosePopover()
    {
        _popupOpen = false;
        _pinnedPreview = false;
        _dragSlider = 0;
        if (_enabled && _status.AnyActive)
        {
            RenderAndCommit();
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        }
        else
        {
            ShowWindow(_hwnd, SW_HIDE);
        }
    }

    private void RenderAndCommit()
    {
        try { _dpi = GetDpiForSystem() / 96f; } catch { _dpi = 1f; }
        int scrW = GetSystemMetrics(0);
        var set = _services.Settings;
        bool edgeActive = set.EnableEdgeLight || (set.EdgeLightAutoOnCamera && _status.CameraActive);

        int dotCount = (_status.MicActive ? 1 : 0) + (_status.CameraActive ? 1 : 0);
        if (!_popupOpen)
        {
            _winW = (int)Math.Round((Math.Max(1, dotCount) == 2 ? 48 : 30) * _dpi);
            _winH = (int)Math.Round(24 * _dpi);
        }
        else
        {
            int appRows = Math.Max(1, _status.Apps.Count);
            _winW = (int)Math.Round(298 * _dpi);
            _winH = (int)Math.Round((42 + appRows * 26 + 14 + 196 + 44) * _dpi);
        }

        _winX = scrW - _winW - (int)Math.Round(14 * _dpi);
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
                    // Sleek top-right pill with soft halo
                    FillRoundRect(g, 0, 0, w, h, h * 0.5f, 0xCC16181Eu);
                    StrokeRoundRect(g, 0.5f, 0.5f, w - 1f, h - 1f, h * 0.5f, edgeActive ? 0x99FBBF24u : 0x44FFFFFFu, edgeActive ? 1.3f : 1f);

                    float dSz = 8.5f * s;
                    float gap = 6.5f * s;
                    float total = dotCount * dSz + Math.Max(0, dotCount - 1) * gap;
                    float dx = (w - total) * 0.5f;
                    float dy = (h - dSz) * 0.5f;

                    if (_status.CameraActive)
                    {
                        FillEllipse(g, dx - 2f * s, dy - 2f * s, dSz + 4f * s, dSz + 4f * s, 0x4430D158u);
                        FillEllipse(g, dx, dy, dSz, dSz, 0xFF30D158u); // macOS green camera dot
                        dx += dSz + gap;
                    }
                    if (_status.MicActive)
                    {
                        FillEllipse(g, dx - 2f * s, dy - 2f * s, dSz + 4f * s, dSz + 4f * s, 0x44FF9F0Au);
                        FillEllipse(g, dx, dy, dSz, dSz, 0xFFFF9F0Au); // macOS orange mic dot
                    }
                }
                else
                {
                    // Multi-layer macOS Liquid Glass Control Center popover
                    FillRoundRect(g, 0, 0, w, h, 18f * s, 0xEA181B22u);
                    FillRoundRect(g, 1f, 1f, w - 2f, h - 2f, 17f * s, 0x16FFFFFFu);
                    FillRoundRect(g, 14f * s, 1.5f * s, w - 28f * s, 16f * s, 10f * s, 0x1AFFFFFFu);
                    StrokeRoundRect(g, 0.5f, 0.5f, w - 1f, h - 1f, 18f * s, 0x4AFFFFFFu, 1.1f);

                    float pad = 16f * s;
                    float innerW = w - pad * 2f;

                    // Section 1: Active Privacy Access
                    DrawText(g, Localizer.T("priv_popup_title").ToUpperInvariant(), _fontSection, new RECTF(pad, 13f * s, innerW, 16f * s), 0x99DCE4F0u, _sfLeft);

                    float y = 34f * s;
                    if (_status.Apps.Count == 0)
                    {
                        DrawText(g, Localizer.T("priv_idle"), _fontSub, new RECTF(pad, y, innerW, 22f * s), 0xB8DCE4F0u, _sfLeft);
                        y += 26f * s;
                    }
                    else
                    {
                        foreach (var app in _status.Apps)
                        {
                            float dx = pad;
                            if (app.UsesCamera) { FillEllipse(g, dx, y + 7.5f * s, 7.5f * s, 7.5f * s, 0xFF30D158u); dx += 11f * s; }
                            if (app.UsesMic) { FillEllipse(g, dx, y + 7.5f * s, 7.5f * s, 7.5f * s, 0xFFFF9F0Au); dx += 11f * s; }
                            string kind = (app.UsesCamera && app.UsesMic) ? Localizer.T("priv_cam_mic")
                                : (app.UsesCamera ? Localizer.T("priv_cam") : Localizer.T("priv_mic"));
                            DrawText(g, app.DisplayName, _fontApp, new RECTF(dx + 4f * s, y, innerW - (dx - pad) - 74f * s, 22f * s), 0xF5FFFFFFu, _sfLeft);
                            DrawText(g, kind, _fontSub, new RECTF(w - pad - 72f * s, y, 72f * s, 22f * s), 0x9EDCE4F0u, _sfRight);
                            y += 26f * s;
                        }
                    }

                    // Divider
                    y += 6f * s;
                    FillRect(g, pad, y, innerW, MathF.Max(1f, s * 0.8f), 0x26FFFFFFu);
                    y += 10f * s;

                    // Section 2: Edge Light Quick Control Card
                    float cardH = 178f * s;
                    FillRoundRect(g, pad - 4f * s, y, innerW + 8f * s, cardH, 13f * s, 0x1EFFFFFFu);
                    StrokeRoundRect(g, pad - 4f * s, y, innerW + 8f * s, cardH, 13f * s, 0x28FFFFFFu, 0.9f);

                    float cy = y + 10f * s;
                    float cardL = pad + 8f * s;
                    float cardW = innerW - 16f * s;

                    // Edge Light header + toggle pill
                    var (tr, tg, tb) = NativeEdgeLightOverlay.KelvinToRgb(set.EdgeLightTemperatureK);
                    uint tempArgb = 0xFF000000u | ((uint)(tr * 255) << 16) | ((uint)(tg * 255) << 8) | (uint)(tb * 255);
                    FillEllipse(g, cardL, cy + 5f * s, 11f * s, 11f * s, edgeActive ? tempArgb : 0x669AA3B2u);
                    DrawText(g, "Edge Light", _fontTitle, new RECTF(cardL + 18f * s, cy, 130f * s, 21f * s), 0xF8FFFFFFu, _sfLeft);

                    _rcEdgeToggle = new RECTF(cardL + cardW - 42f * s, cy, 42f * s, 22f * s);
                    DrawToggle(g, _rcEdgeToggle, set.EnableEdgeLight, 0xFFF59E0Bu, s);
                    cy += 29f * s;

                    // Auto on camera row
                    DrawText(g, Localizer.T("edge_auto"), _fontSub, new RECTF(cardL, cy, cardW - 44f * s, 19f * s), 0xD4E2EAF5u, _sfLeft);
                    _rcAutoToggle = new RECTF(cardL + cardW - 36f * s, cy + 1f * s, 36f * s, 18f * s);
                    DrawToggle(g, _rcAutoToggle, set.EdgeLightAutoOnCamera, 0xFF30D158u, s);
                    cy += 27f * s;

                    // Slider 1: Brightness
                    float bNorm = (float)Math.Clamp((set.EdgeLightBrightness - 0.15) / (1.0 - 0.15), 0, 1);
                    DrawText(g, Localizer.T("edge_brightness"), _fontSub, new RECTF(cardL, cy, 140f * s, 16f * s), 0xCBD8E2F0u, _sfLeft);
                    DrawText(g, $"{(int)Math.Round(set.EdgeLightBrightness * 100)}%", _fontVal, new RECTF(cardL + cardW - 56f * s, cy, 56f * s, 16f * s), 0xF5FFFFFFu, _sfRight);
                    _rcBrightTrack = new RECTF(cardL, cy + 19f * s, cardW, 12f * s);
                    DrawSlider(g, _rcBrightTrack, bNorm, 0xFFFFFFFFu, false, s);
                    cy += 38f * s;

                    // Slider 2: Width
                    float wNorm = (float)Math.Clamp((set.EdgeLightWidthDip - 28.0) / (150.0 - 28.0), 0, 1);
                    DrawText(g, Localizer.T("edge_width"), _fontSub, new RECTF(cardL, cy, 140f * s, 16f * s), 0xCBD8E2F0u, _sfLeft);
                    DrawText(g, $"{(int)Math.Round(set.EdgeLightWidthDip)} px", _fontVal, new RECTF(cardL + cardW - 56f * s, cy, 56f * s, 16f * s), 0xF5FFFFFFu, _sfRight);
                    _rcWidthTrack = new RECTF(cardL, cy + 19f * s, cardW, 12f * s);
                    DrawSlider(g, _rcWidthTrack, wNorm, 0xFF60A5FAu, false, s);
                    cy += 38f * s;

                    // Slider 3: Color Temp (Warm <-> Cool gradient!)
                    float kNorm = (float)Math.Clamp((set.EdgeLightTemperatureK - 2700.0) / (6500.0 - 2700.0), 0, 1);
                    DrawText(g, Localizer.T("edge_temp"), _fontSub, new RECTF(cardL, cy, 175f * s, 16f * s), 0xCBD8E2F0u, _sfLeft);
                    DrawText(g, $"{set.EdgeLightTemperatureK} K", _fontVal, new RECTF(cardL + cardW - 60f * s, cy, 60f * s, 16f * s), tempArgb, _sfRight);
                    _rcTempTrack = new RECTF(cardL, cy + 19f * s, cardW, 12f * s);
                    DrawSlider(g, _rcTempTrack, kNorm, tempArgb, true, s);

                    // Footer buttons
                    float fy = h - 34f * s;
                    float halfW = (innerW - 8f * s) * 0.5f;
                    _rcFooterPrivacy = new RECTF(pad, fy, halfW, 24f * s);
                    _rcFooterOpen = new RECTF(pad + halfW + 8f * s, fy, halfW, 24f * s);

                    FillRoundRect(g, _rcFooterPrivacy.X, _rcFooterPrivacy.Y, _rcFooterPrivacy.Width, _rcFooterPrivacy.Height, 8f * s, 0x22FFFFFFu);
                    DrawText(g, Localizer.T("priv_open_settings"), _fontSub, _rcFooterPrivacy, 0xE8FFFFFFu, _sfCenter);

                    FillRoundRect(g, _rcFooterOpen.X, _rcFooterOpen.Y, _rcFooterOpen.Width, _rcFooterOpen.Height, 8f * s, 0x330A84FFu);
                    DrawText(g, Localizer.T("priv_open_app"), _fontSub, _rcFooterOpen, 0xF5FFFFFFu, _sfCenter);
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

    private static void DrawToggle(IntPtr g, RECTF rc, bool isOn, uint onColor, float s)
    {
        float r = rc.Height * 0.5f;
        FillRoundRect(g, rc.X, rc.Y, rc.Width, rc.Height, r, isOn ? onColor : 0x3AFFFFFFu);
        StrokeRoundRect(g, rc.X, rc.Y, rc.Width, rc.Height, r, isOn ? 0x55FFFFFFu : 0x26FFFFFFu, 0.8f);
        float knob = rc.Height - 4f * s;
        float kx = isOn ? rc.X + rc.Width - knob - 2f * s : rc.X + 2f * s;
        FillEllipse(g, kx, rc.Y + 2f * s, knob, knob, 0xFFFFFFFFu);
    }

    private static void DrawSlider(IntPtr g, RECTF track, float norm, uint fillColor, bool tempGradient, float s)
    {
        float barH = 6f * s;
        float by = track.Y + (track.Height - barH) * 0.5f;
        float br = barH * 0.5f;

        if (tempGradient)
        {
            // Render warm-to-cool gradient segments cleanly
            int segs = 12;
            float sw = track.Width / segs;
            for (int i = 0; i < segs; i++)
            {
                float k = 2700f + (6500f - 2700f) * (i / (segs - 1f));
                var (r, gg, b) = NativeEdgeLightOverlay.KelvinToRgb((int)k);
                uint c = 0xEE000000u | ((uint)(r * 255) << 16) | ((uint)(gg * 255) << 8) | (uint)(b * 255);
                FillRoundRect(g, track.X + i * sw, by, sw + 1.5f, barH, i == 0 || i == segs - 1 ? br : 0f, c);
            }
        }
        else
        {
            FillRoundRect(g, track.X, by, track.Width, barH, br, 0x34FFFFFFu);
            float fw = Math.Max(barH, track.Width * norm);
            FillRoundRect(g, track.X, by, fw, barH, br, fillColor);
        }

        float knob = 13f * s;
        float kx = track.X + (track.Width - knob) * norm;
        float ky = track.Y + (track.Height - knob) * 0.5f;
        FillEllipse(g, kx - 1f, ky + 1f, knob + 2f, knob + 2f, 0x44000000u);
        FillEllipse(g, kx, ky, knob, knob, 0xFFFFFFFFu);
    }

    private static bool Hit(RECTF rc, int x, int y, float pad = 4f) =>
        x >= rc.X - pad && x <= rc.X + rc.Width + pad && y >= rc.Y - pad && y <= rc.Y + rc.Height + pad;

    private void ApplySliderAt(int mx)
    {
        var set = _services.Settings;
        bool changed = false;
        if (_dragSlider == 1)
        {
            double n = Math.Clamp((mx - _rcBrightTrack.X) / Math.Max(1f, _rcBrightTrack.Width), 0, 1);
            set.EdgeLightBrightness = 0.15 + n * (1.0 - 0.15);
            changed = true;
        }
        else if (_dragSlider == 2)
        {
            double n = Math.Clamp((mx - _rcWidthTrack.X) / Math.Max(1f, _rcWidthTrack.Width), 0, 1);
            set.EdgeLightWidthDip = 28.0 + n * (150.0 - 28.0);
            changed = true;
        }
        else if (_dragSlider == 3)
        {
            double n = Math.Clamp((mx - _rcTempTrack.X) / Math.Max(1f, _rcTempTrack.Width), 0, 1);
            int k = (int)Math.Round((2700.0 + n * (6500.0 - 2700.0)) / 50.0) * 50;
            set.EdgeLightTemperatureK = Math.Clamp(k, 2700, 6500);
            changed = true;
        }
        if (changed)
        {
            // Auto turn on Edge Light if user drags slider while it's off
            if (!set.EnableEdgeLight) set.EnableEdgeLight = true;
            App.MainWindowInstance?.RefreshMacFeaturesState();
            App.MainWindowInstance?.RefreshEdgeLightVisuals();
            RenderAndCommit();
        }
    }

    private static IntPtr StaticWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_instance is not null && !_instance._disposed && hWnd == _instance._hwnd)
                return _instance.HandleMessage(hWnd, msg, wParam, lParam);
        }
        catch { }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private IntPtr HandleMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_ACTIVATE:
                if ((wParam.ToInt64() & 0xFFFF) == 0 && _popupOpen && _dragSlider == 0)
                {
                    ClosePopover();
                }
                return IntPtr.Zero;

            case WM_KEYDOWN:
                if (wParam.ToInt32() == 0x1B && _popupOpen) ClosePopover();
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
            {
                int mx = (short)(lParam.ToInt64() & 0xFFFF);
                int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

                if (!_popupOpen)
                {
                    _popupOpen = true;
                    _status = _services.PrivacyMonitor.Sample();
                    RenderAndCommit();
                    ShowWindow(_hwnd, SW_SHOW);
                    SetForegroundWindow(_hwnd);
                    SetFocus(_hwnd);
                    return IntPtr.Zero;
                }

                if (Hit(_rcEdgeToggle, mx, my, 6f))
                {
                    _services.Settings.EnableEdgeLight = !_services.Settings.EnableEdgeLight;
                    _services.SaveSettingsQuiet();
                    App.MainWindowInstance?.RefreshMacFeaturesState();
                    RenderAndCommit();
                    return IntPtr.Zero;
                }
                if (Hit(_rcAutoToggle, mx, my, 6f))
                {
                    _services.Settings.EdgeLightAutoOnCamera = !_services.Settings.EdgeLightAutoOnCamera;
                    _services.SaveSettingsQuiet();
                    App.MainWindowInstance?.RefreshMacFeaturesState();
                    RenderAndCommit();
                    return IntPtr.Zero;
                }
                if (Hit(_rcBrightTrack, mx, my, 6f)) { _dragSlider = 1; SetCapture(hWnd); ApplySliderAt(mx); return IntPtr.Zero; }
                if (Hit(_rcWidthTrack, mx, my, 6f)) { _dragSlider = 2; SetCapture(hWnd); ApplySliderAt(mx); return IntPtr.Zero; }
                if (Hit(_rcTempTrack, mx, my, 6f)) { _dragSlider = 3; SetCapture(hWnd); ApplySliderAt(mx); return IntPtr.Zero; }

                if (Hit(_rcFooterPrivacy, mx, my, 2f))
                {
                    ClosePopover();
                    string page = _status.CameraActive ? "ms-settings:privacy-webcam" : "ms-settings:privacy-microphone";
                    try { Process.Start(new ProcessStartInfo(page) { UseShellExecute = true }); } catch { }
                    return IntPtr.Zero;
                }
                if (Hit(_rcFooterOpen, mx, my, 2f))
                {
                    ClosePopover();
                    App.MainWindowInstance?.ShowFromTray();
                    App.MainWindowInstance?.NavigateTo("edgelight");
                    return IntPtr.Zero;
                }
                return IntPtr.Zero;
            }

            case WM_MOUSEMOVE:
                if (_dragSlider != 0)
                {
                    int mx = (short)(lParam.ToInt64() & 0xFFFF);
                    ApplySliderAt(mx);
                    return IntPtr.Zero;
                }
                break;

            case WM_LBUTTONUP:
                if (_dragSlider != 0)
                {
                    _dragSlider = 0;
                    ReleaseCapture();
                    _services.SaveSettingsQuiet();
                    return IntPtr.Zero;
                }
                break;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static void FillEllipse(IntPtr g, float x, float y, float w, float h, uint argb)
    {
        GdipCreateSolidFill(argb, out IntPtr br);
        GdipFillEllipse(g, br, x, y, w, h);
        GdipDeleteBrush(br);
    }

    private static void FillRect(IntPtr g, float x, float y, float w, float h, uint argb)
    {
        GdipCreateSolidFill(argb, out IntPtr br);
        GdipFillRectangle(g, br, x, y, w, h);
        GdipDeleteBrush(br);
    }

    private static IntPtr CreateRoundPath(float x, float y, float w, float h, float r)
    {
        r = Math.Min(r, Math.Min(w, h) * 0.5f);
        float d = r * 2f;
        GdipCreatePath(0, out IntPtr path);
        if (d <= 0.5f) { GdipAddPathRectangle(path, x, y, w, h); return path; }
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
        foreach (var f in new[] { _fontTitle, _fontSection, _fontApp, _fontSub, _fontVal }) if (f != IntPtr.Zero) GdipDeleteFont(f);
        if (_fontFamily != IntPtr.Zero) GdipDeleteFontFamily(_fontFamily);
        foreach (var sf in new[] { _sfLeft, _sfCenter, _sfRight }) if (sf != IntPtr.Zero) GdipDeleteStringFormat(sf);
        if (_gdipToken != IntPtr.Zero) GdiplusShutdown(_gdipToken);
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_SHOW = 5;
    private const uint WM_ACTIVATE = 0x0006;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;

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
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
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
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathRectangle(IntPtr path, float x, float y, float w, float h);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(IntPtr path, float x, float y, float w, float h, float s, float sw);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(IntPtr g, IntPtr p, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(IntPtr g, IntPtr br, IntPtr path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillRectangle(IntPtr g, IntPtr br, float x, float y, float w, float h);
    [DllImport("gdiplus.dll")] private static extern int GdipFillEllipse(IntPtr g, IntPtr br, float x, float y, float w, float h);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(IntPtr g, string s, int len, IntPtr f, ref RECTF r, IntPtr sf, IntPtr br);
}
