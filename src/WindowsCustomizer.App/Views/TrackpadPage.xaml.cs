using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Trackpad;

namespace WindowsCustomizer.App.Views;

public sealed partial class TrackpadPage : Page
{
    private bool _loading;

    public TrackpadPage()
    {
        InitializeComponent();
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

        bool hasPtp = TrackpadManager.HasPrecisionTouchpad();
        TpStatusIcon.Glyph = hasPtp ? "\uE73E" : "\uE7BA";
        TpStatusIcon.Foreground = new SolidColorBrush(hasPtp ? Windows.UI.Color.FromArgb(255, 16, 185, 129) : Colors.Orange);
        TpStatusText.Text = hasPtp ? Localizer.T("tp_detected") : Localizer.T("tp_not_detected");

        var s = App.Services.Settings;
        EnableGesturesToggle.IsOn = s.EnableTrackpadGestures;
        SelectByTag(SwipeUpCombo, s.TrackpadSwipeUpAction);
        SelectByTag(SwipeDownCombo, s.TrackpadSwipeDownAction);
        SelectByTag(SwipeHCombo, s.TrackpadSwipeHorizontalAction);
        SelectByTag(PinchCombo, s.TrackpadPinchAction);

        var (nat, tap, r2, zoom) = TrackpadManager.ReadSettings();
        NaturalScrollToggle.IsOn = nat;
        TapClickToggle.IsOn = tap;
        RightClickToggle.IsOn = r2;
        PinchZoomToggle.IsOn = zoom;

        _loading = false;
    }

    private static void SelectByTag(ComboBox cb, string tag)
    {
        foreach (var it in cb.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(it.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = it;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private void ApplyLocalization()
    {
        TpTitleText.Text = Localizer.T("tp_title");
        TpSubtitleText.Text = Localizer.T("tp_subtitle");
        TpEnableTitle.Text = Localizer.T("tp_enable");
        TpEnableDesc.Text = Localizer.T("tp_enable_desc");
        EnableGesturesToggle.OnContent = Localizer.T("on");
        EnableGesturesToggle.OffContent = Localizer.T("off");
        TpNativeHeader.Text = Localizer.T("tp_native_header");
        TpNaturalTitle.Text = Localizer.T("tp_natural");
        TpTapTitle.Text = Localizer.T("tp_tap");
        TpRightTitle.Text = Localizer.T("tp_right");
        TpZoomTitle.Text = Localizer.T("tp_zoom");
    }

    private void OnEnableGesturesToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EnableTrackpadGestures = EnableGesturesToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        bool ok = App.MainWindowInstance?.RefreshMacFeaturesState() ?? true;
        if (EnableGesturesToggle.IsOn && ok)
            App.Services.RaiseStatus("Trackpad gesture engine enabled.");
    }

    private void OnGestureActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.TrackpadSwipeUpAction = (SwipeUpCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "TaskView";
        App.Services.Settings.TrackpadSwipeDownAction = (SwipeDownCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "ShowDesktop";
        App.Services.Settings.TrackpadSwipeHorizontalAction = (SwipeHCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "SwitchDesktop";
        App.Services.Settings.TrackpadPinchAction = (PinchCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Launchpad";
        App.Services.SaveSettingsQuiet();
    }

    private void OnNativePtpToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        TrackpadManager.SetNaturalScroll(NaturalScrollToggle.IsOn);
        TrackpadManager.SetTapToClick(TapClickToggle.IsOn);
        TrackpadManager.SetTwoFingerRightClick(RightClickToggle.IsOn);
        TrackpadManager.SetPinchZoom(PinchZoomToggle.IsOn);
        App.Services.Settings.TrackpadNaturalScroll = NaturalScrollToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.Services.RaiseStatus("Precision Touchpad settings updated.", AppServices.StatusSeverity.Info);
    }
}
