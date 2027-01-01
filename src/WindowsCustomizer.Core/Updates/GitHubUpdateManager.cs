using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Updates;

/// <summary>
/// Checks GitHub Releases for application updates and verifies package SHA-256 integrity
/// before allowing installation. Never silently installs unverified binaries.
/// </summary>
public sealed class GitHubUpdateManager
{
    public const string CurrentAppVersion = "1.2.0";
    public const string DefaultRepository = "delyukinoleksandr-arch/wincustomizer";

    private readonly HttpClient _http;

    public GitHubUpdateManager(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("WindowsCustomizer", CurrentAppVersion));
        }
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public async Task<UpdateInfo> CheckForUpdatesAsync(string repository, CancellationToken ct = default)
    {
        var info = new UpdateInfo
        {
            CurrentVersion = CurrentAppVersion,
            LatestVersion = CurrentAppVersion,
            CheckedAtUtc = DateTimeOffset.UtcNow
        };

        if (string.IsNullOrWhiteSpace(repository) || !repository.Contains('/'))
        {
            info.StatusMessage = "Configure a valid GitHub repository (owner/repo) to check for releases.";
            return info;
        }

        string url = $"https://api.github.com/repos/{repository.Trim()}/releases/latest";
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                info.StatusMessage = resp.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "No public GitHub releases published yet for this repository."
                    : $"GitHub returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).";
                return info;
            }

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
            string cleanLatest = tag.TrimStart('v', 'V').Trim();
            info.LatestVersion = string.IsNullOrEmpty(cleanLatest) ? CurrentAppVersion : cleanLatest;
            info.ReleaseTitle = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? tag : tag;
            info.ReleaseNotes = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
            info.ReleasePageUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() : null;
            if (root.TryGetProperty("published_at", out var pubProp) && pubProp.TryGetDateTimeOffset(out var dt))
            {
                info.PublishedAt = dt;
            }

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                // Prefer Setup.exe installer first, then MSIX, then portable ZIP
                JsonElement? chosen = null;
                int bestPriority = 0;
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var aName) ? aName.GetString() ?? "" : "";
                    int priority = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? 3
                        : name.EndsWith(".msix", StringComparison.OrdinalIgnoreCase) ? 2
                        : name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                    if (priority > bestPriority)
                    {
                        bestPriority = priority;
                        chosen = asset;
                    }
                }

                if (chosen is { } picked)
                {
                    string dlUrl = picked.TryGetProperty("browser_download_url", out var aUrl) ? aUrl.GetString() ?? "" : "";
                    info.InstallerDownloadUrl = dlUrl;
                    if (picked.TryGetProperty("size", out var sz)) info.InstallerSizeBytes = sz.GetInt64();
                    if (picked.TryGetProperty("digest", out var dig) && dig.GetString() is string ds
                        && ds.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        info.ExpectedSha256 = ds["sha256:".Length..].Trim();
                    }
                }
            }

            info.IsUpdateAvailable = IsNewerVersion(CurrentAppVersion, info.LatestVersion);
            info.Succeeded = true;
            info.StatusMessage = info.IsUpdateAvailable
                ? $"Version {info.LatestVersion} is available."
                : $"You are running the latest version ({CurrentAppVersion}).";
            return info;
        }
        catch (HttpRequestException ex)
        {
            info.StatusMessage = $"Network error while checking updates: {ex.Message}";
            return info;
        }
        catch (TaskCanceledException)
        {
            info.StatusMessage = "Update check timed out or was cancelled.";
            return info;
        }
        catch (Exception ex)
        {
            info.StatusMessage = $"Failed to check for updates: {ex.Message}";
            return info;
        }
    }

    /// <summary>
    /// Downloads an update package and verifies its SHA-256 hash against the expected digest.
    /// Deletes the downloaded file immediately if verification fails.
    /// </summary>
    public async Task<(bool Verified, string? FilePath, string Message)> DownloadAndVerifyAsync(
        UpdateInfo update,
        string destinationDirectory,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.InstallerDownloadUrl))
            return (false, null, "No downloadable installer asset found in this release.");

        if (string.IsNullOrWhiteSpace(update.ExpectedSha256))
            return (false, null, "Release does not provide a SHA-256 digest. Refusing to stage an unverified package.");

        Directory.CreateDirectory(destinationDirectory);
        string fileName = Path.GetFileName(new Uri(update.InstallerDownloadUrl).LocalPath);
        string targetPath = Path.Combine(destinationDirectory, fileName);

        try
        {
            using var resp = await _http.GetAsync(update.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            await using (var fs = File.Create(targetPath))
            {
                await resp.Content.CopyToAsync(fs, ct);
            }

            string actualHash;
            await using (var fs = File.OpenRead(targetPath))
            {
                byte[] hash = await SHA256.HashDataAsync(fs, ct);
                actualHash = Convert.ToHexString(hash).ToLowerInvariant();
            }

            if (!string.Equals(actualHash, update.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(targetPath);
                return (false, null, $"SHA-256 integrity check failed! File was removed.");
            }

            return (true, targetPath, $"Verified SHA-256 ({actualHash[..12]}...). Ready to install.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            return (false, null, $"Download failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Re-verifies an already-downloaded installer file against its expected SHA-256 digest
    /// immediately before launching it so tampered or corrupted files are never executed.
    /// </summary>
    public static async Task<(bool Verified, string Message)> VerifyFileSha256Async(
        string? filePath,
        string? expectedSha256,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return (false, "Installer file is missing. Please download it again.");

        if (string.IsNullOrWhiteSpace(expectedSha256))
            return (false, "Release does not provide a SHA-256 digest. Refusing to run an unverified file.");

        try
        {
            string actualHash;
            await using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = await SHA256.HashDataAsync(fs, ct);
                actualHash = Convert.ToHexString(hash).ToLowerInvariant();
            }

            if (!string.Equals(actualHash, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return (false, "SHA-256 integrity check failed! The file may have been modified. Refusing to run.");

            return (true, $"Verified SHA-256 ({actualHash[..12]}...).");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to verify installer integrity: {ex.Message}");
        }
    }

    public static bool IsNewerVersion(string current, string candidate)
    {
        if (Version.TryParse(NormalizeSemver(current), out var cur) &&
            Version.TryParse(NormalizeSemver(candidate), out var cand))
        {
            return cand > cur;
        }
        return false;
    }

    private static string NormalizeSemver(string v)
    {
        string clean = v.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        var parts = clean.Split('.');
        return parts.Length switch
        {
            1 => $"{parts[0]}.0.0",
            2 => $"{parts[0]}.{parts[1]}.0",
            _ => string.Join('.', parts.Take(3))
        };
    }
}
