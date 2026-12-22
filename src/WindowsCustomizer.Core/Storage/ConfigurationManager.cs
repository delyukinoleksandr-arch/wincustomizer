using System.Text.Json;
using System.Text.Json.Serialization;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Storage;

/// <summary>
/// Thread-safe JSON persistence manager for Windows Customizer configuration.
/// Uses atomic write-then-replace to prevent corrupted settings files.
/// </summary>
public sealed class ConfigurationManager
{
    public string DataDirectory { get; }
    public string ConfigPath { get; }
    public string IconsDirectory { get; }
    public string BackupsDirectory { get; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _lock = new();

    public ConfigurationManager(string? customDataDirectory = null)
    {
        DataDirectory = customDataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WindowsCustomizer");
        ConfigPath = Path.Combine(DataDirectory, "config.json");
        IconsDirectory = Path.Combine(DataDirectory, "Icons");
        BackupsDirectory = Path.Combine(DataDirectory, "Backups");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(IconsDirectory);
        Directory.CreateDirectory(BackupsDirectory);
    }

    public AppSettings Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(ConfigPath))
                {
                    return new AppSettings();
                }
                string json = File.ReadAllText(ConfigPath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                return settings ?? new AppSettings();
            }
            catch
            {
                // Preserve corrupted file for diagnostics rather than silently wiping user config
                try
                {
                    string corruptBackup = Path.Combine(DataDirectory, $"config.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.json");
                    if (File.Exists(ConfigPath)) File.Copy(ConfigPath, corruptBackup, overwrite: true);
                }
                catch { }
                return new AppSettings();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(DataDirectory);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string tempPath = ConfigPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, ConfigPath, overwrite: true);
        }
    }

    public void ResetToDefaults()
    {
        lock (_lock)
        {
            Save(new AppSettings());
        }
    }
}
