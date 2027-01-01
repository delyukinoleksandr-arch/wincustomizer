using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WindowsCustomizer.Core.Trackpad;

/// <summary>
/// Manages genuine Windows Precision Touchpad settings (Natural Scroll, Tap-to-Click,
/// Two-Finger Right Click, Pinch-to-Zoom) via HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\PrecisionTouchPad
/// AND listens to real Raw Input HID Touchpad contacts (UsagePage 0x0D, Usage 0x05)
/// to trigger macOS-style multi-finger gestures (Mission Control, Spaces, Show Desktop, Launchpad).
/// </summary>
public sealed class TrackpadManager
{
    private const string PtpRegPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\PrecisionTouchPad";

    public static bool HasPrecisionTouchpad()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PtpRegPath);
            if (key is not null) return true;
        }
        catch { }

        try
        {
            uint count = 0;
            uint size = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
            if (GetRawInputDeviceList(null, ref count, size) == 0 && count > 0)
            {
                var list = new RAWINPUTDEVICELIST[count];
                if (GetRawInputDeviceList(list, ref count, size) > 0)
                {
                    foreach (var d in list)
                    {
                        if (d.dwType != 2 /* RIM_TYPEHID */) continue;
                        uint cb = (uint)Marshal.SizeOf<RID_DEVICE_INFO>();
                        var info = new RID_DEVICE_INFO { cbSize = cb };
                        if (GetRawInputDeviceInfo(d.hDevice, 0x2000000B /* RIDI_DEVICEINFO */, ref info, ref cb) > 0)
                        {
                            if (info.hid.usUsagePage == 0x0D && info.hid.usUsage == 0x05)
                                return true;
                        }
                    }
                }
            }
        }
        catch { }
        return false;
    }

    public static (bool NaturalScroll, bool TapToClick, bool TwoFingerRightClick, bool PinchZoom) ReadSettings()
    {
        bool natural = false, tap = true, right2 = true, zoom = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PtpRegPath);
            if (key is not null)
            {
                // ScrollDirection: 0 = down moves content down (natural/macOS on Win11!), 1 = traditional
                if (key.GetValue("ScrollDirection") is int sd) natural = sd == 0;
                if (key.GetValue("TapsEnabled") is int te) tap = te != 0;
                if (key.GetValue("TwoFingerTapEnabled") is int rt) right2 = rt != 0;
                if (key.GetValue("ZoomEnabled") is int ze) zoom = ze != 0;
            }
        }
        catch { }
        return (natural, tap, right2, zoom);
    }

    public static bool ApplySetting(string valueName, int value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(PtpRegPath);
            key?.SetValue(valueName, value, RegistryValueKind.DWord);
            return true;
        }
        catch { return false; }
    }

    public static bool SetNaturalScroll(bool enabled) => ApplySetting("ScrollDirection", enabled ? 0 : 1);
    public static bool SetTapToClick(bool enabled) => ApplySetting("TapsEnabled", enabled ? 1 : 0);
    public static bool SetTwoFingerRightClick(bool enabled) => ApplySetting("TwoFingerTapEnabled", enabled ? 1 : 0);
    public static bool SetPinchZoom(bool enabled) => ApplySetting("ZoomEnabled", enabled ? 1 : 0);

    /// <summary>Executes a macOS-equivalent Windows navigation shortcut cleanly via SendInput.</summary>
    public static void ExecuteGestureAction(string actionId)
    {
        switch (actionId)
        {
            case "TaskView": // Mission Control
                SendCombo(VK_LWIN, VK_TAB);
                break;
            case "ShowDesktop":
                SendCombo(VK_LWIN, VK_D);
                break;
            case "SwitchDesktopLeft":
                SendCombo(VK_CONTROL, VK_LWIN, VK_LEFT);
                break;
            case "SwitchDesktopRight":
                SendCombo(VK_CONTROL, VK_LWIN, VK_RIGHT);
                break;
            case "AltTab":
                SendCombo(VK_MENU, VK_TAB);
                break;
            case "MinimizeAll":
                SendCombo(VK_LWIN, VK_M);
                break;
        }
    }

    private static void SendCombo(params ushort[] vks)
    {
        var inputs = new INPUT[vks.Length * 2];
        int k = 0;
        foreach (ushort vk in vks)
            inputs[k++] = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vk } };
        for (int i = vks.Length - 1; i >= 0; i--)
            inputs[k++] = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vks[i], dwFlags = 2 /* KEYUP */ } };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private const ushort VK_TAB = 0x09;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_LEFT = 0x25;
    private const ushort VK_RIGHT = 0x27;
    private const ushort VK_D = 0x44;
    private const ushort VK_M = 0x4D;
    private const ushort VK_LWIN = 0x5B;

    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICELIST { public IntPtr hDevice; public uint dwType; }
    [StructLayout(LayoutKind.Sequential)] private struct RID_DEVICE_INFO_HID { public uint dwVendorId, dwProductId, dwVersionNumber; public ushort usUsagePage, usUsage; }
    [StructLayout(LayoutKind.Explicit)]
    private struct RID_DEVICE_INFO
    {
        [FieldOffset(0)] public uint cbSize;
        [FieldOffset(4)] public uint dwType;
        [FieldOffset(8)] public RID_DEVICE_INFO_HID hid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public KEYBDINPUT ki;
        private readonly long _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceList([Out] RAWINPUTDEVICELIST[]? pRawInputDeviceList, ref uint puiNumDevices, uint cbSize);
    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, ref RID_DEVICE_INFO pData, ref uint pcbSize);
    [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}

