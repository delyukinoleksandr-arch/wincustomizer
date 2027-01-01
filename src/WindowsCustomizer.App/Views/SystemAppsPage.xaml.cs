using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Integration;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.App.Views;

public sealed partial class SystemAppsPage : Page
{
    private readonly AppServices _services;
    private bool _isReady;
    private bool _isBusy;
    private bool _pageActive;
    private List<DiscoveredShortcut> _cachedShortcuts = new();

    public SystemAppsPage()
    {
        _services = App.Services;
        InitializeComponent();
        EnableAppsBetaToggle.Toggled += OnAppsBetaToggled;
        _isReady = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _pageActive = true;
        _services.StateChanged += OnStateChanged;
        Localizer.LanguageChanged += OnLanguageChanged;
        ApplyLocalization();
        RefreshStyleBanner();

        bool betaOn = _services.Settings.EnableThirdPartyAppIconsBeta;
        _isReady = false;
        EnableAppsBetaToggle.IsOn = betaOn;
        _isReady = true;
        AppsBetaActionsPanel.Visibility = betaOn ? Visibility.Visible : Visibility.Collapsed;

        RefreshSystemIconsListAsync();
        if (betaOn) RefreshAppsListAsync(rescanDesktop: true);
        ConsumePendingShortcutFromContextMenu();
    }

