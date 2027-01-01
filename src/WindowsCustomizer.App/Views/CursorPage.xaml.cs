using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Localization;

namespace WindowsCustomizer.App.Views;

public sealed partial class CursorPage : Page
{
    private bool _loading = true;

    public CursorPage()
    {
        InitializeComponent();
        MacCursorToggle.Toggled += OnMacCursorToggled;
        RestoreBtn.Click += OnRestoreClicked;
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
        MacCursorToggle.IsOn = App.Services.Settings.EnableMacCursor;
        _loading = false;
    }

    private void ApplyLocalization()
    {
        TitleText.Text = Localizer.T("cur_title");
        SubtitleText.Text = Localizer.T("cur_desc");
        EnableTitle.Text = Localizer.T("cur_title");
        MacCursorToggle.OnContent = Localizer.T("on");
        MacCursorToggle.OffContent = Localizer.T("off");
    }

    private void OnMacCursorToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = MacCursorToggle.IsOn;
        var (ok, msg) = on
            ? App.Services.CursorManager.ApplyMacCursor(32)
            : App.Services.CursorManager.RestoreDefaultCursor();
        if (ok)
        {
            App.Services.Settings.EnableMacCursor = on;
            App.Services.SaveSettingsQuiet();
            App.Services.RaiseStatus(msg);
        }
        else
        {
            _loading = true;
            MacCursorToggle.IsOn = !on;
            _loading = false;
            App.Services.RaiseError(msg);
        }
    }

    private void OnRestoreClicked(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = App.Services.CursorManager.RestoreDefaultCursor();
        if (ok)
        {
            _loading = true;
            MacCursorToggle.IsOn = false;
            _loading = false;
            App.Services.Settings.EnableMacCursor = false;
            App.Services.SaveSettingsQuiet();
            App.Services.RaiseStatus(msg);
        }
        else
        {
            App.Services.RaiseError(msg);
        }
    }
}
