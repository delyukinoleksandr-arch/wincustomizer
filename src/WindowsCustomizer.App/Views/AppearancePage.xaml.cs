using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.App.Views;

public sealed partial class AppearancePage : Page
{
    private readonly AppServices _services;
    private bool _loading;

    public AppearancePage()
    {
        _services = App.Services;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        SelectByTag(ThemeCombo, _services.Settings.Theme.ToString());
        SelectByTag(BackdropCombo, _services.Settings.Backdrop.ToString());
        SelectByTag(DefaultMaterialCombo, _services.Settings.GlobalMaterial.ToString());
        GlobalSyncToggle.IsOn = _services.Settings.SyncWithWindowsAccent;

        PopulateLabelFonts();
        var (font, pt, shadow) = _services.LabelStyleManager.GetCurrent();
        LabelFontCombo.SelectedItem = LabelFontCombo.Items.OfType<string>().FirstOrDefault(f => string.Equals(f, font, StringComparison.OrdinalIgnoreCase)) ?? "Segoe UI";
        LabelSizeSlider.Value = pt;
        LabelShadowToggle.IsOn = shadow;
        _loading = false;
        UpdateLabelPreview();
    }

    private void PopulateLabelFonts()
    {
        if (LabelFontCombo.Items.Count > 0) return;
        string[] preferred =
        [
            "Segoe UI Variable Text",
            "Segoe UI Variable Display",
            "Segoe UI",
            "Arial",
            "Calibri",
            "Consolas",
            "Cascadia Code",
            "Verdana",
            "Tahoma",
            "Georgia",
            "SF Pro Display",
            "SF Pro Text",
            "Inter",
            "Roboto",
            "Helvetica Neue"
        ];
        foreach (string f in preferred)
        {
            LabelFontCombo.Items.Add(f);
        }
    }

    private void UpdateLabelPreview()
    {
        string face = LabelFontCombo.SelectedItem as string ?? "Segoe UI";
        int pt = (int)Math.Round(LabelSizeSlider.Value);
        LabelSizeValueText.Text = $"{pt} pt";
        try { LabelPreviewText.FontFamily = new FontFamily(face); } catch { }
        LabelPreviewText.FontSize = pt * 1.33;
        LabelPreviewText.Opacity = LabelShadowToggle.IsOn ? 1.0 : 0.90;
    }

    private void OnLabelPreviewChanged(object sender, object e)
    {
        if (_loading) return;
        UpdateLabelPreview();
    }

    private void OnLabelShadowToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        UpdateLabelPreview();
    }

    private void OnApplyLabelStyleClicked(object sender, RoutedEventArgs e)
    {
        string face = LabelFontCombo.SelectedItem as string ?? "Segoe UI";
        int pt = (int)Math.Round(LabelSizeSlider.Value);
        bool shadow = LabelShadowToggle.IsOn;
        var (ok, msg) = _services.LabelStyleManager.Apply(face, pt, shadow);
        _services.RaiseStatus(msg);
    }

    private void OnRestoreLabelStyleClicked(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = _services.LabelStyleManager.RestoreDefaults();
        _loading = true;
        var (font, pt, shadow) = _services.LabelStyleManager.GetCurrent();
        LabelFontCombo.SelectedItem = LabelFontCombo.Items.OfType<string>().FirstOrDefault(f => string.Equals(f, font, StringComparison.OrdinalIgnoreCase)) ?? "Segoe UI";
        LabelSizeSlider.Value = pt;
        LabelShadowToggle.IsOn = shadow;
        _loading = false;
        UpdateLabelPreview();
        _services.RaiseStatus(msg);
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ThemeCombo.SelectedItem is ComboBoxItem item && Enum.TryParse<AppThemePreference>(item.Tag as string, out var theme))
        {
            _services.Settings.Theme = theme;
            _services.SaveSettings();
            App.MainWindowInstance?.ApplyThemePreference(theme);
        }
    }

    private void OnBackdropChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (BackdropCombo.SelectedItem is ComboBoxItem item && Enum.TryParse<AppBackdropPreference>(item.Tag as string, out var backdrop))
        {
            _services.Settings.Backdrop = backdrop;
            _services.SaveSettings();
            App.MainWindowInstance?.ApplyBackdropPreference(backdrop);
        }
    }

    private void OnGlobalSyncToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.Settings.SyncWithWindowsAccent = GlobalSyncToggle.IsOn;
        if (GlobalSyncToggle.IsOn) _services.Settings.GlobalColorHex = _services.CurrentAccentHex;
        _services.SaveSettings();
    }

    private void OnDefaultMaterialChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DefaultMaterialCombo.SelectedItem is ComboBoxItem item && Enum.TryParse<FolderMaterial>(item.Tag as string, out var mat))
        {
            _services.Settings.GlobalMaterial = mat;
            _services.Settings.GlobalParameters = MaterialParameters.DefaultFor(mat);
            _services.SaveSettings();
        }
    }
}
