using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.App.Views;

public sealed partial class AppearancePage : Page
{
    private static readonly string[] ColorPresets = ["#0A84FF", "#BF5AF2", "#FF375F", "#FF453A", "#FF9F0A", "#FFD60A", "#30D158", "#8E8E93"];

    private static readonly FolderMaterial[] ShowcaseMaterials =
    [
        FolderMaterial.Standard,
        FolderMaterial.Matte,
        FolderMaterial.Glossy,
        FolderMaterial.Metallic,
        FolderMaterial.FrostedGlass,
        FolderMaterial.LiquidGlass,
        FolderMaterial.ClearGlass
    ];

    private readonly AppServices _services;
    private readonly List<Button> _swatchButtons = new();
    private readonly List<(FolderMaterial Material, Image Img)> _styleThumbs = new();
    private bool _loading;

    public AppearancePage()
    {
        _services = App.Services;
        InitializeComponent();

        BuildColorCircles();
        BuildStyleTiles();
        DefaultStyleGrid.SelectionChanged += OnDefaultStyleChanged;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void ApplyLocalization()
    {
        AppearanceTitleText.Text = Localizer.T("app_title");
        ThemeSectionText.Text = Localizer.T("app_theme_section");
        AppearanceModeText.Text = Localizer.T("app_mode");
        WindowMaterialText.Text = Localizer.T("app_material");
        IconFolderStyleSectionText.Text = Localizer.T("app_icon_section");
        IconFolderSubText.Text = Localizer.T("app_icon_sub");
        FolderColorLabel.Text = Localizer.T("app_folder_color");
        SyncAccentTitleText.Text = Localizer.T("app_sync_accent");
        SystemAccentCaption.Text = Localizer.T("app_sync_accent_desc", _services.CurrentAccentHex.ToUpperInvariant());
        GlobalSyncToggle.OnContent = Localizer.T("on");
        GlobalSyncToggle.OffContent = Localizer.T("off");
        ApplyToAllLabel.Text = Localizer.T("apply_to_all_toggle");
        UpdateScopeText();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        Localizer.LanguageChanged += OnLanguageChanged;
        SelectByTag(ThemeCombo, _services.Settings.Theme.ToString());
        SelectByTag(BackdropCombo, _services.Settings.Backdrop.ToString());
        GlobalSyncToggle.IsOn = _services.Settings.SyncWithWindowsAccent;
        ApplyToAllToggle.IsOn = _services.Settings.ApplyToAllMode;

        foreach (var obj in DefaultStyleGrid.Items)
        {
            if (obj is GridViewItem gvi && gvi.Tag is FolderMaterial m && m == _services.Settings.GlobalMaterial)
            {
                DefaultStyleGrid.SelectedItem = gvi;
                break;
            }
        }
        _loading = false;

        ApplyLocalization();
        HighlightColorCircle();
        RenderStyleThumbnailsAsync();
    }

    private void BuildColorCircles()
    {
        DefaultColorRow.Children.Clear();
        _swatchButtons.Clear();
        foreach (string hex in ColorPresets)
        {
            var btn = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = BitmapHelper.BrushFromHex(hex),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Tag = hex
            };
            ToolTipService.SetToolTip(btn, hex);
            btn.Click += (_, _) =>
            {
                _loading = true;
                GlobalSyncToggle.IsOn = false;
                _loading = false;
                _services.Settings.SyncWithWindowsAccent = false;
                _services.Settings.GlobalColorHex = hex;
                _services.SaveSettings();
                HighlightColorCircle();
                RenderStyleThumbnailsAsync();
            };
            _swatchButtons.Add(btn);
            DefaultColorRow.Children.Add(btn);
        }
    }

