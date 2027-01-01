using System.Runtime.InteropServices;

namespace WindowsCustomizer.App.Helpers;

/// <summary>
/// Zero-dependency native Win32 system tray integration using Shell_NotifyIconW.
/// Uses a lightweight message-only hidden window to receive click &amp; context menu events.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 0x100;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_COMMAND = 0x0111;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_CHECKED = 0x00000008;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint CMD_OPEN = 1001;
    private const uint CMD_SPOTLIGHT = 1004;
    private const uint CMD_EDGE_LIGHT = 1005;
    private const uint CMD_LAUNCHPAD = 1006;
    private const uint CMD_TOGGLE_SYNC = 1002;
    private const uint CMD_EXIT = 1003;

    private static readonly IntPtr IDI_APPLICATION = (IntPtr)32512;

    private readonly AppServices _services;
    private readonly Action _onOpen;
    private readonly Action _onExit;
    private readonly WndProcDelegate _wndProc;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private bool _added;
    private bool _disposed;

    public TrayIconService(AppServices services, Action onOpen, Action onExit)
    {
        _services = services;
        _onOpen = onOpen;
        _onExit = onExit;
        _wndProc = WindowProc;

        Initialize();
    }

    private void Initialize()
    {
        try
        {
            string className = $"WindowsCustomizerTray_{Environment.ProcessId}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = className
            };
            RegisterClassEx(ref wc);

            _hwnd = CreateWindowEx(0, className, string.Empty, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;

            // Load app icon from executable if embedded, otherwise system icon
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                _hIcon = ExtractIcon(wc.hInstance, exePath, 0);
            }
            if (_hIcon == IntPtr.Zero || _hIcon == (IntPtr)1)
            {
                _hIcon = LoadIcon(IntPtr.Zero, IDI_APPLICATION);
            }

            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _hIcon,
                szTip = "Windows Customizer"
            };

            _added = Shell_NotifyIcon(NIM_ADD, ref nid);
        }
        catch { }
    }

    public void UpdateTooltip(string text)
    {
        if (!_added || _hwnd == IntPtr.Zero) return;
        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_TIP,
            szTip = text.Length > 127 ? text[..127] : text
        };
        Shell_NotifyIcon(NIM_MODIFY, ref nid);
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                _onOpen();
                return IntPtr.Zero;
            }
            if (mouseMsg == WM_RBUTTONUP)
            {
                ShowContextMenu();
                return IntPtr.Zero;
            }
        }
        else if (msg == WM_COMMAND)
        {
            HandleCommand((uint)(wParam.ToInt64() & 0xFFFF));
            return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            AppendMenu(menu, MF_STRING, CMD_OPEN, "Open Windows Customizer");
            if (_services.Settings.EnableSpotlight)
            {
                AppendMenu(menu, MF_STRING, CMD_SPOTLIGHT, $"Spotlight ({_services.Settings.SpotlightHotkey})");
            }
            uint edgeFlags = MF_STRING | (_services.Settings.EnableEdgeLight ? MF_CHECKED : 0u);
            AppendMenu(menu, edgeFlags, CMD_EDGE_LIGHT, "Edge Light");
            if (_services.Settings.EnableLaunchpad)
            {
                AppendMenu(menu, MF_STRING, CMD_LAUNCHPAD, $"Launchpad ({_services.Settings.LaunchpadHotkey})");
            }
            uint syncFlags = MF_STRING | (_services.Settings.SyncWithWindowsAccent ? MF_CHECKED : 0u);
            AppendMenu(menu, syncFlags, CMD_TOGGLE_SYNC, "Sync with Windows Accent");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, CMD_EXIT, "Exit");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0x0000 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);
            HandleCommand(cmd);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void HandleCommand(uint cmd)
    {
        switch (cmd)
        {
            case CMD_OPEN:
                _onOpen();
                break;
            case CMD_SPOTLIGHT:
                App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() => App.MainWindowInstance?.ShowSpotlightNow());
                break;
            case CMD_EDGE_LIGHT:
                App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() =>
                {
                    _services.Settings.EnableEdgeLight = !_services.Settings.EnableEdgeLight;
                    _services.SaveSettingsQuiet();
                    App.MainWindowInstance?.RefreshMacFeaturesState();
                });
                break;
            case CMD_LAUNCHPAD:
                App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() => App.MainWindowInstance?.ShowLaunchpadNow());
                break;
            case CMD_TOGGLE_SYNC:
                _services.Settings.SyncWithWindowsAccent = !_services.Settings.SyncWithWindowsAccent;
                if (_services.Settings.SyncWithWindowsAccent)
                {
                    _services.Settings.GlobalColorHex = _services.CurrentAccentHex;
                }
                _services.SaveSettings();
                break;
            case CMD_EXIT:
                _onExit();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_added && _hwnd != IntPtr.Zero)
        {
            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1
            };
            Shell_NotifyIcon(NIM_DELETE, ref nid);
            _added = false;
        }

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
}
