using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Trackpad;

namespace WindowsCustomizer.App.Views;

public sealed partial class TrackpadPage : Page
{
    private bool _loading = true;
    private string? _lastGesture;

    public TrackpadPage()
    {
        InitializeComponent();

        // Attach handlers ONLY after InitializeComponent() completes
        EnableGesturesToggle.Toggled += OnEnableGesturesToggled;
        ThreeFingerDragToggle.Toggled += OnThreeFingerDragToggled;
        SwipeUpCombo.SelectionChanged += OnGestureActionChanged;
        SwipeDownCombo.SelectionChanged += OnGestureActionChanged;
        SwipeHCombo.SelectionChanged += OnGestureActionChanged;
        PinchCombo.SelectionChanged += OnGestureActionChanged;
        NaturalScrollToggle.Toggled += OnNativePtpToggled;
        TapClickToggle.Toggled += OnNativePtpToggled;
        RightClickToggle.Toggled += OnNativePtpToggled;
        PinchZoomToggle.Toggled += OnNativePtpToggled;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        Localizer.LanguageChanged += OnLanguageChanged;
        if (App.MainWindowInstance is not null)
            App.MainWindowInstance.TrackpadTelemetry += OnTelemetry;
        ApplyLocalization();

        bool hasPtp = TrackpadManager.HasPrecisionTouchpad();
        TpStatusIcon.Glyph = hasPtp ? "\uE73E" : "\uE7BA";
        TpStatusIcon.Foreground = new SolidColorBrush(hasPtp ? Windows.UI.Color.FromArgb(255, 16, 185, 129) : Colors.Orange);
        TpStatusText.Text = hasPtp ? Localizer.T("tp_detected") : Localizer.T("tp_not_detected");

        var s = App.Services.Settings;
        EnableGesturesToggle.IsOn = s.EnableTrackpadGestures;
        ThreeFingerDragToggle.IsOn = s.TrackpadThreeFingerDrag;
        SelectByTag(SwipeUpCombo, s.TrackpadSwipeUpAction);
        SelectByTag(SwipeDownCombo, s.TrackpadSwipeDownAction);
        SelectByTag(SwipeHCombo, s.TrackpadSwipeHorizontalAction);
        SelectByTag(PinchCombo, s.TrackpadPinchAction);

        var (nat, tap, r2, zoom) = TrackpadManager.ReadSettings();
        NaturalScrollToggle.IsOn = nat;
        TapClickToggle.IsOn = tap;
        RightClickToggle.IsOn = r2;
        PinchZoomToggle.IsOn = zoom;

        LiveGestureStatus.Text = Localizer.T("tp_live_idle");
        _loading = false;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Localizer.LanguageChanged -= OnLanguageChanged;
        if (App.MainWindowInstance is not null)
            App.MainWindowInstance.TrackpadTelemetry -= OnTelemetry;
    }

    private void OnTelemetry(object? sender, (int Fingers, string? Gesture) t)
    {
        if (!string.IsNullOrEmpty(t.Gesture))
            _lastGesture = t.Gesture;
        string suffix = string.IsNullOrEmpty(_lastGesture) ? "Idle" : _lastGesture;
        LiveGestureStatus.Text = $"{t.Fingers}f · {suffix}";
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
        TpDragTitle.Text = Localizer.T("tp_drag_title");
        TpDragDesc.Text = Localizer.T("tp_drag_desc");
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
        else if (EnableGesturesToggle.IsOn && !ok)
            App.Services.RaiseStatus("Could not register Precision Touchpad Raw Input.", AppServices.StatusSeverity.Warning);
    }

    private void OnThreeFingerDragToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.TrackpadThreeFingerDrag = ThreeFingerDragToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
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
