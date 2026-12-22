namespace WindowsCustomizer.Core.Models;

/// <summary>
/// Visual material applied to the original Windows 11 folder geometry.
/// Independent from the folder's color tint.
/// </summary>
public enum FolderMaterial
{
    /// <summary>Untouched original Windows 11 folder icon from imageres.dll.</summary>
    Original = 0,

    /// <summary>Preserves the exact original Windows 11 shading and lighting with color retinting.</summary>
    Standard = 1,

    /// <summary>Soft diffuse matte surface with velvet top-down shading and reduced specular glare.</summary>
    Matte = 2,

    /// <summary>Rich satin-gloss lacquered finish with crisp top-edge specular ribbon.</summary>
    Glossy = 3,

    /// <summary>Anodized brushed aluminum feel with directional sheen and sharp rim catchlights.</summary>
    Metallic = 4,

    /// <summary>Translucent frosted glass with soft internal diffusion and glowing rim edge.</summary>
    FrostedGlass = 5,

    /// <summary>Apple-inspired Liquid Glass with SDF edge refraction, Fresnel, chromatic dispersion, and VCM highlights.</summary>
    LiquidGlass = 6,

    /// <summary>Ultra-clear optical crystal glass with stronger lensing, sharp bright speculars, and subtle tint.</summary>
    ClearGlass = 7
}

/// <summary>
/// Fine-grained optical parameters controlling glass and surface material rendering.
/// Normalized 0..1 values so presets and UI sliders stay intuitive.
/// </summary>
public sealed record MaterialParameters
{
    /// <summary>How translucent the front glass flap is (0 = opaque, 1 = very clear).</summary>
    public double Translucency { get; init; } = 0.62;

    /// <summary>Optical edge refraction strength (0..1).</summary>
    public double Refraction { get; init; } = 0.72;

    /// <summary>Specular &amp; darklight rim highlight intensity (0..1).</summary>
    public double SpecularIntensity { get; init; } = 0.85;

    /// <summary>Gaussian frost blur applied to layers beneath the glass flap (0..1).</summary>
    public double FrostBlur { get; init; } = 0.28;

    /// <summary>Chromatic dispersion along refracted glass edges (0..1).</summary>
    public double Aberration { get; init; } = 0.38;

    /// <summary>Subtle frosted inner sheet tucked inside the folder so refraction bends visible geometry.</summary>
    public bool ShowInnerSheet { get; init; } = true;

    /// <summary>Optional macOS-style monochrome embossed emoji/symbol stamped onto the front flap.</summary>
    public string? EmojiGlyph { get; init; } = null;

    /// <summary>Optional path to a custom photo/image file (PNG, JPG, WEBP, BMP, ICO) used instead of the folder icon.</summary>
    public string? CustomImagePath { get; init; } = null;

    public static MaterialParameters DefaultFor(FolderMaterial material) => material switch
    {
        FolderMaterial.LiquidGlass => new MaterialParameters
        {
            Translucency = 0.74,
            Refraction = 0.82,
            SpecularIntensity = 0.94,
            FrostBlur = 0.18,
            Aberration = 0.48,
            ShowInnerSheet = false
        },
        FolderMaterial.ClearGlass => new MaterialParameters
        {
            Translucency = 0.90,
            Refraction = 0.94,
            SpecularIntensity = 1.0,
            FrostBlur = 0.04,
            Aberration = 0.62,
            ShowInnerSheet = false
        },
        FolderMaterial.FrostedGlass => new MaterialParameters
        {
            Translucency = 0.54,
            Refraction = 0.44,
            SpecularIntensity = 0.76,
            FrostBlur = 0.76,
            Aberration = 0.16,
            ShowInnerSheet = false
        },
        FolderMaterial.Glossy => new MaterialParameters
        {
            Translucency = 0.0,
            Refraction = 0.18,
            SpecularIntensity = 0.85,
            FrostBlur = 0.0,
            Aberration = 0.0,
            ShowInnerSheet = false
        },
        FolderMaterial.Metallic => new MaterialParameters
        {
            Translucency = 0.0,
            Refraction = 0.0,
            SpecularIntensity = 0.90,
            FrostBlur = 0.0,
            Aberration = 0.0,
            ShowInnerSheet = false
        },
        FolderMaterial.Matte => new MaterialParameters
        {
            Translucency = 0.0,
            Refraction = 0.0,
            SpecularIntensity = 0.25,
            FrostBlur = 0.0,
            Aberration = 0.0,
            ShowInnerSheet = false
        },
        _ => new MaterialParameters
        {
            Translucency = 0.0,
            Refraction = 0.0,
            SpecularIntensity = 0.0,
            FrostBlur = 0.0,
            Aberration = 0.0,
            ShowInnerSheet = false
        }
    };

    public static bool IsGlassMaterial(FolderMaterial material) =>
        material is FolderMaterial.FrostedGlass or FolderMaterial.LiquidGlass or FolderMaterial.ClearGlass;

    public static string DisplayName(FolderMaterial material) => material switch
    {
        FolderMaterial.Original => "Original",
        FolderMaterial.Standard => "Standard",
        FolderMaterial.Matte => "Matte",
        FolderMaterial.Glossy => "Glossy",
        FolderMaterial.Metallic => "Metallic",
        FolderMaterial.FrostedGlass => "Frosted Glass",
        FolderMaterial.LiquidGlass => "Liquid Glass",
        FolderMaterial.ClearGlass => "Clear Glass",
        _ => material.ToString()
    };

    public static string Description(FolderMaterial material) => material switch
    {
        FolderMaterial.Original => "Default Windows 11 folder icon",
        FolderMaterial.Standard => "Original lighting with custom color",
        FolderMaterial.Matte => "Soft diffused finish, low glare",
        FolderMaterial.Glossy => "Smooth lacquered sheen & edge glint",
        FolderMaterial.Metallic => "Anodized sheen with crisp bevels",
        FolderMaterial.FrostedGlass => "Diffused translucent frosted pane",
        FolderMaterial.LiquidGlass => "Refractive SDF glass, Fresnel & VCM rim",
        FolderMaterial.ClearGlass => "High-clarity optical crystal lensing",
        _ => string.Empty
    };
}
