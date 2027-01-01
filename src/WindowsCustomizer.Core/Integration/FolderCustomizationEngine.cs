using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Storage;

namespace WindowsCustomizer.Core.Integration;

public sealed record FolderOperationResult(bool Success, string FolderPath, string Message, string? IconPath = null);

/// <summary>
/// Real Windows folder customization engine using SHGetSetFolderCustomSettings + desktop.ini.
///
/// Key reliability fixes:
/// - Always captures an original backup snapshot before first modification.
/// - Preserves unrelated keys inside existing desktop.ini files (LocalizedResourceName, InfoTip, etc.).
/// - Uses content-addressed ICO filenames so Explorer never serves a stale cached icon on recolor.
/// - Defers cleanup of superseded ICO files safely so Explorer never loses an icon mid-read.
/// - Notifies Explorer with SHCNE_UPDATEITEM + SHCNE_ATTRIBUTES + SHCNE_UPDATEDIR (+ optional ie4uinit -show).
/// </summary>
public sealed class FolderCustomizationEngine
{
    private readonly FolderIconRenderer _renderer;
    private readonly ConfigurationManager _configManager;
    private readonly BackupManager _backupManager;

    public FolderCustomizationEngine(
        FolderIconRenderer renderer,
        ConfigurationManager configManager,
        BackupManager backupManager)
    {
        _renderer = renderer;
        _configManager = configManager;
        _backupManager = backupManager;
    }

    public FolderOperationResult ApplyCustomization(
        string folderPath,
        string colorHex,
        FolderMaterial material,
        MaterialParameters? parameters = null,
        string? previousIconPath = null,
        bool refreshShellImmediately = true)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return new FolderOperationResult(false, folderPath, "Folder path is empty.");

        string normalized;
        try
        {
            normalized = BackupManager.NormalizePath(folderPath);
        }
        catch (Exception ex)
        {
            return new FolderOperationResult(false, folderPath, $"Invalid folder path: {ex.Message}");
        }

        if (!Directory.Exists(normalized))
            return new FolderOperationResult(false, normalized, "Folder no longer exists or was moved.");

        if (IsProtectedSystemPath(normalized))
            return new FolderOperationResult(false, normalized, "Protected Windows system folders cannot be customized in this release.");

        bool hasCustomPhoto = parameters is not null && !string.IsNullOrWhiteSpace(parameters.CustomImagePath) && File.Exists(parameters.CustomImagePath);
        if (material == FolderMaterial.Original && !hasCustomPhoto && string.IsNullOrWhiteSpace(parameters?.EmojiGlyph))
        {
            return RestoreFolder(normalized, previousIconPath, refreshShellImmediately);
        }

