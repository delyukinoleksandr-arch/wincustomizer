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
using WindowsCustomizer.Core.Integration;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Rendering;

namespace WindowsCustomizer.App.Views;

public sealed partial class IconsPage : Page
{
    private static readonly string[] PresetRow1 = ["#0078D4", "#3B82F6", "#06B6D4", "#10B981", "#84CC16", "#F59E0B", "#EF4444"];
    private static readonly string[] PresetRow2 = ["#EC4899", "#A855F7", "#6366F1", "#64748B", "#334155", "#1E293B", "#EAECEF"];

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

    private string _selectedColorHex = "#0078D4";
    private FolderMaterial _selectedMaterial = FolderMaterial.LiquidGlass;
    private MaterialParameters _selectedParams = MaterialParameters.DefaultFor(FolderMaterial.LiquidGlass);
    private string? _editingFolderPath;

    private readonly List<(FolderMaterial Material, Image Thumbnail)> _materialThumbs = new();

    // Async latest-wins rendering coordination (eliminates ALL UI thread freezes!)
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

        // Wire input events AFTER InitializeComponent & initial value assignment
        // so WinUI 3 never fires premature callbacks while constructing NumberBox / Slider controls.
        MaterialGrid.SelectionChanged += OnMaterialSelectionChanged;
        SyncAccentToggle.Toggled += OnSyncAccentToggled;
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
        InnerSheetToggle.Toggled += OnInnerSheetToggled;
        InnerSheetGlobalToggle.Toggled += OnInnerSheetGlobalToggled;
        EnableAppsBetaToggle.Toggled += OnAppsBetaToggled;

