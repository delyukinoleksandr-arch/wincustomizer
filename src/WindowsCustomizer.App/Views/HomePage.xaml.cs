using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Updates;

namespace WindowsCustomizer.App.Views;

public sealed partial class HomePage : Page
{
    private readonly AppServices _services;

    public HomePage()
    {
        _services = App.Services;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrowHero = e.NewSize.Width < 760;
        if (narrowHero)
        {
            HeroColRight.Width = new GridLength(0);
            Grid.SetColumn(HeroTrioPanel, 0);
            Grid.SetRow(HeroTrioPanel, 1);
            HeroTrioPanel.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            HeroColRight.Width = GridLength.Auto;
            Grid.SetColumn(HeroTrioPanel, 1);
            Grid.SetRow(HeroTrioPanel, 0);
            HeroTrioPanel.HorizontalAlignment = HorizontalAlignment.Center;
        }

        bool narrowMetrics = e.NewSize.Width < 680;
        if (narrowMetrics)
        {
            MetricCol1.Width = new GridLength(0);
            MetricCol2.Width = new GridLength(0);
            Grid.SetColumn(MetricCard1, 0);
            Grid.SetRow(MetricCard1, 1);
            Grid.SetColumn(MetricCard2, 0);
            Grid.SetRow(MetricCard2, 2);
        }
        else
        {
            MetricCol1.Width = new GridLength(1, GridUnitType.Star);
            MetricCol2.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(MetricCard1, 1);
            Grid.SetRow(MetricCard1, 0);
            Grid.SetColumn(MetricCard2, 2);
            Grid.SetRow(MetricCard2, 0);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _services.StateChanged += OnStateChanged;
        _services.AccentColorChanged += OnStateChanged;
        Localizer.LanguageChanged += OnLanguageChanged;
        RefreshDashboard();
        RenderHeroTrio();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _services.StateChanged -= OnStateChanged;
        _services.AccentColorChanged -= OnStateChanged;
        Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(RefreshDashboard);

    private void OnStateChanged(object? sender, object e)
    {
        DispatcherQueue.TryEnqueue(RefreshDashboard);
    }

    private void RenderHeroTrio()
    {
        var accent = _services.CurrentAccentHex;
        HeroFolder1.Source = BitmapHelper.ToWriteableBitmap(
            _services.Renderer.RenderPreview("#5E5CE6", FolderMaterial.LiquidGlass, 160));
        HeroFolder2.Source = BitmapHelper.ToWriteableBitmap(
            _services.Renderer.RenderPreview(accent, FolderMaterial.LiquidGlass, 180));
        HeroFolder3.Source = BitmapHelper.ToWriteableBitmap(
            _services.Renderer.RenderPreview("#0EA5E9", FolderMaterial.ClearGlass, 160));
    }

    private void RefreshDashboard()
    {
        HomeEyebrowText.Text = Localizer.T("home_eyebrow");
        HomeSubtitleText.Text = Localizer.T("home_subtitle");
        HeroTitleText.Text = Localizer.T("home_hero_title");
        HeroDescText.Text = Localizer.T("home_hero_desc");
        HomeFoldersBtn.Content = Localizer.T("home_btn_folders");
        HomeSystemBtn.Content = Localizer.T("nav_system");
        HomeFontsBtn.Content = Localizer.T("nav_fonts");
        MetricFoldersLabel.Text = Localizer.T("home_metric_folders");
        MetricAccentLabel.Text = Localizer.T("home_metric_accent");
        MetricVersionLabel.Text = Localizer.T("home_metric_version");
        GlobalStyleEyebrow.Text = Localizer.T("home_global_style");
        EditStyleBtn.Content = Localizer.T("home_btn_edit_style");

        NativeAssetBadge.Text = _services.Renderer.IsUsingNativeSystemFolder
            ? Localizer.T("home_native_badge")
            : Localizer.T("home_fallback_badge");

        int count = _services.Settings.Folders.Count;
        int backups = _services.BackupManager.EntryCount;
        FolderCountText.Text = count.ToString();
        BackupStatusText.Text = backups == 1 ? Localizer.T("home_backups_one") : Localizer.T("home_backups_many", backups);

        string accent = _services.CurrentAccentHex;
        AccentSwatch.Background = BitmapHelper.BrushFromHex(accent);
        AccentHexText.Text = accent.ToUpperInvariant();
        AccentSyncText.Text = _services.Settings.SyncWithWindowsAccent
            ? Localizer.T("home_accent_sync")
            : Localizer.T("home_accent_manual");

        VersionText.Text = $"v{GitHubUpdateManager.CurrentAppVersion}";
        if (_services.LastUpdateInfo is not null)
        {
            UpdateSummaryText.Text = _services.LastUpdateInfo.IsUpdateAvailable
                ? Localizer.T("home_update_avail", _services.LastUpdateInfo.LatestVersion)
                : _services.LastUpdateInfo.StatusMessage;
        }
        else
        {
            UpdateSummaryText.Text = Localizer.T("home_updater_ready");
        }

        var mat = _services.Settings.GlobalMaterial;
        string effColor = _services.EffectiveGlobalColorHex;
        ActiveMaterialText.Text = MaterialParameters.DisplayName(mat);
        ActiveColorDetailText.Text = $"{MaterialParameters.Description(mat)} · {effColor.ToUpperInvariant()}";
        ActiveStylePreview.Source = BitmapHelper.ToWriteableBitmap(
            _services.Renderer.RenderPreview(effColor, mat, 96, _services.Settings.GlobalParameters));
    }

    private void OnOpenIconsClicked(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateTo("folders");
    }

    private void OnOpenSystemClicked(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateTo("system");
    }

    private void OnOpenFontsClicked(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateTo("fonts");
    }

    private void OnOpenUpdatesClicked(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateTo("updates");
    }
}
