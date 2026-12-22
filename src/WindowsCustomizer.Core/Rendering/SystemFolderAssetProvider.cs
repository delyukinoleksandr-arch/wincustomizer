using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// Extracts the authentic Windows 11 folder icon directly from the local OS
/// (%SystemRoot%\System32\imageres.dll, icon group 3) so we preserve the exact
/// original folder geometry, proportions, tab, notch, bevel, and identity
/// without redistributing Microsoft's binary assets.
/// </summary>
public sealed class SystemFolderAssetProvider
{
    public const int RenderSize = 512;
    private const float BoundsApproxMinX = 32f;
    private const float BoundsApproxMaxX = 479f;

    private static readonly Lazy<SystemFolderAssetProvider> _instance = new(() => new SystemFolderAssetProvider());
    public static SystemFolderAssetProvider Shared => _instance.Value;

    /// <summary>Untouched 256x256 original Windows 11 folder icon (BGRA).</summary>
    public RawImage Original256 { get; }

    /// <summary>Upsampled 512x512 original Windows 11 folder icon (BGRA).</summary>
    public RawImage Original512 { get; }

    /// <summary>Full closed-folder silhouette coverage (0..1) at 512x512.</summary>
    public float[] BackPlateMask { get; }

    /// <summary>Front flap silhouette coverage (0..1) at 512x512.</summary>
    public float[] FrontFlapMask { get; }

    /// <summary>Raised top bevel lip along the front flap (0..1) at 512x512.</summary>
    public float[] FrontBevelMask { get; }

    /// <summary>Subtle luminance shading extracted from the original folder back plate.</summary>
    public float[] BackShade { get; }

    /// <summary>Subtle luminance shading extracted from the original folder front flap.</summary>
    public float[] FrontShade { get; }

    /// <summary>Exact Euclidean SDF of the back plate (positive inside) at 512x512.</summary>
    public SignedDistanceField BackSdf { get; }

    /// <summary>Exact Euclidean SDF of the front flap (positive inside) at 512x512.</summary>
    public SignedDistanceField FrontSdf { get; }

    /// <summary>Primary sheet tucked inside the folder (left/back sheet, tilted slightly).</summary>
    public float[] InnerSheetBackMask { get; }

    /// <summary>Secondary sheet tucked inside the folder (right/front sheet, slightly taller peeking cleanly).</summary>
    public float[] InnerSheetMask { get; }

    /// <summary>Combined crisp top-edge outline mask for drawing delicate translucent document rims.</summary>
    public float[] InnerSheetEdgeMask { get; }

    /// <summary>Precomputed Gaussian-blurred shadow cast by the front flap onto the back plate (sigma=11).</summary>
    public float[] FrontShadowBlur { get; }

    /// <summary>Exact bounding box of the folder in 512x512 render space.</summary>
    public (int MinX, int MinY, int MaxX, int MaxY) Bounds { get; }

    public bool ExtractedFromSystem { get; }

