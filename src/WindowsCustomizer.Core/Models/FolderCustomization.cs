namespace WindowsCustomizer.Core.Models;

/// <summary>
/// Persisted customization state for an individual Windows folder.
/// </summary>
public sealed class FolderCustomization
{
    public string FolderPath { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#0078D4";
    public FolderMaterial Material { get; set; } = FolderMaterial.LiquidGlass;
    public MaterialParameters Parameters { get; set; } = MaterialParameters.DefaultFor(FolderMaterial.LiquidGlass);
    public bool FollowGlobalStyle { get; set; } = true;
    public bool SyncWithAccentColor { get; set; } = false;
    public string? ActiveIconPath { get; set; }
    public string? BackupId { get; set; }
    public DateTimeOffset LastAppliedUtc { get; set; } = DateTimeOffset.UtcNow;
}
