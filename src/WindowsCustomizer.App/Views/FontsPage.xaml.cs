using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.App.Views;

public sealed partial class FontsPage : Page
{
    private readonly AppServices _services;
    private bool _loading;

    public FontsPage()
    {
        _services = App.Services;
        InitializeComponent();

        PopulateLabelFonts();
        LabelFontCombo.SelectionChanged += (_, _) => { if (!_loading) UpdatePreview(); };
        LabelSizeSlider.ValueChanged += (_, _) => { if (!_loading) UpdatePreview(); };
        LabelShadowToggle.Toggled += (_, _) => { if (!_loading) UpdatePreview(); };

        Loaded += OnLoaded;
        Unloaded += (_, _) => Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void ApplyLocalization()
    {
        FontsTitleText.Text = Localizer.T("fonts_title");
        FontsSubtitleText.Text = Localizer.T("fonts_subtitle");
        FontsPreviewHeader.Text = Localizer.T("fonts_preview_header");
        FontFamilyTitle.Text = Localizer.T("fonts_family");
        FontFamilyDesc.Text = Localizer.T("fonts_family_desc");
        FontSizeTitle.Text = Localizer.T("fonts_size");
        FontShadowTitle.Text = Localizer.T("fonts_shadow");
        FontShadowDesc.Text = Localizer.T("fonts_shadow_desc");
        LabelShadowToggle.OnContent = Localizer.T("on");
        LabelShadowToggle.OffContent = Localizer.T("off");
        ApplyFontBtn.Content = Localizer.T("fonts_apply");
        RestoreFontBtn.Content = Localizer.T("fonts_restore");
        FontsNoteText.Text = Localizer.T("fonts_note");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        var (font, pt, shadow) = _services.LabelStyleManager.GetCurrent();
        LabelFontCombo.SelectedItem = LabelFontCombo.Items.OfType<string>()
            .FirstOrDefault(f => string.Equals(f, font, StringComparison.OrdinalIgnoreCase)) ?? "Segoe UI";
        LabelSizeSlider.Value = pt;
        LabelShadowToggle.IsOn = shadow;
        _loading = false;
        Localizer.LanguageChanged += OnLanguageChanged;
        ApplyLocalization();

        PreviewFolderIcon.Source = BitmapHelper.ToWriteableBitmap(
            _services.Renderer.RenderPreview(
                _services.EffectiveGlobalColorHex,
                _services.Settings.GlobalMaterial,
                96,
                _services.Settings.GlobalParameters));

        UpdatePreview();
    }

    private void PopulateLabelFonts()
    {
        if (LabelFontCombo.Items.Count > 0) return;
        string[] preferred =
        [
            "Segoe UI Variable Text",
            "Segoe UI Variable Display",
            "Segoe UI",
            "SF Pro Display",
            "SF Pro Text",
            "Inter",
            "Roboto",
            "Helvetica Neue",
            "Arial",
            "Calibri",
            "Cascadia Code",
            "Consolas",
            "Verdana",
            "Tahoma",
            "Georgia"
        ];
        foreach (string f in preferred) LabelFontCombo.Items.Add(f);
    }

    private void UpdatePreview()
    {
        string face = LabelFontCombo.SelectedItem as string ?? "Segoe UI";
        int pt = (int)Math.Round(LabelSizeSlider.Value);
        LabelSizeValueText.Text = $"{pt} pt";
        double px = pt * 1.35;

        try
        {
            var ff = new FontFamily(face);
            LabelPreviewText.FontFamily = ff;
            LabelPreviewShadow.FontFamily = ff;
        }
        catch { }

        LabelPreviewText.FontSize = px;
        LabelPreviewShadow.FontSize = px;
        LabelPreviewShadow.Visibility = LabelShadowToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnApplyLabelStyleClicked(object sender, RoutedEventArgs e)
    {
        string face = LabelFontCombo.SelectedItem as string ?? "Segoe UI";
        int pt = (int)Math.Round(LabelSizeSlider.Value);
        bool shadow = LabelShadowToggle.IsOn;
        var (_, msg) = _services.LabelStyleManager.Apply(face, pt, shadow);
        _services.RaiseStatus(msg);
    }

    private void OnRestoreLabelStyleClicked(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _services.LabelStyleManager.RestoreDefaults();
        _loading = true;
        var (font, pt, shadow) = _services.LabelStyleManager.GetCurrent();
        LabelFontCombo.SelectedItem = LabelFontCombo.Items.OfType<string>()
            .FirstOrDefault(f => string.Equals(f, font, StringComparison.OrdinalIgnoreCase)) ?? "Segoe UI";
        LabelSizeSlider.Value = pt;
        LabelShadowToggle.IsOn = shadow;
        _loading = false;
        Localizer.LanguageChanged += OnLanguageChanged;
        ApplyLocalization();
        UpdatePreview();
        _services.RaiseStatus(msg);
    }
}
