using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace WindowsCustomizer.Core.Integration;

public sealed class LabelStyleBackup
{
    public bool HadIconFont { get; set; }
    public string? OriginalIconFontBase64 { get; set; }
    public bool HadListviewShadow { get; set; }
    public int OriginalListviewShadow { get; set; } = 1;
}

/// <summary>
/// Manages desktop/Explorer icon label font (LOGFONTW in HKCU\Control Panel\Desktop\WindowMetrics)
/// and drop shadow (HKCU\...\Explorer\Advanced\ListviewShadow).
/// Zero admin required; always saves original values before first change.
/// </summary>
public sealed class LabelStyleManager
{
    private const string MetricsKeyPath = @"Control Panel\Desktop\WindowMetrics";
    private const string AdvancedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private readonly string _backupPath;

    public LabelStyleManager(string dataDirectory)
    {
        _backupPath = Path.Combine(dataDirectory, "Backups", "label_style.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_backupPath)!);
    }

    public (string FontFamily, int PointSize, bool ShadowEnabled) GetCurrent()
    {
        string face = "Segoe UI";
        int pt = 9;
        bool shadow = true;

        try
        {
            using var mk = Registry.CurrentUser.OpenSubKey(MetricsKeyPath);
            if (mk?.GetValue("IconFont") is byte[] bytes && bytes.Length >= 92)
            {
                int heightPx = BitConverter.ToInt32(bytes, 0);
                // Convert negative pixel height assuming 96 DPI baseline (~1.333px per pt)
                if (heightPx < 0) pt = Math.Clamp((int)Math.Round(-heightPx * 72.0 / 96.0), 7, 18);
                string parsed = Encoding.Unicode.GetString(bytes, 28, 64).TrimEnd('\0');
                if (!string.IsNullOrWhiteSpace(parsed)) face = parsed;
            }
        }
        catch { }

        try
        {
            using var ak = Registry.CurrentUser.OpenSubKey(AdvancedKeyPath);
            if (ak?.GetValue("ListviewShadow") is int sv)
                shadow = sv != 0;
        }
        catch { }

        return (face, pt, shadow);
    }

    public (bool Success, string Message) Apply(string fontFamily, int pointSize, bool shadowEnabled)
    {
        try
        {
            EnsureBackup();

            // 1. Update ListviewShadow (desktop icon label drop shadow)
            using (var ak = Registry.CurrentUser.CreateSubKey(AdvancedKeyPath, writable: true))
            {
                ak?.SetValue("ListviewShadow", shadowEnabled ? 1 : 0, RegistryValueKind.DWord);
            }

            // 2. Update LOGFONTW IconFont in WindowMetrics
            byte[] logFont;
            using (var mkRead = Registry.CurrentUser.OpenSubKey(MetricsKeyPath, writable: false))
            {
                logFont = mkRead?.GetValue("IconFont") is byte[] existing && existing.Length == 92
                    ? (byte[])existing.Clone()
                    : new byte[92];
            }

            int heightPx = -(int)Math.Round(Math.Clamp(pointSize, 7, 18) * 96.0 / 72.0);
            BitConverter.GetBytes(heightPx).CopyTo(logFont, 0);
            // Weight normal (400) if unset
            if (BitConverter.ToInt32(logFont, 16) == 0) BitConverter.GetBytes(400).CopyTo(logFont, 16);

            // Clear and write UTF-16LE lfFaceName (offset 28, max 32 chars = 64 bytes)
            Array.Clear(logFont, 28, 64);
            string trimmed = fontFamily.Length > 31 ? fontFamily[..31] : fontFamily;
            byte[] nameBytes = Encoding.Unicode.GetBytes(trimmed);
            Array.Copy(nameBytes, 0, logFont, 28, Math.Min(nameBytes.Length, 62));

            using (var mk = Registry.CurrentUser.CreateSubKey(MetricsKeyPath, writable: true))
            {
                mk?.SetValue("IconFont", logFont, RegistryValueKind.Binary);
            }

            // Notify system settings change (shadow updates quickly; IconFont takes full effect after sign-out/restart)
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "WindowMetrics", SMTO_ABORTIFHUNG, 500, out _);
            ExplorerCacheRefresher.RefreshShellIcons();

            return (true, $"Saved label style ({trimmed}, {pointSize}pt, shadow {(shadowEnabled ? "on" : "off")}). Sign out/in to apply font changes fully.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to apply label style: {ex.Message}");
        }
    }

    public (bool Success, string Message) RestoreDefaults()
    {
        try
        {
            if (File.Exists(_backupPath))
            {
                var backup = JsonSerializer.Deserialize<LabelStyleBackup>(File.ReadAllText(_backupPath));
                if (backup is not null)
                {
                    using (var mk = Registry.CurrentUser.CreateSubKey(MetricsKeyPath, writable: true))
                    {
                        if (backup.HadIconFont && backup.OriginalIconFontBase64 is not null)
                            mk?.SetValue("IconFont", Convert.FromBase64String(backup.OriginalIconFontBase64), RegistryValueKind.Binary);
                    }
                    using (var ak = Registry.CurrentUser.CreateSubKey(AdvancedKeyPath, writable: true))
                    {
                        if (backup.HadListviewShadow)
                            ak?.SetValue("ListviewShadow", backup.OriginalListviewShadow, RegistryValueKind.DWord);
                    }
                }
                File.Delete(_backupPath);
            }
            else
            {
                return Apply("Segoe UI", 9, true);
            }

            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "WindowMetrics", SMTO_ABORTIFHUNG, 500, out _);
            ExplorerCacheRefresher.RefreshShellIcons();
            return (true, "Restored original icon label font & shadow.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to restore label style: {ex.Message}");
        }
    }

    private void EnsureBackup()
    {
        if (File.Exists(_backupPath)) return;
        var backup = new LabelStyleBackup();
        using (var mk = Registry.CurrentUser.OpenSubKey(MetricsKeyPath))
        {
            if (mk?.GetValue("IconFont") is byte[] bytes)
            {
                backup.HadIconFont = true;
                backup.OriginalIconFontBase64 = Convert.ToBase64String(bytes);
            }
        }
        using (var ak = Registry.CurrentUser.OpenSubKey(AdvancedKeyPath))
        {
            if (ak?.GetValue("ListviewShadow") is int sv)
            {
                backup.HadListviewShadow = true;
                backup.OriginalListviewShadow = sv;
            }
        }
        File.WriteAllText(_backupPath, JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static readonly IntPtr HWND_BROADCAST = (IntPtr)0xFFFF;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
}
