using Microsoft.Win32;

namespace WindowsCustomizer.Core.Integration;

/// <summary>
/// Registers/unregisters the per-user Windows Explorer right-click menu item
/// "Customize with Windows Customizer…" on folders (HKCU, zero admin required).
/// </summary>
public static class ContextMenuManager
{
    private const string DirectoryShellKey = @"Software\Classes\Directory\shell\WindowsCustomizer";
    private const string MenuLabel = "Customize with Windows Customizer…";

    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DirectoryShellKey, writable: false);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, string? executablePath = null)
    {
        try
        {
            if (!enabled)
            {
                Registry.CurrentUser.DeleteSubKeyTree(DirectoryShellKey, throwOnMissingSubKey: false);
                return true;
            }

            string exe = executablePath ?? Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(exe)) return false;

            using var key = Registry.CurrentUser.CreateSubKey(DirectoryShellKey, writable: true);
            if (key is null) return false;
            key.SetValue(string.Empty, MenuLabel, RegistryValueKind.String);
            key.SetValue("Icon", $"\"{exe}\",0", RegistryValueKind.String);

            using var cmdKey = key.CreateSubKey("command", writable: true);
            cmdKey?.SetValue(string.Empty, $"\"{exe}\" --customize-folder \"%V\"", RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
