using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// True-transparency Apple-inspired Liquid Glass material renderer operating on the authentic
/// Windows 11 folder geometry (BackPlate + optional InnerSheet + FrontFlap).
///
/// Design highlights (inspired by Apple macOS Tahoe / iOS Liquid Glass + MIT liquid-composer contract):
/// - GENUINE alpha transparency in the interior of the folder so desktop wallpapers, Explorer surfaces,
///   and UI backgrounds visibly show right through the icon.
/// - Higher optical density, Fresnel grazing reflectance, luminous VCM specular rims, chromatic edge
///   dispersion, and bottom caustic light concentration around the rounded folder edges and S-notch.
/// - Spherical-cap SDF refraction bending the folder's genuine back plate, tab silhouette, and bevel lip.
///
/// Technical honesty: Windows Explorer renders static ICO files and does not provide live shader-based
/// wallpaper refraction/blur behind folder icons; real alpha translucency, tinting, internal refraction,
/// Fresnel rim lighting, and dispersion ARE genuinely rendered directly inside the ICO.
/// </summary>
public static class LiquidGlassMaterialEngine
{
    private readonly record struct HighlightLobe(
        float DistancePx,     // width of band in 512px reference space
        float SpreadRad,      // half-angle falloff from light direction
        float Bias,           // highlight bias (sharper = smaller)
        float Curvature,      // radial profile falloff across band
        float AngleFromKey,   // offset from primary overhead key light (rad)
        float Opacity,        // base strength
        bool IsDark);         // true = darklight grazing lobe

    // Multi-lobe glass highlight specification tuned for high-clarity transparent Liquid Glass
    private static readonly HighlightLobe[] GlassLobes =
    [
        // Crisp narrow overhead specular rim (defines glass top edge sharply on any wallpaper)
        new(4.5f,  92f * MathF.PI / 180f, 0.36f, 0.78f,  0.0f,               1.05f, false),
        // Soft wide upper luminous bevel bloom
        new(24.0f, 68f * MathF.PI / 180f, 0.14f, 1.00f,  0.0f,               0.60f, false),
        // Bright bottom caustic bounce light (overhead light refracts downward out of bottom edge)
        new(6.0f,  74f * MathF.PI / 180f, 0.38f, 0.75f,  MathF.PI,           0.88f, false),
        // Soft lower internal glow
        new(18.0f, 60f * MathF.PI / 180f, 0.18f, 1.00f,  MathF.PI,           0.38f, false),
        // Left & right darklight grazing thickness bands so clear glass retains sculpted depth
        new(7.0f,  80f * MathF.PI / 180f, 0.24f, 0.76f,  MathF.PI * 0.5f,    0.34f, true),
        new(7.0f,  80f * MathF.PI / 180f, 0.24f, 0.76f, -MathF.PI * 0.5f,    0.34f, true),
    ];

