using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Localization;

namespace WindowsCustomizer.App.Views;

public sealed partial class PrivacyPage : Page
{
    private bool _loading = true;

    public PrivacyPage()
    {
        InitializeComponent();
        PrivacyToggle.Toggled += OnPrivacyToggled;
        PreviewPopoverBtn.Click += (_, _) => App.MainWindowInstance?.OpenPrivacyControlPopover();
        RefreshBtn.Click += (_, _) => UpdateStatus();
        Loaded += OnLoaded;
        Unloaded += (_, _) => Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        Localizer.LanguageChanged += OnLanguageChanged;
        ApplyLocalization();
        PrivacyToggle.IsOn = App.Services.Settings.EnablePrivacyIndicators;
        _loading = false;
        UpdateStatus();
    }

    private void ApplyLocalization()
    {
        TitleText.Text = Localizer.T("priv_title");
        SubtitleText.Text = Localizer.T("priv_desc");
        EnableTitle.Text = Localizer.T("priv_title");
        LegendMic.Text = Localizer.T("priv_mic");
        LegendCam.Text = Localizer.T("priv_cam");
        PreviewPopoverBtn.Content = Localizer.T("priv_open_popover");
        PrivacyToggle.OnContent = Localizer.T("on");
        PrivacyToggle.OffContent = Localizer.T("off");
    }

    private void UpdateStatus()
    {
        var st = App.Services.PrivacyMonitor.Sample();
        if (!st.AnyActive)
        {
            LiveStatusText.Text = Localizer.T("priv_idle");
            return;
        }
        var lines = st.Apps.Select(a =>
            $"• {a.DisplayName} — {(a.UsesCamera && a.UsesMic ? Localizer.T("priv_cam_mic") : a.UsesCamera ? Localizer.T("priv_cam") : Localizer.T("priv_mic"))}");
        LiveStatusText.Text = string.Join("\n", lines);
    }

    private void OnPrivacyToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EnablePrivacyIndicators = PrivacyToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
        UpdateStatus();
    }
}
