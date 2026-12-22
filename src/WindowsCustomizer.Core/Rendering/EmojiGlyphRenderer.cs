using System.Runtime.InteropServices;

namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// Rasterizes Unicode emojis &amp; symbols cleanly using Windows built-in fonts
/// (Segoe UI Emoji / Segoe UI Symbol / Segoe Fluent Icons) via GDI into a crisp
/// monochrome alpha mask — zero external packages required.
///
/// The resulting mask drives macOS Tahoe-inspired monochrome engraved/embossed
/// glyphs on opaque folders and translucent glass-etched glyphs on Liquid Glass folders.
/// </summary>
public static class EmojiGlyphRenderer
{
    public static readonly (string Emoji, string Name)[] Presets =
    [
        ("★", "Star"),
        ("♥", "Heart"),
        ("♪", "Music"),
        ("☀", "Sun"),
        ("☾", "Moon"),
        ("☁", "Cloud"),
        ("⚡", "Bolt"),
        ("❄", "Snow"),
        ("✈", "Travel"),
        ("⌂", "Home"),
        ("⚙", "Gear"),
        ("✉", "Mail"),
        ("✎", "Edit"),
        ("✔", "Check"),
        ("✦", "Sparkle"),
        ("◆", "Diamond"),
        ("📷", "Camera"),
        ("🎮", "Games"),
        ("📁", "Files"),
        ("🔒", "Lock"),
        ("🔥", "Fire"),
        ("💎", "Gem"),
        ("🚀", "Launch"),
        ("📚", "Books"),
    ];

    /// <summary>
    /// Renders <paramref name="glyph"/> into a centered square alpha mask (0..1, length = size*size).
    /// Returns null if glyph is empty or fails to render.
    /// </summary>
    public static float[]? RenderGlyphMask(string? glyph, int size = 256)
    {
        if (string.IsNullOrWhiteSpace(glyph)) return null;
        string text = glyph.Trim();

        // Pick best font: ASCII/BMP geometric symbols render super crisply with Segoe UI Symbol / Segoe UI,
        // while full Unicode emoji codepoints (surrogate pairs) need Segoe UI Emoji.
        bool isEmojiCodepoint = text.Any(c => char.IsSurrogate(c)) || text.EnumerateRunes().Any(r => r.Value >= 0x1F000);
        string fontName = isEmojiCodepoint ? "Segoe UI Emoji" : "Segoe UI Symbol";

        float[]? mask = RenderWithFont(text, fontName, size);
        if (mask is not null && HasVisiblePixels(mask)) return NormalizeAndCenter(mask, size);

        // Fallback to alternate built-in font
        string fallback = isEmojiCodepoint ? "Segoe UI Symbol" : "Segoe UI Emoji";
        mask = RenderWithFont(text, fallback, size);
        if (mask is not null && HasVisiblePixels(mask)) return NormalizeAndCenter(mask, size);

        return null;
    }

    private static float[]? RenderWithFont(string text, string fontName, int size)
    {
        IntPtr hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero) return null;

