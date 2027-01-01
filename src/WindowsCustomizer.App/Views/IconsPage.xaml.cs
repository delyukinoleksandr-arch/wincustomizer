using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Storage;

namespace WindowsCustomizer.App.Views;

/// <summary>
/// Dedicated macOS Tahoe-inspired Folders Customization studio.
/// Editing a folder modifies ONLY that folder — never silently overwriting other folders or system icons.
/// </summary>
public sealed partial class IconsPage : Page
{
    private static readonly string[] PrimaryColors = ["#0A84FF", "#30D158", "#FFD60A", "#FF9F0A", "#FF453A", "#BF5AF2", "#8E8E93"];
    private static readonly string[] ExtendedColors = ["#0078D4", "#06B6D4", "#6366F1", "#EC4899", "#334155", "#1E293B", "#EAECEF"];

    private static readonly FolderMaterial[] AllMaterials =
    [
        FolderMaterial.Original,
        FolderMaterial.Standard,
        FolderMaterial.Matte,
        FolderMaterial.Glossy,
        FolderMaterial.Metallic,
        FolderMaterial.FrostedGlass,
        FolderMaterial.LiquidGlass,
        FolderMaterial.ClearGlass
    ];

    private readonly AppServices _services;
    private bool _suppressUiEvents;
    private bool _isReady;
    private bool _isBusy;
    private bool _pageActive;
    private bool _isNarrowStudio;
    private bool _isCompactRows;

    private string _selectedColorHex = "#0A84FF";
    private FolderMaterial _selectedMaterial = FolderMaterial.LiquidGlass;
    private MaterialParameters _selectedParams = MaterialParameters.DefaultFor(FolderMaterial.LiquidGlass);
    private string? _editingFolderPath;

    private readonly List<(FolderMaterial Material, Image Thumbnail)> _materialThumbs = new();
    private readonly List<Button> _swatchButtons = new();

    private int _previewVersion;
    private int _thumbsVersion;
    private DispatcherTimer? _previewDebounceTimer;
    private DispatcherTimer? _thumbsDebounceTimer;
    private DispatcherTimer? _saveDebounceTimer;

    public IconsPage()
    {
        _services = App.Services;
        InitializeComponent();

        BuildSwatches();
        BuildMaterialCards();
        BuildEmojiPresets();
        LoadFromGlobalStyle();

        MaterialGrid.SelectionChanged += OnMaterialSelectionChanged;
        ApplyToAllToggle.Toggled += OnApplyToAllToggled;
        SyncAccentToggle.Toggled += OnSyncAccentToggled;
        FilesInsideToggle.Toggled += OnFilesInsideToggled;
        HexInput.TextChanged += OnHexInputChanged;
        HexInput.LostFocus += OnHexInputCommitted;
        HexInput.KeyDown += OnHexInputKeyDown;
        NativeColorPicker.ColorChanged += OnColorPickerChanged;
        RgbRBox.ValueChanged += OnRgbChanged;
        RgbGBox.ValueChanged += OnRgbChanged;
        RgbBBox.ValueChanged += OnRgbChanged;
        TranslucencySlider.ValueChanged += OnOpticsSliderChanged;
        RefractionSlider.ValueChanged += OnOpticsSliderChanged;
        SpecularSlider.ValueChanged += OnOpticsSliderChanged;
        FrostSlider.ValueChanged += OnOpticsSliderChanged;
        AberrationSlider.ValueChanged += OnOpticsSliderChanged;

        _isReady = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _pageActive = true;
        _services.AccentColorChanged += OnAccentChanged;
        Localizer.LanguageChanged += OnLanguageChanged;
        ApplyLocalization();

        _suppressUiEvents = true;
        ApplyToAllToggle.IsOn = _services.Settings.ApplyToAllMode;
        _suppressUiEvents = false;
        UpdateTargetHeaderUi(
            _editingFolderPath is null ? null : System.IO.Path.GetFileName(_editingFolderPath.TrimEnd('\\')),
            _editingFolderPath is not null);

        PreviewOriginalImg.Source = BitmapHelper.ToWriteableBitmap(
            _services.Renderer.RenderPreview(_selectedColorHex, FolderMaterial.Original, 256));

        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: true);
        RefreshFoldersListAsync();
        ConsumePendingFolderFromContextMenu();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _pageActive = false;
        _services.AccentColorChanged -= OnAccentChanged;
        Localizer.LanguageChanged -= OnLanguageChanged;
        _previewDebounceTimer?.Stop();
        _thumbsDebounceTimer?.Stop();
        _saveDebounceTimer?.Stop();

        if (_editingFolderPath is null) FlushGlobalDraft();
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        if (w < 640)
        {
            HeaderBtnCol.Width = new GridLength(0);
            Grid.SetColumn(HeaderActionsPanel, 0);
            Grid.SetRow(HeaderActionsPanel, 1);
            HeaderActionsPanel.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            HeaderBtnCol.Width = GridLength.Auto;
            Grid.SetColumn(HeaderActionsPanel, 1);
            Grid.SetRow(HeaderActionsPanel, 0);
            HeaderActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
        }

        bool narrowStudio = w < 860;
        if (narrowStudio != _isNarrowStudio)
        {
            _isNarrowStudio = narrowStudio;
            if (narrowStudio)
            {
                InspectorCol.Width = new GridLength(0);
                Grid.SetColumn(InspectorPanel, 0);
                Grid.SetRow(InspectorPanel, 1);
            }
            else
            {
                InspectorCol.Width = new GridLength(372);
                Grid.SetColumn(InspectorPanel, 1);
                Grid.SetRow(InspectorPanel, 0);
            }
        }