    public static RawImage RenderGlass(
        SystemFolderAssetProvider assets,
        RgbF baseColor,
        FolderMaterial material,
        MaterialParameters p)
    {
        const int size = SystemFolderAssetProvider.RenderSize;
        int n = size * size;

        bool isClear = material == FolderMaterial.ClearGlass;
        bool isFrosted = material == FolderMaterial.FrostedGlass;

        float translucency = ColorMath.Clamp01((float)p.Translucency);
        float refraction = ColorMath.Clamp01((float)p.Refraction);
        float specular = ColorMath.Clamp01((float)p.SpecularIntensity);
        float frostBlur = ColorMath.Clamp01((float)p.FrostBlur);
        float aberration = ColorMath.Clamp01((float)p.Aberration);

        // Invert translucency into physical optical opacity factor (higher translucency => REALLY see-through!)
        //   Translucency 0.0 -> ~0.88 (dense tinted glass)
        //   Translucency 0.74 (LiquidGlass default) -> ~0.28 center alpha
        //   Translucency 0.90 (ClearGlass default) -> ~0.13 center alpha
        //   Translucency 1.0 -> ~0.07 center alpha (ultra crystal, held by crisp glowing edges!)
        float opacityCtrl = ColorMath.Lerp(0.88f, 0.06f, MathF.Pow(translucency, 0.92f));
        if (isFrosted) opacityCtrl = MathF.Max(opacityCtrl, ColorMath.Lerp(0.82f, 0.24f, translucency));

        // Harmonious glass tint derived from any user color
        var hsl = ColorMath.ToHsl(baseColor);
        float backSat = isClear ? MathF.Min(hsl.S * 0.65f, 0.58f) : ColorMath.Clamp01(hsl.S * 1.08f);
        float backLum = Math.Clamp(hsl.L * (isClear ? 0.96f : 0.80f), 0.14f, 0.88f);
        RgbF backTint = ColorMath.FromHsl(new HslColor(hsl.H, backSat, backLum));
        RgbF backDeep = ColorMath.FromHsl(new HslColor(hsl.H, ColorMath.Clamp01(backSat * 1.12f), Math.Clamp(backLum * 0.64f, 0.06f, 0.74f)));

        float frontSat = isClear ? MathF.Min(hsl.S * 0.52f, 0.48f) : ColorMath.Clamp01(hsl.S * 1.02f);
        float frontLum = Math.Clamp(hsl.L * 1.08f + (isClear ? 0.16f : 0.07f), 0.24f, 0.95f);
        RgbF frontTint = ColorMath.FromHsl(new HslColor(hsl.H, frontSat, frontLum));

        RgbF sheetBase = ColorMath.Lerp(new RgbF(0.98f, 0.99f, 1.0f), frontTint, isClear ? 0.08f : 0.16f);

        // Reuse precomputed static front-flap shadow blur from SystemFolderAssetProvider
        float[] frontShadowBlur = assets.FrontShadowBlur;
        float[] sharpBackdrop = new float[n * 4];

        float keyAngle = -0.18f; // subtle top-left overhead key light
        float keyLx = MathF.Sin(keyAngle);
        float keyLy = -MathF.Cos(keyAngle);

        float backMinY = assets.Bounds.MinY;
        float backHeight = MathF.Max(1f, assets.Bounds.MaxY - assets.Bounds.MinY);

        // ── PASS 1: Translucent Back Plate (+ optional delicate Inner Sheet) ──
        Parallel.For(0, size, y =>
        {
            float tY = ColorMath.Clamp01((y - backMinY) / backHeight);
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                int idx = row + x;
                float bCov = assets.BackPlateMask[idx];
                if (bCov <= 1e-4f) continue;

                float dBack = assets.BackSdf.Distance[idx];
                float nx = assets.BackSdf.NormalX[idx];
                float ny = assets.BackSdf.NormalY[idx];

                float shade = ColorMath.Lerp(0.88f, 1.08f, assets.BackShade[idx] * 0.85f);
                RgbF backCol = ColorMath.Lerp(backTint, backDeep, tY * 0.55f) * shade;

                // Physical edge thickness: grazing rim is slightly darker/richer AND far more opaque than center
                float edgeBand = 1f - ColorMath.SmoothStep(0f, 22f, dBack);
                float razorEdge = ColorMath.SmoothStep(-0.3f, 1.4f, dBack) * (1f - ColorMath.SmoothStep(2.2f, 5.2f, dBack));
                float topDot = ColorMath.Clamp01(nx * keyLx + ny * keyLy);

                // Dark thickness edge + bright overhead tab catchlight
                backCol = ColorMath.DarkenVcm(backCol, edgeBand * 0.16f);
                backCol = ColorMath.LightenVcm(backCol, razorEdge * MathF.Pow(topDot, 1.3f) * specular * 0.72f);

                // REAL alpha transparency on the back plate:
                // Center stays genuinely translucent so backgrounds show through; rim holds sculpted glass form!
                float backCenterA = opacityCtrl * (isClear ? 0.56f : (isFrosted ? 0.92f : 0.78f));
                float backRimBoost = edgeBand * (isClear ? 0.34f : 0.38f) + razorEdge * (0.28f + 0.32f * topDot) * specular;
                float backAlpha = bCov * ColorMath.Clamp01(backCenterA + backRimBoost);

                RgbF composed = backCol;
                float outAlpha = backAlpha;

                // Delicate dual translucent Liquid Glass sheets peeking clearly above the seam & visible through glass!
                if (p.ShowInnerSheet)
                {
                    float sBack = assets.InnerSheetBackMask[idx];
                    if (sBack > 1e-4f)
                    {
                        float sheetGrad = ColorMath.Clamp01((y - 80f) / 260f);
                        RgbF bSheetCol = ColorMath.Lerp(new RgbF(0.95f, 0.97f, 1.0f), sheetBase, sheetGrad * 0.65f);
                        float sAlpha = sBack * Math.Clamp(opacityCtrl * 0.45f + 0.24f, 0.26f, 0.48f);
                        float nextA = sAlpha + outAlpha * (1f - sAlpha);
                        if (nextA > 1e-4f)
                        {
                            composed = (bSheetCol * sAlpha + composed * outAlpha * (1f - sAlpha)) * (1f / nextA);
                            outAlpha = nextA;
                        }
                    }

                    float sCov = assets.InnerSheetMask[idx];
                    if (sCov > 1e-4f)
                    {
                        float sheetGrad = ColorMath.Clamp01((y - 76f) / 270f);
                        RgbF sheetCol = ColorMath.Lerp(new RgbF(1.0f, 1.0f, 1.0f), sheetBase, sheetGrad * 0.55f);

                        // Subtle translucent document header lines suggesting real files inside
                        float lineAlpha = 0f;
                        if (x >= 200 && x <= 390)
                        {
                            if (y >= 146 && y <= 152) lineAlpha = 0.28f * ColorMath.SmoothStep(390f, 345f, x);
                            else if (x <= 332 && y >= 166 && y <= 171) lineAlpha = 0.20f;
                            else if (x <= 362 && y >= 184 && y <= 189) lineAlpha = 0.16f;
                        }
                        if (lineAlpha > 0f)
                        {
                            sheetCol = ColorMath.Lerp(sheetCol, backDeep, lineAlpha);
                        }

                        float sAlpha = sCov * Math.Clamp(opacityCtrl * 0.50f + 0.28f, 0.30f, 0.54f);
                        float nextA = sAlpha + outAlpha * (1f - sAlpha);
                        if (nextA > 1e-4f)
                        {
                            composed = (sheetCol * sAlpha + composed * outAlpha * (1f - sAlpha)) * (1f / nextA);
                            outAlpha = nextA;
                        }
                    }

                    float sheetEdge = assets.InnerSheetEdgeMask[idx];
                    if (sheetEdge > 0.02f)
                    {
                        float edgeA = sheetEdge * 0.58f * MathF.Max(specular, 0.5f);
                        composed = ColorMath.Screen(composed, new RgbF(1f, 1f, 1f), edgeA * 0.85f);
                        outAlpha = ColorMath.Clamp01(outAlpha + edgeA * 0.40f);
                    }
                }

                // Soft shadow cast upward by the front glass flap onto the tab/back plate
                int shadowSampleY = Math.Clamp(y + 9, 0, size - 1);
                float shCov = frontShadowBlur[shadowSampleY * size + x];
                float shStrength = shCov * (1f - assets.FrontFlapMask[idx]) * (isClear ? 0.22f : 0.32f);
                if (shStrength > 1e-4f)
                {
                    composed = composed * (1f - shStrength);
                    outAlpha = ColorMath.Clamp01(outAlpha + shStrength * 0.18f);
                }

                int pi = idx * 4;
                sharpBackdrop[pi] = composed.R * outAlpha;
                sharpBackdrop[pi + 1] = composed.G * outAlpha;
                sharpBackdrop[pi + 2] = composed.B * outAlpha;
                sharpBackdrop[pi + 3] = outAlpha;
            }
        });

