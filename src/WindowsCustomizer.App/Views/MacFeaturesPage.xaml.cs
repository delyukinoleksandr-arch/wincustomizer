using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WindowsCustomizer.App.Features;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Performance;

namespace WindowsCustomizer.App.Views;

public sealed partial class MacFeaturesPage : Page
{
    private bool _loading;

    public MacFeaturesPage()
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

        var s = App.Services.Settings;
        EdgeLightToggle.IsOn = s.EnableEdgeLight;
        EdgeAutoToggle.IsOn = s.EdgeLightAutoOnCamera;
        EdgeRecessToggle.IsOn = s.EdgeLightCursorRecession;
        EdgeBrightSlider.Value = Math.Round(s.EdgeLightBrightness * 100);
        EdgeWidthSlider.Value = Math.Round(s.EdgeLightWidthDip);
        EdgeTempSlider.Value = s.EdgeLightTemperatureK;
        UpdateEdgeReadouts();

        PrivacyToggle.IsOn = s.EnablePrivacyIndicators;
        QuickLookToggle.IsOn = s.EnableQuickLook;
        MacCursorToggle.IsOn = s.EnableMacCursor;
        PerfCombo.SelectedIndex = (int)s.PerformanceMode;

        _loading = false;
        UpdatePrivacyStatusText();
    }

    private void ApplyLocalization()
    {
        MacTitleText.Text = Localizer.T("mac_title");
        MacSubtitleText.Text = Localizer.T("mac_subtitle");
        EdgeTitleText.Text = Localizer.T("edge_title");
        EdgeDescText.Text = Localizer.T("edge_desc");
        EdgeAutoTitle.Text = Localizer.T("edge_auto");
        EdgeAutoDesc.Text = Localizer.T("edge_auto_desc");
        EdgeRecessTitle.Text = Localizer.T("edge_recess");
        EdgeRecessDesc.Text = Localizer.T("edge_recess_desc");
        EdgeBrightLabel.Text = Localizer.T("edge_brightness");
        EdgeWidthLabel.Text = Localizer.T("edge_width");
        EdgeTempLabel.Text = Localizer.T("edge_temp");
        PrivTitleText.Text = Localizer.T("priv_title");
        PrivDescText.Text = Localizer.T("priv_desc");
        QlTitleText.Text = Localizer.T("ql_title");
        QlDescText.Text = Localizer.T("ql_desc");
        CursorTitleText.Text = Localizer.T("cur_title");
        CursorDescText.Text = Localizer.T("cur_desc");
        PerfTitleText.Text = Localizer.T("perf_title");
        string hw = PerformanceProfile.IsLowEndHardware ? " (low-end detected)" : "";
        PerfDescText.Text = Localizer.T("perf_desc") + hw;

        string on = Localizer.T("on"), off = Localizer.T("off");
        EdgeLightToggle.OnContent = on; EdgeLightToggle.OffContent = off;
        PrivacyToggle.OnContent = on; PrivacyToggle.OffContent = off;
        QuickLookToggle.OnContent = on; QuickLookToggle.OffContent = off;
        MacCursorToggle.OnContent = on; MacCursorToggle.OffContent = off;
    }

    private void UpdateEdgeReadouts()
    {
        EdgeBrightVal.Text = $"{(int)Math.Round(EdgeBrightSlider.Value)}%";
        EdgeWidthVal.Text = $"{(int)Math.Round(EdgeWidthSlider.Value)} px";
        int k = (int)Math.Round(EdgeTempSlider.Value);
        EdgeTempVal.Text = $"{k} K";
        var (r, g, b) = NativeEdgeLightOverlay.KelvinToRgb(k);
        EdgeTempSwatch.Fill = new SolidColorBrush(Color.FromArgb(255, (byte)(r * 255), (byte)(g * 255), (byte)(b * 255)));
    }

    private void UpdatePrivacyStatusText()
    {
        var st = App.Services.PrivacyMonitor.Sample();
        if (!st.AnyActive)
        {
            PrivLiveStatus.Text = Localizer.T("priv_idle");
            return;
        }
        var names = st.Apps.Select(a => $"{a.DisplayName} ({(a.UsesCamera && a.UsesMic ? "Cam+Mic" : a.UsesCamera ? "Cam" : "Mic")})");
        PrivLiveStatus.Text = "Active: " + string.Join(", ", names);
    }

    private void OnEdgeLightToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EnableEdgeLight = EdgeLightToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
    }

    private void OnEdgeOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EdgeLightAutoOnCamera = EdgeAutoToggle.IsOn;
        App.Services.Settings.EdgeLightCursorRecession = EdgeRecessToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
    }

    private void OnEdgeSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        UpdateEdgeReadouts();
        App.Services.Settings.EdgeLightBrightness = EdgeBrightSlider.Value / 100.0;
        App.Services.Settings.EdgeLightWidthDip = EdgeWidthSlider.Value;
        App.Services.Settings.EdgeLightTemperatureK = (int)Math.Round(EdgeTempSlider.Value);
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshEdgeLightVisuals();
    }

    private void OnPrivacyToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EnablePrivacyIndicators = PrivacyToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
        UpdatePrivacyStatusText();
    }

    private void OnQuickLookToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EnableQuickLook = QuickLookToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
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

    private void OnPerfChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.PerformanceMode = (PerformanceMode)Math.Clamp(PerfCombo.SelectedIndex, 0, 2);
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshEdgeLightVisuals();
        App.Services.RaiseStatus($"Performance mode: {App.Services.Settings.PerformanceMode}", AppServices.StatusSeverity.Info);
    }
}
