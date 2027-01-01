using System.Runtime.InteropServices;

namespace WindowsCustomizer.Core.Launchpad;

/// <summary>
/// Global hotkey listener for macOS-style Launchpad using a static pinned WndProc delegate
/// (zero GC crash risk, zero CPU polling).
/// </summary>
public sealed class LaunchpadHotkeyService : IDisposable
{
    private const uint WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0x4C50; // "LP"

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private static readonly IntPtr HWND_MESSAGE = (IntPtr)(-3);
    private static readonly WndProcDelegate StaticProc = WindowProcStatic;
    private static LaunchpadHotkeyService? _activeInstance;

    private IntPtr _hwnd;
    private bool _registered;
    private bool _disposed;
    private string? _registeredHotkeyName;

    public event EventHandler? HotkeyPressed;
    public bool IsRegistered => _registered;
    public string? RegisteredHotkeyName => _registeredHotkeyName;

    public bool Register(string hotkeyName)
    {
        if (_disposed) return false;

        EnsureWindow();
        if (_hwnd == IntPtr.Zero) return false;

        string? prevName = _registered ? _registeredHotkeyName : null;
        Unregister();

        _activeInstance = this;
        var (mods, vk) = ParseHotkey(hotkeyName);
        if (RegisterHotKey(_hwnd, HOTKEY_ID, mods | MOD_NOREPEAT, vk))
        {
            _registered = true;
            _registeredHotkeyName = hotkeyName;
            return true;
        }

        // Restore previous working hotkey if the new one conflicts
        if (!string.IsNullOrWhiteSpace(prevName))
        {
            var (pm, pv) = ParseHotkey(prevName);
            if (RegisterHotKey(_hwnd, HOTKEY_ID, pm | MOD_NOREPEAT, pv))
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
            string className = $"WCLaunchpadHotkey_{Environment.ProcessId}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = className
            };
            RegisterClassEx(ref wc);
            _hwnd = CreateWindowEx(0, className, string.Empty, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        }
        catch { }
    }

    private static IntPtr WindowProcStatic(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
            {
                _activeInstance?.HotkeyPressed?.Invoke(_activeInstance, EventArgs.Empty);
                return IntPtr.Zero;
            }
        }
        catch { }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static (uint Mods, uint Vk) ParseHotkey(string name)
    {
        string n = (name ?? "Ctrl+Shift+L").Trim().ToLowerInvariant();
        return n switch
        {
            "f4" => (0u, 0x73u),
            "alt+l" => (MOD_ALT, 0x4Cu),
            "ctrl+shift+a" => (MOD_CONTROL | MOD_SHIFT, 0x41u),
            "win+shift+l" => (MOD_WIN | MOD_SHIFT, 0x4Cu),
            _ => (MOD_CONTROL | MOD_SHIFT, 0x4Cu) // Ctrl+Shift+L default
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
        if (ReferenceEquals(_activeInstance, this)) _activeInstance = null;
        if (_hwnd != IntPtr.Zero)
        {
            try { DestroyWindow(_hwnd); } catch { }
            _hwnd = IntPtr.Zero;
        }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX { public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName, lpszClassName; public IntPtr hIconSm; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName, int dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
