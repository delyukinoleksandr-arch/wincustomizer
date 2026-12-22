using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Rendering;

namespace WindowsCustomizer.Core.Integration;

/// <summary>
/// Manages safe, per-user (HKCU, zero admin required!) customization of Windows system
/// &amp; file-type icons: ZIP archives, Recycle Bin (Empty/Full), Word documents, This PC, and Network.
///
/// Key visual upgrade:
/// - ZIP Archives are rendered directly on top of the EXACT same FolderIconRenderer master
///   as regular folders, then the authentic metallic zipper hardware extracted from imageres.dll #174
///   is composited cleanly on top. Result: 100% IDENTICAL color, transparency, Liquid Glass optics,
///   and material — ZERO leftover yellow or washed-out white!
/// </summary>
public sealed class SystemIconManager
{
    private const string RecycleBinClsid = "{645FF040-5081-101B-9F08-00AA002F954E}";
    private const string ThisPcClsid = "{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
    private const string NetworkClsid = "{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}";

    private readonly UniversalIconRenderer _universalRenderer = new();
    private readonly FolderIconRenderer _folderRenderer = new();
    private readonly string _iconsDir;
    private readonly string _backupPath;
    private readonly Dictionary<SystemIconTarget, RawImage> _baseCache = new();
    private readonly List<RegistryIconBackup> _backups;
    private readonly object _lock = new();
    private RawImage? _zipperOverlay256;
    private bool _zipperAttempted;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public SystemIconManager(string dataDirectory)
    {
        _iconsDir = Path.Combine(dataDirectory, "SystemIcons");
        Directory.CreateDirectory(_iconsDir);
        _backupPath = Path.Combine(dataDirectory, "Backups", "system_icons.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_backupPath)!);
        _backups = LoadBackups();
    }

    public static string GetDisplayName(SystemIconTarget target) => target switch
    {
        SystemIconTarget.ZipArchive => "ZIP Archives (.zip)",
        SystemIconTarget.RecycleBinEmpty => "Recycle Bin (Empty)",
        SystemIconTarget.RecycleBinFull => "Recycle Bin (Full)",
        SystemIconTarget.WordDocument => "Word Documents (.docx)",
        SystemIconTarget.ThisPc => "This PC",
        SystemIconTarget.Network => "Network",
        _ => target.ToString()
    };

    public static string GetSubtitle(SystemIconTarget target) => target switch
    {
        SystemIconTarget.ZipArchive => "Matches folder style 1:1 with metallic zipper overlay",
        SystemIconTarget.RecycleBinEmpty => "Empty desktop Recycle Bin icon (per-user CLSID)",
        SystemIconTarget.RecycleBinFull => "Full desktop Recycle Bin icon (per-user CLSID)",
        SystemIconTarget.WordDocument => "Per-user .docx file association icon",
        SystemIconTarget.ThisPc => "Desktop & Explorer 'This PC' icon",
        SystemIconTarget.Network => "Desktop & Explorer 'Network' icon",
        _ => string.Empty
    };

    /// <summary>Releases cached 256×256 base icon bitmaps to free RAM when idle/minimized to tray.</summary>
    public void ClearBaseCache()
    {
        lock (_lock)
        {
            _baseCache.Clear();
            _zipperOverlay256 = null;
            _zipperAttempted = false;
        }
    }

    public RawImage GetBaseIcon(SystemIconTarget target)
    {
        lock (_lock)
        {
            if (_baseCache.TryGetValue(target, out var cached)) return cached;

            RawImage? img = target switch
            {
                SystemIconTarget.ZipArchive => IconResourceExtractor.ExtractFromImageres(174, 256),
                SystemIconTarget.RecycleBinEmpty => IconResourceExtractor.ExtractFromImageres(55, 256),
                SystemIconTarget.RecycleBinFull => IconResourceExtractor.ExtractFromImageres(54, 256),
                SystemIconTarget.ThisPc => IconResourceExtractor.ExtractFromImageres(109, 256),
                SystemIconTarget.Network => IconResourceExtractor.ExtractFromImageres(25, 256),
                SystemIconTarget.WordDocument => TryExtractWordIcon() ?? IconResourceExtractor.ExtractFromImageres(19, 256),
                _ => null
            };

            img ??= SystemFolderAssetProvider.Shared.Original256;
            _baseCache[target] = img;
            return img;
        }
    }

    public RawImage RenderPreview(SystemIconTarget target, string colorHex, FolderMaterial material, int size, MaterialParameters? parameters = null)
    {
        RawImage master256 = RenderMaster256(target, colorHex, material, parameters);
        return master256.Width == size ? master256 : SystemFolderAssetProvider.ResizeBilinear(master256, size, size);
    }

    private RawImage RenderMaster256(SystemIconTarget target, string colorHex, FolderMaterial material, MaterialParameters? parameters)
    {
        if (parameters is not null && !string.IsNullOrWhiteSpace(parameters.CustomImagePath) && File.Exists(parameters.CustomImagePath))
        {
            try
            {
                bool glassRim = MaterialParameters.IsGlassMaterial(material) || material == FolderMaterial.Glossy;
                RawImage rawPhoto = CustomImageIconRenderer.LoadImageFromFile(parameters.CustomImagePath);
                return CustomImageIconRenderer.RenderRoundedIcon(rawPhoto, 256, glassRim, preserveFullTransparency: true);
            }
            catch { }
        }

        if (material == FolderMaterial.Original)
        {
            return GetBaseIcon(target);
        }

        // ZIP ARCHIVES: Build on the EXACT same folder master as regular folders so color,
        // transparency, Liquid Glass reflections, and specular rims match 100% identically!
        if (target == SystemIconTarget.ZipArchive)
        {
            RawImage folderBase = _folderRenderer.RenderPreview(colorHex, material, 256, parameters);
            RawImage? zipper = GetZipperOverlay256();
            if (zipper is null) return folderBase;

            return CompositeZipperOverFolder(folderBase, zipper, material);
        }

        RawImage baseImg = GetBaseIcon(target);
        IconRenderStyleHint hint = target switch
        {
            SystemIconTarget.WordDocument => IconRenderStyleHint.DocumentBadge,
            SystemIconTarget.RecycleBinEmpty or SystemIconTarget.RecycleBinFull => IconRenderStyleHint.GlassVessel,
            SystemIconTarget.ThisPc => IconRenderStyleHint.DeviceScreen,
            SystemIconTarget.Network => IconRenderStyleHint.DeviceWithGlobe,
            _ => IconRenderStyleHint.Generic
        };
        return _universalRenderer.RenderStylized(baseImg, colorHex, material, parameters, preserveMetallicNeutralDetails: false, styleHint: hint);
    }

    private RawImage? GetZipperOverlay256()
    {
        lock (_lock)
        {
            if (_zipperAttempted) return _zipperOverlay256;
            _zipperAttempted = true;

            RawImage zipFull = GetBaseIcon(SystemIconTarget.ZipArchive);
            if (zipFull.Width != 256 || zipFull.Height != 256)
            {
                zipFull = SystemFolderAssetProvider.ResizeBilinear(zipFull, 256, 256);
            }

            // Isolate ONLY the metallic zipper, teeth, track shadow, and pull tab (y=124..204)
            // Zero yellow folder pixels allowed!
            byte[] overlay = new byte[256 * 256 * 4];
            for (int y = 123; y <= 203; y++)
            {
                for (int x = 10; x < 246; x++)
                {
                    int pi = (y * 256 + x) * 4;
                    byte b = zipFull.Bgra[pi];
                    byte g = zipFull.Bgra[pi + 1];
                    byte r = zipFull.Bgra[pi + 2];
                    byte a = zipFull.Bgra[pi + 3];
                    if (a < 24) continue;

                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    float sat = maxC == 0 ? 0f : (maxC - minC) / (float)maxC;

                    // Crisp silver/gray hardware has very low saturation
                    float metalMask = 1f - ColorMath.SmoothStep(0.16f, 0.30f, sat);

                    // Keep subtle dark metallic slot between zipper teeth (x=54..216, y=140..158)
                    float inTeethBand = (x >= 50 && x <= 218 && y >= 138 && y <= 162) ? 1f : 0f;
                    float lum = (r * 0.2126f + g * 0.7152f + b * 0.0722f) / 255f;
                    float darkGap = (inTeethBand > 0.5f && lum < 0.52f && r > b) ? 0.55f : 0f;

                    float mask = MathF.Max(metalMask, darkGap);
                    if (mask <= 0.04f) continue;

                    if (darkGap > metalMask)
                    {
                        // Neutral dark translucent track shadow instead of brown-yellow!
                        overlay[pi] = 28;
                        overlay[pi + 1] = 26;
                        overlay[pi + 2] = 24;
                        overlay[pi + 3] = (byte)Math.Clamp((int)(mask * a * 0.65f), 0, 255);
                    }
                    else
                    {
                        // Neutralize any tiny yellow anti-aliasing fringe on zipper edges!
                        byte neutral = (byte)Math.Clamp((int)(r * 0.30f + g * 0.50f + b * 0.20f), 0, 255);
                        overlay[pi] = (byte)Math.Clamp(neutral + 6, 0, 255);
                        overlay[pi + 1] = (byte)Math.Clamp(neutral + 2, 0, 255);
                        overlay[pi + 2] = neutral;
                        overlay[pi + 3] = (byte)Math.Clamp((int)(mask * a), 0, 255);
                    }
                }
            }

            _zipperOverlay256 = new RawImage(256, 256, overlay);
            return _zipperOverlay256;
        }
    }

    private static RawImage CompositeZipperOverFolder(RawImage folder, RawImage zipper, FolderMaterial material)
    {
        bool isGlass = MaterialParameters.IsGlassMaterial(material);
        float zipperOpacity = isGlass ? 0.90f : 0.98f;
        byte[] dst = (byte[])folder.Bgra.Clone();

        for (int i = 0; i < dst.Length; i += 4)
        {
            float za = (zipper.Bgra[i + 3] / 255f) * zipperOpacity;
            if (za <= 0.004f) continue;

            float da = dst[i + 3] / 255f;
            float outA = za + da * (1f - za);
            if (outA <= 1e-4f) continue;

            float db = dst[i] / 255f;
            float dg = dst[i + 1] / 255f;
            float dr = dst[i + 2] / 255f;

            float zb = zipper.Bgra[i] / 255f;
            float zg = zipper.Bgra[i + 1] / 255f;
            float zr = zipper.Bgra[i + 2] / 255f;

            dst[i] = (byte)Math.Clamp((int)MathF.Round(((zb * za + db * da * (1f - za)) / outA) * 255f), 0, 255);
            dst[i + 1] = (byte)Math.Clamp((int)MathF.Round(((zg * za + dg * da * (1f - za)) / outA) * 255f), 0, 255);
            dst[i + 2] = (byte)Math.Clamp((int)MathF.Round(((zr * za + dr * da * (1f - za)) / outA) * 255f), 0, 255);
            dst[i + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
        }

        return new RawImage(folder.Width, folder.Height, dst);
    }

    public FolderOperationResult Apply(SystemIconTarget target, string colorHex, FolderMaterial material, MaterialParameters? parameters = null, string? previousIconPath = null, bool notifyShell = true)
    {
        bool hasCustomPhoto = parameters is not null && !string.IsNullOrWhiteSpace(parameters.CustomImagePath) && File.Exists(parameters.CustomImagePath);
        if (material == FolderMaterial.Original && !hasCustomPhoto)
        {
            return Restore(target, previousIconPath, notifyShell);
        }

        try
        {
            var (subKey, valueName) = ResolveRegistryLocation(target);
            EnsureBackup(target, subKey, valueName);

            RawImage master256 = RenderMaster256(target, colorHex, material, parameters);
            var frames = new List<RawImage>(IcoEncoder.StandardSizes.Length);
            foreach (int sz in IcoEncoder.StandardSizes)
            {
                frames.Add(sz == master256.Width ? master256 : SystemFolderAssetProvider.ResizeBilinear(master256, sz, sz));
            }
            byte[] icoBytes = IcoEncoder.Encode(frames);

            string hash = Convert.ToHexString(SHA256.HashData(icoBytes))[..10].ToLowerInvariant();
            string iconPath = Path.Combine(_iconsDir, $"sys_{target}_{hash}.ico");
            if (!File.Exists(iconPath))
            {
                string tmp = iconPath + ".tmp";
                File.WriteAllBytes(tmp, icoBytes);
                File.Move(tmp, iconPath, overwrite: true);
            }

            using (var key = Registry.CurrentUser.CreateSubKey(subKey, writable: true))
            {
                if (key is null)
                    return new FolderOperationResult(false, subKey, "Failed to open user registry key.");

                string val = $"{iconPath},0";
                key.SetValue(valueName, val, RegistryValueKind.String);

                if (target == SystemIconTarget.RecycleBinEmpty)
                {
                    key.SetValue(string.Empty, val, RegistryValueKind.String);
                }
            }

            TryDeleteOldIcon(previousIconPath, iconPath);
            if (notifyShell)
            {
                ExplorerCacheRefresher.NotifyAssociationsChanged();
            }
            return new FolderOperationResult(true, GetDisplayName(target), $"{GetDisplayName(target)} updated.", iconPath);
        }
        catch (Exception ex)
        {
            return new FolderOperationResult(false, GetDisplayName(target), $"Failed to update {GetDisplayName(target)}: {ex.Message}");
        }
    }

    public FolderOperationResult Restore(SystemIconTarget target, string? activeIconPath = null, bool notifyShell = true)
    {
        try
        {
            var (subKey, valueName) = ResolveRegistryLocation(target);
            RegistryIconBackup? backup;
            lock (_lock)
            {
                backup = _backups.FirstOrDefault(b => b.Target == target);
            }

            using (var key = Registry.CurrentUser.OpenSubKey(subKey, writable: true))
            {
                if (key is not null)
                {
                    if (backup is not null && backup.Existed && backup.OriginalValue is not null)
                    {
                        key.SetValue(valueName, backup.OriginalValue, RegistryValueKind.String);
                        // Also restore Recycle Bin (Default) value which Apply overwrites alongside "empty"
                        if (target == SystemIconTarget.RecycleBinEmpty)
                        {
                            key.SetValue(string.Empty, backup.OriginalValue, RegistryValueKind.String);
                        }
                    }
                    else
                    {
                        key.DeleteValue(valueName, throwOnMissingValue: false);
                        if (target == SystemIconTarget.RecycleBinEmpty)
                        {
                            // Reset Recycle Bin (Default) back to authentic imageres.dll,-55 instead of leaving our .ico!
                            key.DeleteValue(string.Empty, throwOnMissingValue: false);
                        }
                    }
                }
            }

            if (backup is null || !backup.KeyExistedBefore)
            {
                using var check = Registry.CurrentUser.OpenSubKey(subKey);
                if (check is not null && check.ValueCount == 0 && check.SubKeyCount == 0)
                {
                    Registry.CurrentUser.DeleteSubKey(subKey, throwOnMissingSubKey: false);
                }
            }

            lock (_lock)
            {
                _backups.RemoveAll(b => b.Target == target);
                SaveBackups();
            }

            TryDeleteOldIcon(activeIconPath, null);
            if (notifyShell)
            {
                ExplorerCacheRefresher.NotifyAssociationsChanged();
            }
            return new FolderOperationResult(true, GetDisplayName(target), $"{GetDisplayName(target)} restored to default.");
        }
        catch (Exception ex)
        {
            return new FolderOperationResult(false, GetDisplayName(target), $"Failed to restore {GetDisplayName(target)}: {ex.Message}");
        }
    }

    private static (string SubKey, string ValueName) ResolveRegistryLocation(SystemIconTarget target) => target switch
    {
        SystemIconTarget.ZipArchive => (@"Software\Classes\CompressedFolder\DefaultIcon", string.Empty),
        SystemIconTarget.RecycleBinEmpty => ($@"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\{RecycleBinClsid}\DefaultIcon", "empty"),
        SystemIconTarget.RecycleBinFull => ($@"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\{RecycleBinClsid}\DefaultIcon", "full"),
        SystemIconTarget.ThisPc => ($@"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\{ThisPcClsid}\DefaultIcon", string.Empty),
        SystemIconTarget.Network => ($@"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\{NetworkClsid}\DefaultIcon", string.Empty),
        SystemIconTarget.WordDocument => ($@"Software\Classes\{ResolveWordProgId()}\DefaultIcon", string.Empty),
        _ => throw new ArgumentOutOfRangeException(nameof(target))
    };

    private static string ResolveWordProgId()
    {
        // Always inspect HKLM first so our own per-user HKCU customization never interferes!
        try
        {
            using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\.docx");
            if (hklm?.GetValue(string.Empty) is string progId && !string.IsNullOrWhiteSpace(progId))
                return progId;
        }
        catch { }
        try
        {
            using var k = Registry.ClassesRoot.OpenSubKey(".docx");
            if (k?.GetValue(string.Empty) is string progId && !string.IsNullOrWhiteSpace(progId))
                return progId;
        }
        catch { }
        return "Word.Document.12";
    }

    private static RawImage? TryExtractWordIcon()
    {
        try
        {
            string progId = ResolveWordProgId();
            // CRITICAL: Read the TRUE original Word icon from HKLM — NOT ClassesRoot!
            // ClassesRoot merges HKCU over HKLM, which would recursively re-extract our own
            // already-transparent customized Word ICO on subsequent restarts/recolors!
            using var k = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\{progId}\DefaultIcon");
            if (k?.GetValue(string.Empty) is not string raw || string.IsNullOrWhiteSpace(raw)) return null;

            string[] parts = raw.Split(',');
            string file = parts[0].Trim().Trim('"');
            if (file.Contains("WindowsCustomizer", StringComparison.OrdinalIgnoreCase)) return null;

            int index = parts.Length > 1 && int.TryParse(parts[1].Trim(), out int idx) ? idx : 0;
            bool byId = index < 0;
            return IconResourceExtractor.ExtractBestFromFile(file, Math.Abs(index), 256, byId);
        }
        catch { return null; }
    }

    private void EnsureBackup(SystemIconTarget target, string subKey, string valueName)
    {
        lock (_lock)
        {
            if (_backups.Any(b => b.Target == target)) return;
            using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
            var existing = key?.GetValue(valueName) as string;
            _backups.Add(new RegistryIconBackup
            {
                Target = target,
                RegistrySubKey = subKey,
                ValueName = valueName,
                KeyExistedBefore = key is not null,
                Existed = existing is not null,
                OriginalValue = existing
            });
            SaveBackups();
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

    private List<RegistryIconBackup> LoadBackups()
    {
        try
        {
            if (!File.Exists(_backupPath)) return new List<RegistryIconBackup>();
            return JsonSerializer.Deserialize<List<RegistryIconBackup>>(File.ReadAllText(_backupPath), JsonOpts) ?? new List<RegistryIconBackup>();
        }
        catch { return new List<RegistryIconBackup>(); }
    }

    private void SaveBackups()
    {
        string tmp = _backupPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_backups, JsonOpts));
        File.Move(tmp, _backupPath, overwrite: true);
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    private static void NotifyAssocChanged()
    {
        try { SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x1000 /* SHCNF_FLUSH */, IntPtr.Zero, IntPtr.Zero); }
        catch { }
    }
}
