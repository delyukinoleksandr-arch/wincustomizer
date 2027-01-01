using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WindowsCustomizer.App.Features;
using WindowsCustomizer.Core.Localization;

namespace WindowsCustomizer.App.Views;

public sealed partial class EdgeLightPage : Page
{
    private bool _loading = true;

    public EdgeLightPage()
    {
        InitializeComponent();

        // Attach handlers ONLY after InitializeComponent() completes (zero XAML parse crash!)
        EdgeLightToggle.Toggled += OnEdgeLightToggled;
        EdgeAutoToggle.Toggled += OnOptionChanged;
        EdgeRecessToggle.Toggled += OnOptionChanged;
        EdgeBrightSlider.ValueChanged += OnSliderChanged;
        EdgeWidthSlider.ValueChanged += OnSliderChanged;
        EdgeTempSlider.ValueChanged += OnSliderChanged;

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
        EdgeBrightSlider.Value = Math.Clamp(Math.Round(s.EdgeLightBrightness * 100), 15, 100);
        EdgeWidthSlider.Value = Math.Clamp(Math.Round(s.EdgeLightWidthDip), 28, 150);
        EdgeTempSlider.Value = Math.Clamp(s.EdgeLightTemperatureK, 2700, 6500);
        UpdateReadouts();
        _loading = false;
    }

    private void ApplyLocalization()
    {
        TitleText.Text = Localizer.T("edge_title");
        SubtitleText.Text = Localizer.T("edge_desc");
        EnableTitle.Text = Localizer.T("edge_title");
        AutoTitle.Text = Localizer.T("edge_auto");
        AutoDesc.Text = Localizer.T("edge_auto_desc");
        RecessTitle.Text = Localizer.T("edge_recess");
        RecessDesc.Text = Localizer.T("edge_recess_desc");
        BrightLabel.Text = Localizer.T("edge_brightness");
        WidthLabel.Text = Localizer.T("edge_width");
        TempLabel.Text = Localizer.T("edge_temp");
        EdgeLightToggle.OnContent = Localizer.T("on");
        EdgeLightToggle.OffContent = Localizer.T("off");
    }

    private void UpdateReadouts()
    {
        EdgeBrightVal.Text = $"{(int)Math.Round(EdgeBrightSlider.Value)}%";
        EdgeWidthVal.Text = $"{(int)Math.Round(EdgeWidthSlider.Value)} px";
        int k = (int)Math.Round(EdgeTempSlider.Value);
        EdgeTempVal.Text = $"{k} K";
        var (r, g, b) = NativeEdgeLightOverlay.KelvinToRgb(k);
        EdgeTempSwatch.Fill = new SolidColorBrush(Color.FromArgb(255, (byte)(r * 255), (byte)(g * 255), (byte)(b * 255)));
    }

    private void OnEdgeLightToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EnableEdgeLight = EdgeLightToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.EdgeLightAutoOnCamera = EdgeAutoToggle.IsOn;
        App.Services.Settings.EdgeLightCursorRecession = EdgeRecessToggle.IsOn;
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshMacFeaturesState();
    }

    private void OnSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        UpdateReadouts();
        App.Services.Settings.EdgeLightBrightness = EdgeBrightSlider.Value / 100.0;
        App.Services.Settings.EdgeLightWidthDip = EdgeWidthSlider.Value;
        App.Services.Settings.EdgeLightTemperatureK = (int)Math.Round(EdgeTempSlider.Value);
        App.Services.SaveSettingsQuiet();
        App.MainWindowInstance?.RefreshEdgeLightVisuals();
    }
}
