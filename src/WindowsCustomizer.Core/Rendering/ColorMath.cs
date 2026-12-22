using System.Globalization;

namespace WindowsCustomizer.Core.Rendering;

public readonly record struct RgbF(float R, float G, float B)
{
    public static RgbF operator +(RgbF a, RgbF b) => new(a.R + b.R, a.G + b.G, a.B + b.B);
    public static RgbF operator -(RgbF a, RgbF b) => new(a.R - b.R, a.G - b.G, a.B - b.B);
    public static RgbF operator *(RgbF a, float s) => new(a.R * s, a.G * s, a.B * s);
    public static RgbF operator *(RgbF a, RgbF b) => new(a.R * b.R, a.G * b.G, a.B * b.B);
}

public readonly record struct RgbaF(float R, float G, float B, float A);

public readonly record struct HslColor(float H, float S, float L);

/// <summary>
/// Vibrant Color Matrix parameters (black point, white point, saturation boost)
/// used by the Liquid Glass highlight and darklight compositing passes.
/// </summary>
public readonly record struct VcmParams(float Black, float White, float Saturation);

public static class ColorMath
{
    // sRGB Y709 luminance weights
    public const float LumR = 0.2126f;
    public const float LumG = 0.7152f;
    public const float LumB = 0.0722f;

    // Inspired by Icon Composer / Liquid Glass material contract (MIT reference: frontedu/liquid-composer)
    public static readonly VcmParams HighlightVcm = new(0.20f, 1.22f, 1.28f);
    public static readonly VcmParams DarklightVcm = new(-0.14f, 0.72f, 1.22f);

    public static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    public static float Lerp(float a, float b, float t) => a + (b - a) * t;

    public static RgbF Lerp(RgbF a, RgbF b, float t) =>
        new(Lerp(a.R, b.R, t), Lerp(a.G, b.G, t), Lerp(a.B, b.B, t));

    public static float SmoothStep(float edge0, float edge1, float x)
    {
        float denom = edge1 - edge0;
        if (MathF.Abs(denom) < 1e-6f) return x >= edge1 ? 1f : 0f;
        float t = Clamp01((x - edge0) / denom);
        return t * t * (3f - 2f * t);
    }

    public static float Luminance(RgbF c) => c.R * LumR + c.G * LumG + c.B * LumB;

    public static RgbF Clamp(RgbF c) => new(Clamp01(c.R), Clamp01(c.G), Clamp01(c.B));

    /// <summary>
    /// Vibrant Color Matrix: black + (white - black) * Y + sat * (c - Y).
    /// Produces luminous glass highlights and crisp dark grazing rims without chalky gray washout.
    /// </summary>
    public static RgbF ApplyVcm(RgbF c, VcmParams k)
    {
        float y = Luminance(c);
        float scale = k.White - k.Black;
        return new RgbF(
            k.Black + scale * y + k.Saturation * (c.R - y),
            k.Black + scale * y + k.Saturation * (c.G - y),
            k.Black + scale * y + k.Saturation * (c.B - y));
    }

    public static RgbF LightenVcm(RgbF c, float amount, VcmParams? vcm = null)
    {
        if (amount <= 0f) return c;
        float a = Clamp01(amount);
        RgbF target = Clamp(ApplyVcm(c, vcm ?? HighlightVcm));
        return Lerp(c, target, a);
    }

    public static RgbF DarkenVcm(RgbF c, float amount, VcmParams? vcm = null)
    {
        if (amount <= 0f) return c;
        float a = Clamp01(amount);
        RgbF target = Clamp(ApplyVcm(c, vcm ?? DarklightVcm));
        return Lerp(c, target, a);
    }

    public static RgbF Screen(RgbF baseColor, RgbF topColor, float amount)
    {
        if (amount <= 0f) return baseColor;
        float a = Clamp01(amount);
        var screened = new RgbF(
            1f - (1f - baseColor.R) * (1f - topColor.R),
            1f - (1f - baseColor.G) * (1f - topColor.G),
            1f - (1f - baseColor.B) * (1f - topColor.B));
        return Lerp(baseColor, screened, a);
    }

    public static RgbF FromBytes(byte r, byte g, byte b) => new(r / 255f, g / 255f, b / 255f);

    public static (byte R, byte G, byte B) ToBytes(RgbF c) => (
        (byte)Math.Clamp((int)MathF.Round(c.R * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.G * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.B * 255f), 0, 255));

    public static bool TryParseHex(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 3)
        {
            s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
        }
        else if (s.Length == 8)
        {
            // Ignore leading alpha AA in #AARRGGBB
            s = s[2..];
        }
        if (s.Length != 6) return false;
        return byte.TryParse(s[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)
            && byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)
            && byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    public static string ToHex(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";

    public static RgbF ParseHexOrDefault(string? hex, string fallback = "#0078D4")
    {
        if (TryParseHex(hex, out byte r, out byte g, out byte b)) return FromBytes(r, g, b);
        TryParseHex(fallback, out r, out g, out b);
        return FromBytes(r, g, b);
    }

    public static HslColor ToHsl(RgbF c)
    {
        float max = MathF.Max(c.R, MathF.Max(c.G, c.B));
        float min = MathF.Min(c.R, MathF.Min(c.G, c.B));
        float l = (max + min) * 0.5f;
        float d = max - min;
        if (d < 1e-6f) return new HslColor(0f, 0f, l);

        float s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
        float h;
        if (MathF.Abs(max - c.R) < 1e-6f)
            h = ((c.G - c.B) / d + (c.G < c.B ? 6f : 0f)) / 6f;
        else if (MathF.Abs(max - c.G) < 1e-6f)
            h = ((c.B - c.R) / d + 2f) / 6f;
        else
            h = ((c.R - c.G) / d + 4f) / 6f;

        return new HslColor(h, Clamp01(s), Clamp01(l));
    }

    public static RgbF FromHsl(HslColor hsl)
    {
        float h = hsl.H - MathF.Floor(hsl.H);
        float s = Clamp01(hsl.S);
        float l = Clamp01(hsl.L);
        if (s < 1e-6f) return new RgbF(l, l, l);

        float q = l < 0.5f ? l * (1f + s) : l + s - l * s;
        float p = 2f * l - q;
        return new RgbF(
            HueToRgb(p, q, h + 1f / 3f),
            HueToRgb(p, q, h),
            HueToRgb(p, q, h - 1f / 3f));
    }

    private static float HueToRgb(float p, float q, float t)
    {
        if (t < 0f) t += 1f;
        if (t > 1f) t -= 1f;
        if (t < 1f / 6f) return p + (q - p) * 6f * t;
        if (t < 0.5f) return q;
        if (t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6f;
        return p;
    }

    public static RgbF ShiftLuminance(RgbF c, float deltaL, float satScale = 1f)
    {
        var hsl = ToHsl(c);
        return FromHsl(new HslColor(hsl.H, Clamp01(hsl.S * satScale), Clamp01(hsl.L + deltaL)));
    }
}
