using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Localization;

namespace WindowsCustomizer.App.Views;

public sealed partial class LaunchpadPage : Page
{
    private bool _loading;

    public LaunchpadPage()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadState();
        Localizer.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) => Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void LoadState()
    {
        _loading = true;
        try
        {
            ApplyLocalization();
            var s = App.Services.Settings;
            EnableLaunchpadToggle.IsOn = s.EnableLaunchpad;
            DesktopToggle.IsOn = s.LaunchpadShowDesktopShortcuts;

            string hk = s.LaunchpadHotkey ?? "Ctrl+Shift+L";
            foreach (var item in HotkeyCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, hk, StringComparison.OrdinalIgnoreCase))
                {
                    HotkeyCombo.SelectedItem = item;
                    break;
                }
            }
            if (HotkeyCombo.SelectedItem is null) HotkeyCombo.SelectedIndex = 0;

            ColsCombo.SelectedIndex = Math.Clamp(s.LaunchpadColumns - 5, 0, 3);
            RowsCombo.SelectedIndex = Math.Clamp(s.LaunchpadRows - 3, 0, 3);
        }
        finally { _loading = false; }
    }

    private void ApplyLocalization()
    {
        LpTitleText.Text = Localizer.T("lp_title");
        LpSubtitleText.Text = Localizer.T("lp_subtitle");
        LpEnableTitle.Text = Localizer.T("lp_enable");
        LpEnableDesc.Text = Localizer.T("lp_enable_desc");
        EnableLaunchpadToggle.OnContent = Localizer.T("on");
        EnableLaunchpadToggle.OffContent = Localizer.T("off");
        LpHotkeyTitle.Text = Localizer.T("lp_hotkey");
        LpHotkeyDesc.Text = Localizer.T("lp_hotkey_desc");
        OpenLaunchpadBtn.Content = Localizer.T("lp_open_now");
        ResetLayoutBtn.Content = Localizer.T("lp_reset_layout");
        LpDesktopTitle.Text = Localizer.T("lp_desktop_title");
        LpDesktopDesc.Text = Localizer.T("lp_desktop_desc");
        LpColsTitle.Text = Localizer.T("lp_cols_title");
        LpColsDesc.Text = Localizer.T("lp_cols_desc");
        LpRowsTitle.Text = Localizer.T("lp_rows_title");
        LpRowsDesc.Text = Localizer.T("lp_rows_desc");
    }

    private void OnEnableToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = EnableLaunchpadToggle.IsOn;
        App.Services.Settings.EnableLaunchpad = on;
        App.Services.SaveSettingsQuiet();
        bool ok = App.MainWindowInstance?.ConfigureLaunchpad(on, App.Services.Settings.LaunchpadHotkey) ?? false;
        if (on && !ok)
            App.Services.RaiseStatus($"Hotkey {App.Services.Settings.LaunchpadHotkey} is used by another app — try another shortcut.");
    }

    private void OnHotkeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || HotkeyCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not string hk) return;
        App.Services.Settings.LaunchpadHotkey = hk;
        App.Services.SaveSettingsQuiet();
        if (App.Services.Settings.EnableLaunchpad)
        {
            bool ok = App.MainWindowInstance?.ConfigureLaunchpad(true, hk) ?? false;
            if (!ok) App.Services.RaiseStatus($"Hotkey {hk} is used by another app — try another shortcut.");
        }
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.LaunchpadShowDesktopShortcuts = DesktopToggle.IsOn;
        if (ColsCombo.SelectedItem is ComboBoxItem cci && int.TryParse(cci.Tag as string, out int cols))
            App.Services.Settings.LaunchpadColumns = cols;
        if (RowsCombo.SelectedItem is ComboBoxItem rci && int.TryParse(rci.Tag as string, out int rows))
            App.Services.Settings.LaunchpadRows = rows;
        App.Services.SaveSettingsQuiet();
    }

    private void OnOpenClicked(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.ShowLaunchpadNow();

    private void OnResetLayoutClicked(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.ResetLaunchpadLayout();
        App.Services.RaiseStatus(Localizer.T("lp_reset_done"));
    }
}