    private void HighlightColorCircle()
    {
        string activeHex = _services.EffectiveGlobalColorHex;
        foreach (var btn in _swatchButtons)
        {
            bool active = !_services.Settings.SyncWithWindowsAccent
                && btn.Tag is string h
                && string.Equals(h, activeHex, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = active
                ? new SolidColorBrush(Colors.White)
                : new SolidColorBrush(Color.FromArgb(65, 255, 255, 255));
            btn.BorderThickness = new Thickness(active ? 2.5 : 1);
        }
    }

    private void BuildStyleTiles()
    {
        DefaultStyleGrid.Items.Clear();
        _styleThumbs.Clear();

        foreach (var mat in ShowcaseMaterials)
        {
            var img = new Image { Width = 52, Height = 52, Stretch = Stretch.Uniform };
            _styleThumbs.Add((mat, img));

            string label = mat switch
            {
                FolderMaterial.FrostedGlass => "Frosted",
                FolderMaterial.LiquidGlass => "Liquid Glass",
                FolderMaterial.ClearGlass => "Clear Glass",
                _ => MaterialParameters.DisplayName(mat)
            };

            var panel = new StackPanel { Width = 80, Padding = new Thickness(4, 8, 4, 6), Spacing = 5 };
            panel.Children.Add(img);
            panel.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            DefaultStyleGrid.Items.Add(new GridViewItem
            {
                Content = panel,
                Tag = mat,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(10)
            });
        }
    }

    private void RenderStyleThumbnailsAsync()
    {
        string color = _services.EffectiveGlobalColorHex;
        var targets = _styleThumbs.ToList();
        Task.Run(() =>
        {
            var rendered = targets.Select(t => (t.Img, Data: _services.Renderer.RenderPreview(color, t.Material, 88))).ToList();
            DispatcherQueue.TryEnqueue(() =>
            {
                foreach (var (img, data) in rendered) img.Source = BitmapHelper.ToWriteableBitmap(data);
            });
        });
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
        HighlightColorCircle();
        RenderStyleThumbnailsAsync();
    }

    private void OnDefaultStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DefaultStyleGrid.SelectedItem is GridViewItem gvi && gvi.Tag is FolderMaterial mat)
        {
            _services.Settings.GlobalMaterial = mat;
            _services.Settings.GlobalParameters = MaterialParameters.DefaultFor(mat);
            _services.SaveSettings();
        }
    }

    private void UpdateScopeText()
    {
        bool all = ApplyToAllToggle.IsOn;
        ApplyAppearanceBtn.Content = all ? Localizer.T("btn_apply_all") : Localizer.T("btn_save_default");
        if (all)
        {
            int fc = Math.Max(_services.Settings.Folders.Count, AppServices.GetUserDesktopFolders().Count);
            int sc = Enum.GetValues<SystemIconTarget>().Length;
            int ac = _services.Settings.EnableThirdPartyAppIconsBeta ? _services.Settings.AppShortcuts.Count : 0;
            string extra = ac > 0 ? $", {ac} app(s)" : "";
            AppearanceScopeText.Text = Localizer.T("app_scope_all", fc, sc, extra);
        }
        else
        {
            AppearanceScopeText.Text = Localizer.T("app_scope_default");
        }
    }

    private void OnApplyToAllToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.Settings.ApplyToAllMode = ApplyToAllToggle.IsOn;
        _services.SaveSettingsQuiet();
        UpdateScopeText();
    }

    private async void OnApplyAppearanceClicked(object sender, RoutedEventArgs e)
    {
        ApplyAppearanceBtn.IsEnabled = false;
        try
        {
            if (ApplyToAllToggle.IsOn)
            {
                var (fOk, sOk, aOk, fail) = await _services.ApplyStyleToEverythingAsync(
                    _services.EffectiveGlobalColorHex,
                    _services.Settings.GlobalMaterial,
                    _services.Settings.GlobalParameters,
                    _services.Settings.SyncWithWindowsAccent);
                string appsMsg = aOk > 0 ? $", {aOk} app(s)" : "";
                _services.RaiseStatus(fail == 0
                    ? $"Applied to all: {fOk} folder(s), {sOk} system icon(s){appsMsg}."
                    : $"Applied with {fail} error(s): {fOk} folder(s), {sOk} system icon(s){appsMsg}.");
                UpdateScopeText();
            }
            else
            {
                _services.SaveSettings();
                _services.RaiseStatus("Saved default style for new folders and system icons.");
            }
        }
        finally
        {
            ApplyAppearanceBtn.IsEnabled = true;
        }
    }
}
