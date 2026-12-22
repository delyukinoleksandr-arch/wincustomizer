using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// Renders stylized versions of ANY icon (ZIP archives, Recycle Bin, Word documents,
/// This PC, Network, or third-party app/game icons like Minecraft, CS2, etc.)
/// while preserving their exact silhouette, recognizable details, and internal contrast.
///
/// For Glass materials, applies genuine alpha transparency, Fresnel grazing reflection,
/// SDF rim specular highlights, and chromatic dispersion directly onto the icon silhouette!
/// </summary>
public sealed class UniversalIconRenderer
{
    private const int WorkSize = 256;

    /// <summary>
    /// Applies any Windows Customizer material &amp; color onto any source icon image.
    /// Set <paramref name="preserveMetallicNeutralDetails"/> = true for icons like ZIP folders
    /// so neutral silver zippers stay metallic and crisp while the folder body adopts the color &amp; glass!
    /// </summary>
    public RawImage RenderStylized(
        RawImage source,
        string colorHex,
        FolderMaterial material,
        MaterialParameters? parameters = null,
        bool preserveMetallicNeutralDetails = false)
    {
        if (material == FolderMaterial.Original)
        {
            return source.Width == WorkSize && source.Height == WorkSize
                ? source
                : SystemFolderAssetProvider.ResizeBilinear(source, WorkSize, WorkSize);
        }

        RawImage src = source.Width == WorkSize && source.Height == WorkSize
            ? source
            : SystemFolderAssetProvider.ResizeBilinear(source, WorkSize, WorkSize);

        RgbF baseColor = ColorMath.ParseHexOrDefault(colorHex, "#0078D4");
        var baseHsl = ColorMath.ToHsl(baseColor);
        MaterialParameters p = parameters ?? MaterialParameters.DefaultFor(material);

        bool isGlass = MaterialParameters.IsGlassMaterial(material);
        bool isClear = material == FolderMaterial.ClearGlass;
        bool isFrosted = material == FolderMaterial.FrostedGlass;

        float translucency = ColorMath.Clamp01((float)p.Translucency);
        float specular = ColorMath.Clamp01((float)p.SpecularIntensity);
        float aberration = ColorMath.Clamp01((float)p.Aberration);

        float opacityCtrl = ColorMath.Lerp(0.90f, 0.14f, MathF.Pow(translucency, 0.90f));
        if (isFrosted) opacityCtrl = MathF.Max(opacityCtrl, ColorMath.Lerp(0.84f, 0.34f, translucency));

        int n = WorkSize * WorkSize;
        float[] alphaMask = new float[n];
        for (int i = 0; i < n; i++) alphaMask[i] = src.Bgra[i * 4 + 3] / 255f;

        SignedDistanceField sdf = SignedDistanceField.Compute(alphaMask, WorkSize, WorkSize, 1.25f);

        float keyAngle = -0.22f;
        float keyLx = MathF.Sin(keyAngle);
        float keyLy = -MathF.Cos(keyAngle);

        byte[] output = new byte[n * 4];

        Parallel.For(0, WorkSize, y =>
        {
            float tY = (float)y / (WorkSize - 1);
            int row = y * WorkSize;
            for (int x = 0; x < WorkSize; x++)
            {
                int idx = row + x;
                int pi = idx * 4;
                byte aByte = src.Bgra[pi + 3];
                if (aByte == 0) continue;

                float a = aByte / 255f;
                RgbF orig = ColorMath.FromBytes(src.Bgra[pi + 2], src.Bgra[pi + 1], src.Bgra[pi]);
                var origHsl = ColorMath.ToHsl(orig);
                float origLum = ColorMath.Luminance(orig);

                // Detect metallic/silver zipper or neutral crisp chrome details on ZIP folders
                float neutralKeep = 0f;
                if (preserveMetallicNeutralDetails)
                {
                    float isLowSat = 1f - ColorMath.SmoothStep(0.14f, 0.28f, origHsl.S);
                    float isBrightEnough = ColorMath.SmoothStep(0.32f, 0.55f, origLum);
                    float lowerBand = ColorMath.SmoothStep(0.45f, 0.53f, tY);
                    neutralKeep = isLowSat * isBrightEnough * lowerBand;
                }

                // Luminance-preserving tint without washing icons out to white/pastel!
                // Remap bright white/gray surfaces (like Recycle Bin basket) directly to rich mid-tone of baseColor.
                float targetSat = material switch
                {
                    FolderMaterial.Matte => MathF.Min(baseHsl.S * 0.76f, 0.85f),
                    FolderMaterial.Metallic => MathF.Min(baseHsl.S * 0.62f, 0.78f),
                    FolderMaterial.ClearGlass => MathF.Min(baseHsl.S * 0.78f, 0.75f),
                    _ => ColorMath.Clamp01(baseHsl.S * 1.02f)
                };

                float tintMix = isClear ? 0.78f : (preserveMetallicNeutralDetails ? 0.96f : 0.86f);
                // Map original luminance into a balanced band centered on user's chosen color luminance
                float shadeFactor = 0.56f + origLum * 0.58f;
                float remappedLum = Math.Clamp(baseHsl.L * shadeFactor, 0.10f, 0.86f);
                RgbF tinted = ColorMath.FromHsl(new HslColor(baseHsl.H, targetSat, remappedLum));
                RgbF col = ColorMath.Lerp(orig, tinted, tintMix * (1f - neutralKeep));

                // Preserve subtle original zipper/hardware brightness
                if (neutralKeep > 0.01f)
                {
                    col = ColorMath.Lerp(col, ColorMath.ShiftLuminance(orig, 0.02f, 0.25f), neutralKeep * 0.94f);
                }

                float dpx = sdf.Distance[idx];
                float nx = sdf.NormalX[idx];
                float ny = sdf.NormalY[idx];

                float outA = a;

                if (isGlass)
                {
                    // Optical curved bevel & Schlick Fresnel along the icon silhouette
                    float bevelH = 18f;
                    float u = 1f - ColorMath.Clamp01(dpx / bevelH);
                    float slope = MathF.Min(u * 0.94f, 0.96f);
                    float nz = MathF.Sqrt(MathF.Max(1f - slope * slope, 0.03f));
                    float fresnel = 0.043f + (1f - 0.043f) * MathF.Pow(1f - nz, 3.4f);

                    float topDot = ColorMath.Clamp01(nx * keyLx + ny * keyLy);
                    float botDot = ColorMath.Clamp01(ny * 0.92f + 0.1f);
                    float razorRim = ColorMath.SmoothStep(0.05f, 0.85f, dpx) * (1f - ColorMath.SmoothStep(1.4f, 3.0f, dpx));
                    float softRim = ColorMath.SmoothStep(0f, 1.4f, dpx) * (1f - ColorMath.SmoothStep(6.0f, 14.0f, dpx));

                    // Luminous overhead glass glint + bottom caustic bounce
                    col = ColorMath.LightenVcm(col, (razorRim * (0.45f + 0.55f * topDot) + softRim * topDot * 0.55f) * specular * 0.85f);
                    col = ColorMath.Screen(col, new RgbF(1f, 1f, 1f), razorRim * (0.35f + 0.65f * topDot) * specular * 0.65f);
                    col = ColorMath.Screen(col, ColorMath.Lerp(tinted, new RgbF(1f, 1f, 1f), 0.62f), softRim * botDot * specular * 0.36f);

                    // Chromatic dispersion glint along edges
                    if (aberration > 0.05f && softRim > 0.05f)
                    {
                        float hue = nx * 0.5f + ny * 0.35f + 0.5f;
                        RgbF prism = new(
                            0.70f + 0.30f * MathF.Sin(hue * 6.283f),
                            0.76f + 0.24f * MathF.Sin(hue * 6.283f + 2.094f),
                            0.85f + 0.15f * MathF.Sin(hue * 6.283f + 4.189f));
                        col = ColorMath.Screen(col, prism, softRim * aberration * specular * 0.24f);
                    }

                    // Diagonal glass surface reflection
                    float tX = (float)x / (WorkSize - 1);
                    float sheen = MathF.Exp(-MathF.Pow((tX * 0.55f + tY * 0.85f - 0.34f) / 0.20f, 2f)) * 0.18f * specular;
                    col = ColorMath.Screen(col, new RgbF(0.97f, 0.99f, 1f), sheen);

                    // Real alpha transparency: center lets wallpaper show through, rim & crisp zipper/details stay solid!
                    float rimDensity = fresnel * 0.62f + razorRim * 0.68f + softRim * 0.26f;
                    float detailBoost = neutralKeep * 0.68f;
                    float glassAlpha = ColorMath.Clamp01(opacityCtrl * (isClear ? 0.72f : 0.92f) + rimDensity + detailBoost);
                    outA = a * glassAlpha;
                }
                else if (material == FolderMaterial.Glossy)
                {
                    float tX = (float)x / (WorkSize - 1);
                    float ribbon = MathF.Exp(-MathF.Pow((tY - 0.30f + (tX - 0.5f) * 0.12f) / 0.16f, 2f)) * 0.22f;
                    float topRim = ColorMath.SmoothStep(0f, 1f, dpx) * (1f - ColorMath.SmoothStep(2.2f, 5f, dpx)) * ColorMath.Clamp01(-ny) * 0.45f;
                    col = ColorMath.Screen(col, new RgbF(1f, 1f, 1f), ribbon + topRim);
                    col = ColorMath.DarkenVcm(col, ColorMath.SmoothStep(0.66f, 1f, tY) * 0.16f);
                }
                else if (material == FolderMaterial.Metallic)
                {
                    float tX = (float)x / (WorkSize - 1);
                    float diag = tX * 0.65f + tY * 0.35f;
                    float sheen = MathF.Exp(-MathF.Pow((diag - 0.36f) / 0.18f, 2f)) * 0.28f;
                    float brush = MathF.Sin(y * 2.2f) * 0.015f;
                    col = ColorMath.Screen(col, new RgbF(0.95f, 0.97f, 1f), sheen);
                    col = col * (1f + brush);
                }
                else if (material == FolderMaterial.Matte)
                {
                    col = ColorMath.ShiftLuminance(col, ColorMath.Lerp(0.03f, -0.05f, tY), 0.92f);
                }

                var (r, g, b) = ColorMath.ToBytes(ColorMath.Clamp(col));
                output[pi] = b;
                output[pi + 1] = g;
                output[pi + 2] = r;
                output[pi + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
            }
        });

        return new RawImage(WorkSize, WorkSize, output);
    }

    public byte[] RenderIcoBytes(
        RawImage source,
        string colorHex,
        FolderMaterial material,
        MaterialParameters? parameters = null,
        bool preserveMetallicNeutralDetails = false)
    {
        RawImage master = RenderStylized(source, colorHex, material, parameters, preserveMetallicNeutralDetails);
        var frames = new List<RawImage>(IcoEncoder.StandardSizes.Length);
        foreach (int sz in IcoEncoder.StandardSizes)
        {
            frames.Add(sz == master.Width ? master : SystemFolderAssetProvider.ResizeBilinear(master, sz, sz));
        }
        return IcoEncoder.Encode(frames);
    }
}
