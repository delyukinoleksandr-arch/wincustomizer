using System.Runtime.InteropServices;
using WindowsCustomizer.Core.Rendering;

namespace WindowsCustomizer.App.Helpers;

/// <summary>
/// Extracts crisp 32-bit ARGB shell icons (apps, .lnk shortcuts, customized Liquid Glass folders, files)
/// via Win32 SHGetFileInfoW + GetDIBits so Spotlight displays authentic native icons.
/// </summary>
public static class ShellIconExtractor
{
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private static readonly Dictionary<string, RawImage?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheLock = new();

    public static RawImage? GetIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        lock (CacheLock)
        {
            if (Cache.TryGetValue(path, out var cached)) return cached;
        }

        RawImage? result = ExtractNative(path);

        lock (CacheLock)
        {
            if (Cache.Count > 160) Cache.Clear();
            Cache[path] = result;
        }

        return result;
    }

    public static void ClearCache()
    {
        lock (CacheLock) Cache.Clear();
    }

    private static RawImage? ExtractNative(string path)
    {
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            var shfi = new SHFILEINFO();
            IntPtr res = SHGetFileInfo(path, 0, out shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON);
            if (res == IntPtr.Zero || shfi.hIcon == IntPtr.Zero) return null;
            hIcon = shfi.hIcon;

            if (!GetIconInfo(hIcon, out var iconInfo)) return null;
            try
            {
                IntPtr hbm = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
                if (hbm == IntPtr.Zero) return null;

                var bmp = new BITMAP();
                if (GetObject(hbm, Marshal.SizeOf<BITMAP>(), ref bmp) == 0 || bmp.bmWidth <= 0 || bmp.bmHeight <= 0)
                    return null;

                int w = bmp.bmWidth;
                int h = Math.Abs(bmp.bmHeight);

                var bmi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                };

                byte[] pixels = new byte[w * h * 4];
                IntPtr hdc = GetDC(IntPtr.Zero);
                try
                {
                    int lines = GetDIBits(hdc, hbm, 0, (uint)h, pixels, ref bmi, DIB_RGB_COLORS);
                    if (lines == 0) return null;
                }
                finally
                {
                    ReleaseDC(IntPtr.Zero, hdc);
                }

                // Check whether icon already contains alpha data; if all zero, derive from mask or force opaque
                bool hasAlpha = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0) { hasAlpha = true; break; }
                }
                if (!hasAlpha)
                {
                    for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                }

                return new RawImage(w, h, pixels);
            }
            finally
            {
                if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
                if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hObject, int nCount, ref BITMAP lpObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, byte[] lpvBits, ref BITMAPINFOHEADER lpbi, uint uUsage);
}