        bool compactRows = w < 620;
        if (compactRows != _isCompactRows)
        {
            _isCompactRows = compactRows;
            if (_pageActive) RefreshFoldersListAsync();
        }
    }

    private void OnAccentChanged(object? sender, string newHex)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_pageActive) return;
            if (SyncAccentToggle.IsOn)
            {
                SetSelectedColor(newHex, true, true, true);
                SchedulePreviewRender(immediate: true);
                ScheduleMaterialThumbnailsRender(immediate: false);
            }
            RefreshFoldersListAsync();
        });
    }

    public async void ConsumePendingFolderFromContextMenu()
    {
        string? pending = MainWindow.PendingFolderToCustomize;
        bool openPhoto = MainWindow.PendingOpenPhotoPicker;
        if (string.IsNullOrWhiteSpace(pending) || !Directory.Exists(pending)) return;
        MainWindow.PendingFolderToCustomize = null;
        MainWindow.PendingOpenPhotoPicker = false;

        string normalized = BackupManager.NormalizePath(pending);
        var existing = _services.Settings.Folders.FirstOrDefault(f =>
            string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));

        _suppressUiEvents = true;
        ApplyToAllToggle.IsOn = false;
        _suppressUiEvents = false;

        if (existing is not null)
        {
            LoadFolderForEditing(existing);
        }
        else
        {
            _editingFolderPath = normalized;
            string name = System.IO.Path.GetFileName(normalized.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) name = normalized;
            UpdateTargetHeaderUi(name, isSingleFolder: true);
            SchedulePreviewRender(immediate: true);
        }
        _services.RaiseStatus($"Editing folder: {System.IO.Path.GetFileName(normalized.TrimEnd('\\'))}");

        if (openPhoto && App.MainWindowInstance is not null)
        {
            string? imgPath = await FolderPickerHelper.PickImageAsync(App.MainWindowInstance);
            if (!string.IsNullOrWhiteSpace(imgPath))
            {
                _selectedParams = _selectedParams with { CustomImagePath = imgPath, EmojiGlyph = null };
                CustomEmojiBox.Text = string.Empty;
                SetOverlaySegment("photo");
                UpdateCustomPhotoUi();
                SchedulePreviewRender(immediate: true);
            }
        }
    }

    private void BuildSwatches()
    {
        _swatchButtons.Clear();
        AddSwatches(SwatchesRow1, PrimaryColors, 30);
        AddSwatches(SwatchesRow2, ExtendedColors, 28);
    }

    private void AddSwatches(StackPanel row, string[] hexColors, int size)
    {
        row.Children.Clear();
        foreach (string hex in hexColors)
        {
            var btn = new Button
            {
                Width = size,
                Height = size,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(size / 2.0),
                Background = BitmapHelper.BrushFromHex(hex),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Tag = hex
            };
            ToolTipService.SetToolTip(btn, hex);
            btn.Click += (_, _) =>
            {
                if (SyncAccentToggle.IsOn)
                {
                    _suppressUiEvents = true;
                    SyncAccentToggle.IsOn = false;
                    _suppressUiEvents = false;
                }
                SetSelectedColor(hex, true, true, true);
                SchedulePersistDraft();
                SchedulePreviewRender(immediate: true);
                ScheduleMaterialThumbnailsRender(immediate: false);
            };
            _swatchButtons.Add(btn);
            row.Children.Add(btn);
        }
    }

    private void HighlightActiveSwatch()
    {
        foreach (var btn in _swatchButtons)
        {
            bool active = btn.Tag is string h && string.Equals(h, _selectedColorHex, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = active
                ? new SolidColorBrush(Colors.White)
                : new SolidColorBrush(Color.FromArgb(65, 255, 255, 255));
            btn.BorderThickness = new Thickness(active ? 2.5 : 1);
        }
        ActiveColorCaption.Text = SyncAccentToggle.IsOn
            ? $"{_selectedColorHex} · Synced with Windows accent"
            : $"{_selectedColorHex} · Custom tint";
    }

    private void BuildMaterialCards()
    {
        MaterialGrid.Items.Clear();
        _materialThumbs.Clear();

        foreach (var mat in AllMaterials)
        {
            var img = new Image { Width = 46, Height = 46, Stretch = Stretch.Uniform };
            _materialThumbs.Add((mat, img));

            if (mat == FolderMaterial.Original)
            {
                img.Source = BitmapHelper.ToWriteableBitmap(
                    _services.Renderer.RenderPreview("#0A84FF", FolderMaterial.Original, 96));
            }

            string shortName = mat switch
            {
                FolderMaterial.FrostedGlass => "Frosted",
                FolderMaterial.LiquidGlass => "Liquid",
                FolderMaterial.ClearGlass => "Clear",
                _ => MaterialParameters.DisplayName(mat)
            };

            var panel = new StackPanel { Width = 68, Padding = new Thickness(3, 6, 3, 5), Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
            panel.Children.Add(img);
            panel.Children.Add(new TextBlock
            {
                Text = shortName,
                FontSize = 10.5,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var item = new GridViewItem { Content = panel, Tag = mat, Margin = new Thickness(2), CornerRadius = new CornerRadius(10) };
            ToolTipService.SetToolTip(item, MaterialParameters.Description(mat));
            MaterialGrid.Items.Add(item);
        }
    }

    private void BuildEmojiPresets()
    {
        EmojiPresetsGrid.Items.Clear();
        foreach (var (emoji, name) in EmojiGlyphRenderer.Presets)
        {
            var btn = new Button
            {
                Content = emoji,
                Width = 36,
                Height = 36,
                Padding = new Thickness(0),
                Margin = new Thickness(2),
                CornerRadius = new CornerRadius(8),
                FontSize = 15,
                Tag = emoji
            };
            ToolTipService.SetToolTip(btn, name);
            btn.Click += (_, _) => ApplySymbolSelection(emoji);
            EmojiPresetsGrid.Items.Add(btn);
        }
    }

    private void LoadFromGlobalStyle()
    {
        _editingFolderPath = null;
        _selectedMaterial = _services.Settings.GlobalMaterial;
        _selectedParams = _services.Settings.GlobalParameters;
        _selectedColorHex = _services.EffectiveGlobalColorHex;

        _suppressUiEvents = true;
        SyncAccentToggle.IsOn = _services.Settings.SyncWithWindowsAccent;
        SelectMaterialInGrid(_selectedMaterial);
        SetSelectedColor(_selectedColorHex, true, true, true);
        LoadParamsIntoControls(_selectedParams);
        UpdateOpticsVisibility();
        UpdateTargetHeaderUi(null, isSingleFolder: false);
        _suppressUiEvents = false;
    }

    private void LoadFolderForEditing(FolderCustomization folder)
    {
        _editingFolderPath = folder.FolderPath;
        _selectedMaterial = folder.Material;
        _selectedParams = folder.Parameters;
        _selectedColorHex = folder.SyncWithAccentColor ? _services.CurrentAccentHex : folder.ColorHex;

        _suppressUiEvents = true;
        SyncAccentToggle.IsOn = folder.SyncWithAccentColor;
        SelectMaterialInGrid(_selectedMaterial);
        SetSelectedColor(_selectedColorHex, true, true, true);
        LoadParamsIntoControls(_selectedParams);
        UpdateOpticsVisibility();
        string name = System.IO.Path.GetFileName(folder.FolderPath.TrimEnd('\\'));
        if (string.IsNullOrEmpty(name)) name = folder.FolderPath;
        UpdateTargetHeaderUi(name, isSingleFolder: true);
        _suppressUiEvents = false;

        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
        RefreshFoldersListAsync();
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void ApplyLocalization()
    {
        FoldersTitleText.Text = Localizer.T("folders_title");
        FoldersSubtitleText.Text = Localizer.T("folders_subtitle");
        AddFolderHeaderBtn.Content = Localizer.T("btn_add_folder");
        RestoreAllHeaderBtn.Content = Localizer.T("btn_restore_all");
        ApplyToAllLabel.Text = Localizer.T("apply_to_all_toggle");
        ChooseTargetBtn.Content = Localizer.T("btn_choose");
        ChooseFolderMenuItem.Text = Localizer.T("btn_choose_folder");
        ChooseAppMenuItem.Text = Localizer.T("btn_choose_app");
        ChoosePhotoMenuItem.Text = Localizer.T("btn_choose_photo");
        RestoreTargetBtn.Content = Localizer.T("btn_revert");
        MyFoldersEyebrow.Text = Localizer.T("folders_my_folders");
        EmptyFoldersTitle.Text = Localizer.T("folders_empty_title");
        EmptyFoldersDesc.Text = Localizer.T("folders_empty_desc");
        BgLightBtn.Content = Localizer.T("folders_light");
        BgDarkBtn.Content = Localizer.T("folders_dark");
        BgGradientBtn.Content = Localizer.T("folders_wallpaper");
        PreviewOriginalLabel.Text = Localizer.T("folders_original");
        ColorSectionLabel.Text = Localizer.T("folders_color");
        AccentSyncLabel.Text = Localizer.T("folders_accent_sync");
        StyleSectionLabel.Text = Localizer.T("folders_style");
        FilesInsideTitle.Text = Localizer.T("folders_files_inside");
        FilesInsideDesc.Text = Localizer.T("folders_files_inside_desc");
        OverlaySectionLabel.Text = Localizer.T("folders_overlay");
        OverlayNoneBtn.Content = Localizer.T("folders_none");
        OverlaySymbolBtn.Content = Localizer.T("folders_symbol");
        OverlayPhotoBtn.Content = Localizer.T("folders_photo");
        OpticsExpander.Header = Localizer.T("folders_optics");
        UseEmojiBtn.Content = Localizer.T("btn_use");
        ChoosePhotoBtn.Content = Localizer.T("folders_choose_photo_btn");
        ClearPhotoBtn.Content = Localizer.T("btn_clear");
        OptTranslucencyLabel.Text = Localizer.T("opt_translucency");
        OptRefractionLabel.Text = Localizer.T("opt_refraction");
        OptSpecularLabel.Text = Localizer.T("opt_specular");
        OptFrostLabel.Text = Localizer.T("opt_frost");
        OptAberrationLabel.Text = Localizer.T("opt_aberration");
        ResetOpticsBtn.Content = Localizer.T("folders_reset_optics");
        UpdateTargetHeaderUi(
            _editingFolderPath is null ? null : System.IO.Path.GetFileName(_editingFolderPath.TrimEnd('\\')),
            _editingFolderPath is not null);
    }

    private void UpdateTargetHeaderUi(string? folderName, bool isSingleFolder)
    {
        bool applyAll = ApplyToAllToggle.IsOn;

        if (isSingleFolder && !string.IsNullOrWhiteSpace(folderName))
        {
            EditingTargetLabel.Text = folderName;
            ClearTargetBtn.Visibility = Visibility.Visible;
            RestoreTargetBtn.Visibility = Visibility.Visible;
        }
        else
        {
            EditingTargetLabel.Text = Localizer.T("folders_preset_label");
            ClearTargetBtn.Visibility = Visibility.Collapsed;
            RestoreTargetBtn.Visibility = Visibility.Collapsed;
        }

        if (applyAll)
        {
            PrimaryApplyBtn.Content = Localizer.T("btn_apply_all");
            int fc = Math.Max(_services.Settings.Folders.Count, AppServices.GetUserDesktopFolders().Count);
            int sc = Enum.GetValues<SystemIconTarget>().Length;
            int ac = _services.Settings.EnableThirdPartyAppIconsBeta ? _services.Settings.AppShortcuts.Count : 0;
            string appsPart = ac > 0 ? $" · {ac} app(s)" : "";
            ActionScopeCaption.Text = Localizer.T("folders_scope_all", fc, sc, appsPart);
        }
        else if (isSingleFolder && !string.IsNullOrWhiteSpace(folderName))
        {
            PrimaryApplyBtn.Content = Localizer.T("folders_apply_to_target", folderName);
            ActionScopeCaption.Text = Localizer.T("folders_scope_one", folderName);
        }
        else
        {
            PrimaryApplyBtn.Content = Localizer.T("folders_apply_pick");
            ActionScopeCaption.Text = Localizer.T("folders_scope_pick");
        }
    }

    private void SelectMaterialInGrid(FolderMaterial mat)
    {
        foreach (var obj in MaterialGrid.Items)
        {
            if (obj is GridViewItem gvi && gvi.Tag is FolderMaterial m && m == mat)
            {
                MaterialGrid.SelectedItem = gvi;
                break;
            }
        }
        SelectedMaterialDesc.Text = MaterialParameters.DisplayName(mat);
    }

    private void LoadParamsIntoControls(MaterialParameters p)
    {
        FilesInsideToggle.IsOn = p.ShowInnerSheet;
        TranslucencySlider.Value = Math.Round(p.Translucency * 100);
        RefractionSlider.Value = Math.Round(p.Refraction * 100);
        SpecularSlider.Value = Math.Round(p.SpecularIntensity * 100);
        FrostSlider.Value = Math.Round(p.FrostBlur * 100);
        AberrationSlider.Value = Math.Round(p.Aberration * 100);
        UpdateOpticsReadouts();

        bool hasPhoto = !string.IsNullOrWhiteSpace(p.CustomImagePath) && File.Exists(p.CustomImagePath);
        bool hasSymbol = !hasPhoto && !string.IsNullOrWhiteSpace(p.EmojiGlyph);
        SetOverlaySegment(hasPhoto ? "photo" : (hasSymbol ? "symbol" : "none"));
        CustomEmojiBox.Text = p.EmojiGlyph ?? string.Empty;
        UpdateCustomPhotoUi();
    }

    private void SetOverlaySegment(string mode)
    {
        OverlayNoneBtn.IsChecked = mode == "none";
        OverlaySymbolBtn.IsChecked = mode == "symbol";
        OverlayPhotoBtn.IsChecked = mode == "photo";

        SymbolPickerPanel.Visibility = mode == "symbol" ? Visibility.Visible : Visibility.Collapsed;
        PhotoPickerPanel.Visibility = mode == "photo" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateOpticsReadouts()
    {
        TranslucencyVal.Text = $"{(int)Math.Round(TranslucencySlider.Value)}%";
        RefractionVal.Text = $"{(int)Math.Round(RefractionSlider.Value)}%";
        SpecularVal.Text = $"{(int)Math.Round(SpecularSlider.Value)}%";
        FrostVal.Text = $"{(int)Math.Round(FrostSlider.Value)}%";
        AberrationVal.Text = $"{(int)Math.Round(AberrationSlider.Value)}%";
    }

    private void UpdateOpticsVisibility()
    {
        bool isGlass = MaterialParameters.IsGlassMaterial(_selectedMaterial);
        OpticsExpander.Visibility = isGlass ? Visibility.Visible : Visibility.Collapsed;
        FilesInsideToggle.IsEnabled = _selectedMaterial != FolderMaterial.Original;
    }

    private void UpdateCustomPhotoUi()
    {
        bool hasPhoto = !string.IsNullOrWhiteSpace(_selectedParams.CustomImagePath) && File.Exists(_selectedParams.CustomImagePath);
        ClearPhotoBtn.Visibility = hasPhoto ? Visibility.Visible : Visibility.Collapsed;
        CustomPhotoLabel.Text = hasPhoto ? $"Selected: {System.IO.Path.GetFileName(_selectedParams.CustomImagePath)}" : "No photo selected";
    }

    private void SetSelectedColor(string hex, bool updateHexBox, bool updateRgb, bool updatePicker)
    {
        if (!ColorMath.TryParseHex(hex, out byte r, out byte g, out byte b)) return;
        _selectedColorHex = ColorMath.ToHex(r, g, b);
        var winColor = Color.FromArgb(255, r, g, b);

        SelectedColorSwatch.Background = new SolidColorBrush(winColor);
        TargetDot.Fill = new SolidColorBrush(winColor);
        HighlightActiveSwatch();

        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        if (updateHexBox) HexInput.Text = _selectedColorHex;
        if (updateRgb)
        {
            RgbRBox.Value = r;
            RgbGBox.Value = g;
            RgbBBox.Value = b;
        }
        if (updatePicker) NativeColorPicker.Color = winColor;
        _suppressUiEvents = prev;
    }

    private void FlushGlobalDraft()
    {
        _services.Settings.GlobalColorHex = _selectedColorHex;
        if (_selectedMaterial != FolderMaterial.Original)
        {
            _services.Settings.GlobalMaterial = _selectedMaterial;
            _services.Settings.GlobalParameters = _selectedParams;
        }
        _services.Settings.SyncWithWindowsAccent = SyncAccentToggle.IsOn;
        _services.SaveSettingsQuiet();
    }

    private void SchedulePersistDraft()
    {
        if (_editingFolderPath is not null) return;
        _saveDebounceTimer ??= CreateTimer(320, () => { if (_editingFolderPath is null) FlushGlobalDraft(); });
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void SchedulePreviewRender(bool immediate)
    {
        if (!string.IsNullOrWhiteSpace(_selectedParams.CustomImagePath) && File.Exists(_selectedParams.CustomImagePath))
            PreviewCustomLabel.Text = System.IO.Path.GetFileName(_selectedParams.CustomImagePath);
        else if (_selectedMaterial == FolderMaterial.Original)
            PreviewCustomLabel.Text = "Original Win11";
        else
            PreviewCustomLabel.Text = $"{MaterialParameters.DisplayName(_selectedMaterial)} · {_selectedColorHex}{(string.IsNullOrWhiteSpace(_selectedParams.EmojiGlyph) ? "" : $" · {_selectedParams.EmojiGlyph}")}";

        if (immediate)
        {
            _previewDebounceTimer?.Stop();
            StartPreviewRenderAsync();
            return;
        }
        _previewDebounceTimer ??= CreateTimer(40, StartPreviewRenderAsync);
        _previewDebounceTimer.Stop();
        _previewDebounceTimer.Start();
    }

    private void StartPreviewRenderAsync()
    {
        int version = Interlocked.Increment(ref _previewVersion);
        string color = _selectedColorHex;
        var mat = _selectedMaterial;
        var matParams = _selectedParams;

        Task.Run(() =>
        {
            var master = _services.Renderer.RenderMaster512(color, mat, matParams);
            if (version != Volatile.Read(ref _previewVersion)) return;
            var r256 = SystemFolderAssetProvider.ResizeBilinear(master, 256, 256);
            if (version != Volatile.Read(ref _previewVersion)) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pageActive || version != Volatile.Read(ref _previewVersion)) return;
                PreviewCustomImg.Source = BitmapHelper.ToWriteableBitmap(r256);
            });
        });
    }

    private void ScheduleMaterialThumbnailsRender(bool immediate)
    {
        if (immediate)
        {
            _thumbsDebounceTimer?.Stop();
            StartMaterialThumbnailsRenderAsync();
            return;
        }
        _thumbsDebounceTimer ??= CreateTimer(160, StartMaterialThumbnailsRenderAsync);
        _thumbsDebounceTimer.Stop();
        _thumbsDebounceTimer.Start();
    }

    private void StartMaterialThumbnailsRenderAsync()
    {
        int version = Interlocked.Increment(ref _thumbsVersion);
        string color = _selectedColorHex;
        var selectedMat = _selectedMaterial;
        var selectedParams = _selectedParams;
        var targets = _materialThumbs.Where(t => t.Material != FolderMaterial.Original).ToList();

        Task.Run(() =>
        {
            var rendered = new List<(Image Img, RawImage PixelData)>(targets.Count);
            foreach (var (mat, img) in targets)
            {
                if (version != Volatile.Read(ref _thumbsVersion)) return;
                var p = (mat == selectedMat ? selectedParams : MaterialParameters.DefaultFor(mat)) with
                {
                    CustomImagePath = null,
                    EmojiGlyph = selectedParams.EmojiGlyph,
                    ShowInnerSheet = selectedParams.ShowInnerSheet
                };
                rendered.Add((img, _services.Renderer.RenderPreview(color, mat, 96, p)));
            }
            if (version != Volatile.Read(ref _thumbsVersion)) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pageActive || version != Volatile.Read(ref _thumbsVersion)) return;
                foreach (var (img, data) in rendered) img.Source = BitmapHelper.ToWriteableBitmap(data);
            });
        });
    }

    private void RefreshFoldersListAsync()
    {
        var snapshot = _services.Settings.Folders.ToList();
        string accentHex = _services.CurrentAccentHex;
        string? editing = _editingFolderPath;

        if (editing is null || ApplyToAllToggle.IsOn)
            UpdateTargetHeaderUi(editing is null ? null : System.IO.Path.GetFileName(editing.TrimEnd('\\')), editing is not null);
        EmptyFoldersPanel.Visibility = snapshot.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        Task.Run(() =>
        {
            var items = snapshot.Select(f =>
            {
                string color = f.SyncWithAccentColor ? accentHex : f.ColorHex;
                var thumb = _services.Renderer.RenderPreview(color, f.Material, 64, f.Parameters);
                bool exists = Directory.Exists(f.FolderPath);
                return (Folder: f, Color: color, Thumb: thumb, Exists: exists);
            }).ToList();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pageActive) return;
                FoldersListPanel.Children.Clear();
                EmptyFoldersPanel.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

                foreach (var entry in items)
                {
                    var folder = entry.Folder;
                    string displayName = System.IO.Path.GetFileName(folder.FolderPath.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(displayName)) displayName = folder.FolderPath;

                    var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var thumbImg = new Image { Width = 42, Height = 42, Stretch = Stretch.Uniform, Source = BitmapHelper.ToWriteableBitmap(entry.Thumb) };
                    grid.Children.Add(thumbImg);

                    var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                    var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    titleRow.Children.Add(new TextBlock { Text = displayName, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    titleRow.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = BitmapHelper.BrushFromHex(entry.Color), VerticalAlignment = VerticalAlignment.Center });
                    string tag = !string.IsNullOrWhiteSpace(folder.Parameters.CustomImagePath)
                        ? Localizer.T("folders_photo")
                        : $"{MaterialParameters.DisplayName(folder.Material)}{(string.IsNullOrWhiteSpace(folder.Parameters.EmojiGlyph) ? "" : $" · {folder.Parameters.EmojiGlyph}")}";
                    titleRow.Children.Add(new TextBlock { Text = tag, FontSize = 11.5, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"], VerticalAlignment = VerticalAlignment.Center });
                    if (!entry.Exists)
                        titleRow.Children.Add(new TextBlock { Text = Localizer.T("btn_missing"), FontSize = 11.5, Foreground = new SolidColorBrush(Colors.OrangeRed), VerticalAlignment = VerticalAlignment.Center });
                    info.Children.Add(titleRow);
                    info.Children.Add(new TextBlock { Text = folder.FolderPath, FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"], TextTrimming = TextTrimming.CharacterEllipsis });
                    Grid.SetColumn(info, 1);
                    grid.Children.Add(info);

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    var editBtn = new Button { Content = Localizer.T("btn_edit"), CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 5, 12, 5) };
                    editBtn.Click += (_, _) => LoadFolderForEditing(folder);
                    actions.Children.Add(editBtn);

                    if (entry.Exists)
                    {
                        var openBtn = new Button { Content = Localizer.T("btn_open"), CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                        openBtn.Click += (_, _) =>
                        {
                            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder.FolderPath}\"") { UseShellExecute = true }); }
                            catch { }
                        };
                        actions.Children.Add(openBtn);
                    }

                    var revertBtn = new Button { Content = Localizer.T("btn_revert"), CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                    revertBtn.Click += async (_, _) =>
                    {
                        if (_isBusy) return;
                        SetBusy(true);
                        try
                        {
                            var res = await _services.RestoreFolderAsync(folder.FolderPath);
                            if (string.Equals(_editingFolderPath, folder.FolderPath, StringComparison.OrdinalIgnoreCase))
                            {
                                LoadFromGlobalStyle();
                                SchedulePreviewRender(immediate: true);
                            }
                            _services.RaiseStatus(res.Message);
                            RefreshFoldersListAsync();
                        }
                        finally { SetBusy(false); }
                    };
                    actions.Children.Add(revertBtn);

                    if (_isCompactRows)
                    {
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        Grid.SetColumn(actions, 0);
                        Grid.SetColumnSpan(actions, 2);
                        Grid.SetRow(actions, 1);
                    }
                    else
                    {
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        Grid.SetColumn(actions, 2);
                    }
                    grid.Children.Add(actions);

                    bool isSelected = editing is not null && string.Equals(editing, folder.FolderPath, StringComparison.OrdinalIgnoreCase);
                    FoldersListPanel.Children.Add(new Border
                    {
                        Background = (Brush)Application.Current.Resources[isSelected ? "CardBackgroundFillColorDefaultBrush" : "CardBackgroundFillColorSecondaryBrush"],
                        BorderBrush = isSelected ? (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"] : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                        BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(12, 10, 12, 10),
                        Child = grid
                    });
                }
            });
        });
    }

    #region Event Handlers

    private void OnBackdropModeChanged(object sender, RoutedEventArgs e)
    {
        BgLightBtn.IsChecked = ReferenceEquals(sender, BgLightBtn);
        BgDarkBtn.IsChecked = ReferenceEquals(sender, BgDarkBtn);
        BgGradientBtn.IsChecked = ReferenceEquals(sender, BgGradientBtn);

        if (BgLightBtn.IsChecked == true)
        {
            PreviewStage.Background = new SolidColorBrush(Color.FromArgb(255, 244, 245, 249));
            PreviewOriginalLabel.Foreground = new SolidColorBrush(Color.FromArgb(255, 86, 92, 104));
            PreviewCustomLabel.Foreground = new SolidColorBrush(Color.FromArgb(255, 24, 28, 36));
        }
        else if (BgGradientBtn.IsChecked == true)
        {
            PreviewStage.Background = new ImageBrush { ImageSource = BitmapHelper.ToWriteableBitmap(BuildPatternedWallpaper(640, 260)), Stretch = Stretch.UniformToFill };
            PreviewOriginalLabel.Foreground = new SolidColorBrush(Colors.White);
            PreviewCustomLabel.Foreground = new SolidColorBrush(Colors.White);
        }
        else
        {
            PreviewStage.Background = new SolidColorBrush(Color.FromArgb(255, 23, 25, 33));
            PreviewOriginalLabel.Foreground = new SolidColorBrush(Color.FromArgb(255, 184, 190, 201));
            PreviewCustomLabel.Foreground = new SolidColorBrush(Color.FromArgb(255, 240, 243, 248));
        }
    }

    private void OnOverlayModeChanged(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, OverlayNoneBtn))
        {
            SetOverlaySegment("none");
            _selectedParams = _selectedParams with { EmojiGlyph = null, CustomImagePath = null };
            CustomEmojiBox.Text = string.Empty;
            UpdateCustomPhotoUi();
            SchedulePersistDraft();
            SchedulePreviewRender(immediate: true);
            ScheduleMaterialThumbnailsRender(immediate: false);
        }
        else if (ReferenceEquals(sender, OverlaySymbolBtn))
        {
            SetOverlaySegment("symbol");
            if (!string.IsNullOrWhiteSpace(_selectedParams.CustomImagePath))
            {
                _selectedParams = _selectedParams with { CustomImagePath = null };
                UpdateCustomPhotoUi();
                SchedulePreviewRender(immediate: true);
            }
        }
        else if (ReferenceEquals(sender, OverlayPhotoBtn))
        {
            SetOverlaySegment("photo");
        }
    }

    private void ApplySymbolSelection(string? glyph)
    {
        string? clean = null;
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            // P2 FIX #16: Keep full first grapheme cluster (supports ZWJ, skin tones, flags, VS16!)
            var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(glyph.Trim());
            if (enumerator.MoveNext()) clean = enumerator.GetTextElement();
        }
        _selectedParams = _selectedParams with { EmojiGlyph = clean, CustomImagePath = null };
        CustomEmojiBox.Text = clean ?? string.Empty;
        UpdateCustomPhotoUi();
        SetOverlaySegment(clean is null ? "none" : "symbol");
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnApplyCustomEmojiTextClicked(object sender, RoutedEventArgs e) => ApplySymbolSelection(CustomEmojiBox.Text);

    private async void OnChooseCustomPhotoClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is null) return;
        string? path = await FolderPickerHelper.PickImageAsync(App.MainWindowInstance);
        if (string.IsNullOrWhiteSpace(path)) return;

        _selectedParams = _selectedParams with { CustomImagePath = path, EmojiGlyph = null };
        CustomEmojiBox.Text = string.Empty;
        SetOverlaySegment("photo");
        UpdateCustomPhotoUi();
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
    }

    private void OnClearCustomPhotoClicked(object sender, RoutedEventArgs e)
    {
        _selectedParams = _selectedParams with { CustomImagePath = null };
        UpdateCustomPhotoUi();
        SetOverlaySegment("none");
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
    }

    private void OnMaterialSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        if (MaterialGrid.SelectedItem is not GridViewItem gvi || gvi.Tag is not FolderMaterial mat)
        {
            _suppressUiEvents = true;
            SelectMaterialInGrid(_selectedMaterial);
            _suppressUiEvents = false;
            return;
        }
        if (mat == _selectedMaterial) return;

        _selectedMaterial = mat;
        _selectedParams = MaterialParameters.DefaultFor(mat) with
        {
            ShowInnerSheet = _selectedParams.ShowInnerSheet,
            EmojiGlyph = _selectedParams.EmojiGlyph,
            CustomImagePath = _selectedParams.CustomImagePath
        };
        SelectedMaterialDesc.Text = MaterialParameters.DisplayName(mat);

        _suppressUiEvents = true;
        LoadParamsIntoControls(_selectedParams);
        UpdateOpticsVisibility();
        _suppressUiEvents = false;

        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
    }

    private void OnFilesInsideToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        _selectedParams = _selectedParams with { ShowInnerSheet = FilesInsideToggle.IsOn };
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnSyncAccentToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        if (SyncAccentToggle.IsOn) SetSelectedColor(_services.CurrentAccentHex, true, true, true);
        else HighlightActiveSwatch();
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnHexInputChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        string cleaned = HexInput.Text.Trim().TrimStart('#');
        if (cleaned.Length != 6) return;
        if (ColorMath.TryParseHex(cleaned, out byte r, out byte g, out byte b))
        {
            _suppressUiEvents = true; SyncAccentToggle.IsOn = false; _suppressUiEvents = false;
            SetSelectedColor(ColorMath.ToHex(r, g, b), false, true, true);
            SchedulePersistDraft(); SchedulePreviewRender(immediate: true); ScheduleMaterialThumbnailsRender(immediate: false);
        }
    }

    private void OnHexInputCommitted(object sender, RoutedEventArgs e) => CommitHexInput();
    private void OnHexInputKeyDown(object sender, KeyRoutedEventArgs e) { if (e.Key == VirtualKey.Enter) CommitHexInput(); }

    private void CommitHexInput()
    {
        if (!_isReady || _suppressUiEvents) return;
        if (ColorMath.TryParseHex(HexInput.Text, out byte r, out byte g, out byte b))
        {
            _suppressUiEvents = true; SyncAccentToggle.IsOn = false; _suppressUiEvents = false;
            SetSelectedColor(ColorMath.ToHex(r, g, b), true, true, true);
            SchedulePersistDraft(); SchedulePreviewRender(immediate: true); ScheduleMaterialThumbnailsRender(immediate: false);
        }
        else { _suppressUiEvents = true; HexInput.Text = _selectedColorHex; _suppressUiEvents = false; }
    }

    private void OnColorPickerChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (!_isReady || _suppressUiEvents) return;
        _suppressUiEvents = true; SyncAccentToggle.IsOn = false; _suppressUiEvents = false;
        SetSelectedColor(BitmapHelper.ToHex(args.NewColor), true, true, false);
        SchedulePersistDraft(); SchedulePreviewRender(immediate: false); ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnRgbChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_isReady || _suppressUiEvents) return;
        if (double.IsNaN(RgbRBox.Value) || double.IsNaN(RgbGBox.Value) || double.IsNaN(RgbBBox.Value)) return;
        byte r = (byte)Math.Clamp((int)Math.Round(RgbRBox.Value), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(RgbGBox.Value), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(RgbBBox.Value), 0, 255);
        _suppressUiEvents = true; SyncAccentToggle.IsOn = false; _suppressUiEvents = false;
        SetSelectedColor(ColorMath.ToHex(r, g, b), true, false, true);
        SchedulePersistDraft(); SchedulePreviewRender(immediate: false); ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnOpticsSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        UpdateOpticsReadouts();
        _selectedParams = _selectedParams with
        {
            Translucency = TranslucencySlider.Value / 100.0,
            Refraction = RefractionSlider.Value / 100.0,
            SpecularIntensity = SpecularSlider.Value / 100.0,
            FrostBlur = FrostSlider.Value / 100.0,
            Aberration = AberrationSlider.Value / 100.0
        };
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: false);
    }

    private void OnResetOpticsClicked(object sender, RoutedEventArgs e)
    {
        _selectedParams = MaterialParameters.DefaultFor(_selectedMaterial) with
        {
            ShowInnerSheet = _selectedParams.ShowInnerSheet,
            EmojiGlyph = _selectedParams.EmojiGlyph,
            CustomImagePath = _selectedParams.CustomImagePath
        };
        _suppressUiEvents = true; LoadParamsIntoControls(_selectedParams); _suppressUiEvents = false;
        SchedulePersistDraft(); SchedulePreviewRender(immediate: true);
    }

    private void OnSwitchToGlobalClicked(object sender, RoutedEventArgs e)
    {
        LoadFromGlobalStyle();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
        RefreshFoldersListAsync();
    }

    private void OnRefreshExplorerClicked(object sender, RoutedEventArgs e)
    {
        Task.Run(() => _services.RefreshAllExplorerViews());
        _services.RaiseStatus("Refreshed Windows Explorer & Desktop.");
    }

    private void OnApplyToAllToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        _services.Settings.ApplyToAllMode = ApplyToAllToggle.IsOn;
        _services.SaveSettingsQuiet();
        string? name = _editingFolderPath is null ? null : System.IO.Path.GetFileName(_editingFolderPath.TrimEnd('\\'));
        UpdateTargetHeaderUi(name, _editingFolderPath is not null);
    }

    private async void OnPrimaryApplyClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        if (ApplyToAllToggle.IsOn)
        {
            // P1 FIX #4: Explicit confirmation with exact counts before mass apply!
            int folderCount = AppServices.GetUserDesktopFolders()
                .Union(_services.Settings.Folders.Select(f => f.FolderPath), StringComparer.OrdinalIgnoreCase)
                .Count();
            int sysCount = Enum.GetValues<SystemIconTarget>().Length;
            int appCount = _services.Settings.EnableThirdPartyAppIconsBeta ? _services.Settings.AppShortcuts.Count : 0;

            var dialog = new ContentDialog
            {
                Title = Localizer.T("dlg_apply_all_title"),
                Content = Localizer.T("dlg_apply_all_body", folderCount, sysCount, appCount),
                PrimaryButtonText = Localizer.T("btn_apply_all"),
                CloseButtonText = Localizer.T("btn_cancel"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            SetBusy(true);
            try
            {
                var (fOk, sOk, aOk, fail) = await _services.ApplyStyleToEverythingAsync(
                    _selectedColorHex, _selectedMaterial, _selectedParams, SyncAccentToggle.IsOn);
                string appsMsg = aOk > 0 ? $", {aOk} app(s)" : "";
                if (fail == 0)
                    _services.RaiseStatus($"Applied to all: {fOk} folder(s), {sOk} system icon(s){appsMsg}.");
                else
                    _services.RaiseWarning($"Applied with {fail} error(s): {fOk} folder(s), {sOk} system icon(s){appsMsg}.");
                RefreshFoldersListAsync();
            }
            finally { SetBusy(false); }
            return;
        }

        if (_editingFolderPath is not null)
        {
            SetBusy(true);
            try
            {
                var res = await _services.AddOrApplyFolderAsync(
                    _editingFolderPath, _selectedColorHex, _selectedMaterial, _selectedParams,
                    followGlobal: false, syncWithAccent: SyncAccentToggle.IsOn);

                if (res.Success && _selectedMaterial == FolderMaterial.Original && string.IsNullOrWhiteSpace(_selectedParams.CustomImagePath) && string.IsNullOrWhiteSpace(_selectedParams.EmojiGlyph))
                {
                    LoadFromGlobalStyle();
                    SchedulePreviewRender(immediate: true);
                }
                _services.RaiseStatus(res.Message);
                RefreshFoldersListAsync();
            }
            finally { SetBusy(false); }
        }
        else
        {
            await PickAndAddFolderAsync();
        }
    }

    private async void OnChooseFolderAndApplyClicked(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) await PickAndAddFolderAsync();
    }

    private async void OnChooseAppAndApplyClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || App.MainWindowInstance is null) return;
        string? lnk = await FolderPickerHelper.PickShortcutAsync(App.MainWindowInstance);
        if (string.IsNullOrWhiteSpace(lnk)) return;

        SetBusy(true);
        try
        {
            if (!_services.Settings.EnableThirdPartyAppIconsBeta)
            {
                _services.Settings.EnableThirdPartyAppIconsBeta = true;
                _services.SaveSettingsQuiet();
            }
            var appParams = _selectedParams with { CustomImagePath = null };
            var res = await _services.ApplyAppShortcutIconAsync(lnk, _selectedColorHex, _selectedMaterial, appParams);
            _services.RaiseStatus(res.Message);
            UpdateTargetHeaderUi(_editingFolderPath is null ? null : System.IO.Path.GetFileName(_editingFolderPath.TrimEnd('\\')), _editingFolderPath is not null);
        }
        finally { SetBusy(false); }
    }

    private async void OnAddAndApplyFolderClicked(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) await PickAndAddFolderAsync();
    }

    private async Task PickAndAddFolderAsync()
    {
        if (App.MainWindowInstance is null) return;
        string? picked = await FolderPickerHelper.PickFolderAsync(App.MainWindowInstance);
        if (string.IsNullOrWhiteSpace(picked)) return;

        // P1 FIX #5: Picking a folder selects it for LIVE PREVIEW first instead of applying immediately!
        string normalized = BackupManager.NormalizePath(picked);
        var existing = _services.Settings.Folders.FirstOrDefault(f =>
            string.Equals(BackupManager.NormalizePath(f.FolderPath), normalized, StringComparison.OrdinalIgnoreCase));

        _suppressUiEvents = true;
        ApplyToAllToggle.IsOn = false;
        _suppressUiEvents = false;

        if (existing is not null)
        {
            LoadFolderForEditing(existing);
        }
        else
        {
            _editingFolderPath = normalized;
            string name = System.IO.Path.GetFileName(normalized.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) name = normalized;
            UpdateTargetHeaderUi(name, isSingleFolder: true);
            SchedulePreviewRender(immediate: true);
        }
        _services.RaiseStatus($"Selected \"{System.IO.Path.GetFileName(normalized.TrimEnd('\\'))}\" — preview your style and click Apply.", AppServices.StatusSeverity.Info);
    }

    private async void OnApplyAllFoldersOnlyClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _services.Settings.Folders.Count == 0) return;
        SetBusy(true);
        try
        {
            FlushGlobalDraft();
            var (ok, fail) = await _services.ApplyGlobalStyleToAllFoldersAsync(
                _selectedColorHex, _selectedMaterial, _selectedParams, SyncAccentToggle.IsOn);
            _services.RaiseStatus(fail == 0
                ? $"Updated {ok} folder(s). System icons were not changed."
                : $"Updated {ok} folder(s); {fail} failed.");
            RefreshFoldersListAsync();
        }
        finally { SetBusy(false); }
    }

    private async void OnRevertTargetClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _editingFolderPath is null) return;
        SetBusy(true);
        try
        {
            var res = await _services.RestoreFolderAsync(_editingFolderPath);
            LoadFromGlobalStyle();
            SchedulePreviewRender(immediate: true);
            RefreshFoldersListAsync();
            _services.RaiseStatus(res.Message);
        }
        finally { SetBusy(false); }
    }

    private async void OnRestoreAllClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dialog = new ContentDialog
        {
            Title = Localizer.T("dlg_restore_all_title"),
            Content = Localizer.T("dlg_restore_all_body"),
            PrimaryButtonText = Localizer.T("btn_restore_all"),
            CloseButtonText = Localizer.T("btn_cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            SetBusy(true);
            try
            {
                var (fOk, sOk, aOk, fail) = await _services.RestoreEverythingAsync();
                LoadFromGlobalStyle();
                SchedulePreviewRender(immediate: true);
                RefreshFoldersListAsync();
                string appsMsg = aOk > 0 ? $", {aOk} app(s)" : "";
                _services.RaiseStatus(fail == 0
                    ? $"Restored everything: {fOk} folder(s), {sOk} system icon(s){appsMsg}."
                    : $"Restored {fOk} folder(s), {sOk} system icon(s){appsMsg}; {fail} failed.");
            }
            finally { SetBusy(false); }
        }
    }

    #endregion

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        PrimaryApplyBtn.IsEnabled = !busy;
        ApplyToAllToggle.IsEnabled = !busy;
        ChooseTargetBtn.IsEnabled = !busy;
        RestoreTargetBtn.IsEnabled = !busy;
    }

    private DispatcherTimer CreateTimer(int ms, Action onTick)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); onTick(); };
        return t;
    }

    private static RawImage BuildPatternedWallpaper(int w, int h)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float ny = (float)y / h;
            for (int x = 0; x < w; x++)
            {
                float nx = (float)x / w;
                float wave1 = MathF.Exp(-MathF.Pow((ny - (0.35f + 0.16f * MathF.Sin(nx * 5.2f))) / 0.18f, 2f));
                float wave2 = MathF.Exp(-MathF.Pow((ny - (0.70f + 0.14f * MathF.Cos(nx * 4.5f + 0.8f))) / 0.15f, 2f));
                float grid = ((x % 32) == 0 || (y % 32) == 0) ? 0.12f : 0f;
                int i = (y * w + x) * 4;
                bgra[i] = (byte)Math.Clamp((int)((0.24f + wave1 * 0.56f + wave2 * 0.65f + grid) * 255f), 0, 255);
                bgra[i + 1] = (byte)Math.Clamp((int)((0.11f + wave1 * 0.24f + wave2 * 0.68f + grid) * 255f), 0, 255);
                bgra[i + 2] = (byte)Math.Clamp((int)((0.08f + wave1 * 0.82f + wave2 * 0.18f + grid) * 255f), 0, 255);
                bgra[i + 3] = 255;
            }
        }
        return new RawImage(w, h, bgra);
    }
}
