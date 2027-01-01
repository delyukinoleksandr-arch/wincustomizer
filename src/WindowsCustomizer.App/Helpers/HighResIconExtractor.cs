using System.Runtime.InteropServices;
using WindowsCustomizer.Core.Rendering;

namespace WindowsCustomizer.App.Helpers;

/// <summary>
/// Extracts razor-sharp high-resolution (128x128 / 256x256) native Windows shell icons
/// via IShellItemImageFactory for macOS-quality Launchpad rendering.
/// Falls back cleanly to ShellIconExtractor when needed.
/// </summary>
public static class HighResIconExtractor
{
    private static readonly Guid IID_IShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");
    private static readonly Dictionary<string, RawImage?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheLock = new();
    private static string? _diskCacheDir;

    public static void SetDiskCacheDirectory(string dir)
    {
        _diskCacheDir = dir;
        try { Directory.CreateDirectory(dir); } catch { }
    }

    public static RawImage? GetIcon(string path, int size = 128)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string key = $"{path}|{size}";
        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
        }

        // Fast persistent disk cache lookup (makes Launchpad reopen instant on potato PCs!)
        RawImage? img = TryReadDiskCache(key);
        if (img is null)
        {
            img = ExtractViaFactory(path, size) ?? (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ? null : ShellIconExtractor.GetIcon(path));
            if (img is not null) WriteDiskCache(key, img);
        }

        lock (CacheLock)
        {
            if (Cache.Count > 320) Cache.Clear();
            Cache[key] = img;
        }
        return img;
    }

    public static void ClearCache(bool clearDisk = false)
    {
        lock (CacheLock) Cache.Clear();
        if (clearDisk && !string.IsNullOrWhiteSpace(_diskCacheDir) && Directory.Exists(_diskCacheDir))
        {
            try
            {
                foreach (string f in Directory.EnumerateFiles(_diskCacheDir, "*.bgra"))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }
    }

    private static string? GetCacheFile(string key)
    {
        if (string.IsNullOrWhiteSpace(_diskCacheDir)) return null;
        uint hash = 2166136261u;
        foreach (char c in key.ToLowerInvariant()) { hash ^= c; hash *= 16777619u; }
        return Path.Combine(_diskCacheDir, $"{hash:x8}.bgra");
    }

    private static RawImage? TryReadDiskCache(string key)
    {
        try
        {
            string? f = GetCacheFile(key);
            if (f is null || !File.Exists(f)) return null;
            byte[] all = File.ReadAllBytes(f);
            if (all.Length < 8) return null;
            int w = BitConverter.ToInt32(all, 0);
            int h = BitConverter.ToInt32(all, 4);
            if (w <= 0 || h <= 0 || all.Length != 8 + w * h * 4) return null;
            byte[] px = new byte[w * h * 4];
            Buffer.BlockCopy(all, 8, px, 0, px.Length);
            return new RawImage(w, h, px);
        }
        catch { return null; }
    }

    private static void WriteDiskCache(string key, RawImage img)
    {
        try
        {
            string? f = GetCacheFile(key);
            if (f is null) return;
            Directory.CreateDirectory(_diskCacheDir!);
            byte[] all = new byte[8 + img.Bgra.Length];
            BitConverter.GetBytes(img.Width).CopyTo(all, 0);
            BitConverter.GetBytes(img.Height).CopyTo(all, 4);
            Buffer.BlockCopy(img.Bgra, 0, all, 8, img.Bgra.Length);
            File.WriteAllBytes(f, all);
        }
        catch { }
    }

    private static RawImage? ExtractViaFactory(string path, int size)
    {
        IntPtr factoryPtr = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            Guid iid = IID_IShellItemImageFactory;
            int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factoryPtr);
            if (hr < 0 || factoryPtr == IntPtr.Zero) return null;

            var factory = (IShellItemImageFactory)Marshal.GetObjectForIUnknown(factoryPtr);
            try
            {
                hr = factory.GetImage(new SIZE(size, size), 0x00 /* SIIGBF_RESIZETOFIT */, out hBitmap);
                if (hr < 0 || hBitmap == IntPtr.Zero) return null;

                var bmp = new BITMAP();
                if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), ref bmp) == 0 || bmp.bmWidth <= 0 || bmp.bmHeight <= 0)
                    return null;

                int w = bmp.bmWidth;
                int h = Math.Abs(bmp.bmHeight);
                var bmi = new BITMAPINFOHEADER
                {
                    biSize = 40, biWidth = w, biHeight = -h,
                    biPlanes = 1, biBitCount = 32, biCompression = 0
                };
                byte[] pixels = new byte[w * h * 4];
                IntPtr hdc = GetDC(IntPtr.Zero);
                try
                {
                    if (GetDIBits(hdc, hBitmap, 0, (uint)h, pixels, ref bmi, 0) == 0) return null;
                }
                finally { ReleaseDC(IntPtr.Zero, hdc); }

                bool hasAlpha = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0) { hasAlpha = true; break; }
                }
                if (!hasAlpha)
                {
                    for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                }
                else
                {
                    // Premultiply RGB for crisp GDI+ 32bppPARGB blitting
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        byte a = pixels[i + 3];
                        if (a == 255) continue;
                        if (a == 0) { pixels[i] = pixels[i + 1] = pixels[i + 2] = 0; }
                        else
                        {
                            pixels[i] = (byte)((pixels[i] * a) / 255);
                            pixels[i + 1] = (byte)((pixels[i + 1] * a) / 255);
                            pixels[i + 2] = (byte)((pixels[i + 2] * a) / 255);
                        }
                    }
                }
                return new RawImage(w, h, pixels);
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        catch { return null; }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
        }
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)] private struct SIZE(int w, int h) { public int cx = w, cy = h; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int cb, ref BITMAP bm);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] buf, ref BITMAPINFOHEADER bmi, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
}
