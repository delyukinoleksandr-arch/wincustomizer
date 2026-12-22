using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// Extracts high-resolution icons from any Windows PE binary (.dll, .exe), .ico file,
/// or shell icon resource without redistributing copyrighted system/app binaries.
/// </summary>
public static class IconResourceExtractor
{
    private const uint LoadLibraryAsDatafile = 0x00000002;
    private const uint LoadLibraryAsImageResource = 0x00000020;
    private static readonly IntPtr RtIcon = (IntPtr)3;
    private static readonly IntPtr RtGroupIcon = (IntPtr)14;

    public static RawImage? ExtractFromImageres(int groupId, int wantedSize = 256)
    {
        string dllPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "imageres.dll");
        return ExtractBestFromFile(dllPath, groupId, wantedSize);
    }

    public static RawImage? ExtractBestFromFile(string filePath, int iconIndexOrId = 0, int targetSize = 256, bool useResourceId = true)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        string expanded = Environment.ExpandEnvironmentVariables(filePath).Trim().Trim('"');
        if (!File.Exists(expanded)) return null;

        try
        {
            if (expanded.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                return DecodeBestFromIcoBytes(File.ReadAllBytes(expanded), targetSize);
            }

            // Try PE group icon extraction first (best lossless 256x256 PNG quality)
            RawImage? peIcon = ExtractFromPe(expanded, iconIndexOrId, useResourceId, targetSize);
            if (peIcon is not null) return peIcon;

            // Fallback: Win32 PrivateExtractIconsW (handles arbitrary icon indices cleanly)
            return ExtractViaPrivateExtractIcons(expanded, Math.Max(0, iconIndexOrId), targetSize);
        }
        catch
        {
            return null;
        }
    }

    public static RawImage? DecodePngToBgra(byte[] pngBytes)
    {
        using var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(pngBytes);
            writer.StoreAsync().AsTask().GetAwaiter().GetResult();
            writer.FlushAsync().AsTask().GetAwaiter().GetResult();
        }
        ras.Seek(0);

        var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
        var pixelData = decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();

        return new RawImage((int)decoder.PixelWidth, (int)decoder.PixelHeight, pixelData.DetachPixelData());
    }

    private static RawImage? DecodeBestFromIcoBytes(byte[] icoBytes, int targetSize)
    {
        if (icoBytes.Length < 6) return null;
        ushort type = BitConverter.ToUInt16(icoBytes, 2);
        ushort count = BitConverter.ToUInt16(icoBytes, 4);
        if (type != 1 || count == 0) return null;

        int bestIdx = -1;
        int bestScore = int.MinValue;
        for (int i = 0; i < count; i++)
        {
            int off = 6 + i * 16;
            if (off + 16 > icoBytes.Length) break;
            int w = icoBytes[off] == 0 ? 256 : icoBytes[off];
            int h = icoBytes[off + 1] == 0 ? 256 : icoBytes[off + 1];
            int size = Math.Max(w, h);
            int score = size == targetSize ? 10000 : (size < targetSize ? size : 5000 - size);
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }
        if (bestIdx < 0) return null;

        int eOff = 6 + bestIdx * 16;
        int ew = icoBytes[eOff] == 0 ? 256 : icoBytes[eOff];
        int eh = icoBytes[eOff + 1] == 0 ? 256 : icoBytes[eOff + 1];
        uint imgSize = BitConverter.ToUInt32(icoBytes, eOff + 8);
        uint imgOffset = BitConverter.ToUInt32(icoBytes, eOff + 12);
        if (imgOffset + imgSize > icoBytes.Length || imgSize < 8) return null;

        byte[] entry = new byte[imgSize];
        Array.Copy(icoBytes, imgOffset, entry, 0, imgSize);

        if (entry[0] == 0x89 && entry[1] == 0x50 && entry[2] == 0x4E && entry[3] == 0x47)
            return DecodePngToBgra(entry);

        return DecodeDib32(entry, ew, eh);
    }

    private static RawImage? DecodeDib32(byte[] dib, int fallbackW, int fallbackH)
    {
        if (dib.Length < 40) return null;
        int headerSize = BitConverter.ToInt32(dib, 0);
        int w = BitConverter.ToInt32(dib, 4);
        int h = BitConverter.ToInt32(dib, 8) / 2;
        short bpp = BitConverter.ToInt16(dib, 14);
        if (w <= 0) w = fallbackW;
        if (h <= 0) h = fallbackH;
        if (bpp != 32 || headerSize + w * h * 4 > dib.Length) return null;

        byte[] bgra = new byte[w * h * 4];
        int rowBytes = w * 4;
        for (int y = 0; y < h; y++)
        {
            int srcOff = headerSize + (h - 1 - y) * rowBytes;
            Array.Copy(dib, srcOff, bgra, y * rowBytes, rowBytes);
        }
        return new RawImage(w, h, bgra);
    }

    private static RawImage? ExtractFromPe(string pePath, int indexOrId, bool byId, int targetSize)
    {
        IntPtr hMod = LoadLibraryEx(pePath, IntPtr.Zero, LoadLibraryAsDatafile | LoadLibraryAsImageResource);
        if (hMod == IntPtr.Zero) return null;
        try
        {
            IntPtr hRes = IntPtr.Zero;
            if (byId)
            {
                hRes = FindResource(hMod, (IntPtr)indexOrId, RtGroupIcon);
            }
            else
            {
                var names = new List<IntPtr>();
                EnumResourceNames(hMod, RtGroupIcon, (hm, type, name, lp) =>
                {
                    names.Add(name);
                    return true;
                }, IntPtr.Zero);

                if (indexOrId >= 0 && indexOrId < names.Count)
                    hRes = FindResource(hMod, names[indexOrId], RtGroupIcon);
                else if (names.Count > 0)
                    hRes = FindResource(hMod, names[0], RtGroupIcon);
            }

            if (hRes == IntPtr.Zero) return null;

            IntPtr pData = LockResource(LoadResource(hMod, hRes));
            uint size = SizeofResource(hMod, hRes);
            if (pData == IntPtr.Zero || size < 6) return null;

            byte[] grp = new byte[size];
            Marshal.Copy(pData, grp, 0, (int)size);
            ushort count = BitConverter.ToUInt16(grp, 4);

            int bestId = -1;
            int bestW = 0, bestH = 0;
            int bestScore = int.MinValue;

            for (int i = 0; i < count; i++)
            {
                int off = 6 + i * 14;
                if (off + 14 > grp.Length) break;
                int w = grp[off] == 0 ? 256 : grp[off];
                int h = grp[off + 1] == 0 ? 256 : grp[off + 1];
                int dim = Math.Max(w, h);
                int score = dim == targetSize ? 10000 : (dim < targetSize ? dim : 5000 - dim);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestId = BitConverter.ToUInt16(grp, off + 12);
                    bestW = w;
                    bestH = h;
                }
            }

            if (bestId < 0) return null;
            IntPtr hIconRes = FindResource(hMod, (IntPtr)bestId, RtIcon);
            if (hIconRes == IntPtr.Zero) return null;
            uint iconSize = SizeofResource(hMod, hIconRes);
            IntPtr pIconData = LockResource(LoadResource(hMod, hIconRes));
            if (pIconData == IntPtr.Zero || iconSize < 8) return null;

            byte[] bytes = new byte[iconSize];
            Marshal.Copy(pIconData, bytes, 0, (int)iconSize);

            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return DecodePngToBgra(bytes);

            return DecodeDib32(bytes, bestW, bestH);
        }
        finally
        {
            FreeLibrary(hMod);
        }
    }

    private static RawImage? ExtractViaPrivateExtractIcons(string path, int index, int size)
    {
        IntPtr[] icons = new IntPtr[1];
        uint[] ids = new uint[1];
        uint extracted = PrivateExtractIcons(path, index, size, size, icons, ids, 1, 0);
        if (extracted == 0 || icons[0] == IntPtr.Zero) return null;

        try
        {
            if (!GetIconInfo(icons[0], out var info)) return null;
            try
            {
                IntPtr hbm = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                if (hbm == IntPtr.Zero) return null;

                var bi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                };

                byte[] pixels = new byte[size * size * 4];
                IntPtr hdc = GetDC(IntPtr.Zero);
                try
                {
                    int rows = GetDIBits(hdc, hbm, 0, (uint)size, pixels, ref bi, 0);
                    if (rows <= 0) return null;
                    return new RawImage(size, size, pixels);
                }
                finally
                {
                    ReleaseDC(IntPtr.Zero, hdc);
                }
            }
            finally
            {
                if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
            }
        }
        finally
        {
            DestroyIcon(icons[0]);
        }
    }

    private delegate bool EnumResNameProc(IntPtr hModule, IntPtr lpszType, IntPtr lpszName, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindResource(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LockResource(IntPtr hResData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumResourceNames(IntPtr hModule, IntPtr lpszType, EnumResNameProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string lpszFile, int nIconIndex, int cxIcon, int cyIcon, IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, byte[] lpvBits, ref BITMAPINFOHEADER lpbi, uint uUsage);

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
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
}