        // ── PASS 2: Separable Gaussian Blur of internal back layer behind the front glass flap ──
        float blurSigma = frostBlur * 16.0f + (isFrosted ? 5.5f : (isClear ? 0.4f : 1.5f));
        float[] blurredBackdrop = blurSigma > 0.45f
            ? SignedDistanceField.GaussianBlurRgbaPremul(sharpBackdrop, size, size, blurSigma)
            : sharpBackdrop;

        // ── PASS 3: Front Glass Flap (TRUE alpha translucency + SDF bevel refraction + Fresnel + VCM rim) ──
        float bevelHeight = 42f;
        float refrMaxPx = refraction * (isClear ? 24f : (isFrosted ? 10f : 19f));
        float caAmount = aberration * (isClear ? 0.34f : 0.24f);

        float fMinY = 122f;
        float fMaxY = 409f;
        float fSpanY = fMaxY - fMinY;

        byte[] output = new byte[n * 4];

        Parallel.For(0, size, y =>
        {
            int row = y * size;
            float tY = ColorMath.Clamp01((y - fMinY) / fSpanY);

            for (int x = 0; x < size; x++)
            {
                int idx = row + x;
                int pi = idx * 4;

                float backA = sharpBackdrop[pi + 3];
                float fCov = assets.FrontFlapMask[idx];
                if (backA <= 1e-4f && fCov <= 1e-4f) continue;

                RgbF backSharpCol = backA > 1e-4f
                    ? new RgbF(sharpBackdrop[pi] / backA, sharpBackdrop[pi + 1] / backA, sharpBackdrop[pi + 2] / backA)
                    : new RgbF(0, 0, 0);

                if (fCov <= 1e-4f)
                {
                    var (br, bg, bb) = ColorMath.ToBytes(ColorMath.Clamp(backSharpCol));
                    output[pi] = bb;
                    output[pi + 1] = bg;
                    output[pi + 2] = br;
                    output[pi + 3] = (byte)Math.Clamp((int)MathF.Round(backA * 255f), 0, 255);
                    continue;
                }

                float dpx = assets.FrontSdf.Distance[idx];
                float nx = assets.FrontSdf.NormalX[idx];
                float ny = assets.FrontSdf.NormalY[idx];

                // Spherical-cap bevel refraction driven by exact SDF
                float tNorm = ColorMath.Clamp01(dpx / bevelHeight);
                float u = 1f - tNorm;
                float lensProfile = 1f - MathF.Sqrt(MathF.Max(1f - u * u, 0f));
                float edgeMask = ColorMath.SmoothStep(bevelHeight + 4f, bevelHeight - 4f, dpx);
                float dispMag = refrMaxPx * lensProfile * edgeMask;

                float dx = -nx * dispMag;
                float dy = -ny * dispMag;

                RgbaF refrSharp = caAmount > 0.005f
                    ? SampleDispersion(sharpBackdrop, size, x, y, dx, dy, caAmount)
                    : SampleBilinearPremul(sharpBackdrop, size, x + dx, y + dy);

                RgbaF refrBlur = caAmount > 0.005f
                    ? SampleDispersion(blurredBackdrop, size, x, y, dx * 0.72f, dy * 0.72f, caAmount * 0.5f)
                    : SampleBilinearPremul(blurredBackdrop, size, x + dx * 0.72f, y + dy * 0.72f);

                float blurMix = ColorMath.Clamp01(frostBlur * (isFrosted ? 0.94f : (isClear ? 0.20f : 0.62f)) * (1f - lensProfile * 0.4f));
                float bgR = ColorMath.Lerp(refrSharp.R, refrBlur.R, blurMix);
                float bgG = ColorMath.Lerp(refrSharp.G, refrBlur.G, blurMix);
                float bgB = ColorMath.Lerp(refrSharp.B, refrBlur.B, blurMix);
                float bgA = ColorMath.Lerp(refrSharp.A, refrBlur.A, blurMix);

                RgbF underCol = bgA > 1e-4f
                    ? new RgbF(bgR / bgA, bgG / bgA, bgB / bgA)
                    : frontTint;

                // Analytic 3D bevel normal -> Schlick Fresnel (IOR ~ 1.52)
                float slope = MathF.Min(u * 0.94f, 0.97f);
                float nz = MathF.Sqrt(MathF.Max(1f - slope * slope, 0.03f));
                float fresnel = 0.043f + (1f - 0.043f) * MathF.Pow(1f - nz, 3.6f);

                // Subtle frost veil (keeps real clarity!)
                RgbF frostVeil = new(0.96f, 0.98f, 1.0f);
                RgbF glassCol = ColorMath.Lerp(underCol, frontTint, ColorMath.Lerp(0.32f, 0.64f, tY));
                if (frostBlur > 0.05f)
                {
                    glassCol = ColorMath.Lerp(glassCol, frostVeil, frostBlur * (isFrosted ? 0.28f : 0.09f));
                }

                // Authentic raised Windows 11 top lip bevel glint
                float bevelBoost = assets.FrontBevelMask[idx] * (isClear ? 0.56f : 0.44f) * specular;
                glassCol = ColorMath.Screen(glassCol, new RgbF(1f, 1f, 1f), bevelBoost * 0.72f);

                // Diagonal curved pane reflection
                float uNorm = (x - assets.Bounds.MinX) / MathF.Max(1f, assets.Bounds.MaxX - assets.Bounds.MinX);
                float sheenBand = MathF.Exp(-MathF.Pow((uNorm * 0.55f + tY * 0.85f - 0.34f) / 0.20f, 2f)) * 0.20f * specular;
                float upperGlow = MathF.Pow(1f - tY, 2.2f) * 0.22f * specular;

                // Internal caustic concentration along bottom rounded glass rim
                float bottomCaustic = ColorMath.SmoothStep(-0.5f, 2.5f, dpx)
                    * (1f - ColorMath.SmoothStep(16f, 44f, dpx))
                    * ColorMath.Clamp01(ny * 0.90f + 0.12f)
                    * (isClear ? 0.52f : 0.40f) * specular;
                glassCol = ColorMath.Screen(glassCol, ColorMath.Lerp(frontTint, new RgbF(1f, 1f, 1f), 0.65f), bottomCaustic);

                // Fresnel bright reflective edge
                RgbF envReflect = ColorMath.Lerp(new RgbF(0.96f, 0.99f, 1.0f), frontTint, 0.18f);
                float fresnelLight = fresnel * (isClear ? 0.95f : 0.74f) * specular + sheenBand + upperGlow;
                glassCol = ColorMath.Screen(glassCol, envReflect, fresnelLight);

                // Subtle prismatic iridescence along the refracted bevel edge
                float prismAlpha = 0f;
                if (aberration > 0.05f && lensProfile > 0.08f)
                {
                    float rimBand = ColorMath.SmoothStep(0.3f, 2.2f, dpx) * (1f - ColorMath.SmoothStep(7.0f, 18.0f, dpx));
                    float prism = rimBand * aberration * specular * 0.28f;
                    float hueShift = (nx * 0.5f + ny * 0.35f + 0.5f);
                    RgbF prismCol = new(
                        0.68f + 0.32f * MathF.Sin(hueShift * 6.283f),
                        0.76f + 0.24f * MathF.Sin(hueShift * 6.283f + 2.094f),
                        0.85f + 0.15f * MathF.Sin(hueShift * 6.283f + 4.189f));
                    glassCol = ColorMath.Screen(glassCol, prismCol, prism);
                    prismAlpha = prism * 0.45f;
                }

                // Multi-lobe VCM specular highlights & darklights
                float hlBoostAlpha = 0f;
                float aa = 0.95f * MathF.Max(MathF.Abs(nx) + MathF.Abs(ny), 1f);
                foreach (var lobe in GlassLobes)
                {
                    float angle = keyAngle + lobe.AngleFromKey;
                    float lx = MathF.Sin(angle);
                    float ly = -MathF.Cos(angle);
                    float cosSpread = MathF.Cos(lobe.SpreadRad);
                    float biasAmt = 1f / lobe.Bias - 2f;

                    float h = GlassHighlight(dpx, nx, ny, lobe.DistancePx, 0f, cosSpread, biasAmt, lobe.Curvature, lx, ly, aa);
                    float strength = h * lobe.Opacity * specular * (isClear ? 1.15f : (isFrosted ? 0.85f : 1.0f));
                    if (strength <= 1e-4f) continue;

                    if (lobe.IsDark)
                    {
                        glassCol = ColorMath.DarkenVcm(glassCol, strength * 0.58f);
                        hlBoostAlpha += strength * 0.30f;
                    }
                    else
                    {
                        glassCol = ColorMath.LightenVcm(glassCol, strength * 0.85f);
                        hlBoostAlpha += strength * 0.55f;
                    }
                }

                // Razor-sharp optical edge glint (gives Apple Liquid Glass unmistakable clarity on light AND dark wallpapers!)
                float razorRim = ColorMath.SmoothStep(0.1f, 1.2f, dpx) * (1f - ColorMath.SmoothStep(2.0f, 4.2f, dpx));
                float rimDir = 0.42f + 0.58f * ColorMath.Clamp01(ny * -0.78f + 0.22f);
                float razorStrength = razorRim * rimDir * specular * (isClear ? 0.92f : 0.72f);
                glassCol = ColorMath.Screen(glassCol, new RgbF(1f, 1f, 1f), razorStrength);

                // ── KEY FIX: REAL ALPHA TRANSPARENCY for the front glass pane! ──
                // Center is genuinely see-through; edges, Fresnel, bevel lip, caustic & specular rim become dense & crisp!
                float frontCenterA = opacityCtrl * (0.76f + 0.44f * tY);
                if (isClear) frontCenterA *= 0.82f;
                float edgeDensity = fresnel * 0.52f + bevelBoost * 0.45f + bottomCaustic * 0.35f
                    + razorStrength * 0.65f + hlBoostAlpha * 0.65f + sheenBand * 0.28f + prismAlpha;

                float outF = fCov * ColorMath.Clamp01(frontCenterA + edgeDensity);

                // Porter-Duff Over: glass front flap composited over the translucent back plate
                // Result keeps REAL transparency straight into the PNG/ICO alpha channel!
                float outA = outF + backA * (1f - outF);
                RgbF finalCol = outA > 1e-4f
                    ? (glassCol * outF + backSharpCol * backA * (1f - outF)) * (1f / outA)
                    : glassCol;

                var (fr, fg, fb) = ColorMath.ToBytes(ColorMath.Clamp(finalCol));
                output[pi] = fb;
                output[pi + 1] = fg;
                output[pi + 2] = fr;
                output[pi + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
            }
        });

        return new RawImage(size, size, output);
    }

