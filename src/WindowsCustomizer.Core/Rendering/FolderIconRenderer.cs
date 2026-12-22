using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// Master icon rendering engine combining authentic Windows 11 folder geometry
/// with independent Color and Material pipelines.
/// </summary>
public sealed class FolderIconRenderer
{
    private readonly SystemFolderAssetProvider _assets;

    public FolderIconRenderer() : this(SystemFolderAssetProvider.Shared) { }

    public FolderIconRenderer(SystemFolderAssetProvider assets)
    {
        _assets = assets;
    }

    public bool IsUsingNativeSystemFolder => _assets.ExtractedFromSystem;

    /// <summary>Renders a 512x512 master image for the requested color, material, and optical parameters.</summary>
    public RawImage RenderMaster512(string colorHex, FolderMaterial material, MaterialParameters? parameters = null)
    {
        if (material == FolderMaterial.Original)
        {
            return _assets.Original512;
        }

        RgbF baseColor = ColorMath.ParseHexOrDefault(colorHex, "#0078D4");
        MaterialParameters p = parameters ?? MaterialParameters.DefaultFor(material);

        return material switch
        {
            FolderMaterial.Standard => RenderSurface(baseColor, material, p),
            FolderMaterial.Matte => RenderSurface(baseColor, material, p),
            FolderMaterial.Glossy => RenderSurface(baseColor, material, p),
            FolderMaterial.Metallic => RenderSurface(baseColor, material, p),
            FolderMaterial.FrostedGlass => LiquidGlassMaterialEngine.RenderGlass(_assets, baseColor, material, p),
            FolderMaterial.LiquidGlass => LiquidGlassMaterialEngine.RenderGlass(_assets, baseColor, material, p),
            FolderMaterial.ClearGlass => LiquidGlassMaterialEngine.RenderGlass(_assets, baseColor, material, p),
            _ => RenderSurface(baseColor, FolderMaterial.Standard, p)
        };
    }

    /// <summary>Renders a crisp preview image at the requested square size (e.g., 256, 128, 64, 48, 32, 16).</summary>
    public RawImage RenderPreview(string colorHex, FolderMaterial material, int size, MaterialParameters? parameters = null)
    {
        if (material == FolderMaterial.Original && size == 256)
        {
            return _assets.Original256;
        }

        RawImage master = RenderMaster512(colorHex, material, parameters);
        return size == master.Width ? master : SystemFolderAssetProvider.ResizeBilinear(master, size, size);
    }

    /// <summary>Generates a spec-compliant multi-resolution Windows ICO file byte array.</summary>
    public byte[] RenderIcoBytes(string colorHex, FolderMaterial material, MaterialParameters? parameters = null)
    {
        RawImage master = RenderMaster512(colorHex, material, parameters);
        var frames = new List<RawImage>(IcoEncoder.StandardSizes.Length);
        foreach (int sz in IcoEncoder.StandardSizes)
        {
            if (material == FolderMaterial.Original && sz == 256)
            {
                frames.Add(_assets.Original256);
            }
            else
            {
                frames.Add(SystemFolderAssetProvider.ResizeBilinear(master, sz, sz));
            }
        }
        return IcoEncoder.Encode(frames);
    }