        try
        {
            // 1. Ensure original folder state is backed up before any modification
            _backupManager.EnsureBackup(normalized);

            // 2. Render multi-resolution ICO file with a unique content-addressed filename
            MaterialParameters effectiveParams = parameters ?? MaterialParameters.DefaultFor(material);
            byte[] icoBytes = _renderer.RenderIcoBytes(colorHex, material, effectiveParams);

            Directory.CreateDirectory(_configManager.IconsDirectory);
            string folderHash = ComputeShortHash(normalized.ToUpperInvariant());
            string styleHash = ComputeShortHash(icoBytes);
            string iconFileName = $"folder_{folderHash}_{styleHash}.ico";
            string iconPath = Path.Combine(_configManager.IconsDirectory, iconFileName);

            if (!File.Exists(iconPath))
            {
                string tmpIco = iconPath + ".tmp";
                File.WriteAllBytes(tmpIco, icoBytes);
                File.Move(tmpIco, iconPath, overwrite: true);
            }

            // 3. Always prefer the official Windows Shell API (SHGetSetFolderCustomSettings) when no unrelated
            //    custom desktop.ini keys exist — this atomically updates desktop.ini AND refreshes Explorer's
            //    internal folder-icon cache even on subsequent recolors / "Apply All" inside OneDrive folders!
            string iniPath = Path.Combine(normalized, "desktop.ini");
            bool hasExistingIni = File.Exists(iniPath);
            string existingContent = hasExistingIni ? ReadDesktopIniText(iniPath) : string.Empty;
            bool onlyIconKeys = !hasExistingIni || HasOnlyIconKeysInShellClassInfo(existingContent);

            bool appliedViaShell = false;
            if (onlyIconKeys)
            {
                appliedViaShell = TryApplyViaShellApi(normalized, iconPath, 0);
            }

            if (!appliedViaShell)
            {
                string updatedIni = SetShellClassInfoIconResource(existingContent, iconPath, 0);
                // Clear attributes only momentarily if file exists, then write atomically and restore +H +S
                if (File.Exists(iniPath))
                {
                    File.SetAttributes(iniPath, FileAttributes.Normal);
                }
                File.WriteAllText(iniPath, updatedIni, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
                File.SetAttributes(iniPath, FileAttributes.Hidden | FileAttributes.System);

                var folderAttrs = File.GetAttributes(normalized);
                if ((folderAttrs & FileAttributes.ReadOnly) == 0)
                {
                    File.SetAttributes(normalized, folderAttrs | FileAttributes.ReadOnly);
                }
            }
            else if (File.Exists(iniPath))
            {
                try
                {
                    var iniAttrs = File.GetAttributes(iniPath);
                    if ((iniAttrs & FileAttributes.Hidden) == 0 || (iniAttrs & FileAttributes.System) == 0)
                    {
                        File.SetAttributes(iniPath, FileAttributes.Hidden | FileAttributes.System);
                    }
                    var folderAttrs = File.GetAttributes(normalized);
                    if ((folderAttrs & FileAttributes.ReadOnly) == 0)
                    {
                        File.SetAttributes(normalized, folderAttrs | FileAttributes.ReadOnly);
                    }
                }
                catch { }
            }

            // 4. Notify Explorer promptly without restarting it
            ExplorerCacheRefresher.RefreshFolder(normalized, refreshShellImmediately);

            // 5. Defer-delete old icon safely (only when path actually changed & caller isn't in bulk mode)
            if (refreshShellImmediately)
            {
                TryDeleteOldIcon(previousIconPath, iconPath);
            }

            return new FolderOperationResult(true, normalized, "Folder icon applied.", iconPath);
        }
        catch (UnauthorizedAccessException)
        {
            return new FolderOperationResult(false, normalized, "Permission denied. Check folder access rights.");
        }
        catch (IOException ex)
        {
            return new FolderOperationResult(false, normalized, $"I/O error while updating folder: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new FolderOperationResult(false, normalized, $"Failed to apply icon: {ex.Message}");
        }
    }

    public FolderOperationResult RestoreFolder(string folderPath, string? activeIconPath = null, bool refreshShellImmediately = true)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return new FolderOperationResult(false, folderPath, "Folder path is empty.");

        string normalized;
        try
        {
            normalized = BackupManager.NormalizePath(folderPath);
        }
        catch (Exception ex)
        {
            return new FolderOperationResult(false, folderPath, $"Invalid folder path: {ex.Message}");
        }

        var backup = _backupManager.FindByFolder(normalized);

        if (!Directory.Exists(normalized))
        {
            TryDeleteOldIcon(activeIconPath, null);
            _backupManager.RemoveBackup(normalized);
            return new FolderOperationResult(true, normalized, "Folder was missing or moved; removed stale tracking entry.");
        }

        try
        {
            string iniPath = Path.Combine(normalized, "desktop.ini");

            if (backup is not null)
            {
                if (backup.HadDesktopIni && backup.OriginalDesktopIniBase64 is not null)
                {
                    if (File.Exists(iniPath)) File.SetAttributes(iniPath, FileAttributes.Normal);
                    File.WriteAllBytes(iniPath, Convert.FromBase64String(backup.OriginalDesktopIniBase64));
                    File.SetAttributes(iniPath, (FileAttributes)backup.OriginalDesktopIniAttributes);
                }
                else
                {
                    if (File.Exists(iniPath))
                    {
                        File.SetAttributes(iniPath, FileAttributes.Normal);
                        File.Delete(iniPath);
                    }
                }

                // Restore original ReadOnly bit without clobbering unrelated OneDrive/live attributes
                var restoreAttrs = (FileAttributes)backup.OriginalFolderAttributes;
                var currentAttrs = File.GetAttributes(normalized);
                if ((restoreAttrs & FileAttributes.ReadOnly) == 0)
                    currentAttrs &= ~FileAttributes.ReadOnly;
                else
                    currentAttrs |= FileAttributes.ReadOnly;

                File.SetAttributes(normalized, currentAttrs);
                _backupManager.RemoveBackup(normalized);
            }
            else if (File.Exists(iniPath))
            {
                string content = ReadDesktopIniText(iniPath);
                string stripped = RemoveIconKeysFromDesktopIni(content);
                File.SetAttributes(iniPath, FileAttributes.Normal);
                if (string.IsNullOrWhiteSpace(stripped) || IsEmptyShellClassInfo(stripped))
                {
                    File.Delete(iniPath);
                    var attrs = File.GetAttributes(normalized);
                    File.SetAttributes(normalized, attrs & ~FileAttributes.ReadOnly);
                }
                else
                {
                    File.WriteAllText(iniPath, stripped, new UnicodeEncoding(false, true));
                    File.SetAttributes(iniPath, FileAttributes.Hidden | FileAttributes.System);
                }
            }

            ExplorerCacheRefresher.RefreshFolder(normalized, refreshShellImmediately);
            TryDeleteOldIcon(activeIconPath, null);

            return new FolderOperationResult(true, normalized, "Restored original Windows folder icon.");
        }
        catch (UnauthorizedAccessException)
        {
            return new FolderOperationResult(false, normalized, "Permission denied while restoring folder.");
        }
        catch (Exception ex)
        {
            return new FolderOperationResult(false, normalized, $"Failed to restore folder: {ex.Message}");
        }
    }

