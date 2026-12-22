using Microsoft.Win32;
using WindowsCustomizer.Core.Localization;

namespace WindowsCustomizer.Core.Integration;

/// <summary>
/// Registers/unregisters the per-user Windows Explorer cascading right-click menu
/// "Windows Customizer ▸" on folders and .lnk app shortcuts (HKCU, zero admin required).
/// On Windows 11, classic HKCU menus appear under "Show more options" (Shift+F10).
/// </summary>
public static class ContextMenuManager
{
    public const int CurrentSchemaVersion = 3;

    private const string DirectoryShellKey = @"Software\Classes\Directory\shell\WindowsCustomizer";
    private const string ShortcutShellKey = @"Software\Classes\lnkfile\shell\WindowsCustomizer";
    private const int SeparatorBefore = 0x20;

    private static (string Key, string Label, string Args, bool Sep)[] BuildFolderMenuItems()
    {
        string color = Localizer.T("ctx_color");
        string style = Localizer.T("ctx_style");
        string sym = Localizer.T("ctx_symbol");
        return
        [
            ("01_Studio", Localizer.T("ctx_studio_folder"), "--customize-folder \"%V\"", false),
            ("02_Blue", $"{color}: Blue", "--quick-color \"#0A84FF\" \"%V\"", true),
            ("03_Purple", $"{color}: Purple", "--quick-color \"#BF5AF2\" \"%V\"", false),
            ("04_Pink", $"{color}: Pink", "--quick-color \"#FF375F\" \"%V\"", false),
            ("05_Red", $"{color}: Red", "--quick-color \"#FF453A\" \"%V\"", false),
            ("06_Orange", $"{color}: Orange", "--quick-color \"#FF9F0A\" \"%V\"", false),
            ("07_Yellow", $"{color}: Yellow", "--quick-color \"#FFD60A\" \"%V\"", false),
            ("08_Green", $"{color}: Green", "--quick-color \"#30D158\" \"%V\"", false),
            ("09_Graphite", $"{color}: Graphite", "--quick-color \"#8E8E93\" \"%V\"", false),
            ("10_Liquid", $"{style}: Liquid Glass", "--quick-material \"LiquidGlass\" \"%V\"", true),
            ("11_Clear", $"{style}: Clear Glass", "--quick-material \"ClearGlass\" \"%V\"", false),
            ("12_Standard", $"{style}: Standard", "--quick-material \"Standard\" \"%V\"", false),
            ("13_Star", $"{sym}: ⭐", "--quick-emoji \"⭐\" \"%V\"", true),
            ("14_Heart", $"{sym}: ❤️", "--quick-emoji \"❤️\" \"%V\"", false),
            ("15_Work", $"{sym}: 💼", "--quick-emoji \"💼\" \"%V\"", false),
            ("16_Code", $"{sym}: 💻", "--quick-emoji \"💻\" \"%V\"", false),
            ("17_Photo", Localizer.T("ctx_choose_photo"), "--quick-photo \"%V\"", true),
            ("18_Restore", Localizer.T("ctx_restore"), "--quick-restore \"%V\"", true)
        ];
    }

    private static (string Key, string Label, string Args, bool Sep)[] BuildShortcutMenuItems() =>
    [
        ("01_Studio", Localizer.T("ctx_studio_app"), "--customize-shortcut \"%1\"", false),
        ("02_ApplyCurrent", Localizer.T("ctx_apply_current"), "--quick-shortcut-apply \"%1\"", true),
        ("03_Restore", Localizer.T("ctx_restore"), "--quick-shortcut-restore \"%1\"", true)
    ];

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
            // Clean previous registrations first so upgrades never leave stale entries
            Registry.CurrentUser.DeleteSubKeyTree(DirectoryShellKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(ShortcutShellKey, throwOnMissingSubKey: false);

            if (!enabled) return true;

            string exe = executablePath ?? Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(exe)) return false;

            WriteCascadingMenu(DirectoryShellKey, "Windows Customizer", exe, BuildFolderMenuItems());
            WriteCascadingMenu(ShortcutShellKey, "Windows Customizer", exe, BuildShortcutMenuItems());
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteCascadingMenu(
        string rootSubKey,
        string rootLabel,
        string exe,
        (string Key, string Label, string Args, bool Sep)[] items)
    {
        using var root = Registry.CurrentUser.CreateSubKey(rootSubKey, writable: true);
        if (root is null) return;

        root.SetValue("MUIVerb", rootLabel, RegistryValueKind.String);
        root.SetValue("Icon", $"\"{exe}\",0", RegistryValueKind.String);
        root.SetValue("SubCommands", string.Empty, RegistryValueKind.String);

        using var shell = root.CreateSubKey("shell", writable: true);
        if (shell is null) return;

        foreach (var (subKeyName, label, args, sep) in items)
        {
            using var item = shell.CreateSubKey(subKeyName, writable: true);
            if (item is null) continue;

            item.SetValue(string.Empty, label, RegistryValueKind.String);
            if (sep)
            {
                item.SetValue("CommandFlags", SeparatorBefore, RegistryValueKind.DWord);
            }

            using var cmd = item.CreateSubKey("command", writable: true);
            cmd?.SetValue(string.Empty, $"\"{exe}\" {args}", RegistryValueKind.String);
        }
    }
}
