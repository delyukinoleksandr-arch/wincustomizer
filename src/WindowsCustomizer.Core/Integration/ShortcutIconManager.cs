using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Rendering;

namespace WindowsCustomizer.Core.Integration;

public sealed record DiscoveredShortcut(string ShortcutPath, string DisplayName, string TargetPath, string IconPath, int IconIndex);

/// <summary>
/// BETA: Customizes third-party application &amp; game shortcut (.lnk) icons cleanly
/// via native COM IShellLinkW + IPersistFile without touching original executables or requiring admin.
/// </summary>
public sealed class ShortcutIconManager
{
    private readonly UniversalIconRenderer _renderer = new();
    private readonly string _iconsDir;

    public ShortcutIconManager(string dataDirectory)
    {
        _iconsDir = Path.Combine(dataDirectory, "AppIcons");
        Directory.CreateDirectory(_iconsDir);
    }

    public List<DiscoveredShortcut> ScanUserDesktopShortcuts()
    {
        var results = new List<DiscoveredShortcut>();
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!Directory.Exists(desktop)) return results;

        foreach (string lnk in Directory.EnumerateFiles(desktop, "*.lnk"))
        {
            var info = ReadShortcut(lnk);
            if (info is null) continue;
            // Skip our own app shortcut to avoid self-modification confusion
            if (info.DisplayName.Contains("Windows Customizer", StringComparison.OrdinalIgnoreCase)) continue;
            results.Add(info);
        }
        return results.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public DiscoveredShortcut? ReadShortcut(string shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) || !File.Exists(shortcutPath)) return null;
        try
        {
            var link = (IShellLinkW)new ShellLink();
            var file = (IPersistFile)link;
            file.Load(shortcutPath, 0);

            var sbTarget = new StringBuilder(1024);
            link.GetPath(sbTarget, sbTarget.Capacity, IntPtr.Zero, 0);

            var sbIcon = new StringBuilder(1024);
            link.GetIconLocation(sbIcon, sbIcon.Capacity, out int iconIndex);

            string target = sbTarget.ToString();
            string iconPath = sbIcon.ToString();
            if (string.IsNullOrWhiteSpace(iconPath))
            {
                iconPath = target;
                iconIndex = 0;
            }

            string displayName = Path.GetFileNameWithoutExtension(shortcutPath);
            return new DiscoveredShortcut(shortcutPath, displayName, target, iconPath, iconIndex);
        }
        catch
        {
            return null;
        }
    }

    public RawImage? ExtractShortcutIcon(string iconPath, int iconIndex, string? fallbackTargetPath = null)
    {
        bool byId = iconIndex < 0;
        RawImage? img = IconResourceExtractor.ExtractBestFromFile(iconPath, Math.Abs(iconIndex), 256, byId);
        if (img is null && !string.IsNullOrWhiteSpace(fallbackTargetPath))
        {
            img = IconResourceExtractor.ExtractBestFromFile(fallbackTargetPath, 0, 256, useResourceId: false);
        }
        return img;
    }

    public RawImage? RenderPreview(string iconPath, int iconIndex, string? targetPath, string colorHex, FolderMaterial material, int size, MaterialParameters? parameters = null)
    {
        RawImage? src = ExtractShortcutIcon(iconPath, iconIndex, targetPath);
        if (src is null) return null;
        RawImage stylized = _renderer.RenderStylized(src, colorHex, material, parameters, preserveMetallicNeutralDetails: false);
        return stylized.Width == size ? stylized : SystemFolderAssetProvider.ResizeBilinear(stylized, size, size);
    }

    public (FolderOperationResult Result, AppShortcutCustomization? Record) Apply(
        string shortcutPath,
        string colorHex,
        FolderMaterial material,
        MaterialParameters? parameters = null,
        AppShortcutCustomization? existing = null)
    {
        try
        {
            var info = ReadShortcut(shortcutPath);
            if (info is null)
                return (new FolderOperationResult(false, shortcutPath, "Could not read shortcut (.lnk) file."), null);

            string origIconPath = existing?.OriginalIconPath ?? info.IconPath;
            int origIconIndex = existing?.OriginalIconIndex ?? info.IconIndex;

            if (material == FolderMaterial.Original)
            {
                var restoreRes = Restore(shortcutPath, origIconPath, origIconIndex, existing?.ActiveIconPath);
                return (restoreRes, null);
            }

            RawImage? sourceIcon = ExtractShortcutIcon(origIconPath, origIconIndex, info.TargetPath);
            if (sourceIcon is null)
                return (new FolderOperationResult(false, shortcutPath, $"No extractable icon found for {info.DisplayName}."), null);

            byte[] icoBytes = _renderer.RenderIcoBytes(sourceIcon, colorHex, material, parameters, preserveMetallicNeutralDetails: false);
            string nameHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(shortcutPath.ToUpperInvariant())))[..10].ToLowerInvariant();
            string styleHash = Convert.ToHexString(SHA256.HashData(icoBytes))[..10].ToLowerInvariant();
            string iconFile = Path.Combine(_iconsDir, $"app_{nameHash}_{styleHash}.ico");

            if (!File.Exists(iconFile))
            {
                string tmp = iconFile + ".tmp";
                File.WriteAllBytes(tmp, icoBytes);
                File.Move(tmp, iconFile, overwrite: true);
            }

            var link = (IShellLinkW)new ShellLink();
            var pf = (IPersistFile)link;
            pf.Load(shortcutPath, 2 /* STGM_READWRITE */);
            link.SetIconLocation(iconFile, 0);
            pf.Save(shortcutPath, true);

            TryDeleteOldIcon(existing?.ActiveIconPath, iconFile);
            ExplorerCacheRefresher.RefreshFolder(Path.GetDirectoryName(shortcutPath) ?? shortcutPath, notifyShell: true);

            var record = existing ?? new AppShortcutCustomization { ShortcutPath = shortcutPath };
            record.DisplayName = info.DisplayName;
            record.TargetPath = info.TargetPath;
            record.OriginalIconPath = origIconPath;
            record.OriginalIconIndex = origIconIndex;
            record.ColorHex = colorHex;
            record.Material = material;
            record.Parameters = parameters ?? MaterialParameters.DefaultFor(material);
            record.ActiveIconPath = iconFile;
            record.LastAppliedUtc = DateTimeOffset.UtcNow;

            return (new FolderOperationResult(true, shortcutPath, $"Applied {MaterialParameters.DisplayName(material)} to {info.DisplayName} (Beta)."), record);
        }
        catch (Exception ex)
        {
            return (new FolderOperationResult(false, shortcutPath, $"Failed to customize shortcut: {ex.Message}"), null);
        }
    }

    public FolderOperationResult Restore(string shortcutPath, string originalIconPath, int originalIconIndex, string? activeIconPath = null)
    {
        try
        {
            if (File.Exists(shortcutPath))
            {
                var link = (IShellLinkW)new ShellLink();
                var pf = (IPersistFile)link;
                pf.Load(shortcutPath, 2 /* STGM_READWRITE */);
                link.SetIconLocation(originalIconPath, originalIconIndex);
                pf.Save(shortcutPath, true);
                ExplorerCacheRefresher.RefreshFolder(Path.GetDirectoryName(shortcutPath) ?? shortcutPath, notifyShell: true);
            }
            TryDeleteOldIcon(activeIconPath, null);
            return new FolderOperationResult(true, shortcutPath, $"Restored original icon for {Path.GetFileNameWithoutExtension(shortcutPath)}.");
        }
        catch (Exception ex)
        {
            return new FolderOperationResult(false, shortcutPath, $"Failed to restore shortcut: {ex.Message}");
        }
    }

    private void TryDeleteOldIcon(string? oldPath, string? keepPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath)) return;
        if (keepPath is not null && string.Equals(oldPath, keepPath, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            string fullOld = Path.GetFullPath(oldPath);
            string fullDir = Path.GetFullPath(_iconsDir);
            if (fullOld.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(fullOld))
                File.Delete(fullOld);
        }
        catch { }
    }

    #region COM IShellLinkW / IPersistFile Interop

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    #endregion
}