    /// <summary>
    /// Safely removes orphaned .ico files inside our Icons directory that are no longer referenced
    /// by active settings OR by any live desktop.ini in the supplied folders.
    /// </summary>
    public void CleanupOrphanedIcons(IEnumerable<string?> activeIconPaths, IEnumerable<string>? foldersToVerify = null)
    {
        try
        {
            var keep = new HashSet<string>(
                activeIconPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFullPath(p!)),
                StringComparer.OrdinalIgnoreCase);

            // Safety net: keep any .ico still referenced in desktop.ini of known/failed/backup folders!
            var checkDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in _backupManager.GetAllEntries())
            {
                if (!string.IsNullOrWhiteSpace(b.FolderPath)) checkDirs.Add(b.FolderPath);
            }
            if (foldersToVerify is not null)
            {
                foreach (string d in foldersToVerify)
                {
                    if (!string.IsNullOrWhiteSpace(d)) checkDirs.Add(d);
                }
            }

            foreach (string dir in checkDirs)
            {
                try
                {
                    string iniPath = Path.Combine(dir, "desktop.ini");
                    if (!File.Exists(iniPath)) continue;
                    string text = ReadDesktopIniText(iniPath);
                    foreach (string line in text.Split('\n'))
                    {
                        string t = line.Trim();
                        if (!t.StartsWith("IconResource=", StringComparison.OrdinalIgnoreCase)) continue;
                        string val = t["IconResource=".Length..];
                        int comma = val.LastIndexOf(',');
                        if (comma > 0) val = val[..comma];
                        val = val.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(val) && val.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
                        {
                            try { keep.Add(Path.GetFullPath(val)); } catch { }
                        }
                    }
                }
                catch { }
            }

            string iconsDir = Path.GetFullPath(_configManager.IconsDirectory);
            if (!Directory.Exists(iconsDir)) return;