    private static float GlassHighlight(
        float dpx,
        float nx,
        float ny,
        float heightPx,
        float insetPx,
        float cosSpread,
        float biasAmt,
        float curvature,
        float lx,
        float ly,
        float aa)
    {
        float d = dpx - insetPx;
        float band = ColorMath.Clamp01(d / aa + 0.5f) * ColorMath.Clamp01((heightPx - d) / aa + 0.5f);
        if (band <= 1e-4f) return 0f;

        float k = ColorMath.SmoothStep(0f, 1f, (heightPx - 1f) * 0.5f) * curvature;
        float prof = ColorMath.Lerp(1f, 1f - ColorMath.Clamp01(d / MathF.Max(heightPx, 1e-4f)), k);
        float dot = nx * lx + ny * ly;
        float f = ColorMath.Clamp01((dot - cosSpread) / MathF.Max(1f - cosSpread, 1f / 1024f)) * prof;
        return band * f / MathF.Max(1f + (1f - f) * biasAmt, 1f / 1024f);
    }

    private static RgbaF SampleDispersion(float[] premul, int size, float x, float y, float dx, float dy, float ca)
    {
        var r = SampleBilinearPremul(premul, size, x + dx * (1f - ca), y + dy * (1f - ca));
        var g = SampleBilinearPremul(premul, size, x + dx, y + dy);
        var b = SampleBilinearPremul(premul, size, x + dx * (1f + ca), y + dy * (1f + ca));
        return new RgbaF(r.R, g.G, b.B, g.A);
    }

