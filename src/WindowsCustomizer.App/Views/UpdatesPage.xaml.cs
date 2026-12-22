using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Updates;

namespace WindowsCustomizer.App.Views;

public sealed partial class UpdatesPage : Page
{
    private readonly AppServices _services;
    private bool _loading;

    public UpdatesPage()
    {
        _services = App.Services;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(ApplyLocalization);

    private void ApplyLocalization()
    {
        UpdatesTitleText.Text = Localizer.T("upd_title");
        UpdatesSubtitleText.Text = Localizer.T("upd_subtitle");
        InstalledVersionText.Text = Localizer.T("upd_installed", GitHubUpdateManager.CurrentAppVersion);
        CheckButton.Content = Localizer.T("upd_check_now");
        DownloadVerifyButton.Content = Localizer.T("upd_install");
        AutoCheckTitleText.Text = Localizer.T("upd_auto_check");
        AutoCheckDescText.Text = Localizer.T("upd_auto_check_desc");
        AutoCheckToggle.OnContent = Localizer.T("on");
        AutoCheckToggle.OffContent = Localizer.T("off");
        WhatsNewHeader.Text = Localizer.T("upd_whats_new");
        OpenReleasePageButton.Content = Localizer.T("upd_view_github");
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        Localizer.LanguageChanged += OnLanguageChanged;
        ApplyLocalization();
        AutoCheckToggle.IsOn = _services.Settings.CheckUpdatesOnStartup;
        _loading = false;

        if (_services.LastUpdateInfo is not null)
        {
            ApplyUpdateInfo(_services.LastUpdateInfo);
        }
        else
        {
            await CheckNowAsync();
        }
    }

    private void OnAutoCheckToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.Settings.CheckUpdatesOnStartup = AutoCheckToggle.IsOn;
        _services.SaveSettingsQuiet();
    }

    private async void OnCheckUpdatesClicked(object sender, RoutedEventArgs e) => await CheckNowAsync();

    private async Task CheckNowAsync()
    {
        CheckButton.IsEnabled = false;
        CheckSpinner.Visibility = Visibility.Visible;
        CheckSpinner.IsActive = true;
        StatusBadgeText.Text = "Checking…";

        try
        {
            string repo = string.IsNullOrWhiteSpace(_services.Settings.GitHubRepository)
                ? GitHubUpdateManager.DefaultRepository
                : _services.Settings.GitHubRepository.Trim();

            var info = await _services.UpdateManager.CheckForUpdatesAsync(repo);
            _services.LastUpdateInfo = info;
            ApplyUpdateInfo(info);
        }
        finally
        {
            CheckSpinner.IsActive = false;
            CheckSpinner.Visibility = Visibility.Collapsed;
            CheckButton.IsEnabled = true;
        }
    }

    private void ApplyUpdateInfo(WindowsCustomizer.Core.Models.UpdateInfo info)
    {
        LatestVersionText.Text = info.Succeeded
            ? $"Latest available: v{info.LatestVersion}"
            : "Latest available: Unavailable";
        StatusMessageText.Text = info.StatusMessage;

        OpenReleasePageButton.Visibility = string.IsNullOrWhiteSpace(info.ReleasePageUrl)
            ? Visibility.Collapsed
            : Visibility.Visible;

        bool isSkipped = !string.IsNullOrWhiteSpace(_services.Settings.SkippedUpdateVersion)
            && string.Equals(_services.Settings.SkippedUpdateVersion, info.LatestVersion, StringComparison.OrdinalIgnoreCase);

        if (info.IsUpdateAvailable)
        {
            StatusBadgeText.Text = isSkipped ? "Skipped" : "Update available";
            UpdatePromptTitle.Text = $"Version v{info.LatestVersion} is available";
            UpdateChoicePanel.Visibility = Visibility.Visible;
            DownloadVerifyButton.IsEnabled = !string.IsNullOrWhiteSpace(info.InstallerDownloadUrl);
            SkipVersionButton.Content = isSkipped ? "Skipped" : "Skip Version";
            SkipVersionButton.IsEnabled = !isSkipped;
        }
        else if (info.Succeeded)
        {
            StatusBadgeText.Text = "Up to date";
            UpdateChoicePanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            StatusBadgeText.Text = "Unavailable";
            UpdateChoicePanel.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(info.ReleaseNotes))
        {
            ReleaseNotesText.Text = info.ReleaseNotes;
        }
    }

