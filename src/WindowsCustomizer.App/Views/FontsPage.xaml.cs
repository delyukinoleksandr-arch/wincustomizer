using System.Runtime.InteropServices;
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
    private readonly HashSet<string> _installedFonts = new(StringComparer.OrdinalIgnoreCase);
    private bool _loading;

    public FontsPage()
    {
        _services = App.Services;
        InitializeComponent();

        LoadInstalledFonts();
        PopulateLabelFonts();
        LabelFontCombo.SelectionChanged += (_, _) => { if (!_loading) UpdatePreview(); };
        LabelSizeSlider.ValueChanged += (_, _) => { if (!_loading) UpdatePreview(); };
        LabelShadowToggle.Toggled += (_, _) => { if (!_loading) UpdatePreview(); };

        Loaded += OnLoaded;
        Unloaded += (_, _) => Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyLocalization();
            string cur = GetSelectedFontFamily();
            PopulateLabelFonts();
            SelectFontByName(cur);
        });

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
        SelectFontByName(font);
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

    private void LoadInstalledFonts()
    {
        _installedFonts.Clear();
        try
        {
            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return;
            try
            {
                var lf = new LOGFONTW { lfCharSet = 1 /* DEFAULT_CHARSET */, lfFaceName = string.Empty };
                EnumFontFamiliesExW(hdc, ref lf, (ref LOGFONTW font, IntPtr _, uint _, IntPtr _) =>
                {
                    string name = font.lfFaceName;
                    if (!string.IsNullOrWhiteSpace(name) && !name.StartsWith('@'))
                        _installedFonts.Add(name.Trim());
                    return 1;
                }, IntPtr.Zero, 0);
            }
            finally { ReleaseDC(IntPtr.Zero, hdc); }
        }
        catch { }
    }

    private void PopulateLabelFonts()
    {
        LabelFontCombo.Items.Clear();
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
        string missingSuffix = Localizer.T("fonts_not_installed");
        foreach (string f in preferred)
        {
            bool installed = _installedFonts.Count == 0 || _installedFonts.Contains(f);
            LabelFontCombo.Items.Add(new ComboBoxItem
            {
                Content = installed ? f : $"{f} {missingSuffix}",
                Tag = f,
                Opacity = installed ? 1.0 : 0.55
            });
        }
    }

    private void SelectFontByName(string? name)
    {
        string target = string.IsNullOrWhiteSpace(name) ? "Segoe UI" : name;
        foreach (var item in LabelFontCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, target, StringComparison.OrdinalIgnoreCase))
            {
                LabelFontCombo.SelectedItem = item;
                return;
            }
        }
        foreach (var item in LabelFontCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, "Segoe UI", StringComparison.OrdinalIgnoreCase))
            {
                LabelFontCombo.SelectedItem = item;
                return;
            }
        }
        if (LabelFontCombo.Items.Count > 0) LabelFontCombo.SelectedIndex = 0;
    }

    private string GetSelectedFontFamily() =>
        (LabelFontCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Segoe UI";

    private void UpdatePreview()
    {
        string face = GetSelectedFontFamily();
        bool installed = _installedFonts.Count == 0 || _installedFonts.Contains(face);
        ApplyFontBtn.IsEnabled = installed;

        int pt = (int)Math.Round(LabelSizeSlider.Value);
        LabelSizeValueText.Text = $"{pt} pt";
        double px = pt * 1.35;

        try
        {
            var ff = new FontFamily(installed ? face : "Segoe UI");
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
        string face = GetSelectedFontFamily();
        if (_installedFonts.Count > 0 && !_installedFonts.Contains(face))
        {
            _services.RaiseError(Localizer.T("fonts_missing_error", face));
            return;
        }
        int pt = (int)Math.Round(LabelSizeSlider.Value);
        bool shadow = LabelShadowToggle.IsOn;
        var (ok, msg) = _services.LabelStyleManager.Apply(face, pt, shadow);
        _services.RaiseStatus(msg, ok ? AppServices.StatusSeverity.Success : AppServices.StatusSeverity.Error);
    }

    private void OnRestoreLabelStyleClicked(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = _services.LabelStyleManager.RestoreDefaults();
        _loading = true;
        var (font, pt, shadow) = _services.LabelStyleManager.GetCurrent();
        SelectFontByName(font);
        LabelSizeSlider.Value = pt;
        LabelShadowToggle.IsOn = shadow;
        _loading = false;
        ApplyLocalization();
        UpdatePreview();
        _services.RaiseStatus(msg, ok ? AppServices.StatusSeverity.Success : AppServices.StatusSeverity.Error);
    }

    private delegate int EnumFontFamExProc(ref LOGFONTW lpelfe, IntPtr lpntme, uint fontType, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONTW
    {
        public int lfHeight, lfWidth, lfEscapement, lfOrientation, lfWeight;
        public byte lfItalic, lfUnderline, lfStrikeOut, lfCharSet, lfOutPrecision, lfClipPrecision, lfQuality, lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern int EnumFontFamiliesExW(IntPtr hdc, ref LOGFONTW lpLogfont, EnumFontFamExProc lpEnumFontFamExProc, IntPtr lParam, uint dwFlags);
}