    private static RgbaF SampleBilinearPremul(float[] premul, int size, float fx, float fy)
    {
        fx = Math.Clamp(fx, 0f, size - 1.001f);
        fy = Math.Clamp(fy, 0f, size - 1.001f);
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        int x1 = Math.Min(x0 + 1, size - 1);
        int y1 = Math.Min(y0 + 1, size - 1);
        float tx = fx - x0;
        float ty = fy - y0;

        float w00 = (1f - tx) * (1f - ty);
        float w10 = tx * (1f - ty);
        float w01 = (1f - tx) * ty;
        float w11 = tx * ty;

        int i00 = (y0 * size + x0) * 4;
        int i10 = (y0 * size + x1) * 4;
        int i01 = (y1 * size + x0) * 4;
        int i11 = (y1 * size + x1) * 4;

        return new RgbaF(
            premul[i00] * w00 + premul[i10] * w10 + premul[i01] * w01 + premul[i11] * w11,
            premul[i00 + 1] * w00 + premul[i10 + 1] * w10 + premul[i01 + 1] * w01 + premul[i11 + 1] * w11,
            premul[i00 + 2] * w00 + premul[i10 + 2] * w10 + premul[i01 + 2] * w01 + premul[i11 + 2] * w11,
            premul[i00 + 3] * w00 + premul[i10 + 3] * w10 + premul[i01 + 3] * w01 + premul[i11 + 3] * w11);
    }
}