    private void OnSkipVersionClicked(object sender, RoutedEventArgs e)
    {
        var info = _services.LastUpdateInfo;
        if (info is null) return;
        _services.Settings.SkippedUpdateVersion = info.LatestVersion;
        _services.SaveSettingsQuiet();
        SkipVersionButton.Content = "Skipped";
        SkipVersionButton.IsEnabled = false;
        StatusBadgeText.Text = "Skipped";
        _services.RaiseStatus($"Skipped update v{info.LatestVersion}. You can still install it anytime here.");
    }

    private void OnOpenReleasePageClicked(object sender, RoutedEventArgs e)
    {
        string? url = _services.LastUpdateInfo?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private string? _verifiedInstallerPath;
    private string? _verifiedInstallerVersion;

    private async void OnDownloadClicked(object sender, RoutedEventArgs e)
    {
        var info = _services.LastUpdateInfo;
        if (info is null) return;

        // If we already downloaded & verified this exact installer version, launch it directly!
        if (!string.IsNullOrWhiteSpace(_verifiedInstallerPath)
            && string.Equals(_verifiedInstallerVersion, info.LatestVersion, StringComparison.OrdinalIgnoreCase)
            && File.Exists(_verifiedInstallerPath))
        {
            TryLaunchOrRevealInstaller(_verifiedInstallerPath, info.LatestVersion);
            return;
        }

        DownloadVerifyButton.IsEnabled = false;
        CheckSpinner.Visibility = Visibility.Visible;
        CheckSpinner.IsActive = true;
        StatusBadgeText.Text = "Downloading…";
        StatusMessageText.Text = $"Downloading v{info.LatestVersion} and verifying SHA-256…";
        try
        {
            string stagingDir = System.IO.Path.Combine(_services.ConfigManager.DataDirectory, "Updates");
            var (verified, filePath, msg) = await _services.UpdateManager.DownloadAndVerifyAsync(info, stagingDir);
            StatusMessageText.Text = msg;
            _services.RaiseStatus(msg);

            if (verified && !string.IsNullOrEmpty(filePath))
            {
                _verifiedInstallerPath = filePath;
                _verifiedInstallerVersion = info.LatestVersion;
                StatusBadgeText.Text = "Verified & Ready";
                DownloadVerifyButton.Content = "Run Installer";
                TryLaunchOrRevealInstaller(filePath, info.LatestVersion);
            }
            else
            {
                StatusBadgeText.Text = "Download failed";
            }
        }
        catch (Exception ex)
        {
            StatusBadgeText.Text = "Error";
            StatusMessageText.Text = $"Update failed: {ex.Message}";
            _services.RaiseStatus($"Update failed: {ex.Message}");
        }
        finally
        {
            CheckSpinner.IsActive = false;
            CheckSpinner.Visibility = Visibility.Collapsed;
            DownloadVerifyButton.IsEnabled = true;
        }
    }

    private void TryLaunchOrRevealInstaller(string filePath, string version)
    {
        try
        {
            if (filePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                StatusBadgeText.Text = "Launching Setup…";
                StatusMessageText.Text = $"Starting installer for v{version}…";
                var proc = Process.Start(new ProcessStartInfo(filePath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(filePath) ?? string.Empty
                });
                if (proc is not null)
                {
                    ((App)Application.Current).RequestExit();
                    return;
                }
            }

            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            StatusMessageText.Text = $"Downloaded to: {filePath}. Run it to finish updating.";
        }
        catch (Exception ex)
        {
            StatusBadgeText.Text = "Ready (Manual)";
            StatusMessageText.Text = $"Could not auto-start installer ({ex.Message}). Run it manually from: {filePath}";
            _services.RaiseStatus("Installer downloaded. Run it manually from the opened folder.");
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            }
            catch { }
        }
    }
}
