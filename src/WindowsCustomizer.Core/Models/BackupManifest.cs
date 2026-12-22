namespace WindowsCustomizer.Core.Models;

/// <summary>
/// Captures the exact pre-customization state of a folder so it can be restored faithfully.
/// </summary>
public sealed class FolderBackupEntry
{
    public string BackupId { get; set; } = Guid.NewGuid().ToString("N");
    public string FolderPath { get; set; } = string.Empty;
    public bool HadDesktopIni { get; set; }
    public string? OriginalDesktopIniBase64 { get; set; }
    public int OriginalDesktopIniAttributes { get; set; }
    public int OriginalFolderAttributes { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class BackupManifest
{
    public int SchemaVersion { get; set; } = 1;
    public List<FolderBackupEntry> Entries { get; set; } = new();
}
