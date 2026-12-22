using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Rendering;

public enum IconRenderStyleHint
{
    /// <summary>Generic icon or third-party app shortcut (preserves original logo hues lightly).</summary>
    Generic = 0,

    /// <summary>Document page with bright badge and crisp white glyph (e.g., Word .docx).</summary>
    DocumentBadge = 1,

    /// <summary>Translucent glass vessel with high-contrast center emblem (e.g., Recycle Bin Empty/Full).</summary>
    GlassVessel = 2,

    /// <summary>Hardware display with crisp frame/bezel and translucent glowing screen (e.g., This PC).</summary>
    DeviceScreen = 3,

    /// <summary>Hardware display with spherical globe overlay (e.g., Network).</summary>
    DeviceWithGlobe = 4
}

/// <summary>
/// High-legibility optical material renderer for Windows system icons, documents,
/// Recycle Bin, This PC, Network, and third-party app shortcuts.
///
/// Key visual upgrades:
/// - Computes local luminance edge-contrast map so internal glyphs (Word's "W", Recycle Bin arrows,
///   monitor bezel, globe continents) stay RAZOR-SHARP and higher opacity even in transparent Liquid Glass!
/// - Large flat surfaces remain genuinely see-through (true alpha transparency).
/// - White symbols on colored badges stay crisp frosted white instead of turning muddy brown/gray.
/// </summary>
public sealed class UniversalIconRenderer
{
    private const int WorkSize = 256;

