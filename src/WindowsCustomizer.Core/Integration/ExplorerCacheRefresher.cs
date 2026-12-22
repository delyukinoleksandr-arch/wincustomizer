using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WindowsCustomizer.Core.Integration;

/// <summary>
/// Notifies Windows Explorer of folder, Desktop, and system icon changes promptly without restarting Explorer.
/// Combines SHCNE_UPDATEITEM, SHCNE_ATTRIBUTES, SHCNE_UPDATEDIR, targeted SHCNE_ASSOCCHANGED (for bulk/system ops),
/// and ie4uinit -show so changes reflect cleanly even inside OneDrive Desktop folders.
/// </summary>
public static class ExplorerCacheRefresher
{
    private const uint SHCNE_ATTRIBUTES = 0x00000800;
    private const uint SHCNE_UPDATEDIR = 0x00001000;
    private const uint SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;
    private const uint SHCNF_PATHW = 0x0005;
    private const uint SHCNF_FLUSHNOWAIT = 0x3000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string? dwItem1, IntPtr dwItem2);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    /// <summary>
    /// Targets a single folder (and its parent directory listing) so Explorer reloads desktop.ini promptly
    /// without clearing the entire global icon association cache or blinking folders back to yellow.
    /// </summary>
    public static void RefreshFolder(string folderPath, bool notifyShell = true)
    {
        try
        {
            string full = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            SHChangeNotify(SHCNE_ATTRIBUTES, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, full, IntPtr.Zero);
            SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, full, IntPtr.Zero);
            SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, full, IntPtr.Zero);

            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent))
            {
                SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, parent, IntPtr.Zero);
            }

            if (notifyShell)
            {
                NudgeExplorerIconCache();
            }
        }
        catch { }
    }

    /// <summary>Forces Desktop view to reload icons immediately (safe, no Explorer restart).</summary>
    public static void RefreshDesktop()
    {
        try
        {
            string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(userDesktop) && Directory.Exists(userDesktop))
            {
                SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, userDesktop, IntPtr.Zero);
            }
            string commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (!string.IsNullOrEmpty(commonDesktop) && Directory.Exists(commonDesktop))
            {
                SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, commonDesktop, IntPtr.Zero);
            }
        }
        catch { }
    }

    /// <summary>Single global file-association &amp; Desktop icon refresh (call once after system/bulk changes).</summary>
    public static void NotifyAssociationsChanged()
    {
        try
        {
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST | SHCNF_FLUSHNOWAIT, IntPtr.Zero, IntPtr.Zero);
            RefreshDesktop();
            NudgeExplorerIconCache();
        }
        catch { }
    }

    /// <summary>Lightweight shell icon cache nudge for Desktop &amp; Explorer (never terminates Explorer).</summary>
    public static void RefreshShellIcons()
    {
        RefreshDesktop();
        NudgeExplorerIconCache();
    }

    private static void NudgeExplorerIconCache()
    {
        try
        {
            var psi = new ProcessStartInfo("ie4uinit.exe", "-show")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
        }
        catch { }
    }
}
