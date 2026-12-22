namespace WindowsCustomizer.Core.Models;

public enum SystemIconTarget
{
    ZipArchive = 0,
    RecycleBinEmpty = 1,
    RecycleBinFull = 2,
    WordDocument = 3,
    ThisPc = 4,
    Network = 5
}

public sealed class SystemIconCustomization
{
    public SystemIconTarget Target { get; set; }
    public string ColorHex { get; set; } = "#0078D4";
    public FolderMaterial Material { get; set; } = FolderMaterial.LiquidGlass;
    public MaterialParameters Parameters { get; set; } = MaterialParameters.DefaultFor(FolderMaterial.LiquidGlass);
    public string? ActiveIconPath { get; set; }
    public DateTimeOffset LastAppliedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AppShortcutCustomization
{
    public string ShortcutPath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public string OriginalIconPath { get; set; } = string.Empty;
    public int OriginalIconIndex { get; set; }
    public string ColorHex { get; set; } = "#0078D4";
    public FolderMaterial Material { get; set; } = FolderMaterial.LiquidGlass;
    public MaterialParameters Parameters { get; set; } = MaterialParameters.DefaultFor(FolderMaterial.LiquidGlass);
    public string? ActiveIconPath { get; set; }
    public DateTimeOffset LastAppliedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RegistryIconBackup
{
    public SystemIconTarget Target { get; set; }
    public string RegistrySubKey { get; set; } = string.Empty;
    public string ValueName { get; set; } = string.Empty;
    public bool Existed { get; set; }
    public string? OriginalValue { get; set; }
    public bool KeyExistedBefore { get; set; }
}