    public async void ConsumePendingShortcutFromContextMenu()
    {
        string? lnk = MainWindow.PendingShortcutToCustomize;
        if (string.IsNullOrWhiteSpace(lnk) || !File.Exists(lnk)) return;
        MainWindow.PendingShortcutToCustomize = null;

        if (!_services.Settings.EnableThirdPartyAppIconsBeta)
        {
            _services.Settings.EnableThirdPartyAppIconsBeta = true;
            _services.SaveSettingsQuiet();
            _isReady = false;
            EnableAppsBetaToggle.IsOn = true;
            _isReady = true;
            AppsBetaActionsPanel.Visibility = Visibility.Visible;
        }

        SetBusy(true);
        try
        {
            var p = _services.Settings.GlobalParameters with { CustomImagePath = null };
            var res = await _services.ApplyAppShortcutIconAsync(lnk, _services.EffectiveGlobalColorHex, _services.Settings.GlobalMaterial, p);
            _services.RaiseStatus(res.Message);
            RefreshAppsListAsync(rescanDesktop: true);
        }
        finally { SetBusy(false); }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _pageActive = false;
        _services.StateChanged -= OnStateChanged;
        Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void ApplyLocalization()
    {
        SysTitleText.Text = Localizer.T("sys_title");
        SysSubtitleText.Text = Localizer.T("sys_subtitle");
        ActiveStyleSub.Text = Localizer.T("sys_default_banner_sub");
        ChooseAppHeaderBtn.Content = Localizer.T("btn_choose_app");
        OpenAppearanceBtn.Content = Localizer.T("nav_appearance");
        SysSectionHeader.Text = Localizer.T("sys_section_header");
        ApplyAllSysBtn.Content = Localizer.T("sys_apply_all");
        RestoreAllSysBtn.Content = Localizer.T("btn_restore_all");
        AppsBetaTitleText.Text = Localizer.T("sys_beta_title");
        AppsBetaDescText.Text = Localizer.T("sys_beta_desc");
        EnableAppsBetaToggle.OnContent = Localizer.T("on");
        EnableAppsBetaToggle.OffContent = Localizer.T("off");
        ScanDesktopBtn.Content = Localizer.T("sys_scan_desktop");
        PickShortcutBtn.Content = Localizer.T("sys_pick_shortcut");
        RestoreShortcutsBtn.Content = Localizer.T("sys_restore_shortcuts");
        RefreshStyleBanner();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_pageActive) return;
            RefreshStyleBanner();
        });
    }

    private void RefreshStyleBanner()
    {
        string color = _services.EffectiveGlobalColorHex;
        var mat = _services.Settings.GlobalMaterial;
        ActiveStyleSwatch.Background = BitmapHelper.BrushFromHex(color);
        ActiveStyleTitle.Text = Localizer.T("sys_default_banner", MaterialParameters.DisplayName(mat), color.ToUpperInvariant());
    }

    private void OnOpenAppearanceClicked(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.NavigateTo("appearance");

    private void OnRefreshExplorerClicked(object sender, RoutedEventArgs e)
    {
        Task.Run(() => _services.RefreshAllExplorerViews());
        _services.RaiseStatus("Refreshed Windows Explorer & Desktop.");
    }

    private void RefreshSystemIconsListAsync()
    {
        string color = _services.EffectiveGlobalColorHex;
        var mat = _services.Settings.GlobalMaterial;
        var matParams = _services.Settings.GlobalParameters with { CustomImagePath = null };
        var activeMap = _services.Settings.SystemIcons.ToDictionary(s => s.Target);
        var targets = Enum.GetValues<SystemIconTarget>();

        Task.Run(() =>
        {
            var rows = targets.Select(t =>
            {
                bool hasCustom = activeMap.TryGetValue(t, out var rec);
                var orig = _services.SystemIconManager.RenderPreview(t, color, FolderMaterial.Original, 52);
                var preview = _services.SystemIconManager.RenderPreview(
                    t,
                    hasCustom ? rec!.ColorHex : color,
                    hasCustom ? rec!.Material : mat,
                    52,
                    hasCustom ? rec!.Parameters : matParams);
                return (Target: t, HasCustom: hasCustom, Record: rec, Orig: orig, Preview: preview);
            }).ToList();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pageActive) return;
                SystemIconsListPanel.Children.Clear();

                foreach (var entry in rows)
                {
                    var grid = new Grid { ColumnSpacing = 12 };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var iconsPair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                    iconsPair.Children.Add(new Image { Width = 32, Height = 32, Source = BitmapHelper.ToWriteableBitmap(entry.Orig), Opacity = 0.80 });
                    iconsPair.Children.Add(new Image { Width = 42, Height = 42, Source = BitmapHelper.ToWriteableBitmap(entry.Preview) });
                    grid.Children.Add(iconsPair);

                    var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                    var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    titleRow.Children.Add(new TextBlock { Text = SystemIconManager.GetDisplayName(entry.Target), FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    if (entry.HasCustom && entry.Record is not null)
                    {
                        titleRow.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = BitmapHelper.BrushFromHex(entry.Record.ColorHex), VerticalAlignment = VerticalAlignment.Center });
                        string lbl = !string.IsNullOrWhiteSpace(entry.Record.Parameters.CustomImagePath)
                            ? Localizer.T("folders_photo")
                            : MaterialParameters.DisplayName(entry.Record.Material);
                        titleRow.Children.Add(new TextBlock { Text = lbl, FontSize = 11.5, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"], VerticalAlignment = VerticalAlignment.Center });
                    }
                    info.Children.Add(titleRow);
                    info.Children.Add(new TextBlock { Text = SystemIconManager.GetSubtitle(entry.Target), FontSize = 11.5, Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"], TextTrimming = TextTrimming.CharacterEllipsis });
                    Grid.SetColumn(info, 1);
                    grid.Children.Add(info);

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    var photoBtn = new Button { Content = Localizer.T("btn_photo"), CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                    photoBtn.Click += async (_, _) =>
                    {
                        if (_isBusy || App.MainWindowInstance is null) return;
                        string? imgPath = await FolderPickerHelper.PickImageAsync(App.MainWindowInstance);
                        if (string.IsNullOrWhiteSpace(imgPath)) return;
                        SetBusy(true);
                        try
                        {
                            var p = _services.Settings.GlobalParameters with { CustomImagePath = imgPath, EmojiGlyph = null };
                            var res = await _services.ApplySystemIconAsync(entry.Target, _services.EffectiveGlobalColorHex, _services.Settings.GlobalMaterial, p);
                            _services.RaiseStatus(res.Message);
                            RefreshSystemIconsListAsync();
                        }
                        finally { SetBusy(false); }
                    };
                    actions.Children.Add(photoBtn);

                    var applyBtn = new Button { Content = Localizer.T("btn_apply"), CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 5, 12, 5) };
                    applyBtn.Click += async (_, _) =>
                    {
                        if (_isBusy) return;
                        SetBusy(true);
                        try
                        {
                            var p = _services.Settings.GlobalParameters with { CustomImagePath = null };
                            var res = await _services.ApplySystemIconAsync(entry.Target, _services.EffectiveGlobalColorHex, _services.Settings.GlobalMaterial, p);
                            _services.RaiseStatus(res.Message);
                            RefreshSystemIconsListAsync();
                        }
                        finally { SetBusy(false); }
                    };
                    actions.Children.Add(applyBtn);

                    if (entry.HasCustom)
                    {
                        var revertBtn = new Button { Content = Localizer.T("btn_revert"), CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                        revertBtn.Click += async (_, _) =>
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
                        actions.Children.Add(revertBtn);
                    }

                    Grid.SetColumn(actions, 2);
                    grid.Children.Add(actions);

                    SystemIconsListPanel.Children.Add(new Border
                    {
                        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                        BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(12, 9, 12, 9),
                        Child = grid
                    });
                }
            });
        });
    }

    private async void OnApplyAllSystemClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        try
        {
            string color = _services.EffectiveGlobalColorHex;
            var mat = _services.Settings.GlobalMaterial;
            var p = _services.Settings.GlobalParameters with { CustomImagePath = null };
            int ok = 0, fail = 0;
            foreach (var target in Enum.GetValues<SystemIconTarget>())
            {
                var res = await _services.ApplySystemIconAsync(target, color, mat, p, notifyShell: false);
                if (res.Success) ok++; else fail++;
            }
            ExplorerCacheRefresher.NotifyAssociationsChanged();
            _services.RaiseStatus(fail == 0 ? $"Updated {ok} system icon(s)." : $"Updated {ok}; {fail} failed.");
            RefreshSystemIconsListAsync();
        }
        finally { SetBusy(false); }
    }

    private async void OnRestoreAllSystemClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        int sysCount = Enum.GetValues<SystemIconTarget>().Length;
        var dialog = new ContentDialog
        {
            Title = Localizer.T("dlg_restore_sys_title"),
            Content = Localizer.T("dlg_restore_sys_body", sysCount),
            PrimaryButtonText = Localizer.T("btn_restore_all"),
            CloseButtonText = Localizer.T("btn_cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true);
        try
        {
            var (ok, fail) = await _services.RestoreAllSystemIconsAsync();
            if (fail == 0) _services.RaiseStatus($"Restored {ok} system icon(s).");
            else _services.RaiseWarning($"Restored {ok}; {fail} failed.");
            RefreshSystemIconsListAsync();
        }
        finally { SetBusy(false); }
    }

    private async void OnAppsBetaToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        bool enabled = EnableAppsBetaToggle.IsOn;

        if (enabled)
        {
            _services.Settings.EnableThirdPartyAppIconsBeta = true;
            _services.SaveSettingsQuiet();
            AppsBetaActionsPanel.Visibility = Visibility.Visible;
            RefreshAppsListAsync(rescanDesktop: true);
            return;
        }

        // P1 FIX #3: Warn before disabling if customized app shortcuts exist!
        int customCount = _services.Settings.AppShortcuts.Count;
        if (customCount > 0)
        {
            var dialog = new ContentDialog
            {
                Title = Localizer.T("dlg_beta_off_title"),
                Content = Localizer.T("dlg_beta_off_body", customCount),
                PrimaryButtonText = Localizer.T("dlg_beta_disable_restore"),
                SecondaryButtonText = Localizer.T("dlg_beta_disable_keep"),
                CloseButtonText = Localizer.T("btn_cancel"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None)
            {
                _isReady = false;
                EnableAppsBetaToggle.IsOn = true;
                _isReady = true;
                return;
            }

            _services.Settings.EnableThirdPartyAppIconsBeta = false;
            _services.SaveSettingsQuiet();
            AppsBetaActionsPanel.Visibility = Visibility.Collapsed;
            AppsListPanel.Children.Clear();

            if (choice == ContentDialogResult.Primary)
            {
                SetBusy(true);
                try
                {
                    var (restored, failed) = await _services.RestoreAllAppShortcutsAsync();
                    _cachedShortcuts.Clear();
                    if (failed == 0) _services.RaiseStatus($"Apps (Beta) disabled — restored {restored} shortcut(s).");
                    else _services.RaiseWarning($"Apps (Beta) disabled — restored {restored}; {failed} failed.");
                }
                finally { SetBusy(false); }
            }
            else
            {
                _services.RaiseStatus("Apps (Beta) disabled. Shortcut records were kept so you can restore them anytime.", AppServices.StatusSeverity.Info);
            }
            return;
        }

        _services.Settings.EnableThirdPartyAppIconsBeta = false;
        _services.SaveSettingsQuiet();
        AppsBetaActionsPanel.Visibility = Visibility.Collapsed;
        AppsListPanel.Children.Clear();
        _services.RaiseStatus("Apps (Beta) disabled.", AppServices.StatusSeverity.Info);
    }

    private void OnScanShortcutsClicked(object sender, RoutedEventArgs e) => RefreshAppsListAsync(rescanDesktop: true);

    private async void OnPickShortcutClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is null) return;
        string? lnk = await FolderPickerHelper.PickShortcutAsync(App.MainWindowInstance);
        if (string.IsNullOrWhiteSpace(lnk)) return;

        SetBusy(true);
        try
        {
            if (!_services.Settings.EnableThirdPartyAppIconsBeta)
            {
                _services.Settings.EnableThirdPartyAppIconsBeta = true;
                _services.SaveSettingsQuiet();
                _isReady = false;
                EnableAppsBetaToggle.IsOn = true;
                _isReady = true;
                AppsBetaActionsPanel.Visibility = Visibility.Visible;
            }
            var p = _services.Settings.GlobalParameters with { CustomImagePath = null };
            var res = await _services.ApplyAppShortcutIconAsync(lnk, _services.EffectiveGlobalColorHex, _services.Settings.GlobalMaterial, p);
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
            _services.RaiseStatus(fail == 0 ? $"Restored {ok} app shortcut(s)." : $"Restored {ok}; {fail} failed.");
            RefreshAppsListAsync(rescanDesktop: true);
        }
        finally { SetBusy(false); }
    }

    private void RefreshAppsListAsync(bool rescanDesktop)
    {
        string color = _services.EffectiveGlobalColorHex;
        var mat = _services.Settings.GlobalMaterial;
        var matParams = _services.Settings.GlobalParameters with { CustomImagePath = null };
        var customMap = _services.Settings.AppShortcuts.ToDictionary(s => s.ShortcutPath, StringComparer.OrdinalIgnoreCase);

        Task.Run(() =>
        {
            if (rescanDesktop || _cachedShortcuts.Count == 0)
            {
                var found = _services.ShortcutIconManager.ScanUserDesktopShortcuts();
                foreach (var c in customMap.Values)
                {
                    if (!found.Any(f => string.Equals(f.ShortcutPath, c.ShortcutPath, StringComparison.OrdinalIgnoreCase)) && File.Exists(c.ShortcutPath))
                        found.Add(new DiscoveredShortcut(c.ShortcutPath, c.DisplayName, c.TargetPath, c.OriginalIconPath, c.OriginalIconIndex));
                }
                _cachedShortcuts = found;
            }

            var rows = _cachedShortcuts.Select(sc =>
            {
                bool hasCustom = customMap.TryGetValue(sc.ShortcutPath, out var rec);
                string srcIcon = hasCustom ? rec!.OriginalIconPath : sc.IconPath;
                int srcIdx = hasCustom ? rec!.OriginalIconIndex : sc.IconIndex;
                var orig = _services.ShortcutIconManager.RenderPreview(srcIcon, srcIdx, sc.TargetPath, color, FolderMaterial.Original, 44);
                var preview = _services.ShortcutIconManager.RenderPreview(
                    srcIcon, srcIdx, sc.TargetPath,
                    hasCustom ? rec!.ColorHex : color,
                    hasCustom ? rec!.Material : mat,
                    44,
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
                        Text = "No desktop shortcuts (.lnk) found.",
                        FontSize = 12.5,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                    });
                    return;
                }

                foreach (var entry in rows)
                {
                    var sc = entry.Shortcut;
                    var grid = new Grid { ColumnSpacing = 12 };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var iconsPair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                    if (entry.Orig is not null)
                        iconsPair.Children.Add(new Image { Width = 32, Height = 32, Source = BitmapHelper.ToWriteableBitmap(entry.Orig), Opacity = 0.80 });
                    if (entry.Preview is not null)
                        iconsPair.Children.Add(new Image { Width = 38, Height = 38, Source = BitmapHelper.ToWriteableBitmap(entry.Preview) });
                    grid.Children.Add(iconsPair);

                    var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                    info.Children.Add(new TextBlock { Text = sc.DisplayName, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    info.Children.Add(new TextBlock { Text = sc.ShortcutPath, FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"], TextTrimming = TextTrimming.CharacterEllipsis });
                    Grid.SetColumn(info, 1);
                    grid.Children.Add(info);

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    var applyBtn = new Button { Content = Localizer.T("btn_apply"), CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 5, 12, 5) };
                    applyBtn.Click += async (_, _) =>
                    {
                        if (_isBusy) return;
                        SetBusy(true);
                        try
                        {
                            var res = await _services.ApplyAppShortcutIconAsync(sc.ShortcutPath, _services.EffectiveGlobalColorHex, _services.Settings.GlobalMaterial, matParams);
                            _services.RaiseStatus(res.Message);
                            RefreshAppsListAsync(rescanDesktop: false);
                        }
                        finally { SetBusy(false); }
                    };
                    actions.Children.Add(applyBtn);

                    if (entry.HasCustom)
                    {
                        var revertBtn = new Button { Content = Localizer.T("btn_revert"), CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5) };
                        revertBtn.Click += async (_, _) =>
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
                        actions.Children.Add(revertBtn);
                    }
                    Grid.SetColumn(actions, 2);
                    grid.Children.Add(actions);

                    AppsListPanel.Children.Add(new Border
                    {
                        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                        BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(12, 9, 12, 9),
                        Child = grid
                    });
                }
            });
        });
    }

    private void SetBusy(bool busy) => _isBusy = busy;
}
