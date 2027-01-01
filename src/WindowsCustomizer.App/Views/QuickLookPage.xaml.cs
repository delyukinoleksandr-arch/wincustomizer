using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Localization;

namespace WindowsCustomizer.App.Views;

public sealed partial class QuickLookPage : Page
{
    private bool _loading = true;

    public QuickLookPage()
    {
        InitializeComponent();
        QuickLookToggle.Toggled += OnQuickLookToggled;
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
        QuickLookToggle.IsOn = App.Services.Settings.EnableQuickLook;
        _loading = false;
    }

    private void ApplyLocalization()
    {
        TitleText.Text = Localizer.T("ql_title");
        SubtitleText.Text = Localizer.T("ql_desc");
        EnableTitle.Text = Localizer.T("ql_title");
        QuickLookToggle.OnContent = Localizer.T("on");
        QuickLookToggle.OffContent = Localizer.T("off");
    }

    private void OnQuickLookToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EnableQuickLook = QuickLookToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
    }
}
