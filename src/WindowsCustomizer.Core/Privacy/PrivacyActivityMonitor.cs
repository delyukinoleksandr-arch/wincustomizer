using Microsoft.Win32;

namespace WindowsCustomizer.Core.Privacy;

public sealed record ActivePrivacyApp(string DisplayName, string RawKey, bool IsPackaged, bool UsesMic, bool UsesCamera);

public sealed class PrivacyStatus
{
    public static PrivacyStatus Empty { get; } = new();
    public bool MicActive { get; init; }
    public bool CameraActive { get; init; }
    public IReadOnlyList<ActivePrivacyApp> Apps { get; init; } = [];
    public bool AnyActive => MicActive || CameraActive;
}

/// <summary>
/// Real-time Windows microphone &amp; camera activity monitor (NOT just permissions!).
/// Inspects CapabilityAccessManager\ConsentStore\microphone and \webcam for both
/// packaged Microsoft Store apps and NonPackaged Win32 desktop apps where
/// LastUsedTimeStart &gt; 0 and LastUsedTimeStop == 0.
/// </summary>
public sealed class PrivacyActivityMonitor
{
    private const string MicKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string CamKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    public PrivacyStatus Sample()
    {
        var micApps = ScanCapability(MicKeyPath);
        var camApps = ScanCapability(CamKeyPath);

        var merged = new Dictionary<string, ActivePrivacyApp>(StringComparer.OrdinalIgnoreCase);

        foreach (var (raw, name, pkg) in micApps)
        {
            merged[raw] = new ActivePrivacyApp(name, raw, pkg, UsesMic: true, UsesCamera: false);
        }

        foreach (var (raw, name, pkg) in camApps)
        {
            if (merged.TryGetValue(raw, out var existing))
                merged[raw] = existing with { UsesCamera = true };
            else
                merged[raw] = new ActivePrivacyApp(name, raw, pkg, UsesMic: false, UsesCamera: true);
        }

        var list = merged.Values
            .OrderByDescending(a => a.UsesCamera)
            .ThenBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new PrivacyStatus
        {
            MicActive = micApps.Count > 0,
            CameraActive = camApps.Count > 0,
            Apps = list
        };
    }

    private static List<(string RawKey, string DisplayName, bool IsPackaged)> ScanCapability(string subKeyPath)
    {
        var active = new List<(string, string, bool)>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(subKeyPath);
            if (root is null) return active;

            foreach (string childName in root.GetSubKeyNames())
            {
                if (string.Equals(childName, "NonPackaged", StringComparison.OrdinalIgnoreCase))
                {
                    using var np = root.OpenSubKey("NonPackaged");
                    if (np is null) continue;
                    foreach (string appKeyName in np.GetSubKeyNames())
                    {
                        using var appKey = np.OpenSubKey(appKeyName);
                        if (appKey is not null && IsActivelyUsing(appKey))
                        {
                            active.Add((appKeyName, FriendlyNonPackagedName(appKeyName), false));
                        }
                    }
                }
                else
                {
                    using var pkgKey = root.OpenSubKey(childName);
                    if (pkgKey is not null && IsActivelyUsing(pkgKey))
                    {
                        active.Add((childName, FriendlyPackagedName(childName), true));
                    }
                }
            }
        }
        catch { }
        return active;
    }

    private static bool IsActivelyUsing(RegistryKey key)
    {
        try
        {
            object? startObj = key.GetValue("LastUsedTimeStart");
            object? stopObj = key.GetValue("LastUsedTimeStop");
            long start = startObj is long sl ? sl : (startObj is int si ? si : 0);
            long stop = stopObj is long el ? el : (stopObj is int ei ? ei : -1);
            return start > 0 && stop == 0;
        }
        catch { return false; }
    }

    private static string FriendlyNonPackagedName(string rawKey)
    {
        // Format is C:#Program Files#Discord#app-1.0#Discord.exe
        string path = rawKey.Replace('#', '\\');
        string file = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(file)) return rawKey;
        return char.ToUpperInvariant(file[0]) + file[1..];
    }

    private static string FriendlyPackagedName(string pkgFamily)
    {
        // Format is Microsoft.WindowsCamera_8wekyb3d8bbwe
        int under = pkgFamily.IndexOf('_');
        string baseName = under > 0 ? pkgFamily[..under] : pkgFamily;
        int dot = baseName.LastIndexOf('.');
        string shortName = dot >= 0 && dot < baseName.Length - 1 ? baseName[(dot + 1)..] : baseName;
        // Split CamelCase lightly
        var chars = new List<char>(shortName.Length + 6);
        for (int i = 0; i < shortName.Length; i++)
        {
            char c = shortName[i];
            if (i > 0 && char.IsUpper(c) && char.IsLower(shortName[i - 1]))
                chars.Add(' ');
            chars.Add(c);
        }
        return new string(chars.ToArray()).Trim();
    }
}