    /// <summary>
    /// Renders opaque materials (Standard, Matte, Glossy, Metallic) directly on the authentic
    /// Windows 11 folder geometry with exact back plate, front flap, and bevel lip preservation.
    /// </summary>
    private RawImage RenderSurface(RgbF baseColor, FolderMaterial material, MaterialParameters p)
    {
        const int size = SystemFolderAssetProvider.RenderSize;
        int n = size * size;
        byte[] output = new byte[n * 4];

        var hsl = ColorMath.ToHsl(baseColor);
        float spec = ColorMath.Clamp01((float)p.SpecularIntensity);

        // Derive harmonious back & front colors matching the relative contrast of Windows 11's amber/yellow folder
        RgbF backBase = material switch
        {
            FolderMaterial.Matte => ColorMath.FromHsl(new HslColor(hsl.H, hsl.S * 0.78f, Math.Clamp(hsl.L * 0.72f, 0.10f, 0.74f))),
            FolderMaterial.Metallic => ColorMath.FromHsl(new HslColor(hsl.H, hsl.S * 0.68f, Math.Clamp(hsl.L * 0.66f, 0.12f, 0.72f))),
            FolderMaterial.Glossy => ColorMath.FromHsl(new HslColor(hsl.H, ColorMath.Clamp01(hsl.S * 1.12f), Math.Clamp(hsl.L * 0.70f, 0.08f, 0.74f))),
            _ => ColorMath.FromHsl(new HslColor(hsl.H, ColorMath.Clamp01(hsl.S * 1.05f), Math.Clamp(hsl.L * 0.76f, 0.10f, 0.78f)))
        };

        RgbF frontBase = material switch
        {
            FolderMaterial.Matte => ColorMath.FromHsl(new HslColor(hsl.H, hsl.S * 0.76f, Math.Clamp(hsl.L * 0.94f + 0.04f, 0.18f, 0.88f))),
            FolderMaterial.Metallic => ColorMath.FromHsl(new HslColor(hsl.H, hsl.S * 0.60f, Math.Clamp(hsl.L * 0.96f + 0.06f, 0.22f, 0.88f))),
            FolderMaterial.Glossy => ColorMath.FromHsl(new HslColor(hsl.H, ColorMath.Clamp01(hsl.S * 1.08f), Math.Clamp(hsl.L * 1.04f + 0.04f, 0.20f, 0.90f))),
            _ => ColorMath.FromHsl(new HslColor(hsl.H, ColorMath.Clamp01(hsl.S * 0.96f), Math.Clamp(hsl.L * 1.06f + 0.08f, 0.22f, 0.94f)))
        };

        RgbF bevelColor = ColorMath.Lerp(frontBase, new RgbF(1f, 1f, 1f), material switch
        {
            FolderMaterial.Matte => 0.22f,
            FolderMaterial.Metallic => 0.62f,
            FolderMaterial.Glossy => 0.65f,
            _ => 0.42f
        });

        float minY = _assets.Bounds.MinY;
        float spanY = MathF.Max(1f, _assets.Bounds.MaxY - _assets.Bounds.MinY);
        float minX = _assets.Bounds.MinX;
        float spanX = MathF.Max(1f, _assets.Bounds.MaxX - _assets.Bounds.MinX);

        Parallel.For(0, size, y =>
        {
            float tY = ColorMath.Clamp01((y - minY) / spanY);
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                int idx = row + x;
                float bCov = _assets.BackPlateMask[idx];
                if (bCov <= 1e-4f) continue;

                float fCov = _assets.FrontFlapMask[idx];
                float tX = ColorMath.Clamp01((x - minX) / spanX);

                // Back plate
                float backShade = _assets.BackShade[idx];
                RgbF backCol = backBase * ColorMath.Lerp(0.86f, 1.08f, backShade * 0.85f);

                if (material == FolderMaterial.Metallic)
                {
                    float band = MathF.Sin((tX * 0.6f + tY * 0.4f) * MathF.PI * 1.15f) * 0.08f;
                    backCol = backCol * (1f + band);
                }

                // Peeking miniature document pages between back plate and front flap (for ALL opaque styles!)
                if (p.ShowInnerSheet)
                {
                    float sBack = _assets.InnerSheetBackMask[idx];
                    if (sBack > 1e-4f)
                    {
                        RgbF pageBack = ColorMath.Lerp(new RgbF(0.92f, 0.94f, 0.97f), frontBase, 0.14f);
                        backCol = ColorMath.Lerp(backCol, pageBack, sBack * 0.92f);
                    }
                    float sFront = _assets.InnerSheetMask[idx];
                    if (sFront > 1e-4f)
                    {
                        RgbF pageFront = ColorMath.Lerp(new RgbF(0.99f, 0.99f, 1.0f), frontBase, 0.06f);
                        if (x >= 205 && x <= 382 && y >= 158 && y <= 163)
                            pageFront = ColorMath.Lerp(pageFront, backBase, 0.25f * ColorMath.SmoothStep(382f, 340f, x));
                        backCol = ColorMath.Lerp(backCol, pageFront, sFront * 0.96f);
                    }
                    float sEdge = _assets.InnerSheetEdgeMask[idx];
                    if (sEdge > 0.04f)
                    {
                        backCol = ColorMath.DarkenVcm(backCol, sEdge * 0.14f);
                    }
                }

                // Front flap
                RgbF frontCol = frontBase;
                if (fCov > 1e-4f)
                {
                    float dpx = _assets.FrontSdf.Distance[idx];
                    float nx = _assets.FrontSdf.NormalX[idx];
                    float ny = _assets.FrontSdf.NormalY[idx];

                    float fShade = _assets.FrontShade[idx];
                    frontCol = frontBase * ColorMath.Lerp(0.92f, 1.05f, fShade);

                    // Top raised lip bevel (signature Windows 11 folder detail)
                    float bevel = _assets.FrontBevelMask[idx];
                    if (bevel > 1e-4f)
                    {
                        frontCol = ColorMath.Lerp(frontCol, bevelColor, bevel * (material == FolderMaterial.Matte ? 0.55f : 0.88f));
                    }

                    if (material == FolderMaterial.Matte)
                    {
                        // Soft velvet top-to-bottom diffuse roll-off
                        frontCol = ColorMath.Lerp(
                            ColorMath.ShiftLuminance(frontCol, 0.03f, 0.95f),
                            ColorMath.ShiftLuminance(frontCol, -0.05f, 1.02f),
                            tY);
                    }
                    else if (material == FolderMaterial.Glossy)
                    {
                        // Crisp curved lacquered highlight ribbon across upper half
                        float ribbon = MathF.Exp(-MathF.Pow((tY - 0.34f + (tX - 0.5f) * 0.12f) / 0.16f, 2f)) * 0.22f * spec;
                        float upperSheen = MathF.Pow(1f - tY, 2.4f) * 0.18f * spec;
                        float topRim = ColorMath.SmoothStep(0f, 1.2f, dpx) * (1f - ColorMath.SmoothStep(3f, 7f, dpx))
                            * ColorMath.Clamp01(-ny) * 0.48f * spec;
                        frontCol = ColorMath.Screen(frontCol, new RgbF(1f, 1f, 1f), ribbon + upperSheen + topRim);

                        // Rich dark glossy bottom edge falloff
                        float botDark = ColorMath.SmoothStep(0.65f, 1.0f, tY) * 0.16f;
                        frontCol = ColorMath.DarkenVcm(frontCol, botDark);
                    }
                    else if (material == FolderMaterial.Metallic)
                    {
                        // Anisotropic diagonal brushed aluminum gradient + fine horizontal micro-grain
                        float diag = tX * 0.65f + tY * 0.35f;
                        float sheen = MathF.Exp(-MathF.Pow((diag - 0.36f) / 0.18f, 2f)) * 0.28f
                                    + MathF.Exp(-MathF.Pow((diag - 0.78f) / 0.14f, 2f)) * 0.15f;
                        float brush = (MathF.Sin(y * 1.45f) * 0.5f + MathF.Sin(y * 3.1f + x * 0.04f) * 0.5f) * 0.016f;
                        frontCol = ColorMath.Screen(frontCol, new RgbF(0.95f, 0.97f, 1.0f), sheen * spec);
                        frontCol = frontCol * (1f + brush);

                        // Sharp machined bevel rim
                        float rim = ColorMath.SmoothStep(0f, 1.1f, dpx) * (1f - ColorMath.SmoothStep(2.5f, 5.2f, dpx));
                        float rimLight = ColorMath.Clamp01(-ny * 0.8f - nx * 0.3f) * rim * 0.52f * spec;
                        float rimDark = ColorMath.Clamp01(ny * 0.8f + nx * 0.3f) * rim * 0.28f * spec;
                        frontCol = ColorMath.Screen(frontCol, new RgbF(1f, 1f, 1f), rimLight);
                        frontCol = ColorMath.DarkenVcm(frontCol, rimDark);
                    }
                    else // Standard (exact Win11 lighting preservation)
                    {
                        float grad = ColorMath.Lerp(0.03f, -0.04f, tY);
                        frontCol = ColorMath.ShiftLuminance(frontCol, grad);
                    }
                }

                RgbF finalCol = ColorMath.Clamp(ColorMath.Lerp(backCol, frontCol, fCov));
                var (r, g, b) = ColorMath.ToBytes(finalCol);
                int pi = idx * 4;
                output[pi] = b;
                output[pi + 1] = g;
                output[pi + 2] = r;
                output[pi + 3] = (byte)Math.Clamp((int)MathF.Round(bCov * 255f), 0, 255);
            }
        });

        return new RawImage(size, size, output);
    }
}