    private SystemFolderAssetProvider()
    {
        RawImage? extracted = TryExtractImageresFolder(3, 256);
        if (extracted is not null)
        {
            Original256 = extracted;
            ExtractedFromSystem = true;
        }
        else
        {
            Original256 = BuildFallbackFolder256();
            ExtractedFromSystem = false;
        }

        Original512 = ResizeBilinear(Original256, RenderSize, RenderSize);

        // Separate the exact original Windows 11 folder into BackPlate, FrontFlap, and Bevel layers
        int n = RenderSize * RenderSize;
        float[] backMask = new float[n];
        float[] frontMask = new float[n];
        float[] bevelMask = new float[n];
        float[] backShade = new float[n];
        float[] frontShade = new float[n];

        // In Windows 11 imageres.dll ID 3:
        // - Back plate (tab, right lip, bottom rim): deep amber (R~230-254, G~167-190, B~24-45)
        // - Front flap body: warm pastel yellow (R~255, G~206-229, B~70-154)
        // - Front flap top raised bevel: pale cream highlight (R~255, G~226-238, B~146-185)
        int minX = RenderSize, minY = RenderSize, maxX = 0, maxY = 0;
        for (int y = 0; y < RenderSize; y++)
        {
            int row = y * RenderSize;
            for (int x = 0; x < RenderSize; x++)
            {
                int idx = row + x;
                int pi = idx * 4;
                byte b = Original512.Bgra[pi];
                byte g = Original512.Bgra[pi + 1];
                byte r = Original512.Bgra[pi + 2];
                byte a = Original512.Bgra[pi + 3];

                float af = a / 255f;
                backMask[idx] = af;
                if (af > 0.08f)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }

                // Smooth color-based front-flap classification ONLY along the top seam (S-notch).
                // Below y=170, the authentic Windows 11 front flap fills horizontally edge-to-edge down to y=408
                // with symmetric rounded bottom corners — preventing the shaded bottom-right yellow gradient
                // from being misclassified as back plate!
                float blueNorm = b / 255f;
                if (y <= 178)
                {
                    float frontProb = ColorMath.SmoothStep(0.19f, 0.30f, blueNorm);
                    float yTop = ColorMath.SmoothStep(110f, 118f, y);
                    frontMask[idx] = af * frontProb * yTop;
                }
                else
                {
                    // Symmetric bottom edge at y=408 (leaves exact authentic ~12px back-plate rim peeking below in 512px space)
                    // Use exact rounded-rect SDF clip matching the outer folder bottom corner radius!
                    float dBottom = RoundedRectSdf(x, y, BoundsApproxMinX, 140f, BoundsApproxMaxX, 409f, 26f);
                    float bottomShape = ColorMath.Clamp01(-dBottom / 1.4f + 0.5f);
                    frontMask[idx] = af * bottomShape;
                }

                // Subtle normalized brightness from original icon so we preserve Win11 vertical shading
                float lum = (r * 0.2126f + g * 0.7152f + b * 0.0722f) / 255f;
                backShade[idx] = Math.Clamp(lum / 0.74f, 0.78f, 1.12f);
                frontShade[idx] = Math.Clamp(lum / 0.87f, 0.84f, 1.10f);

                // Raised upper bevel lip: noticeably brighter blue channel in the top strip right along the seam
                if (frontMask[idx] > 0.2f && y >= 118 && y <= 172)
                {
                    float bevelProb = ColorMath.SmoothStep(0.55f, 0.67f, blueNorm);
                    bevelMask[idx] = frontMask[idx] * bevelProb;
                }
            }
        }

        // Smooth front mask subtly so upsampled color transition along S-notch becomes silky-smooth SDF contour
        float[] frontSoft = SignedDistanceField.GaussianBlurGray(frontMask, RenderSize, RenderSize, 1.15f);
        float[] backSoft = SignedDistanceField.GaussianBlurGray(backMask, RenderSize, RenderSize, 0.75f);

        // Compute exact SDFs
        BackSdf = SignedDistanceField.Compute(backSoft, RenderSize, RenderSize, 1.8f);
        FrontSdf = SignedDistanceField.Compute(frontSoft, RenderSize, RenderSize, 1.8f);

        // Re-sharpen masks from exact SDF for crisp 512px anti-aliased edges without blur haze
        BackPlateMask = new float[n];
        FrontFlapMask = new float[n];
        for (int i = 0; i < n; i++)
        {
            BackPlateMask[i] = ColorMath.Clamp01(BackSdf.Distance[i] / 1.25f + 0.5f);
            FrontFlapMask[i] = ColorMath.Clamp01(FrontSdf.Distance[i] / 1.25f + 0.5f);
        }

        // Derive clean geometric bevel band strictly inside the top edge of the front flap
        FrontBevelMask = new float[n];
        for (int i = 0; i < n; i++)
        {
            float d = FrontSdf.Distance[i];
            float ny = FrontSdf.NormalY[i];
            float nx = FrontSdf.NormalX[i];
            // Bevel follows top rim (normal points predominantly up, ny < -0.25) within ~8px of the lip
            float upFactor = ColorMath.SmoothStep(-0.12f, -0.58f, ny) * (1f - MathF.Abs(nx) * 0.2f);
            float band = ColorMath.SmoothStep(-0.5f, 0.9f, d) * (1f - ColorMath.SmoothStep(5.5f, 10.0f, d));
            float origBevel = bevelMask[i];
            FrontBevelMask[i] = MathF.Max(band * upFactor * 0.85f, origBevel * 0.65f) * FrontFlapMask[i];
        }