        IntPtr hdcMem = CreateCompatibleDC(hdcScreen);
        if (hdcMem == IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, hdcScreen);
            return null;
        }

        IntPtr hBitmap = IntPtr.Zero;
        IntPtr hOldBmp = IntPtr.Zero;
        IntPtr hFont = IntPtr.Zero;
        IntPtr hOldFont = IntPtr.Zero;

        try
        {
            var bi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            hBitmap = CreateDIBSection(hdcMem, ref bi, 0, out IntPtr pBits, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero) return null;

            hOldBmp = SelectObject(hdcMem, hBitmap);

            // Clear to pure black (we render pure white text so luminance = clean coverage)
            var rect = new RECT { Left = 0, Top = 0, Right = size, Bottom = size };
            IntPtr blackBrush = GetStockObject(4 /* BLACK_BRUSH */);
            FillRect(hdcMem, ref rect, blackBrush);

            int fontHeight = -(int)(size * 0.72f);
            hFont = CreateFont(
                fontHeight, 0, 0, 0,
                700 /* FW_BOLD */, 0, 0, 0,
                1 /* DEFAULT_CHARSET */, 0, 0,
                4 /* ANTIALIASED_QUALITY */, 0,
                fontName);

            hOldFont = SelectObject(hdcMem, hFont);
            SetBkMode(hdcMem, 1 /* TRANSPARENT */);
            SetTextColor(hdcMem, 0x00FFFFFF); // pure white

            DrawText(hdcMem, text, text.Length, ref rect, 0x0001 | 0x0004 | 0x0020 | 0x0100 /* DT_CENTER|DT_VCENTER|DT_SINGLELINE|DT_NOCLIP */);
            GdiFlush();

            byte[] pixels = new byte[size * size * 4];
            Marshal.Copy(pBits, pixels, 0, pixels.Length);

            float[] mask = new float[size * size];
            for (int i = 0; i < mask.Length; i++)
            {
                int pi = i * 4;
                // Works for both monochrome white text AND color emoji (uses max channel so dark emoji parts stay filled!)
                byte b = pixels[pi];
                byte g = pixels[pi + 1];
                byte r = pixels[pi + 2];
                float maxC = Math.Max(r, Math.Max(g, b)) / 255f;
                mask[i] = maxC;
            }
            return mask;
        }
        finally
        {
            if (hOldFont != IntPtr.Zero) SelectObject(hdcMem, hOldFont);
            if (hFont != IntPtr.Zero) DeleteObject(hFont);
            if (hOldBmp != IntPtr.Zero) SelectObject(hdcMem, hOldBmp);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(hdcMem);
            ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    private static bool HasVisiblePixels(float[] mask)
    {
        int count = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] > 0.12f)
            {
                count++;
                if (count > 8) return true;
            }
        }
        return false;
    }

    /// <summary>Tightly crops and re-centers the glyph inside the target square so every emoji has uniform visual weight.</summary>
    private static float[] NormalizeAndCenter(float[] src, int size)
    {
        int minX = size, minY = size, maxX = -1, maxY = -1;
        for (int y = 0; y < size; y++)
        {
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                if (src[row + x] > 0.12f)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < minX || maxY < minY) return src;

        float bw = maxX - minX + 1;
        float bh = maxY - minY + 1;
        float target = size * 0.86f;
        float scale = MathF.Min(target / bw, target / bh);

        float cxSrc = (minX + maxX) * 0.5f;
        float cySrc = (minY + maxY) * 0.5f;
        float cxDst = size * 0.5f;
        float cyDst = size * 0.5f;

        float[] dst = new float[size * size];
        for (int y = 0; y < size; y++)
        {
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                float sx = (x - cxDst) / scale + cxSrc;
                float sy = (y - cyDst) / scale + cySrc;
                if (sx < 0 || sy < 0 || sx >= size - 1 || sy >= size - 1) continue;

                int x0 = (int)MathF.Floor(sx);
                int y0 = (int)MathF.Floor(sy);
                float tx = sx - x0;
                float ty = sy - y0;

                float v00 = src[y0 * size + x0];
                float v10 = src[y0 * size + x0 + 1];
                float v01 = src[(y0 + 1) * size + x0];
                float v11 = src[(y0 + 1) * size + x0 + 1];
                float v = (v00 * (1 - tx) + v10 * tx) * (1 - ty) + (v01 * (1 - tx) + v11 * tx) * ty;
                dst[row + x] = ColorMath.Clamp01(v);
            }
        }
        return dst;
    }

    #region Win32 GDI Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int i);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr hdc, uint color);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawText(IntPtr hdc, string lpchText, int cchText, ref RECT lprc, uint format);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFont(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight, uint bItalic,
        uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);

    #endregion
}
