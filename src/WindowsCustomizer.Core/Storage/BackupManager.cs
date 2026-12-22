using System.Text.Json;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Storage;

/// <summary>
/// Captures and restores the exact original customization state (desktop.ini bytes &amp; attributes,
/// plus folder attributes) before any folder is modified.
/// </summary>
public sealed class BackupManager
{
    public string ManifestPath { get; }
    private readonly object _lock = new();
    private BackupManifest _manifest;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public BackupManager(string backupsDirectory)
    {
        Directory.CreateDirectory(backupsDirectory);
        ManifestPath = Path.Combine(backupsDirectory, "backups.json");
        _manifest = LoadManifest();
    }

    public int EntryCount
    {
        get { lock (_lock) return _manifest.Entries.Count; }
    }

    public IReadOnlyList<FolderBackupEntry> GetAllEntries()
    {
        lock (_lock) return _manifest.Entries.ToList();
    }

    /// <summary>
    /// Ensures a pre-modification backup exists for <paramref name="folderPath"/>.
    /// Does NOT overwrite an existing original backup so repeated color/material changes
    /// always preserve the user's true original Windows folder state.
    /// </summary>
    public FolderBackupEntry EnsureBackup(string folderPath)
    {
        string normalized = NormalizePath(folderPath);
        lock (_lock)
        {
            var existing = _manifest.Entries.FirstOrDefault(e =>
                string.Equals(NormalizePath(e.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return existing;
            }

            if (!Directory.Exists(normalized))
                throw new DirectoryNotFoundException($"Folder not found: {normalized}");

            var entry = new FolderBackupEntry
            {
                BackupId = Guid.NewGuid().ToString("N"),
                FolderPath = normalized,
                OriginalFolderAttributes = (int)File.GetAttributes(normalized),
                CreatedUtc = DateTimeOffset.UtcNow
            };

            string iniPath = Path.Combine(normalized, "desktop.ini");
            if (File.Exists(iniPath))
            {
                entry.HadDesktopIni = true;
                entry.OriginalDesktopIniAttributes = (int)File.GetAttributes(iniPath);
                byte[] rawBytes = File.ReadAllBytes(iniPath);
                entry.OriginalDesktopIniBase64 = Convert.ToBase64String(rawBytes);
            }

            _manifest.Entries.Add(entry);
            SaveManifest();
            return entry;
        }
    }

    public FolderBackupEntry? FindByFolder(string folderPath)
    {
        string normalized = NormalizePath(folderPath);
        lock (_lock)
        {
            return _manifest.Entries.FirstOrDefault(e =>
                string.Equals(NormalizePath(e.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void RemoveBackup(string folderPath)
    {
        string normalized = NormalizePath(folderPath);
        lock (_lock)
        {
            int removed = _manifest.Entries.RemoveAll(e =>
                string.Equals(NormalizePath(e.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) SaveManifest();
        }
    }

    public static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private BackupManifest LoadManifest()
    {
        try
        {
            if (!File.Exists(ManifestPath)) return new BackupManifest();
            string json = File.ReadAllText(ManifestPath);
            return JsonSerializer.Deserialize<BackupManifest>(json, JsonOptions) ?? new BackupManifest();
        }
        catch
        {
            return new BackupManifest();
        }
    }

    private void SaveManifest()
    {
        string json = JsonSerializer.Serialize(_manifest, JsonOptions);
        string tmp = ManifestPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, ManifestPath, overwrite: true);
    }
}
