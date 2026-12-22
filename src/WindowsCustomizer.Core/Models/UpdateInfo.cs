namespace WindowsCustomizer.Core.Models;

public sealed class UpdateInfo
{
    public string CurrentVersion { get; set; } = "0.1.0";
    public string LatestVersion { get; set; } = "0.1.0";
    public bool IsUpdateAvailable { get; set; }
    public string ReleaseTitle { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public string? ReleasePageUrl { get; set; }
    public string? InstallerDownloadUrl { get; set; }
    public string? ExpectedSha256 { get; set; }
    public long? InstallerSizeBytes { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string StatusMessage { get; set; } = string.Empty;
    public bool Succeeded { get; set; }
}
