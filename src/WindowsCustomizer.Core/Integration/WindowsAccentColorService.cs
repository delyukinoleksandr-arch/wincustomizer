using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.UI.ViewManagement;
using WindowsCustomizer.Core.Rendering;

namespace WindowsCustomizer.Core.Integration;

/// <summary>
/// Reads the active Windows accent color and listens for changes using the
/// kernel-event-driven RegNotifyChangeKeyValue API (zero background polling!).
/// </summary>
public sealed class WindowsAccentColorService : IDisposable
{
    private const string DwmKeyPath = @"Software\Microsoft\Windows\DWM";
    private const uint KEY_NOTIFY = 0x0010;
    private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;
    private static readonly UIntPtr HKEY_CURRENT_USER = (UIntPtr)0x80000001u;

    private CancellationTokenSource? _cts;
    private Thread? _watchThread;
    private string _lastHex;
    private bool _disposed;

    /// <summary>Raised when the Windows system accent color changes. Payload is #RRGGBB.</summary>
    public event EventHandler<string>? AccentColorChanged;

    public WindowsAccentColorService()
    {
        _lastHex = GetCurrentAccentColorHex();
    }

    public static string GetCurrentAccentColorHex()
    {
        // Primary: HKCU\Software\Microsoft\Windows\DWM\AccentColor (ABGR DWORD on Windows 10/11)
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DwmKeyPath);
            if (key?.GetValue("AccentColor") is int abgr)
            {
                byte r = (byte)(abgr & 0xFF);
                byte g = (byte)((abgr >> 8) & 0xFF);
                byte b = (byte)((abgr >> 16) & 0xFF);
                return ColorMath.ToHex(r, g, b);
            }
            if (key?.GetValue("ColorizationColor") is int argb)
            {
                byte r = (byte)((argb >> 16) & 0xFF);
                byte g = (byte)((argb >> 8) & 0xFF);
                byte b = (byte)(argb & 0xFF);
                return ColorMath.ToHex(r, g, b);
            }
        }
        catch { }

        // Fallback: WinRT UISettings
        try
        {
            var ui = new UISettings();
            var c = ui.GetColorValue(UIColorType.Accent);
            return ColorMath.ToHex(c.R, c.G, c.B);
        }
        catch
        {
            return "#0078D4";
        }
    }

    public void StartListening()
    {
        if (_disposed || _watchThread is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _watchThread = new Thread(() => WatchRegistryLoop(token))
        {
            Name = "WindowsAccentWatcher",
            IsBackground = true
        };
        _watchThread.Start();
    }

    public void StopListening()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _watchThread = null;
    }

    private void WatchRegistryLoop(CancellationToken token)
    {
        using var stopEvent = token.WaitHandle;
        IntPtr hKey = IntPtr.Zero;
        if (RegOpenKeyEx(HKEY_CURRENT_USER, DwmKeyPath, 0, KEY_NOTIFY, out hKey) != 0)
            return;

        using var regEvent = new AutoResetEvent(false);
        var handles = new WaitHandle[] { stopEvent, regEvent };

        try
        {
            while (!token.IsCancellationRequested)
            {
                int rc = RegNotifyChangeKeyValue(
                    hKey,
                    bWatchSubtree: false,
                    REG_NOTIFY_CHANGE_LAST_SET,
                    regEvent.SafeWaitHandle.DangerousGetHandle(),
                    fAsynchronous: true);

                if (rc != 0) break;

                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0 || token.IsCancellationRequested) break;

                // Brief debounce so Windows finishes writing both AccentColor & ColorizationColor
                Thread.Sleep(180);
                string current = GetCurrentAccentColorHex();
                if (!string.Equals(current, _lastHex, StringComparison.OrdinalIgnoreCase))
                {
                    _lastHex = current;
                    AccentColorChanged?.Invoke(this, current);
                }
            }
        }
        finally
        {
            if (hKey != IntPtr.Zero) RegCloseKey(hKey);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopListening();
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyEx(UIntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(
        IntPtr hKey,
        [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
        uint dwNotifyFilter,
        IntPtr hEvent,
        [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);
}