        _isReady = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    private bool _isNarrowStudio;
    private bool _isCompactRows;

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        bool narrowHeader = w < 660;
        if (narrowHeader)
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
                InspectorCol.Width = new GridLength(340);
                Grid.SetColumn(InspectorPanel, 1);
                Grid.SetRow(InspectorPanel, 0);
            }
        }

        bool narrowTabs = w < 580;
        if (narrowTabs)
        {
            TabRefreshCol.Width = new GridLength(0);
            Grid.SetColumn(RefreshExplorerBtn, 0);
            Grid.SetRow(RefreshExplorerBtn, 1);
            RefreshExplorerBtn.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            TabRefreshCol.Width = GridLength.Auto;
            Grid.SetColumn(RefreshExplorerBtn, 1);
            Grid.SetRow(RefreshExplorerBtn, 0);
            RefreshExplorerBtn.HorizontalAlignment = HorizontalAlignment.Right;
        }

        bool compactRows = w < 680;
        if (compactRows != _isCompactRows)
        {
            _isCompactRows = compactRows;
            if (_pageActive)
            {
                if (FoldersSectionPanel.Visibility == Visibility.Visible) RefreshFoldersListAsync();
                if (SystemSectionPanel.Visibility == Visibility.Visible) RefreshSystemIconsListAsync();
                if (AppsSectionPanel.Visibility == Visibility.Visible && _services.Settings.EnableThirdPartyAppIconsBeta) RefreshAppsListAsync(rescanDesktop: false);
            }
        }
    }

    private Border BuildResponsiveCard(UIElement iconsSlot, UIElement infoSlot, UIElement actionsSlot, bool isSelected = false)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(iconsSlot);
        Grid.SetColumn(infoSlot as FrameworkElement, 1);
        grid.Children.Add(infoSlot);

        if (_isCompactRows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(actionsSlot as FrameworkElement, 0);
            Grid.SetColumnSpan(actionsSlot as FrameworkElement, 2);
            Grid.SetRow(actionsSlot as FrameworkElement, 1);
            if (actionsSlot is FrameworkElement fe) fe.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(actionsSlot as FrameworkElement, 2);
            if (actionsSlot is FrameworkElement fe) fe.HorizontalAlignment = HorizontalAlignment.Right;
        }
        grid.Children.Add(actionsSlot);

        return new Border
        {
            Background = (Brush)Application.Current.Resources[isSelected
                ? "CardBackgroundFillColorDefaultBrush"
                : "CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = isSelected
                ? (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]
                : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Child = grid
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _pageActive = true;
        _services.AccentColorChanged += OnAccentChanged;
        AccentSubLabel.Text = $"System accent: {_services.CurrentAccentHex.ToUpperInvariant()}";

        // Set static original preview immediately (0ms cached 256px bitmap)
        PreviewOriginalImg.Source = BitmapHelper.ToWriteableBitmap(
            _services.Renderer.RenderPreview(_selectedColorHex, FolderMaterial.Original, 256));

        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: true);
        RefreshFoldersListAsync();
        ConsumePendingFolderFromContextMenu();
    }

    public void ConsumePendingFolderFromContextMenu()
    {
        string? pending = MainWindow.PendingFolderToCustomize;
        if (string.IsNullOrWhiteSpace(pending) || !Directory.Exists(pending)) return;
        MainWindow.PendingFolderToCustomize = null;

        var existing = _services.Settings.Folders.FirstOrDefault(f =>
            string.Equals(Core.Storage.BackupManager.NormalizePath(f.FolderPath), Core.Storage.BackupManager.NormalizePath(pending), StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            LoadFolderForEditing(existing);
        }
        else
        {
            _editingFolderPath = pending;
            string name = System.IO.Path.GetFileName(pending.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) name = pending;
            EditingTargetLabel.Text = $"Context menu: editing \"{name}\"";
            ApplySelectedBtn.Content = $"Apply to \"{name}\"";
            SchedulePreviewRender(immediate: true);
        }
        _services.RaiseStatus($"Ready to customize: {System.IO.Path.GetFileName(pending.TrimEnd('\\'))}");
    }

    private void BuildEmojiPresets()
    {
        EmojiPresetsGrid.Items.Clear();
        foreach (var (emoji, name) in EmojiGlyphRenderer.Presets)
        {
            var btn = new Button
            {
                Content = emoji,
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                Margin = new Thickness(2),
                CornerRadius = new CornerRadius(7),
                FontSize = 15,
                Tag = emoji
            };
            ToolTipService.SetToolTip(btn, name);
            btn.Click += (_, _) => SetEmojiGlyph(emoji);
            EmojiPresetsGrid.Items.Add(btn);
        }
    }

    private void SetEmojiGlyph(string? glyph)
    {
        string? clean = string.IsNullOrWhiteSpace(glyph) ? null : glyph.Trim();
        _selectedParams = _selectedParams with { EmojiGlyph = clean, CustomImagePath = clean is not null ? null : _selectedParams.CustomImagePath };
        CustomEmojiBox.Text = clean ?? string.Empty;
        ClearEmojiBtn.Visibility = clean is not null ? Visibility.Visible : Visibility.Collapsed;
        UpdateCustomPhotoUi();
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void UpdateCustomPhotoUi()
    {
        bool hasPhoto = !string.IsNullOrWhiteSpace(_selectedParams.CustomImagePath) && File.Exists(_selectedParams.CustomImagePath);
        ClearPhotoBtn.Visibility = hasPhoto ? Visibility.Visible : Visibility.Collapsed;
        CustomPhotoLabel.Visibility = hasPhoto ? Visibility.Visible : Visibility.Collapsed;
        CustomPhotoLabel.Text = hasPhoto ? System.IO.Path.GetFileName(_selectedParams.CustomImagePath) : string.Empty;
    }

    private void OnApplyCustomEmojiTextClicked(object sender, RoutedEventArgs e)
    {
        SetEmojiGlyph(CustomEmojiBox.Text);
    }

    private void OnClearEmojiClicked(object sender, RoutedEventArgs e)
    {
        SetEmojiGlyph(null);
    }

    private async void OnChooseCustomPhotoClicked(object sender, RoutedEventArgs e)
    {
        var win = App.MainWindowInstance;
        if (win is null) return;
        string? path = await FolderPickerHelper.PickImageAsync(win);
        if (string.IsNullOrWhiteSpace(path)) return;

        _selectedParams = _selectedParams with { CustomImagePath = path };
        UpdateCustomPhotoUi();
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        if (SystemSectionPanel.Visibility == Visibility.Visible) RefreshSystemIconsListAsync();
        if (AppsSectionPanel.Visibility == Visibility.Visible && _services.Settings.EnableThirdPartyAppIconsBeta) RefreshAppsListAsync(rescanDesktop: false);
        _services.RaiseStatus($"Loaded photo: {System.IO.Path.GetFileName(path)}");
    }

    private void OnClearCustomPhotoClicked(object sender, RoutedEventArgs e)
    {
        _selectedParams = _selectedParams with { CustomImagePath = null };
        UpdateCustomPhotoUi();
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        if (SystemSectionPanel.Visibility == Visibility.Visible) RefreshSystemIconsListAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _pageActive = false;
        _services.AccentColorChanged -= OnAccentChanged;
        _previewDebounceTimer?.Stop();
        _thumbsDebounceTimer?.Stop();
        _saveDebounceTimer?.Stop();

        // Flush any pending draft settings cleanly when leaving page
        if (_editingFolderPath is null)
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
    }

    private void OnAccentChanged(object? sender, string newHex)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_pageActive) return;
            AccentSubLabel.Text = $"System accent: {newHex.ToUpperInvariant()}";
            if (SyncAccentToggle.IsOn)
            {
                SetSelectedColor(newHex, updateHexBox: true, updateRgb: true, updatePicker: true);
                SchedulePreviewRender(immediate: true);
                ScheduleMaterialThumbnailsRender(immediate: false);
            }
            RefreshFoldersListAsync();
        });
    }

    private void BuildSwatches()
    {
        AddSwatchButtons(SwatchesRow1, PresetRow1);
        AddSwatchButtons(SwatchesRow2, PresetRow2);
    }

    private void AddSwatchButtons(StackPanel row, string[] hexColors)
    {
        row.Spacing = 6;
        foreach (string hex in hexColors)
        {
            var btn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(15),
                Background = BitmapHelper.BrushFromHex(hex),
                BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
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
            row.Children.Add(btn);
        }
    }

    private void BuildMaterialCards()
    {
        MaterialGrid.Items.Clear();
        _materialThumbs.Clear();

        foreach (var mat in AllMaterials)
        {
            var img = new Image { Width = 62, Height = 62, Stretch = Stretch.Uniform };
            _materialThumbs.Add((mat, img));

            // Original icon is static — render once immediately (0ms)
            if (mat == FolderMaterial.Original)
            {
                img.Source = BitmapHelper.ToWriteableBitmap(
                    _services.Renderer.RenderPreview("#0078D4", FolderMaterial.Original, 96));
            }

            var panel = new StackPanel
            {
                Width = 104,
                Padding = new Thickness(6, 10, 6, 8),
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            panel.Children.Add(img);
            panel.Children.Add(new TextBlock
            {
                Text = MaterialParameters.DisplayName(mat),
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var item = new GridViewItem
            {
                Content = panel,
                Tag = mat,
                Margin = new Thickness(4),
                CornerRadius = new CornerRadius(10)
            };
            ToolTipService.SetToolTip(item, MaterialParameters.Description(mat));
            MaterialGrid.Items.Add(item);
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
        LoadParamsIntoSliders(_selectedParams);
        UpdateOpticsVisibility();
        EnableAppsBetaToggle.IsOn = _services.Settings.EnableThirdPartyAppIconsBeta;
        AppsBetaActionsPanel.Visibility = _services.Settings.EnableThirdPartyAppIconsBeta ? Visibility.Visible : Visibility.Collapsed;
        EditingTargetLabel.Text = "Editing: Global Style (applies to new folders)";
        ApplySelectedBtn.Content = "Apply to Folder…";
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
        LoadParamsIntoSliders(_selectedParams);
        UpdateOpticsVisibility();
        string name = System.IO.Path.GetFileName(folder.FolderPath.TrimEnd('\\'));
        EditingTargetLabel.Text = $"Editing folder: {name}";
        ApplySelectedBtn.Content = $"Apply to \"{name}\"";
        _suppressUiEvents = false;

        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
        RefreshFoldersListAsync();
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
        SelectedMaterialDesc.Text = MaterialParameters.Description(mat);
    }

    private void LoadParamsIntoSliders(MaterialParameters p)
    {
        TranslucencySlider.Value = Math.Round(p.Translucency * 100);
        RefractionSlider.Value = Math.Round(p.Refraction * 100);
        SpecularSlider.Value = Math.Round(p.SpecularIntensity * 100);
        FrostSlider.Value = Math.Round(p.FrostBlur * 100);
        AberrationSlider.Value = Math.Round(p.Aberration * 100);
        InnerSheetToggle.IsOn = p.ShowInnerSheet;
        InnerSheetGlobalToggle.IsOn = p.ShowInnerSheet;
        CustomEmojiBox.Text = p.EmojiGlyph ?? string.Empty;
        ClearEmojiBtn.Visibility = string.IsNullOrWhiteSpace(p.EmojiGlyph) ? Visibility.Collapsed : Visibility.Visible;
        UpdateCustomPhotoUi();
        UpdateOpticsReadouts();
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
        bool isOriginal = _selectedMaterial == FolderMaterial.Original;
        GlassSlidersPanel.Visibility = isGlass ? Visibility.Visible : Visibility.Collapsed;
        InnerSheetGlobalToggle.Visibility = (!isGlass && !isOriginal) ? Visibility.Visible : Visibility.Collapsed;
        OpticsHintText.Visibility = isGlass ? Visibility.Collapsed : Visibility.Visible;
        OpticsHintText.Text = isOriginal
            ? "Original Windows 11 folder — switch to any material to customize color or files inside."
            : "Toggle \"Show files inside folder\" above, or pick a Glass material for refraction & blur.";
    }

    private void SetSelectedColor(string hex, bool updateHexBox, bool updateRgb, bool updatePicker)
    {
        if (!ColorMath.TryParseHex(hex, out byte r, out byte g, out byte b)) return;
        _selectedColorHex = ColorMath.ToHex(r, g, b);
        var winColor = Color.FromArgb(255, r, g, b);

        SelectedColorSwatch.Background = new SolidColorBrush(winColor);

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

    private void SchedulePersistDraft()
    {
        if (_editingFolderPath is not null) return;
        _saveDebounceTimer ??= CreateTimer(320, () =>
        {
            if (_editingFolderPath is not null) return;
            _services.Settings.GlobalColorHex = _selectedColorHex;
            if (_selectedMaterial != FolderMaterial.Original)
            {
                _services.Settings.GlobalMaterial = _selectedMaterial;
                _services.Settings.GlobalParameters = _selectedParams;
            }
            _services.Settings.SyncWithWindowsAccent = SyncAccentToggle.IsOn;
            _services.SaveSettingsQuiet();
        });
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void SchedulePreviewRender(bool immediate)
    {
        PreviewCustomLabel.Text = _selectedMaterial == FolderMaterial.Original
            ? "Original Windows 11"
            : $"{MaterialParameters.DisplayName(_selectedMaterial)} · {_selectedColorHex}";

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
            var r64 = SystemFolderAssetProvider.ResizeBilinear(master, 64, 64);
            var r48 = SystemFolderAssetProvider.ResizeBilinear(master, 48, 48);
            var r32 = SystemFolderAssetProvider.ResizeBilinear(master, 32, 32);
            var r24 = SystemFolderAssetProvider.ResizeBilinear(master, 24, 24);
            var r16 = SystemFolderAssetProvider.ResizeBilinear(master, 16, 16);

            if (version != Volatile.Read(ref _previewVersion)) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pageActive || version != Volatile.Read(ref _previewVersion)) return;
                PreviewCustomImg.Source = BitmapHelper.ToWriteableBitmap(r256);
                Size64Img.Source = BitmapHelper.ToWriteableBitmap(r64);
                Size48Img.Source = BitmapHelper.ToWriteableBitmap(r48);
                Size32Img.Source = BitmapHelper.ToWriteableBitmap(r32);
                Size24Img.Source = BitmapHelper.ToWriteableBitmap(r24);
                Size16Img.Source = BitmapHelper.ToWriteableBitmap(r16);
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
                var p = mat == selectedMat ? selectedParams : MaterialParameters.DefaultFor(mat);
                var bmp = _services.Renderer.RenderPreview(color, mat, 96, p);
                rendered.Add((img, bmp));
            }

            if (version != Volatile.Read(ref _thumbsVersion)) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pageActive || version != Volatile.Read(ref _thumbsVersion)) return;
                foreach (var (img, data) in rendered)
                {
                    img.Source = BitmapHelper.ToWriteableBitmap(data);
                }
            });
        });
    }

    private void RefreshFoldersListAsync()
    {
        var snapshot = _services.Settings.Folders.ToList();
        string accentHex = _services.CurrentAccentHex;
        string? editing = _editingFolderPath;

        EmptyFoldersPanel.Visibility = snapshot.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Pre-render folder thumbnails off the UI thread so list rebuilds are silky smooth!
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

                    var thumbImg = new Image
                    {
                        Width = 42,
                        Height = 42,
                        Stretch = Stretch.Uniform,
                        Source = BitmapHelper.ToWriteableBitmap(entry.Thumb)
                    };

                    var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                    var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    titleRow.Children.Add(new TextBlock { Text = displayName, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    titleRow.Children.Add(new Ellipse
                    {
                        Width = 10,
                        Height = 10,
                        Fill = BitmapHelper.BrushFromHex(entry.Color),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    titleRow.Children.Add(new TextBlock
                    {
                        Text = MaterialParameters.DisplayName(folder.Material),
                        FontSize = 11.5,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    if (!entry.Exists)
                    {
                        titleRow.Children.Add(new TextBlock
                        {
                            Text = "(Missing)",
                            FontSize = 11.5,
                            Foreground = new SolidColorBrush(Colors.OrangeRed),
                            VerticalAlignment = VerticalAlignment.Center
                        });
                    }
                    info.Children.Add(titleRow);
                    info.Children.Add(new TextBlock
                    {
                        Text = folder.FolderPath,
                        FontSize = 11.5,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    var editBtn = new Button { Content = "Edit", CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 5, 12, 5) };
                    editBtn.Click += (_, _) => LoadFolderForEditing(folder);
                    actions.Children.Add(editBtn);

                    if (entry.Exists)
                    {
                        var openBtn = new Button { Content = "Open", CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                        openBtn.Click += (_, _) =>
                        {
                            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder.FolderPath}\"") { UseShellExecute = true }); }
                            catch { }
                        };
                        actions.Children.Add(openBtn);
                    }

                    var restoreBtn = new Button { Content = "Restore", CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                    restoreBtn.Click += async (_, _) =>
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
                        finally
                        {
                            SetBusy(false);
                        }
                    };
                    actions.Children.Add(restoreBtn);

                    bool isSelected = editing is not null
                        && string.Equals(editing, folder.FolderPath, StringComparison.OrdinalIgnoreCase);

                    FoldersListPanel.Children.Add(BuildResponsiveCard(thumbImg, info, actions, isSelected));
                }
            });
        });
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        ApplyEverythingBtn.IsEnabled = !busy;
        ApplySelectedBtn.IsEnabled = !busy;
        ApplyAllBtn.IsEnabled = !busy;
    }

    private DispatcherTimer CreateTimer(int ms, Action onTick)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            onTick();
        };
        return t;
    }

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
            // Render a vivid high-contrast striped/orb wallpaper directly behind the preview
            // so genuine glass alpha transparency is unmistakably visible!
            PreviewStage.Background = new ImageBrush
            {
                ImageSource = BitmapHelper.ToWriteableBitmap(BuildPatternedWallpaper(640, 260)),
                Stretch = Stretch.UniformToFill
            };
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

    private static RawImage BuildPatternedWallpaper(int w, int h)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float ny = (float)y / h;
            for (int x = 0; x < w; x++)
            {
                float nx = (float)x / w;
                // Vibrant flowing macOS-style abstract bands + diagonal light wave
                float wave1 = MathF.Exp(-MathF.Pow((ny - (0.35f + 0.16f * MathF.Sin(nx * 5.2f))) / 0.18f, 2f));
                float wave2 = MathF.Exp(-MathF.Pow((ny - (0.70f + 0.14f * MathF.Cos(nx * 4.5f + 0.8f))) / 0.15f, 2f));
                float grid = ((x % 32) == 0 || (y % 32) == 0) ? 0.12f : 0f;

                float r = 0.08f + wave1 * 0.82f + wave2 * 0.18f + grid;
                float g = 0.11f + wave1 * 0.24f + wave2 * 0.68f + grid;
                float b = 0.24f + wave1 * 0.56f + wave2 * 0.65f + grid;

                int i = (y * w + x) * 4;
                bgra[i] = (byte)Math.Clamp((int)(b * 255f), 0, 255);
                bgra[i + 1] = (byte)Math.Clamp((int)(g * 255f), 0, 255);
                bgra[i + 2] = (byte)Math.Clamp((int)(r * 255f), 0, 255);
                bgra[i + 3] = 255;
            }
        }
        return new RawImage(w, h, bgra);
    }

    private void OnMaterialSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;

        // Prevent empty selection glitch when clicking an already-selected card or during layout pass
        if (MaterialGrid.SelectedItem is not GridViewItem gvi || gvi.Tag is not FolderMaterial mat)
        {
            _suppressUiEvents = true;
            SelectMaterialInGrid(_selectedMaterial);
            _suppressUiEvents = false;
            return;
        }

        if (mat == _selectedMaterial) return;

        _selectedMaterial = mat;
        // Preserve user's chosen inner-sheet toggle, emoji symbol & custom photo when switching materials!
        _selectedParams = MaterialParameters.DefaultFor(mat) with
        {
            ShowInnerSheet = _selectedParams.ShowInnerSheet,
            EmojiGlyph = _selectedParams.EmojiGlyph,
            CustomImagePath = _selectedParams.CustomImagePath
        };
        SelectedMaterialDesc.Text = MaterialParameters.Description(mat);

        _suppressUiEvents = true;
        LoadParamsIntoSliders(_selectedParams);
        UpdateOpticsVisibility();
        _suppressUiEvents = false;

        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
    }

    private void OnSyncAccentToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        if (SyncAccentToggle.IsOn)
        {
            SetSelectedColor(_services.CurrentAccentHex, true, true, true);
        }
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnHexInputChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        string cleaned = HexInput.Text.Trim().TrimStart('#');
        // Only live-apply full 6-digit hex strings so typing "#0078D4" never jumps at "#007"!
        if (cleaned.Length != 6) return;
        if (ColorMath.TryParseHex(cleaned, out byte r, out byte g, out byte b))
        {
            _suppressUiEvents = true;
            SyncAccentToggle.IsOn = false;
            _suppressUiEvents = false;
            SetSelectedColor(ColorMath.ToHex(r, g, b), updateHexBox: false, updateRgb: true, updatePicker: true);
            SchedulePersistDraft();
            SchedulePreviewRender(immediate: true);
            ScheduleMaterialThumbnailsRender(immediate: false);
        }
    }

    private void OnHexInputCommitted(object sender, RoutedEventArgs e) => CommitHexInput();

    private void OnHexInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) CommitHexInput();
    }

    private void CommitHexInput()
    {
        if (!_isReady || _suppressUiEvents) return;
        if (ColorMath.TryParseHex(HexInput.Text, out byte r, out byte g, out byte b))
        {
            _suppressUiEvents = true;
            SyncAccentToggle.IsOn = false;
            _suppressUiEvents = false;
            SetSelectedColor(ColorMath.ToHex(r, g, b), updateHexBox: true, updateRgb: true, updatePicker: true);
            SchedulePersistDraft();
            SchedulePreviewRender(immediate: true);
            ScheduleMaterialThumbnailsRender(immediate: false);
        }
        else
        {
            // Revert invalid partial input cleanly
            _suppressUiEvents = true;
            HexInput.Text = _selectedColorHex;
            _suppressUiEvents = false;
        }
    }

    private void OnColorPickerChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (!_isReady || _suppressUiEvents) return;
        _suppressUiEvents = true;
        SyncAccentToggle.IsOn = false;
        _suppressUiEvents = false;
        SetSelectedColor(BitmapHelper.ToHex(args.NewColor), updateHexBox: true, updateRgb: true, updatePicker: false);
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: false);
        ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnRgbChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_isReady || _suppressUiEvents) return;
        if (double.IsNaN(RgbRBox.Value) || double.IsNaN(RgbGBox.Value) || double.IsNaN(RgbBBox.Value)) return;

        byte r = (byte)Math.Clamp((int)Math.Round(RgbRBox.Value), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(RgbGBox.Value), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(RgbBBox.Value), 0, 255);

        _suppressUiEvents = true;
        SyncAccentToggle.IsOn = false;
        _suppressUiEvents = false;
        SetSelectedColor(ColorMath.ToHex(r, g, b), updateHexBox: true, updateRgb: false, updatePicker: true);
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: false);
        ScheduleMaterialThumbnailsRender(immediate: false);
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

    private void OnInnerSheetToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        _suppressUiEvents = true;
        InnerSheetGlobalToggle.IsOn = InnerSheetToggle.IsOn;
        _suppressUiEvents = false;
        _selectedParams = _selectedParams with { ShowInnerSheet = InnerSheetToggle.IsOn };
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnInnerSheetGlobalToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        _suppressUiEvents = true;
        InnerSheetToggle.IsOn = InnerSheetGlobalToggle.IsOn;
        _suppressUiEvents = false;
        _selectedParams = _selectedParams with { ShowInnerSheet = InnerSheetGlobalToggle.IsOn };
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
    }

    private void OnResetOpticsClicked(object sender, RoutedEventArgs e)
    {
        _selectedParams = MaterialParameters.DefaultFor(_selectedMaterial);
        _suppressUiEvents = true;
        LoadParamsIntoSliders(_selectedParams);
        _suppressUiEvents = false;
        SchedulePersistDraft();
        SchedulePreviewRender(immediate: true);
    }

    private void OnSwitchToGlobalClicked(object sender, RoutedEventArgs e)
    {
        LoadFromGlobalStyle();
        SchedulePreviewRender(immediate: true);
        ScheduleMaterialThumbnailsRender(immediate: false);
        RefreshFoldersListAsync();
    }

    private async void OnApplyPrimaryClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_editingFolderPath is not null)
        {
            SetBusy(true);
            try
            {
                var res = await _services.AddOrApplyFolderAsync(
                    _editingFolderPath,
                    _selectedColorHex,
                    _selectedMaterial,
                    _selectedParams,
                    followGlobal: false,
                    syncWithAccent: SyncAccentToggle.IsOn);

                if (res.Success && _selectedMaterial == FolderMaterial.Original)
                {
                    LoadFromGlobalStyle();
                    SchedulePreviewRender(immediate: true);
                }

                _services.RaiseStatus(res.Message);
                RefreshFoldersListAsync();
            }
            finally
            {
                SetBusy(false);
            }
        }
        else
        {
            await PickAndApplyFolderAsync();
        }
    }

    private async void OnAddAndApplyFolderClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        await PickAndApplyFolderAsync();
    }

    private async Task PickAndApplyFolderAsync()
    {
        var window = App.MainWindowInstance;
        if (window is null) return;

        string? picked = await FolderPickerHelper.PickFolderAsync(window);
        if (string.IsNullOrWhiteSpace(picked)) return;

        SetBusy(true);
        try
        {
            var res = await _services.AddOrApplyFolderAsync(
                picked,
                _selectedColorHex,
                _selectedMaterial,
                _selectedParams,
                followGlobal: _editingFolderPath is null,
                syncWithAccent: SyncAccentToggle.IsOn);

            _services.RaiseStatus(res.Message);
            RefreshFoldersListAsync();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnApplyEverythingClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        try
        {
            _services.Settings.GlobalColorHex = _selectedColorHex;
            if (_selectedMaterial != FolderMaterial.Original)
            {
                _services.Settings.GlobalMaterial = _selectedMaterial;
                _services.Settings.GlobalParameters = _selectedParams;
            }
            _services.Settings.SyncWithWindowsAccent = SyncAccentToggle.IsOn;

            int fOk = 0, fFail = 0;
            if (_services.Settings.Folders.Count > 0)
            {
                (fOk, fFail) = await _services.ApplyGlobalStyleToAllFoldersAsync(
                    _selectedColorHex,
                    _selectedMaterial,
                    _selectedParams,
                    SyncAccentToggle.IsOn);
            }

            int sOk = 0, sFail = 0;
            foreach (var target in Enum.GetValues<SystemIconTarget>())
            {
                var res = await _services.ApplySystemIconAsync(target, _selectedColorHex, _selectedMaterial, _selectedParams);
                if (res.Success) sOk++; else sFail++;
            }

            RefreshFoldersListAsync();
            if (SystemSectionPanel.Visibility == Visibility.Visible) RefreshSystemIconsListAsync();

            int totalFail = fFail + sFail;
            _services.RaiseStatus(totalFail == 0
                ? $"Applied {MaterialParameters.DisplayName(_selectedMaterial)} to {fOk} folder(s) & {sOk} system/ZIP icons."
                : $"Applied {fOk} folder(s) & {sOk} system icons ({totalFail} failed).");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnApplyAllClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_services.Settings.Folders.Count == 0)
        {
            _services.RaiseStatus("No customized folders yet. Click \"Add Folder…\" first.");
            return;
        }

        SetBusy(true);
        try
        {
            _services.Settings.GlobalColorHex = _selectedColorHex;
            if (_selectedMaterial != FolderMaterial.Original)
            {
                _services.Settings.GlobalMaterial = _selectedMaterial;
                _services.Settings.GlobalParameters = _selectedParams;
            }
            _services.Settings.SyncWithWindowsAccent = SyncAccentToggle.IsOn;

            var (ok, fail) = await _services.ApplyGlobalStyleToAllFoldersAsync(
                _selectedColorHex,
                _selectedMaterial,
                _selectedParams,
                SyncAccentToggle.IsOn);
            _services.RaiseStatus(fail == 0
                ? $"Updated {ok} folder(s) with {MaterialParameters.DisplayName(_selectedMaterial)}."
                : $"Updated {ok} folder(s); {fail} failed.");
            RefreshFoldersListAsync();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnRestoreAllClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_services.Settings.Folders.Count == 0 && _services.BackupManager.EntryCount == 0)
        {
            _services.RaiseStatus("No customized folders to restore.");
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Restore all folders?",
            Content = "Every customized folder will be restored to its original Windows 11 appearance using saved backups.",
            PrimaryButtonText = "Restore All",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            SetBusy(true);
            try
            {
                var (ok, fail) = await _services.RestoreAllFoldersAsync();
                LoadFromGlobalStyle();
                SchedulePreviewRender(immediate: true);
                RefreshFoldersListAsync();
                _services.RaiseStatus(fail == 0
                    ? $"Restored {ok} folder(s) to original Windows defaults."
                    : $"Restored {ok} folder(s); {fail} failed.");
            }
            finally
            {
                SetBusy(false);
            }
        }
    }

    #region Category Tabs: Folders | System & Files | Apps (Beta)

    private void OnCategoryTabClicked(object sender, RoutedEventArgs e)
    {
        bool showFolders = ReferenceEquals(sender, TabFoldersBtn);
        bool showSystem = ReferenceEquals(sender, TabSystemBtn);
        bool showApps = ReferenceEquals(sender, TabAppsBtn);

        TabFoldersBtn.IsChecked = showFolders;
        TabSystemBtn.IsChecked = showSystem;
        TabAppsBtn.IsChecked = showApps;

        FoldersSectionPanel.Visibility = showFolders ? Visibility.Visible : Visibility.Collapsed;
        SystemSectionPanel.Visibility = showSystem ? Visibility.Visible : Visibility.Collapsed;
        AppsSectionPanel.Visibility = showApps ? Visibility.Visible : Visibility.Collapsed;

        if (showSystem) RefreshSystemIconsListAsync();
        if (showApps && _services.Settings.EnableThirdPartyAppIconsBeta) RefreshAppsListAsync(rescanDesktop: true);
    }

    private void OnRefreshExplorerClicked(object sender, RoutedEventArgs e)
    {
        Task.Run(() => _services.RefreshAllExplorerViews());
        _services.RaiseStatus("Refreshed Windows Explorer & Desktop icon cache.");
    }

    private void RefreshSystemIconsListAsync()
    {
        string color = _selectedColorHex;
        var mat = _selectedMaterial;
        var matParams = _selectedParams;
        var activeMap = _services.Settings.SystemIcons.ToDictionary(s => s.Target);
        var targets = Enum.GetValues<SystemIconTarget>();

        Task.Run(() =>
        {
            var rows = targets.Select(t =>
            {
                bool hasCustom = activeMap.TryGetValue(t, out var rec);
                string renderColor = hasCustom ? rec!.ColorHex : color;
                var renderMat = hasCustom ? rec!.Material : mat;
                var renderParams = hasCustom ? rec!.Parameters : matParams;
                var origThumb = _services.SystemIconManager.RenderPreview(t, color, FolderMaterial.Original, 56);
                var previewThumb = _services.SystemIconManager.RenderPreview(t, renderColor, renderMat, 56, renderParams);
                return (Target: t, HasCustom: hasCustom, Record: rec, Orig: origThumb, Preview: previewThumb);
            }).ToList();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pageActive) return;
                SystemIconsListPanel.Children.Clear();

                foreach (var entry in rows)
                {
                    var iconsPair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                    iconsPair.Children.Add(new Image { Width = 34, Height = 34, Source = BitmapHelper.ToWriteableBitmap(entry.Orig), Opacity = 0.82 });
                    iconsPair.Children.Add(new Image { Width = 42, Height = 42, Source = BitmapHelper.ToWriteableBitmap(entry.Preview) });

                    var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                    var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    titleRow.Children.Add(new TextBlock { Text = SystemIconManager.GetDisplayName(entry.Target), FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    if (entry.HasCustom && entry.Record is not null)
                    {
                        titleRow.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = BitmapHelper.BrushFromHex(entry.Record.ColorHex), VerticalAlignment = VerticalAlignment.Center });
                        titleRow.Children.Add(new TextBlock
                        {
                            Text = MaterialParameters.DisplayName(entry.Record.Material),
                            FontSize = 11.5,
                            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                            VerticalAlignment = VerticalAlignment.Center
                        });
                    }
                    info.Children.Add(titleRow);
                    info.Children.Add(new TextBlock
                    {
                        Text = SystemIconManager.GetSubtitle(entry.Target),
                        FontSize = 11.5,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    var applyBtn = new Button { Content = "Apply", CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 5, 12, 5) };
                    applyBtn.Click += async (_, _) =>
                    {
                        if (_isBusy) return;
                        SetBusy(true);
                        try
                        {
                            var res = await _services.ApplySystemIconAsync(entry.Target, _selectedColorHex, _selectedMaterial, _selectedParams);
                            _services.RaiseStatus(res.Message);
                            RefreshSystemIconsListAsync();
                        }
                        finally { SetBusy(false); }
                    };
                    actions.Children.Add(applyBtn);

                    if (entry.HasCustom)
                    {
                        var restoreBtn = new Button { Content = "Restore", CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                        restoreBtn.Click += async (_, _) =>
                        {
                            if (_isBusy) return;
                            SetBusy(true);
                            try
                            {
                                var res = await _services.RestoreSystemIconAsync(entry.Target);
                                _services.RaiseStatus(res.Message);
                                RefreshSystemIconsListAsync();
                            }
                            finally { SetBusy(false); }
                        };
                        actions.Children.Add(restoreBtn);
                    }

                    SystemIconsListPanel.Children.Add(BuildResponsiveCard(iconsPair, info, actions));
                }
            });
        });
    }

    private async void OnApplyAllSystemIconsClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        try
        {
            int ok = 0, fail = 0;
            foreach (var target in Enum.GetValues<SystemIconTarget>())
            {
                var res = await _services.ApplySystemIconAsync(target, _selectedColorHex, _selectedMaterial, _selectedParams);
                if (res.Success) ok++; else fail++;
            }
            _services.RaiseStatus(fail == 0
                ? $"Updated {ok} system/file icons with {MaterialParameters.DisplayName(_selectedMaterial)}."
                : $"Updated {ok} icons; {fail} failed.");
            RefreshSystemIconsListAsync();
        }
        finally { SetBusy(false); }
    }

    private async void OnRestoreAllSystemIconsClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        try
        {
            var (ok, fail) = await _services.RestoreAllSystemIconsAsync();
            _services.RaiseStatus(fail == 0
                ? $"Restored {ok} system/file icons to defaults."
                : $"Restored {ok} icons; {fail} failed.");
            RefreshSystemIconsListAsync();
        }
        finally { SetBusy(false); }
    }

    private List<DiscoveredShortcut> _cachedShortcuts = new();

    private async void OnAppsBetaToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressUiEvents) return;
        bool enabled = EnableAppsBetaToggle.IsOn;
        _services.Settings.EnableThirdPartyAppIconsBeta = enabled;
        _services.SaveSettingsQuiet();
        AppsBetaActionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        if (enabled)
        {
            RefreshAppsListAsync(rescanDesktop: true);
        }
        else
        {
            AppsListPanel.Children.Clear();
            // Automatically restore all customized third-party shortcut icons back to normal!
            int customizedCount = _services.Settings.AppShortcuts.Count;
            if (customizedCount > 0)
            {
                SetBusy(true);
                try
                {
                    var (restored, failed) = await _services.RestoreAllAppShortcutsAsync();
                    _cachedShortcuts.Clear();
                    _services.RaiseStatus(failed == 0
                        ? $"Apps (Beta) disabled — restored {restored} app shortcut(s) to original icons."
                        : $"Apps (Beta) disabled — restored {restored}; {failed} failed.");
                }
                finally
                {
                    SetBusy(false);
                }
            }
            else
            {
                _services.RaiseStatus("Third-party app customization (Beta) disabled.");
            }
        }
    }

    private void OnScanShortcutsClicked(object sender, RoutedEventArgs e) => RefreshAppsListAsync(rescanDesktop: true);

    private async void OnPickShortcutClicked(object sender, RoutedEventArgs e)
    {
        var win = App.MainWindowInstance;
        if (win is null) return;
        string? lnk = await FolderPickerHelper.PickShortcutAsync(win);
        if (string.IsNullOrWhiteSpace(lnk)) return;

        SetBusy(true);
        try
        {
            var res = await _services.ApplyAppShortcutIconAsync(lnk, _selectedColorHex, _selectedMaterial, _selectedParams);
            _services.RaiseStatus(res.Message);
            RefreshAppsListAsync(rescanDesktop: true);
        }
        finally { SetBusy(false); }
    }

    private async void OnRestoreAllShortcutsClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        try
        {
            var (ok, fail) = await _services.RestoreAllAppShortcutsAsync();
            _services.RaiseStatus(fail == 0
                ? $"Restored {ok} app shortcut icon(s)."
                : $"Restored {ok}; {fail} failed.");
            RefreshAppsListAsync(rescanDesktop: true);
        }
        finally { SetBusy(false); }
    }

    private void RefreshAppsListAsync(bool rescanDesktop)
    {
        string color = _selectedColorHex;
        var mat = _selectedMaterial;
        var matParams = _selectedParams;
        var customMap = _services.Settings.AppShortcuts.ToDictionary(s => s.ShortcutPath, StringComparer.OrdinalIgnoreCase);

        Task.Run(() =>
        {
            if (rescanDesktop || _cachedShortcuts.Count == 0)
            {
                var found = _services.ShortcutIconManager.ScanUserDesktopShortcuts();
                foreach (var c in customMap.Values)
                {
                    if (!found.Any(f => string.Equals(f.ShortcutPath, c.ShortcutPath, StringComparison.OrdinalIgnoreCase)) && File.Exists(c.ShortcutPath))
                    {
                        found.Add(new DiscoveredShortcut(c.ShortcutPath, c.DisplayName, c.TargetPath, c.OriginalIconPath, c.OriginalIconIndex));
                    }
                }
                _cachedShortcuts = found;
            }

            var rows = _cachedShortcuts.Select(sc =>
            {
                bool hasCustom = customMap.TryGetValue(sc.ShortcutPath, out var rec);
                string srcIcon = hasCustom ? rec!.OriginalIconPath : sc.IconPath;
                int srcIdx = hasCustom ? rec!.OriginalIconIndex : sc.IconIndex;
                var orig = _services.ShortcutIconManager.RenderPreview(srcIcon, srcIdx, sc.TargetPath, color, FolderMaterial.Original, 48);
                var preview = _services.ShortcutIconManager.RenderPreview(
                    srcIcon, srcIdx, sc.TargetPath,
                    hasCustom ? rec!.ColorHex : color,
                    hasCustom ? rec!.Material : mat,
                    48,
                    hasCustom ? rec!.Parameters : matParams);
                return (Shortcut: sc, HasCustom: hasCustom, Record: rec, Orig: orig, Preview: preview);
            }).ToList();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pageActive) return;
                AppsListPanel.Children.Clear();

                if (rows.Count == 0)
                {
                    AppsListPanel.Children.Add(new TextBlock
                    {
                        Text = "No desktop shortcuts (.lnk) found. Use \"Pick Shortcut (.lnk)…\" to choose any app or game shortcut.",
                        FontSize = 12.5,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        Margin = new Thickness(0, 8, 0, 8)
                    });
                    return;
                }

                foreach (var entry in rows)
                {
                    var sc = entry.Shortcut;
                    var iconsPair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                    if (entry.Orig is not null)
                        iconsPair.Children.Add(new Image { Width = 34, Height = 34, Source = BitmapHelper.ToWriteableBitmap(entry.Orig), Opacity = 0.82 });
                    if (entry.Preview is not null)
                        iconsPair.Children.Add(new Image { Width = 40, Height = 40, Source = BitmapHelper.ToWriteableBitmap(entry.Preview) });

                    var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                    var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    titleRow.Children.Add(new TextBlock { Text = sc.DisplayName, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    if (entry.HasCustom && entry.Record is not null)
                    {
                        titleRow.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = BitmapHelper.BrushFromHex(entry.Record.ColorHex), VerticalAlignment = VerticalAlignment.Center });
                        titleRow.Children.Add(new TextBlock
                        {
                            Text = MaterialParameters.DisplayName(entry.Record.Material),
                            FontSize = 11.5,
                            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                            VerticalAlignment = VerticalAlignment.Center
                        });
                    }
                    info.Children.Add(titleRow);
                    info.Children.Add(new TextBlock
                    {
                        Text = sc.ShortcutPath,
                        FontSize = 11,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    var applyBtn = new Button { Content = "Apply", CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 5, 12, 5) };
                    applyBtn.Click += async (_, _) =>
                    {
                        if (_isBusy) return;
                        SetBusy(true);
                        try
                        {
                            var res = await _services.ApplyAppShortcutIconAsync(sc.ShortcutPath, _selectedColorHex, _selectedMaterial, _selectedParams);
                            _services.RaiseStatus(res.Message);
                            RefreshAppsListAsync(rescanDesktop: false);
                        }
                        finally { SetBusy(false); }
                    };
                    actions.Children.Add(applyBtn);

                    if (entry.HasCustom)
                    {
                        var restoreBtn = new Button { Content = "Restore", CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                        restoreBtn.Click += async (_, _) =>
                        {
                            if (_isBusy) return;
                            SetBusy(true);
                            try
                            {
                                var res = await _services.RestoreAppShortcutIconAsync(sc.ShortcutPath);
                                _services.RaiseStatus(res.Message);
                                RefreshAppsListAsync(rescanDesktop: false);
                            }
                            finally { SetBusy(false); }
                        };
                        actions.Children.Add(restoreBtn);
                    }

                    AppsListPanel.Children.Add(BuildResponsiveCard(iconsPair, info, actions));
                }
            });
        });
    }

    #endregion
}
