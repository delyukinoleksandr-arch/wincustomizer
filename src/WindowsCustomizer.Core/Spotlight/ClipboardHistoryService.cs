using System.Runtime.InteropServices;

namespace WindowsCustomizer.Core.Spotlight;

/// <summary>
/// Event-driven clipboard history monitor using Win32 AddClipboardFormatListener
/// (zero polling, zero disk persistence by default for privacy, capped at 30 items / 4 KB each).
/// </summary>
public sealed class ClipboardHistoryService : IDisposable
{
    private const int MaxItems = 30;
    private const int MaxTextLength = 4096;
    private const uint WM_CLIPBOARDUPDATE = 0x031D;
    private const uint CF_UNICODETEXT = 13;
    private static readonly IntPtr HWND_MESSAGE = (IntPtr)(-3);

    private readonly List<ClipboardHistoryItem> _items = new();
    private readonly object _lock = new();
    private readonly WndProcDelegate _wndProc;
    private IntPtr _hwnd;
    private bool _listening;
    private bool _disposed;

    public ClipboardHistoryService()
    {
        _wndProc = WindowProc;
    }

    public IReadOnlyList<ClipboardHistoryItem> GetItems()
    {
        lock (_lock) return _items.ToList();
    }

    public void Clear()
    {
        lock (_lock) _items.Clear();
    }

    public void Start()
    {
        if (_disposed || _listening) return;
        try
        {
            string className = $"WCSpotlightClip_{Environment.ProcessId}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = className
            };
            RegisterClassEx(ref wc);

            _hwnd = CreateWindowEx(0, className, string.Empty, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (_hwnd != IntPtr.Zero)
            {
                _listening = AddClipboardFormatListener(_hwnd);
            }
        }
        catch { }
    }

    public void Stop()
    {
        if (_hwnd != IntPtr.Zero)
        {
            try { RemoveClipboardFormatListener(_hwnd); } catch { }
            try { DestroyWindow(_hwnd); } catch { }
            _hwnd = IntPtr.Zero;
        }
        _listening = false;
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            CaptureClipboardText();
            return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void CaptureClipboardText()
    {
        try
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return;
            if (!OpenClipboard(_hwnd)) return;
            try
            {
                IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                if (hData == IntPtr.Zero) return;
                IntPtr ptr = GlobalLock(hData);
                if (ptr == IntPtr.Zero) return;
                try
                {
                    string? text = Marshal.PtrToStringUni(ptr);
                    if (string.IsNullOrWhiteSpace(text)) return;
                    if (text.Length > MaxTextLength) text = text[..MaxTextLength];
                    AddText(text);
                }
                finally { GlobalUnlock(hData); }
            }
            finally { CloseClipboard(); }
        }
        catch { }
    }

    private void AddText(string text)
    {
        lock (_lock)
        {
            _items.RemoveAll(i => string.Equals(i.Text, text, StringComparison.Ordinal));
            _items.Insert(0, new ClipboardHistoryItem(text, DateTimeOffset.UtcNow));
            if (_items.Count > MaxItems)
                _items.RemoveRange(MaxItems, _items.Count - MaxItems);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        Clear();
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
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);
}