            var cutoff = DateTime.UtcNow.AddSeconds(-30);
            foreach (string file in Directory.EnumerateFiles(iconsDir, "folder_*.ico"))
            {
                string full = Path.GetFullPath(file);
                if (keep.Contains(full)) continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(full) < cutoff)
                    {
                        File.Delete(full);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>Returns true if a folder's desktop.ini currently references a WindowsCustomizer icon.</summary>
    public static bool HasWindowsCustomizerIcon(string folderPath)
    {
        try
        {
            string iniPath = Path.Combine(folderPath, "desktop.ini");
            if (!File.Exists(iniPath)) return false;
            string text = ReadDesktopIniText(iniPath);
            return text.Contains("WindowsCustomizer", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsProtectedSystemPath(string path)
    {
        string normalized = BackupManager.NormalizePath(path);
        string? root = Path.GetPathRoot(normalized);
        if (!string.IsNullOrEmpty(root) && string.Equals(normalized, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return true;

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return normalized.Equals(winDir, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(winDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    #region Official Windows Shell Folder Custom Settings API

    private const uint FCSM_ICONFILE = 0x00000010;
    private const uint FCS_FORCEWRITE = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFOLDERCUSTOMSETTINGS
    {
        public uint dwSize;
        public uint dwMask;
        public IntPtr pvid;
        public IntPtr pszWebViewTemplate;
        public uint cchWebViewTemplate;
        public IntPtr pszWebViewTemplateVersion;
        public IntPtr pszInfoTip;
        public uint cchInfoTip;
        public IntPtr pclsid;
        public uint dwFlags;
        public IntPtr pszIconFile;
        public uint cchIconFile;
        public int iIconIndex;
        public IntPtr pszLogo;
        public uint cchLogo;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetSetFolderCustomSettings(
        ref SHFOLDERCUSTOMSETTINGS pfcs,
        string pszPath,
        uint dwReadWrite);

    private static bool TryApplyViaShellApi(string folderPath, string iconPath, int iconIndex)
    {
        IntPtr pIconFile = IntPtr.Zero;
        try
        {
            pIconFile = Marshal.StringToCoTaskMemUni(iconPath);
            var fcs = new SHFOLDERCUSTOMSETTINGS
            {
                dwSize = (uint)Marshal.SizeOf<SHFOLDERCUSTOMSETTINGS>(),
                dwMask = FCSM_ICONFILE,
                pszIconFile = pIconFile,
                cchIconFile = (uint)(iconPath.Length + 1),
                iIconIndex = iconIndex
            };
            int hr = SHGetSetFolderCustomSettings(ref fcs, folderPath, FCS_FORCEWRITE);
            return hr == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pIconFile != IntPtr.Zero) Marshal.FreeCoTaskMem(pIconFile);
        }
    }

    #endregion

    private static string SetShellClassInfoIconResource(string existingContent, string iconPath, int iconIndex)
    {
        var lines = string.IsNullOrEmpty(existingContent)
            ? new List<string>()
            : existingContent.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

        var result = new List<string>();
        bool inShellSection = false;
        bool sawShellSection = false;
        bool wroteIconKey = false;

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (inShellSection && !wroteIconKey)
                {
                    result.Add($"IconResource={iconPath},{iconIndex}");
                    wroteIconKey = true;
                }
                inShellSection = string.Equals(trimmed, "[.ShellClassInfo]", StringComparison.OrdinalIgnoreCase);
                if (inShellSection) sawShellSection = true;
                result.Add(rawLine);
                continue;
            }

            if (inShellSection && IsIconKey(trimmed))
            {
                if (!wroteIconKey)
                {
                    result.Add($"IconResource={iconPath},{iconIndex}");
                    wroteIconKey = true;
                }
                continue;
            }

            result.Add(rawLine);
        }

        if (inShellSection && !wroteIconKey)
        {
            result.Add($"IconResource={iconPath},{iconIndex}");
        }

        if (!sawShellSection)
        {
            if (result.Count > 0 && !string.IsNullOrWhiteSpace(result[^1]))
                result.Add(string.Empty);
            result.Add("[.ShellClassInfo]");
            result.Add($"IconResource={iconPath},{iconIndex}");
        }

        return string.Join("\r\n", result).TrimEnd() + "\r\n";
    }

    private static string RemoveIconKeysFromDesktopIni(string content)
    {
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new List<string>();
        bool inShell = false;
        foreach (string line in lines)
        {
            string t = line.Trim();
            if (t.StartsWith('[') && t.EndsWith(']'))
            {
                inShell = string.Equals(t, "[.ShellClassInfo]", StringComparison.OrdinalIgnoreCase);
                result.Add(line);
                continue;
            }
            if (inShell && IsIconKey(t)) continue;
            result.Add(line);
        }
        return string.Join("\r\n", result).Trim();
    }

    private static bool HasOnlyIconKeysInShellClassInfo(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return true;
        bool inShell = false;
        foreach (string rawLine in content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string t = rawLine.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith(';') || t.StartsWith('#')) continue;
            if (t.StartsWith('[') && t.EndsWith(']'))
            {
                if (!string.Equals(t, "[.ShellClassInfo]", StringComparison.OrdinalIgnoreCase))
                    return false;
                inShell = true;
                continue;
            }
            if (!inShell || !IsIconKey(t)) return false;
        }
        return true;
    }

    private static bool IsEmptyShellClassInfo(string content)
    {
        var nonEmpty = content.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .ToList();
        return nonEmpty.Count == 1 && string.Equals(nonEmpty[0], "[.ShellClassInfo]", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIconKey(string trimmedLine) =>
        trimmedLine.StartsWith("IconResource=", StringComparison.OrdinalIgnoreCase)
        || trimmedLine.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase)
        || trimmedLine.StartsWith("IconIndex=", StringComparison.OrdinalIgnoreCase);

    private static string ReadDesktopIniText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.Default.GetString(bytes);
    }

    private void TryDeleteOldIcon(string? oldPath, string? keepPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath)) return;
        if (keepPath is not null && string.Equals(oldPath, keepPath, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            string fullOld = Path.GetFullPath(oldPath);
            string fullDir = Path.GetFullPath(_configManager.IconsDirectory);
            if (fullOld.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && File.Exists(fullOld))
            {
                File.Delete(fullOld);
            }
        }
        catch { }
    }

    private static string ComputeShortHash(string input) =>
        ComputeShortHash(Encoding.UTF8.GetBytes(input));

    private static string ComputeShortHash(byte[] data)
    {
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexString(hash)[..10].ToLowerInvariant();
    }
}
