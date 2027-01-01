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
            StoreToggle.IsOn = s.LaunchpadIncludeStoreApps;
            foreach (var it in SortCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(it.Tag as string, s.LaunchpadSortMode, StringComparison.OrdinalIgnoreCase))
                {
                    SortCombo.SelectedItem = it;
                    break;
                }
            }
            if (SortCombo.SelectedItem is null) SortCombo.SelectedIndex = 0;
            UpdateUnhideButton();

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
        LpStoreTitle.Text = Localizer.T("lp_store_title");
        LpStoreDesc.Text = Localizer.T("lp_store_desc");
        LpSortTitle.Text = Localizer.T("lp_sort_title");
        UpdateUnhideButton();
        LpColsTitle.Text = Localizer.T("lp_cols_title");
        LpColsDesc.Text = Localizer.T("lp_cols_desc");
        LpRowsTitle.Text = Localizer.T("lp_rows_title");
        LpRowsDesc.Text = Localizer.T("lp_rows_desc");
    }

    private void SelectHotkey(string hk)
    {
        foreach (var item in HotkeyCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, hk, StringComparison.OrdinalIgnoreCase))
            {
                HotkeyCombo.SelectedItem = item;
                return;
            }
        }
        HotkeyCombo.SelectedIndex = 0;
    }

    private void OnEnableToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = EnableLaunchpadToggle.IsOn;
        if (on)
        {
            bool ok = App.MainWindowInstance?.ConfigureLaunchpad(true, App.Services.Settings.LaunchpadHotkey) ?? false;
            if (!ok)
            {
                _loading = true;
                EnableLaunchpadToggle.IsOn = false;
                _loading = false;
                App.Services.Settings.EnableLaunchpad = false;
                App.Services.SaveSettingsQuiet();
                App.Services.RaiseWarning(Localizer.T("hotkey_not_registered", App.Services.Settings.LaunchpadHotkey));
                return;
            }
            App.Services.Settings.EnableLaunchpad = true;
            App.Services.SaveSettingsQuiet();
        }
        else
        {
            App.Services.Settings.EnableLaunchpad = false;
            App.Services.SaveSettingsQuiet();
            App.MainWindowInstance?.ConfigureLaunchpad(false, App.Services.Settings.LaunchpadHotkey);
        }
    }

    private void OnHotkeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || HotkeyCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not string hk) return;
        string prev = App.Services.Settings.LaunchpadHotkey;
        if (string.Equals(prev, hk, StringComparison.OrdinalIgnoreCase)) return;

        if (App.Services.Settings.EnableLaunchpad)
        {
            bool ok = App.MainWindowInstance?.ConfigureLaunchpad(true, hk) ?? false;
            if (!ok)
            {
                _loading = true;
                SelectHotkey(prev);
                _loading = false;
                App.Services.RaiseWarning(Localizer.T("hotkey_not_registered", hk));
                return;
            }
        }
        App.Services.Settings.LaunchpadHotkey = hk;
        App.Services.SaveSettingsQuiet();
    }

    private void UpdateUnhideButton()
    {
        int cnt = App.Services.Settings.LaunchpadHiddenIds.Count;
        UnhideAllBtn.Content = Localizer.T("lp_unhide_all", cnt);
        UnhideAllBtn.Visibility = cnt > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnUnhideAllClicked(object sender, RoutedEventArgs e)
    {
        App.Services.Settings.LaunchpadHiddenIds.Clear();
        App.Services.SaveSettingsQuiet();
        UpdateUnhideButton();
        App.MainWindowInstance?.ReloadLaunchpadLayoutSettings();
        App.Services.RaiseStatus(Localizer.T("lp_unhide_done"));
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.LaunchpadShowDesktopShortcuts = DesktopToggle.IsOn;
        App.Services.Settings.LaunchpadIncludeStoreApps = StoreToggle.IsOn;
        if (SortCombo.SelectedItem is ComboBoxItem sci && sci.Tag is string sm)
            App.Services.Settings.LaunchpadSortMode = sm;
        if (ColsCombo.SelectedItem is ComboBoxItem cci && int.TryParse(cci.Tag as string, out int cols))
            App.Services.Settings.LaunchpadColumns = cols;
        if (RowsCombo.SelectedItem is ComboBoxItem rci && int.TryParse(rci.Tag as string, out int rows))
            App.Services.Settings.LaunchpadRows = rows;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.ReloadLaunchpadLayoutSettings();
    }

    private void OnOpenClicked(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.ShowLaunchpadNow();

    private async void OnResetLayoutClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = Localizer.T("dlg_reset_lp_title"),
            Content = Localizer.T("dlg_reset_lp_body"),
            PrimaryButtonText = Localizer.T("btn_revert"),
            CloseButtonText = Localizer.T("btn_cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        App.MainWindowInstance?.ResetLaunchpadLayout();
        App.Services.RaiseStatus(Localizer.T("lp_reset_done"));
    }
}
