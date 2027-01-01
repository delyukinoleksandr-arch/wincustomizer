using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Localization;

namespace WindowsCustomizer.App.Views;

public sealed partial class SpotlightPage : Page
{
    private readonly AppServices _services;
    private bool _loading;

    public SpotlightPage()
    {
        _services = App.Services;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        Localizer.LanguageChanged += OnLanguageChanged;
        EnableSpotlightToggle.IsOn = _services.Settings.EnableSpotlight;
        SelectHotkey(_services.Settings.SpotlightHotkey);
        SrcAppsToggle.IsOn = _services.Settings.SpotlightSearchApps;
        SrcFilesToggle.IsOn = _services.Settings.SpotlightSearchFiles;
        SrcCalcToggle.IsOn = _services.Settings.SpotlightCalculator;
        SrcActionsToggle.IsOn = _services.Settings.SpotlightActions;
        SrcClipToggle.IsOn = _services.Settings.SpotlightClipboardHistory;
        SrcWebToggle.IsOn = _services.Settings.SpotlightWebSearch;
        ApplyLocalization();
        _loading = false;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void ApplyLocalization()
    {
        SpotTitleText.Text = Localizer.T("spot_title");
        SpotSubtitleText.Text = Localizer.T("spot_subtitle");
        SpotEnableTitle.Text = Localizer.T("spot_enable");
        SpotEnableDesc.Text = Localizer.T("spot_enable_desc");
        EnableSpotlightToggle.OnContent = Localizer.T("on");
        EnableSpotlightToggle.OffContent = Localizer.T("off");
        SpotHotkeyTitle.Text = Localizer.T("spot_hotkey");
        SpotHotkeyDesc.Text = Localizer.T("spot_hotkey_desc");
        OpenSpotlightBtn.Content = Localizer.T("spot_open_now");
        ClearClipboardBtn.Content = Localizer.T("spot_clear_clip");
        SpotSourcesHeader.Text = Localizer.T("spot_sec_sources");
        SrcAppsText.Text = Localizer.T("spot_src_apps");
        SrcFilesText.Text = Localizer.T("spot_src_files");
        SrcCalcText.Text = Localizer.T("spot_src_calc");
        SrcActionsText.Text = Localizer.T("spot_src_actions");
        SrcClipText.Text = Localizer.T("spot_src_clip");
        SrcWebText.Text = Localizer.T("spot_src_web");
    }

    private void SelectHotkey(string? tag)
    {
        string target = string.IsNullOrWhiteSpace(tag) ? "Alt+Space" : tag;
        foreach (var item in HotkeyCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, target, StringComparison.OrdinalIgnoreCase))
            {
                HotkeyCombo.SelectedItem = item;
                return;
            }
        }
        HotkeyCombo.SelectedIndex = 0;
    }

    private void OnEnableSpotlightToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = EnableSpotlightToggle.IsOn;
        if (on)
        {
            bool ok = App.MainWindowInstance?.ConfigureSpotlight(true, _services.Settings.SpotlightHotkey) ?? false;
            if (!ok)
            {
                _loading = true;
                EnableSpotlightToggle.IsOn = false;
                _loading = false;
                _services.Settings.EnableSpotlight = false;
                _services.SaveSettingsQuiet();
                App.MainWindowInstance?.ConfigureSpotlight(false, _services.Settings.SpotlightHotkey);
                _services.RaiseWarning(Localizer.T("hotkey_not_registered", _services.Settings.SpotlightHotkey));
                return;
            }
            _services.Settings.EnableSpotlight = true;
            _services.SaveSettings();
            _services.RaiseStatus($"Spotlight enabled ({_services.Settings.SpotlightHotkey}).");
        }
        else
        {
            _services.Settings.EnableSpotlight = false;
            _services.SaveSettings();
            App.MainWindowInstance?.ConfigureSpotlight(false, _services.Settings.SpotlightHotkey);
            _services.RaiseStatus("Spotlight disabled.", AppServices.StatusSeverity.Info);
        }
    }

    private void OnHotkeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (HotkeyCombo.SelectedItem is ComboBoxItem item && item.Tag is string hk)
        {
            string prev = _services.Settings.SpotlightHotkey;
            if (string.Equals(prev, hk, StringComparison.OrdinalIgnoreCase)) return;

            if (_services.Settings.EnableSpotlight)
            {
                bool ok = App.MainWindowInstance?.ConfigureSpotlight(true, hk) ?? false;
                if (!ok)
                {
                    // HotkeyService automatically kept the previous working combo registered!
                    _loading = true;
                    SelectHotkey(prev);
                    _loading = false;
                    _services.RaiseWarning(Localizer.T("hotkey_not_registered", hk));
                    return;
                }
                _services.Settings.SpotlightHotkey = hk;
                _services.SaveSettingsQuiet();
                _services.RaiseStatus($"Spotlight hotkey updated to {hk}.");
            }
            else
            {
                _services.Settings.SpotlightHotkey = hk;
                _services.SaveSettingsQuiet();
            }
        }
    }

    private void OnSourceToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.Settings.SpotlightSearchApps = SrcAppsToggle.IsOn;
        _services.Settings.SpotlightSearchFiles = SrcFilesToggle.IsOn;
        _services.Settings.SpotlightCalculator = SrcCalcToggle.IsOn;
        _services.Settings.SpotlightActions = SrcActionsToggle.IsOn;
        _services.Settings.SpotlightClipboardHistory = SrcClipToggle.IsOn;
        _services.Settings.SpotlightWebSearch = SrcWebToggle.IsOn;
        _services.SaveSettingsQuiet();
        _services.ApplySpotlightClipboardState();
    }

    private void OnOpenSpotlightClicked(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.ShowSpotlightNow();
    }

    private void OnClearClipboardClicked(object sender, RoutedEventArgs e)
    {
        _services.ClipboardHistory.Clear();
        _services.RaiseStatus("Spotlight clipboard history cleared.");
    }
}