    public RawImage RenderStylized(
        RawImage source,
        string colorHex,
        FolderMaterial material,
        MaterialParameters? parameters = null,
        bool preserveMetallicNeutralDetails = false,
        IconRenderStyleHint styleHint = IconRenderStyleHint.Generic)
    {
        if (parameters is not null && !string.IsNullOrWhiteSpace(parameters.CustomImagePath) && File.Exists(parameters.CustomImagePath))
        {
            try
            {
                bool glassRim = MaterialParameters.IsGlassMaterial(material) || material == FolderMaterial.Glossy;
                RawImage rawPhoto = CustomImageIconRenderer.LoadImageFromFile(parameters.CustomImagePath);
                return CustomImageIconRenderer.RenderRoundedIcon(rawPhoto, WorkSize, glassRim, preserveFullTransparency: true);
            }
            catch { }
        }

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

        // Glass body baseline opacity (flat interiors stay truly translucent!)
        float bodyOpacity = ColorMath.Lerp(0.90f, 0.24f, MathF.Pow(translucency, 0.85f));
        if (isFrosted) bodyOpacity = MathF.Max(bodyOpacity, ColorMath.Lerp(0.84f, 0.42f, translucency));
        if (isClear) bodyOpacity *= 0.82f;

        int n = WorkSize * WorkSize;
        float[] alphaMask = new float[n];
        float[] lumMap = new float[n];
        float[] satMap = new float[n];

        for (int i = 0; i < n; i++)
        {
            int pi = i * 4;
            alphaMask[i] = src.Bgra[pi + 3] / 255f;
            RgbF c = ColorMath.FromBytes(src.Bgra[pi + 2], src.Bgra[pi + 1], src.Bgra[pi]);
            lumMap[i] = ColorMath.Luminance(c);
            satMap[i] = ColorMath.ToHsl(c).S;
        }

        // Exact Euclidean SDF for crisp curved optical rim, Fresnel & specular catchlights
        SignedDistanceField sdf = SignedDistanceField.Compute(alphaMask, WorkSize, WorkSize, 1.25f);

        // Local luminance edge contrast map (detects crisp internal symbols, strokes, bezels & continents!)
        float[] detailEdge = new float[n];
        Parallel.For(1, WorkSize - 1, y =>
        {
            int row = y * WorkSize;
            for (int x = 1; x < WorkSize - 1; x++)
            {
                int i = row + x;
                if (alphaMask[i] < 0.08f) continue;
                float gx = lumMap[i + 1] - lumMap[i - 1];
                float gy = lumMap[i + WorkSize] - lumMap[i - WorkSize];
                float grad = MathF.Sqrt(gx * gx + gy * gy);
                detailEdge[i] = ColorMath.SmoothStep(0.05f, 0.28f, grad);
            }
        });

        float keyAngle = -0.22f;
        float keyLx = MathF.Sin(keyAngle);
        float keyLy = -MathF.Cos(keyAngle);

        // Harmonious palette anchored to user's chosen color
        float targetSat = material switch
        {
            FolderMaterial.Matte => MathF.Min(baseHsl.S * 0.78f, 0.85f),
            FolderMaterial.Metallic => MathF.Min(baseHsl.S * 0.62f, 0.78f),
            FolderMaterial.ClearGlass => MathF.Min(baseHsl.S * 0.85f, 0.82f),
            _ => ColorMath.Clamp01(baseHsl.S * 1.05f)
        };
        RgbF accentDeep = ColorMath.FromHsl(new HslColor(baseHsl.H, ColorMath.Clamp01(targetSat * 1.08f), Math.Clamp(baseHsl.L * 0.62f, 0.08f, 0.62f)));
        RgbF accentMid = ColorMath.FromHsl(new HslColor(baseHsl.H, targetSat, Math.Clamp(baseHsl.L * 0.94f, 0.20f, 0.78f)));
        RgbF accentLight = ColorMath.FromHsl(new HslColor(baseHsl.H, MathF.Min(targetSat * 0.75f, 0.78f), Math.Clamp(baseHsl.L * 1.18f + 0.14f, 0.42f, 0.95f)));

        byte[] output = new byte[n * 4];

        Parallel.For(0, WorkSize, y =>
        {
            float tY = (float)y / (WorkSize - 1);
            float tXBase = 1f / (WorkSize - 1);
            int row = y * WorkSize;

            for (int x = 0; x < WorkSize; x++)
            {
                int idx = row + x;
                int pi = idx * 4;
                byte aByte = src.Bgra[pi + 3];
                if (aByte == 0) continue;

                float a = aByte / 255f;
                float tX = x * tXBase;
                RgbF orig = ColorMath.FromBytes(src.Bgra[pi + 2], src.Bgra[pi + 1], src.Bgra[pi]);
                float origLum = lumMap[idx];
                float origSat = satMap[idx];
                float edge = detailEdge[idx];
                float dpx = sdf.Distance[idx];
                float nx = sdf.NormalX[idx];
                float ny = sdf.NormalY[idx];

                RgbF col;
                float featureAlphaBoost = 0f;

                if (styleHint == IconRenderStyleHint.DocumentBadge)
                {
                    // Word Document (.docx):
                    // - Saturated areas (blue 'W' badge & center layered ribbon): rich colored glass + high opacity!
                    // - Crisp bright white 'W' letter strictly INSIDE the bottom-left rounded badge: pure frosted white!
                    // - Curved white cutout gap outside the badge stays clean transparent glass!
                    bool inWLetterBox = x >= 22 && x <= 102 && y >= 156 && y <= 230;
                    float isWhiteGlyph = inWLetterBox ? ColorMath.SmoothStep(0.76f, 0.94f, origLum) * (1f - ColorMath.SmoothStep(0.10f, 0.24f, origSat)) : 0f;
                    float isColorFeature = ColorMath.SmoothStep(0.22f, 0.48f, origSat);
                    float isBorderStroke = (1f - isColorFeature) * (1f - ColorMath.SmoothStep(0.62f, 0.80f, origLum)) * ColorMath.SmoothStep(0.0f, 2.0f, 12f - dpx);

                    // Color the saturated badge/ribbon with user's exact hue preserving rich 3-step gradient
                    RgbF coloredFeature = ColorMath.Lerp(accentDeep, accentLight, ColorMath.Clamp01(origLum * 1.15f - 0.08f));
                    // Translucent page body with gentle vertical glass tint
                    RgbF pageGlass = ColorMath.Lerp(accentLight, accentMid, tY * 0.45f + 0.12f);
                    // Subtle border line
                    RgbF borderCol = ColorMath.Lerp(accentDeep, new RgbF(0.95f, 0.97f, 1f), 0.35f);

                    col = ColorMath.Lerp(pageGlass, borderCol, isBorderStroke * 0.82f);
                    col = ColorMath.Lerp(col, coloredFeature, isColorFeature * 0.96f);
                    col = ColorMath.Lerp(col, new RgbF(0.98f, 0.99f, 1.0f), isWhiteGlyph * 0.98f);

                    // Keep badge, ribbon, border & white 'W' unmistakably crisp even in transparent glass!
                    featureAlphaBoost = isWhiteGlyph * 0.74f + isColorFeature * 0.58f + isBorderStroke * 0.48f + edge * 0.32f;
                    if (isGlass && isWhiteGlyph < 0.2f && isColorFeature < 0.2f)
                    {
                        col = ColorMath.Lerp(col, new RgbF(0.96f, 0.98f, 1f), isFrosted ? 0.24f : 0.12f);
                    }
                }
                else if (styleHint == IconRenderStyleHint.GlassVessel)
                {
                    // Recycle Bin (Empty & Full) — luminous balanced Liquid Glass!
                    // Arrows & bottom base stay vivid and matched to the user's color (never muddy black/navy).
                    float isArrow = ColorMath.SmoothStep(0.24f, 0.55f, origSat);
                    float isBase = ColorMath.SmoothStep(206f, 214f, y) * (1f - ColorMath.SmoothStep(0.68f, 0.82f, origLum));
                    float isTopRim = (1f - ColorMath.SmoothStep(0f, 12f, dpx)) * (1f - ColorMath.SmoothStep(0.0f, 45f, y));

                    // Luminous vibrant arrows preserving subtle 2-tone folded-ribbon depth without darkening into mud!
                    float arrowShade = ColorMath.Clamp01((origLum - 0.25f) * 1.9f);
                    RgbF arrowDark = ColorMath.Lerp(accentMid, accentDeep, 0.25f);
                    RgbF arrowBright = ColorMath.Lerp(accentMid, accentLight, 0.58f);
                    RgbF arrowCol = ColorMath.Lerp(arrowDark, arrowBright, arrowShade);

                    RgbF basketCol = ColorMath.Lerp(accentMid, accentLight, origLum * 0.62f + 0.04f);
                    float paperFacet = (1f - isArrow) * (1f - isBase) * ColorMath.SmoothStep(0.82f, 0.96f, origLum) * ColorMath.SmoothStep(0.01f, 0.10f, edge + 0.04f);
                    basketCol = ColorMath.Lerp(basketCol, new RgbF(0.97f, 0.99f, 1.0f), paperFacet * 0.58f);

                    // Clean tinted glass base matching the folder's glass bottom rim (no crushed dark strip!)
                    float baseTopEdge = isBase * (1f - ColorMath.SmoothStep(206f, 218f, y));
                    RgbF baseCol = ColorMath.Lerp(accentMid, accentLight, 0.22f + baseTopEdge * 0.45f);

                    col = basketCol;
                    col = ColorMath.Lerp(col, baseCol, isBase * 0.88f);
                    col = ColorMath.Lerp(col, arrowCol, isArrow * 0.94f);

                    featureAlphaBoost = isArrow * 0.52f + isBase * 0.38f + isTopRim * 0.40f + paperFacet * 0.34f + edge * 0.28f;
                }
                else if (styleHint is IconRenderStyleHint.DeviceScreen or IconRenderStyleHint.DeviceWithGlobe)
                {
                    // This PC (clean display) & Network (display + spherical globe overlay)
                    float isGlobeSphere = 0f;
                    float isContinent = 0f;
                    float isOcean = 0f;
                    float globeRim = 0f;
                    float globeShade = 0.5f;
                    float distG = 1000f;

                    if (styleHint == IconRenderStyleHint.DeviceWithGlobe)
                    {
                        float dxG = x - 71f;
                        float dyG = y - 69f;
                        distG = MathF.Sqrt(dxG * dxG + dyG * dyG);
                        isGlobeSphere = (1f - ColorMath.SmoothStep(61f, 65f, distG)) * ColorMath.SmoothStep(0.05f, 0.25f, origSat + origLum - 0.40f);
                        // Bright sky-blue/white landmasses inside globe stand out sharply against deeper ocean!
                        float isContinentRaw = ColorMath.SmoothStep(0.62f, 0.78f, origLum);
                        isContinent = isGlobeSphere * isContinentRaw;
                        isOcean = isGlobeSphere * (1f - isContinentRaw);

                        float gn = ColorMath.Clamp01(distG / 63f);
                        float gz = MathF.Sqrt(MathF.Max(1f - gn * gn, 0.04f));
                        globeShade = ColorMath.Clamp01(gz * 0.75f + (-(dxG / 63f) * 0.28f - (dyG / 63f) * 0.35f) * 0.55f + 0.25f);
                        globeRim = isGlobeSphere * ColorMath.SmoothStep(53f, 61f, distG) * 0.45f;
                    }

                    float isBezelOrStand = (1f - isGlobeSphere) * (1f - ColorMath.SmoothStep(0.18f, 0.42f, origSat)) * (1f - ColorMath.SmoothStep(0.60f, 0.78f, origLum));

                    float screenGrad = ColorMath.Clamp01(1f - tX * 0.45f - tY * 0.35f);
                    RgbF screenCol = ColorMath.Lerp(accentDeep, accentLight, screenGrad * 0.72f + 0.18f);
                    RgbF frameCol = ColorMath.Lerp(ColorMath.DarkenVcm(accentDeep, 0.40f), accentMid, ColorMath.Clamp01(origLum * 0.88f));
                    RgbF oceanCol = ColorMath.Lerp(ColorMath.DarkenVcm(accentDeep, 0.30f), accentMid, globeShade * 0.85f);
                    RgbF continentCol = ColorMath.Lerp(accentLight, new RgbF(0.99f, 1.0f, 1.0f), 0.78f * (0.70f + 0.30f * globeShade));

                    col = screenCol;
                    col = ColorMath.Lerp(col, frameCol, isBezelOrStand * 0.95f);
                    col = ColorMath.Lerp(col, oceanCol, isOcean * 0.94f);
                    col = ColorMath.Lerp(col, continentCol, isContinent * 0.96f);

                    float streak = MathF.Exp(-MathF.Pow((tX * 0.65f + tY * 0.85f - 0.44f) / 0.12f, 2f)) * 0.20f;
                    col = ColorMath.Screen(col, new RgbF(1f, 1f, 1f), streak * (1f - isBezelOrStand) * (1f - isGlobeSphere) * specular);

                    if (globeRim > 0.001f)
                        col = ColorMath.Screen(col, new RgbF(1f, 1f, 1f), globeRim * specular);

                    featureAlphaBoost = isBezelOrStand * 0.74f + isOcean * 0.44f + isContinent * 0.82f + globeRim * 0.50f + edge * 0.38f;
                }
                else
                {
                    // Generic / Third-party app shortcut icon (Minecraft, CS2, etc.)
                    float neutralKeep = 0f;
                    if (preserveMetallicNeutralDetails)
                    {
                        float isLowSat = 1f - ColorMath.SmoothStep(0.14f, 0.28f, origSat);
                        float isBrightEnough = ColorMath.SmoothStep(0.32f, 0.55f, origLum);
                        float lowerBand = ColorMath.SmoothStep(0.45f, 0.53f, tY);
                        neutralKeep = isLowSat * isBrightEnough * lowerBand;
                    }

                    float tintMix = isClear ? 0.66f : 0.76f;
                    float shadeFactor = 0.56f + origLum * 0.58f;
                    float remappedLum = Math.Clamp(baseHsl.L * shadeFactor, 0.10f, 0.86f);
                    RgbF tinted = ColorMath.FromHsl(new HslColor(baseHsl.H, targetSat, remappedLum));
                    col = ColorMath.Lerp(orig, tinted, tintMix * (1f - neutralKeep));

                    if (neutralKeep > 0.01f)
                        col = ColorMath.Lerp(col, ColorMath.ShiftLuminance(orig, 0.02f, 0.25f), neutralKeep * 0.94f);

                    featureAlphaBoost = edge * 0.38f + neutralKeep * 0.65f;
                }

                float outA = a;

                if (isGlass)
                {
                    float bevelH = 16f;
                    float u = 1f - ColorMath.Clamp01(dpx / bevelH);
                    float slope = MathF.Min(u * 0.94f, 0.96f);
                    float nz = MathF.Sqrt(MathF.Max(1f - slope * slope, 0.03f));
                    float fresnel = 0.043f + (1f - 0.043f) * MathF.Pow(1f - nz, 3.2f);

                    float topDot = ColorMath.Clamp01(nx * keyLx + ny * keyLy);
                    float botDot = ColorMath.Clamp01(ny * 0.92f + 0.1f);
                    float razorRim = ColorMath.SmoothStep(0.05f, 0.9f, dpx) * (1f - ColorMath.SmoothStep(1.6f, 3.4f, dpx));
                    float softRim = ColorMath.SmoothStep(0f, 1.4f, dpx) * (1f - ColorMath.SmoothStep(5.5f, 13.0f, dpx));

                    // Crisp overhead specular rim & subtle dark thickness edge so EVERY icon reads on white AND dark!
                    col = ColorMath.DarkenVcm(col, (1f - ColorMath.SmoothStep(0f, 6.0f, dpx)) * 0.18f);
                    col = ColorMath.LightenVcm(col, (razorRim * (0.48f + 0.52f * topDot) + softRim * topDot * 0.45f) * specular * 0.85f);
                    col = ColorMath.Screen(col, new RgbF(1f, 1f, 1f), razorRim * (0.40f + 0.60f * topDot) * specular * 0.65f);
                    col = ColorMath.Screen(col, accentLight, softRim * botDot * specular * 0.30f);

                    if (aberration > 0.05f && softRim > 0.05f)
                    {
                        float hue = nx * 0.5f + ny * 0.35f + 0.5f;
                        RgbF prism = new(
                            0.72f + 0.28f * MathF.Sin(hue * 6.283f),
                            0.78f + 0.22f * MathF.Sin(hue * 6.283f + 2.094f),
                            0.86f + 0.14f * MathF.Sin(hue * 6.283f + 4.189f));
                        col = ColorMath.Screen(col, prism, softRim * aberration * specular * 0.20f);
                    }

                    // Key legibility balance: flat glass stays truly translucent, features/edges stay crisp & solid!
                    float rimDensity = fresnel * 0.60f + razorRim * 0.72f + softRim * 0.22f;
                    float glassAlpha = ColorMath.Clamp01(bodyOpacity + rimDensity + featureAlphaBoost);
                    outA = a * glassAlpha;
                }
                else if (material == FolderMaterial.Glossy)
                {
                    float ribbon = MathF.Exp(-MathF.Pow((tY - 0.30f + (tX - 0.5f) * 0.12f) / 0.16f, 2f)) * 0.18f;
                    float topRim = ColorMath.SmoothStep(0f, 1f, dpx) * (1f - ColorMath.SmoothStep(2.2f, 5f, dpx)) * ColorMath.Clamp01(-ny) * 0.42f;
                    col = ColorMath.Screen(col, new RgbF(1f, 1f, 1f), ribbon + topRim);
                    col = ColorMath.DarkenVcm(col, ColorMath.SmoothStep(0.66f, 1f, tY) * 0.14f);
                }
                else if (material == FolderMaterial.Metallic)
                {
                    float diag = tX * 0.65f + tY * 0.35f;
                    float sheen = MathF.Exp(-MathF.Pow((diag - 0.36f) / 0.18f, 2f)) * 0.24f;
                    float brush = MathF.Sin(y * 2.2f) * 0.015f;
                    col = ColorMath.Screen(col, new RgbF(0.95f, 0.97f, 1f), sheen);
                    col = col * (1f + brush);
                }
                else if (material == FolderMaterial.Matte)
                {
                    col = ColorMath.ShiftLuminance(col, ColorMath.Lerp(0.02f, -0.04f, tY), 0.94f);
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
        bool preserveMetallicNeutralDetails = false,
        IconRenderStyleHint styleHint = IconRenderStyleHint.Generic)
    {
        RawImage master = RenderStylized(source, colorHex, material, parameters, preserveMetallicNeutralDetails, styleHint);
        var frames = new List<RawImage>(IcoEncoder.StandardSizes.Length);
        foreach (int sz in IcoEncoder.StandardSizes)
        {
            frames.Add(sz == master.Width ? master : SystemFolderAssetProvider.ResizeBilinear(master, sz, sz));
        }
        return IcoEncoder.Encode(frames);
    }
}