/// <summary>
/// Real HID Precision Touchpad gesture listener (UsagePage 0x0D, Usage 0x05).
/// Parses live finger contact count &amp; centroid motion on a lightweight message window
/// to detect 3-finger swipes (Up/Down/Left/Right) and 4-finger pinch/spread gestures.
/// </summary>
public sealed class TrackpadGestureService : IDisposable
{
    private const uint WM_INPUT = 0x00FF;
    private static readonly WndProcDelegate StaticProc = StaticWindowProc;
    private static TrackpadGestureService? _instance;

    private IntPtr _hwnd;
    private bool _active;
    private bool _disposed;

    // Live contact gesture tracking
    private int _peakFingers;
    private bool _inGesture;
    private bool _fired;
    private int _startX, _startY;
    private int _lastX, _lastY;
    private long _gestureStartMs;
    private long _lastFireMs;
    private readonly Dictionary<IntPtr, IntPtr> _preparsedCache = new();
    private readonly Dictionary<IntPtr, (int MaxX, int MaxY)> _rangeCache = new();

    public event EventHandler<string>? GestureDetected;

    public bool Start()
    {
        if (_disposed) return false;
        if (_active) return true;
        _instance = this;
        EnsureWindow();
        if (_hwnd == IntPtr.Zero) return false;

        var rid = new RAWINPUTDEVICE
        {
            usUsagePage = 0x0D, // Digitizer
            usUsage = 0x05,     // Touch Pad
            dwFlags = 0x00000100 /* RIDEV_INPUTSINK */,
            hwndTarget = _hwnd
        };
        _active = RegisterRawInputDevices([rid], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        return _active;
    }

    public void Stop()
    {
        if (!_active) return;
        _active = false;
        try
        {
            var rid = new RAWINPUTDEVICE
            {
                usUsagePage = 0x0D,
                usUsage = 0x05,
                dwFlags = 0x00000001 /* RIDEV_REMOVE */,
                hwndTarget = IntPtr.Zero
            };
            RegisterRawInputDevices([rid], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }
        catch { }
    }

    private void EnsureWindow()
    {
        if (_hwnd != IntPtr.Zero) return;
        string cls = $"WCTrackpadHid_{Environment.ProcessId}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = cls
        };
        RegisterClassEx(ref wc);
        _hwnd = CreateWindowEx(0, cls, "", 0, 0, 0, 0, 0, (IntPtr)(-3) /* HWND_MESSAGE */, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    private static IntPtr StaticWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WM_INPUT && _instance is not null && _instance._active && !_instance._disposed)
            {
                _instance.ProcessRawInput(lParam);
                return IntPtr.Zero;
            }
        }
        catch { }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void ProcessRawInput(IntPtr hRawInput)
    {
        uint size = 0;
        uint hdrSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        GetRawInputData(hRawInput, 0x10000003 /* RID_INPUT */, IntPtr.Zero, ref size, hdrSize);
        if (size == 0 || size > 4096) return;

        byte[] buffer = new byte[size];
        if (GetRawInputData(hRawInput, 0x10000003, buffer, ref size, hdrSize) != size) return;

        var header = MemoryMarshal.Read<RAWINPUTHEADER>(buffer);
        if (header.dwType != 2 /* RIM_TYPEHID */) return;

        IntPtr ppd = GetPreparsedPtr(header.hDevice, out var range);
        if (ppd == IntPtr.Zero) return;

        // Read contact count (UsagePage 0x0D, Usage 0x54 = Contact Count)
        int reportOff = (int)hdrSize + 8; // skip dwSizeHid (4) + dwCount (4)
        if (reportOff >= buffer.Length) return;
        byte[] report = buffer[reportOff..];

        uint contactCount = 0;
        if (HidP_GetUsageValue(0 /* HidP_Input */, 0x0D, 0, 0x54, out contactCount, ppd, report, (uint)report.Length) != 0x00110000)
            contactCount = 0;

        // Read first contact X/Y (UsagePage 0x01, X=0x30, Y=0x31)
        uint xVal = 0, yVal = 0;
        HidP_GetUsageValue(0, 0x01, 1, 0x30, out xVal, ppd, report, (uint)report.Length);
        HidP_GetUsageValue(0, 0x01, 1, 0x31, out yVal, ppd, report, (uint)report.Length);
        int nx = range.MaxX > 0 ? (int)(xVal * 1000L / range.MaxX) : (int)xVal;
        int ny = range.MaxY > 0 ? (int)(yVal * 1000L / range.MaxY) : (int)yVal;

        long now = Environment.TickCount64;
        if (contactCount >= 3)
        {
            if (!_inGesture)
            {
                _inGesture = true;
                _fired = false;
                _peakFingers = (int)contactCount;
                _startX = _lastX = nx;
                _startY = _lastY = ny;
                _gestureStartMs = now;
            }
            else
            {
                if ((int)contactCount > _peakFingers) _peakFingers = (int)contactCount;
                _lastX = nx;
                _lastY = ny;

                if (!_fired && now - _lastFireMs > 380)
                {
                    int dx = _lastX - _startX;
                    int dy = _lastY - _startY;
                    int thresh = 140; // ~14% of touchpad width/height

                    if (Math.Abs(dx) > thresh || Math.Abs(dy) > thresh)
                    {
                        _fired = true;
                        _lastFireMs = now;
                        if (_peakFingers >= 4 && dy > thresh)
                            GestureDetected?.Invoke(this, "PinchLaunchpad");
                        else if (Math.Abs(dx) > Math.Abs(dy))
                            GestureDetected?.Invoke(this, dx > 0 ? "SwipeRight" : "SwipeLeft");
                        else
                            GestureDetected?.Invoke(this, dy < 0 ? "SwipeUp" : "SwipeDown");
                    }
                }
            }
        }
        else if (_inGesture)
        {
            _inGesture = false;
            _fired = false;
            _peakFingers = 0;
        }
    }

    private IntPtr GetPreparsedPtr(IntPtr hDevice, out (int MaxX, int MaxY) range)
    {
        if (!_preparsedCache.TryGetValue(hDevice, out IntPtr ppd))
        {
            uint cb = 0;
            GetRawInputDeviceInfo(hDevice, 0x20000005 /* RIDI_PREPARSEDDATA */, IntPtr.Zero, ref cb);
            if (cb == 0 || cb > 65536) { range = (1000, 1000); return IntPtr.Zero; }
            byte[] data = new byte[cb];
            if (GetRawInputDeviceInfo(hDevice, 0x20000005, data, ref cb) == unchecked((uint)-1))
            {
                range = (1000, 1000);
                return IntPtr.Zero;
            }
            ppd = Marshal.AllocHGlobal((int)cb);
            Marshal.Copy(data, 0, ppd, (int)cb);
            _preparsedCache[hDevice] = ppd;
            _rangeCache[hDevice] = QueryAxisMax(ppd);
        }
        range = _rangeCache[hDevice];
        return ppd;
    }

    private static (int MaxX, int MaxY) QueryAxisMax(IntPtr ppd)
    {
        int maxX = 1000, maxY = 1000;
        try
        {
            ushort count = 64;
            var caps = new HIDP_VALUE_CAPS[count];
            if (HidP_GetValueCaps(0 /* HidP_Input */, caps, ref count, ppd) == 0x00110000)
            {
                for (int i = 0; i < count; i++)
                {
                    if (caps[i].UsagePage == 0x01 && caps[i].LogicalMax > 10)
                    {
                        if (caps[i].UsageMin == 0x30) maxX = caps[i].LogicalMax;
                        else if (caps[i].UsageMin == 0x31) maxY = caps[i].LogicalMax;
                    }
                }
            }
        }
        catch { }
        return (Math.Max(100, maxX), Math.Max(100, maxY));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        foreach (var ptr in _preparsedCache.Values)
        {
            if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
        }
        _preparsedCache.Clear();
        _rangeCache.Clear();
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_VALUE_CAPS
    {
        public ushort UsagePage;
        public byte ReportID, IsAlias;
        public ushort BitField, LinkCollection, LinkUsage, LinkUsagePage;
        public byte IsRange, IsStringRange, IsDesignatorRange, IsAbsolute, HasNull, Reserved;
        public ushort BitSize, ReportCount;
        public ushort Reserved2a, Reserved2b, Reserved2c, Reserved2d, Reserved2e;
        public uint UnitsExp, Units;
        public int LogicalMin, LogicalMax, PhysicalMin, PhysicalMax;
        public ushort UsageMin, UsageMax, StringMin, StringMax, DesignatorMin, DesignatorMax, DataIndexMin, DataIndexMax;
    }

    [DllImport("hid.dll")] private static extern uint HidP_GetValueCaps(int reportType, [Out] HIDP_VALUE_CAPS[] valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);

    private delegate IntPtr WndProcDelegate(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASSEX { public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName, lpszClassName; public IntPtr hIconSm; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort usUsagePage, usUsage; public uint dwFlags; public IntPtr hwndTarget; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTHEADER { public uint dwType, dwSize; public IntPtr hDevice, wParam; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, [Out] byte[]? pData, ref uint pcbSize, uint cbSizeHeader);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, [Out] byte[]? pData, ref uint pcbSize);
    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);
    [DllImport("hid.dll")] private static extern uint HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage, out uint usageValue, IntPtr preparsedData, byte[] report, uint reportLength);
}
