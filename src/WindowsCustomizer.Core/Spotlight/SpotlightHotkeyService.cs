using System.Runtime.InteropServices;

namespace WindowsCustomizer.Core.Spotlight;

/// <summary>
/// Registers a lightweight system-wide hotkey (Win32 RegisterHotKey on a hidden message-only window)
/// to summon Spotlight instantly with zero polling overhead.
/// </summary>
public sealed class SpotlightHotkeyService : IDisposable
{
    private const uint WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0x5743; // "WC"

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_SPACE = 0x20;

    private static readonly IntPtr HWND_MESSAGE = (IntPtr)(-3);

    private readonly WndProcDelegate _wndProc;
    private IntPtr _hwnd;
    private bool _registered;
    private bool _disposed;
    private string? _registeredHotkeyName;

    public event EventHandler? HotkeyPressed;
    public bool IsRegistered => _registered;
    public string? RegisteredHotkeyName => _registeredHotkeyName;

    public SpotlightHotkeyService()
    {
        _wndProc = WindowProc;
    }

    public bool Register(string hotkeyName)
    {
        if (_disposed) return false;

        EnsureWindow();
        if (_hwnd == IntPtr.Zero) return false;

        string? prevName = _registered ? _registeredHotkeyName : null;
        Unregister();

        uint mods = ParseModifiers(hotkeyName) | MOD_NOREPEAT;
        if (RegisterHotKey(_hwnd, HOTKEY_ID, mods, VK_SPACE))
        {
            _registered = true;
            _registeredHotkeyName = hotkeyName;
            return true;
        }

        // Restore previous working hotkey if the new one conflicts
        if (!string.IsNullOrWhiteSpace(prevName))
        {
            uint prevMods = ParseModifiers(prevName) | MOD_NOREPEAT;
            if (RegisterHotKey(_hwnd, HOTKEY_ID, prevMods, VK_SPACE))
            {
                _registered = true;
                _registeredHotkeyName = prevName;
            }
        }
        return false;
    }

    public void Unregister()
    {
        if (_registered && _hwnd != IntPtr.Zero)
        {
            try { UnregisterHotKey(_hwnd, HOTKEY_ID); } catch { }
            _registered = false;
            _registeredHotkeyName = null;
        }
    }

    private void EnsureWindow()
    {
        if (_hwnd != IntPtr.Zero) return;
        try
        {
            string className = $"WCSpotlightHotkey_{Environment.ProcessId}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = className
            };
            RegisterClassEx(ref wc);
            _hwnd = CreateWindowEx(0, className, string.Empty, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        }
        catch { }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
            return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static uint ParseModifiers(string name)
    {
        string n = (name ?? "Alt+Space").Trim().ToLowerInvariant();
        if (n == "ctrl+space") return MOD_CONTROL;
        if (n == "ctrl+alt+space") return MOD_CONTROL | MOD_ALT;
        if (n == "win+alt+space") return MOD_WIN | MOD_ALT;
        return MOD_ALT; // Default: Alt+Space (zero Windows OS conflict)
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
        if (_hwnd != IntPtr.Zero)
        {
            try { DestroyWindow(_hwnd); } catch { }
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
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