        // Build two delicately layered translucent sheets tucked inside the folder.
        // Sized & positioned so they cleanly peek ABOVE the front flap notch (y≈114..148)
        // on EVERY material (opaque & glass) while staying strictly inside the back plate!
        InnerSheetBackMask = BuildTiltedSheetMask(RenderSize, BackPlateMask, BackSdf, cx: 204f, cy: 224f, hw: 122f, hh: 136f, angleRad: -0.065f, radius: 18f);
        InnerSheetMask = BuildTiltedSheetMask(RenderSize, BackPlateMask, BackSdf, cx: 302f, cy: 212f, hw: 130f, hh: 140f, angleRad: 0.042f, radius: 18f);
        InnerSheetEdgeMask = BuildSheetEdgeMask(RenderSize, InnerSheetMask, InnerSheetBackMask);

        // Precompute static inter-layer shadow blur once (saves ~35M ops per Glass render!)
        FrontShadowBlur = SignedDistanceField.GaussianBlurGray(FrontFlapMask, RenderSize, RenderSize, 11.0f);

        BackShade = SignedDistanceField.GaussianBlurGray(backShade, RenderSize, RenderSize, 1.5f);
        FrontShade = SignedDistanceField.GaussianBlurGray(frontShade, RenderSize, RenderSize, 1.5f);
        Bounds = (minX, minY, maxX, maxY);
    }

    private static float[] BuildTiltedSheetMask(
        int size,
        float[] backMask,
        SignedDistanceField backSdf,
        float cx,
        float cy,
        float hw,
        float hh,
        float angleRad,
        float radius)
    {
        float cos = MathF.Cos(-angleRad);
        float sin = MathF.Sin(-angleRad);
        float[] sheet = new float[size * size];

        Parallel.For(0, size, y =>
        {
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                float dx = x - cx;
                float dy = y - cy;
                float lx = dx * cos - dy * sin;
                float ly = dx * sin + dy * cos;

                float d = RoundedRectSdf(lx, ly, -hw, -hh, hw, hh, radius);
                float cov = ColorMath.Clamp01(-d / 1.4f + 0.5f);
                // Clip cleanly inside the back plate so nothing ever pokes outside the tab/bottom rim
                float insideBack = ColorMath.Clamp01((backSdf.Distance[row + x] - 10f) / 1.6f + 0.5f);
                sheet[row + x] = cov * insideBack * backMask[row + x];
            }
        });
        return sheet;
    }

    private static float[] BuildSheetEdgeMask(int size, float[] frontSheet, float[] backSheet)
    {
        float[] edge = new float[size * size];
        Parallel.For(1, size - 1, y =>
        {
            int row = y * size;
            for (int x = 1; x < size - 1; x++)
            {
                int i = row + x;
                float cf = frontSheet[i];
                float gf = MathF.Abs(frontSheet[i + 1] - frontSheet[i - 1]) + MathF.Abs(frontSheet[i + size] - frontSheet[i - size]);
                float gb = MathF.Abs(backSheet[i + 1] - backSheet[i - 1]) + MathF.Abs(backSheet[i + size] - backSheet[i - size]);
                edge[i] = ColorMath.Clamp01(gf * 0.85f + gb * (1f - cf) * 0.65f);
            }
        });
        return edge;
    }

    private static float RoundedRectSdf(float x, float y, float x0, float y0, float x1, float y1, float r)
    {
        float cx = (x0 + x1) * 0.5f;
        float cy = (y0 + y1) * 0.5f;
        float hx = (x1 - x0) * 0.5f - r;
        float hy = (y1 - y0) * 0.5f - r;
        float qx = MathF.Abs(x - cx) - hx;
        float qy = MathF.Abs(y - cy) - hy;
        float outDist = MathF.Sqrt(MathF.Max(qx, 0f) * MathF.Max(qx, 0f) + MathF.Max(qy, 0f) * MathF.Max(qy, 0f));
        float inDist = MathF.Min(MathF.Max(qx, qy), 0f);
        return outDist + inDist - r;
    }

    private static RawImage? TryExtractImageresFolder(int groupId, int targetSize)
    {
        try
        {
            string dllPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "imageres.dll");
            if (!File.Exists(dllPath)) return null;

            byte[]? pngBytes = ExtractIconPngFromDll(dllPath, groupId, targetSize);
            if (pngBytes is null) return null;

            return DecodePngToBgra(pngBytes);
        }
        catch
        {
            return null;
        }
    }

    private static RawImage? DecodePngToBgra(byte[] pngBytes)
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
        var transform = new BitmapTransform();
        var pixelData = decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();

        return new RawImage((int)decoder.PixelWidth, (int)decoder.PixelHeight, pixelData.DetachPixelData());
    }

    /// <summary>Bilinear high-quality down/up-scaler in premultiplied alpha space to eliminate dark fringes.</summary>
    public static RawImage ResizeBilinear(RawImage src, int dstW, int dstH)
    {
        if (src.Width == dstW && src.Height == dstH) return src;
        byte[] dst = new byte[dstW * dstH * 4];
        float scaleX = (float)src.Width / dstW;
        float scaleY = (float)src.Height / dstH;

        bool isDownscale = dstW < src.Width || dstH < src.Height;

        Parallel.For(0, dstH, y =>
        {
            for (int x = 0; x < dstW; x++)
            {
                float pr = 0f, pg = 0f, pb = 0f, pa = 0f;

                if (isDownscale)
                {
                    // Box/area averaging for crisp alias-free small icons (16..64px)
                    float x0 = x * scaleX;
                    float y0 = y * scaleY;
                    float x1 = (x + 1) * scaleX;
                    float y1 = (y + 1) * scaleY;
                    int ix0 = (int)MathF.Floor(x0);
                    int iy0 = (int)MathF.Floor(y0);
                    int ix1 = Math.Min(src.Width - 1, (int)MathF.Ceiling(x1) - 1);
                    int iy1 = Math.Min(src.Height - 1, (int)MathF.Ceiling(y1) - 1);
                    float wSum = 0f;

                    for (int sy = iy0; sy <= iy1; sy++)
                    {
                        float wy = MathF.Min(y1, sy + 1f) - MathF.Max(y0, sy);
                        if (wy <= 0f) continue;
                        int row = sy * src.Width;
                        for (int sx = ix0; sx <= ix1; sx++)
                        {
                            float wx = MathF.Min(x1, sx + 1f) - MathF.Max(x0, sx);
                            if (wx <= 0f) continue;
                            float w = wx * wy;
                            int si = (row + sx) * 4;
                            float a = src.Bgra[si + 3] / 255f;
                            pb += (src.Bgra[si] / 255f) * a * w;
                            pg += (src.Bgra[si + 1] / 255f) * a * w;
                            pr += (src.Bgra[si + 2] / 255f) * a * w;
                            pa += a * w;
                            wSum += w;
                        }
                    }

                    if (wSum > 0f)
                    {
                        pr /= wSum; pg /= wSum; pb /= wSum; pa /= wSum;
                    }
                }
                else
                {
                    float fx = (x + 0.5f) * scaleX - 0.5f;
                    float fy = (y + 0.5f) * scaleY - 0.5f;
                    int x0 = Math.Clamp((int)MathF.Floor(fx), 0, src.Width - 1);
                    int y0 = Math.Clamp((int)MathF.Floor(fy), 0, src.Height - 1);
                    int x1 = Math.Min(x0 + 1, src.Width - 1);
                    int y1 = Math.Min(y0 + 1, src.Height - 1);
                    float tx = ColorMath.Clamp01(fx - x0);
                    float ty = ColorMath.Clamp01(fy - y0);

                    SamplePremul(src, x0, y0, out float b00, out float g00, out float r00, out float a00);
                    SamplePremul(src, x1, y0, out float b10, out float g10, out float r10, out float a10);
                    SamplePremul(src, x0, y1, out float b01, out float g01, out float r01, out float a01);
                    SamplePremul(src, x1, y1, out float b11, out float g11, out float r11, out float a11);

                    float w00 = (1 - tx) * (1 - ty);
                    float w10 = tx * (1 - ty);
                    float w01 = (1 - tx) * ty;
                    float w11 = tx * ty;

                    pb = b00 * w00 + b10 * w10 + b01 * w01 + b11 * w11;
                    pg = g00 * w00 + g10 * w10 + g01 * w01 + g11 * w11;
                    pr = r00 * w00 + r10 * w10 + r01 * w01 + r11 * w11;
                    pa = a00 * w00 + a10 * w10 + a01 * w01 + a11 * w11;
                }

                int di = (y * dstW + x) * 4;
                if (pa > 1e-4f)
                {
                    dst[di] = (byte)Math.Clamp((int)MathF.Round((pb / pa) * 255f), 0, 255);
                    dst[di + 1] = (byte)Math.Clamp((int)MathF.Round((pg / pa) * 255f), 0, 255);
                    dst[di + 2] = (byte)Math.Clamp((int)MathF.Round((pr / pa) * 255f), 0, 255);
                    dst[di + 3] = (byte)Math.Clamp((int)MathF.Round(pa * 255f), 0, 255);
                }
            }
        });

        return new RawImage(dstW, dstH, dst);
    }

    private static void SamplePremul(RawImage img, int x, int y, out float b, out float g, out float r, out float a)
    {
        int i = (y * img.Width + x) * 4;
        a = img.Bgra[i + 3] / 255f;
        b = (img.Bgra[i] / 255f) * a;
        g = (img.Bgra[i + 1] / 255f) * a;
        r = (img.Bgra[i + 2] / 255f) * a;
    }

    /// <summary>Fallback procedural Windows 11 silhouette only if imageres.dll is unavailable.</summary>
    private static RawImage BuildFallbackFolder256()
    {
        const int s = 256;
        byte[] bgra = new byte[s * s * 4];
        for (int y = 0; y < s; y++)
        {
            for (int x = 0; x < s; x++)
            {
                bool inTab = x >= 16 && x <= 114 && y >= 34 && y <= 80;
                bool inBody = x >= 16 && x <= 239 && y >= 58 && y <= 209;
                if (!inTab && !inBody) continue;
                bool isFront = y >= 74 && y <= 205;
                int i = (y * s + x) * 4;
                if (isFront)
                {
                    bgra[i] = 110; bgra[i + 1] = 216; bgra[i + 2] = 255; bgra[i + 3] = 255;
                }
                else
                {
                    bgra[i] = 30; bgra[i + 1] = 180; bgra[i + 2] = 248; bgra[i + 3] = 255;
                }
            }
        }
        return new RawImage(s, s, bgra);
    }

    #region Win32 Resource Extraction

    private const uint LoadLibraryAsDatafile = 0x00000002;
    private const uint LoadLibraryAsImageResource = 0x00000020;
    private static readonly IntPtr RtIcon = (IntPtr)3;
    private static readonly IntPtr RtGroupIcon = (IntPtr)14;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr FindResource(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LockResource(IntPtr hResData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    private static byte[]? ExtractIconPngFromDll(string dllPath, int groupId, int wantedSize)
    {
        IntPtr hMod = LoadLibraryEx(dllPath, IntPtr.Zero, LoadLibraryAsDatafile | LoadLibraryAsImageResource);
        if (hMod == IntPtr.Zero) return null;
        try
        {
            IntPtr hRes = FindResource(hMod, (IntPtr)groupId, RtGroupIcon);
            if (hRes == IntPtr.Zero) return null;

            IntPtr hData = LoadResource(hMod, hRes);
            IntPtr pData = LockResource(hData);
            uint size = SizeofResource(hMod, hRes);
            if (pData == IntPtr.Zero || size < 6) return null;

            byte[] grp = new byte[size];
            Marshal.Copy(pData, grp, 0, (int)size);
            ushort count = BitConverter.ToUInt16(grp, 4);

            for (int i = 0; i < count; i++)
            {
                int off = 6 + i * 14;
                if (off + 14 > grp.Length) break;
                int w = grp[off] == 0 ? 256 : grp[off];
                int h = grp[off + 1] == 0 ? 256 : grp[off + 1];
                if (w != wantedSize || h != wantedSize) continue;

                ushort iconId = BitConverter.ToUInt16(grp, off + 12);
                IntPtr hIconRes = FindResource(hMod, (IntPtr)iconId, RtIcon);
                if (hIconRes == IntPtr.Zero) continue;
                IntPtr hIconData = LoadResource(hMod, hIconRes);
                IntPtr pIconData = LockResource(hIconData);
                uint iconSize = SizeofResource(hMod, hIconRes);
                if (pIconData == IntPtr.Zero || iconSize < 8) continue;

                byte[] bytes = new byte[iconSize];
                Marshal.Copy(pIconData, bytes, 0, (int)iconSize);
                // Verify PNG signature
                if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                    return bytes;
            }
            return null;
        }
        finally
        {
            FreeLibrary(hMod);
        }
    }

    #endregion
}
