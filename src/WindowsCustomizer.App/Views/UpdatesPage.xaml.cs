using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Updates;

namespace WindowsCustomizer.App.Views;

public sealed partial class UpdatesPage : Page
{
    private readonly AppServices _services;
    private bool _loading;
    private string? _verifiedInstallerPath;
    private string? _verifiedInstallerVersion;

    public UpdatesPage()
    {
        _services = App.Services;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyLocalization();
            if (_services.LastUpdateInfo is not null) ApplyUpdateInfo(_services.LastUpdateInfo);
        });

    private void ApplyLocalization()
    {
        UpdatesTitleText.Text = Localizer.T("upd_title");
        UpdatesSubtitleText.Text = Localizer.T("upd_subtitle");
        InstalledVersionText.Text = Localizer.T("upd_installed", GitHubUpdateManager.CurrentAppVersion);
        CheckButton.Content = Localizer.T("upd_check_now");
        DownloadVerifyButton.Content = HasVerifiedInstallerForCurrent()
            ? Localizer.T("upd_run_installer")
            : Localizer.T("upd_install");
        AutoCheckTitleText.Text = Localizer.T("upd_auto_check");
        AutoCheckDescText.Text = Localizer.T("upd_auto_check_desc");
        AutoCheckToggle.OnContent = Localizer.T("on");
        AutoCheckToggle.OffContent = Localizer.T("off");
        WhatsNewHeader.Text = Localizer.T("upd_whats_new");
        OpenReleasePageButton.Content = Localizer.T("upd_view_github");
    }

    private bool HasVerifiedInstallerForCurrent()
    {
        var info = _services.LastUpdateInfo;
        return info is not null
            && !string.IsNullOrWhiteSpace(_verifiedInstallerPath)
            && string.Equals(_verifiedInstallerVersion, info.LatestVersion, StringComparison.OrdinalIgnoreCase)
            && File.Exists(_verifiedInstallerPath);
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
        StatusBadgeText.Text = Localizer.T("upd_checking");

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
            ? Localizer.T("upd_latest", info.LatestVersion)
            : Localizer.T("upd_latest_unavail");
        StatusMessageText.Text = info.StatusMessage;

        OpenReleasePageButton.Visibility = string.IsNullOrWhiteSpace(info.ReleasePageUrl)
            ? Visibility.Collapsed
            : Visibility.Visible;

        bool isSkipped = !string.IsNullOrWhiteSpace(_services.Settings.SkippedUpdateVersion)
            && string.Equals(_services.Settings.SkippedUpdateVersion, info.LatestVersion, StringComparison.OrdinalIgnoreCase);

        if (info.IsUpdateAvailable)
        {
            if (HasVerifiedInstallerForCurrent())
            {
                StatusBadgeText.Text = Localizer.T("upd_verified_ready");
                DownloadVerifyButton.Content = Localizer.T("upd_run_installer");
            }
            else
            {
                StatusBadgeText.Text = isSkipped ? Localizer.T("upd_skipped") : Localizer.T("upd_available_badge");
                DownloadVerifyButton.Content = Localizer.T("upd_install");
            }
            UpdatePromptTitle.Text = Localizer.T("upd_prompt_title", info.LatestVersion);
            UpdateChoicePanel.Visibility = Visibility.Visible;
            DownloadVerifyButton.IsEnabled = !string.IsNullOrWhiteSpace(info.InstallerDownloadUrl);
            SkipVersionButton.Content = isSkipped ? Localizer.T("upd_skipped") : Localizer.T("upd_skip");
            SkipVersionButton.IsEnabled = !isSkipped;
        }
        else if (info.Succeeded)
        {
            StatusBadgeText.Text = Localizer.T("upd_up_to_date");
            UpdateChoicePanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            StatusBadgeText.Text = Localizer.T("upd_unavailable");
            UpdateChoicePanel.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(info.ReleaseNotes))
        {
            ReleaseNotesText.Text = FormatReleaseNotes(info.ReleaseNotes);
        }
    }

    /// <summary>Converts raw GitHub Release Markdown into clean, readable plain text.</summary>
    private static string FormatReleaseNotes(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;
        string s = markdown.Replace("\r\n", "\n").Replace("\r", "\n");
        // Convert markdown links [text](url) -> text
        s = Regex.Replace(s, @"\[([^\]]+)\]\((https?://[^\)]+)\)", "$1");
        // Remove bold/italic markers **text** / __text__
        s = Regex.Replace(s, @"\*\*([^*]+)\*\*", "$1");
        s = Regex.Replace(s, @"__([^_]+)__", "$1");
        // Clean markdown headings ### Title -> Title
        s = Regex.Replace(s, @"(?m)^#{1,6}\s+", "");
        // Clean GitHub compare URLs on "Full Changelog:" line
        s = Regex.Replace(s, @"(?m)^Full Changelog:\s*https?://\S+\s*$", "");
        // Normalize bullet symbols
        s = Regex.Replace(s, @"(?m)^[-*]\s+", "• ");
        // Strip inline backticks
        s = s.Replace("`", "");
        // Collapse excessive blank lines
        s = Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
        return s;
    }

    private void OnSkipVersionClicked(object sender, RoutedEventArgs e)
    {
        var info = _services.LastUpdateInfo;
        if (info is null) return;
        _services.Settings.SkippedUpdateVersion = info.LatestVersion;
        _services.SaveSettingsQuiet();
        SkipVersionButton.Content = Localizer.T("upd_skipped");
        SkipVersionButton.IsEnabled = false;
        StatusBadgeText.Text = Localizer.T("upd_skipped");
        _services.RaiseStatus($"Skipped update v{info.LatestVersion}. You can still install it anytime here.", AppServices.StatusSeverity.Info);
    }

    private void OnOpenReleasePageClicked(object sender, RoutedEventArgs e)
    {
        string? url = _services.LastUpdateInfo?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private async void OnDownloadClicked(object sender, RoutedEventArgs e)
    {
        var info = _services.LastUpdateInfo;
        if (info is null) return;

        // P1 FIX #7: Re-verify SHA-256 directly before launching any cached installer!
        if (HasVerifiedInstallerForCurrent() && _verifiedInstallerPath is not null)
        {
            DownloadVerifyButton.IsEnabled = false;
            CheckSpinner.Visibility = Visibility.Visible;
            CheckSpinner.IsActive = true;
            try
            {
                var (ok, verifyMsg) = await GitHubUpdateManager.VerifyFileSha256Async(_verifiedInstallerPath, info.ExpectedSha256);
                if (!ok)
                {
                    try { if (File.Exists(_verifiedInstallerPath)) File.Delete(_verifiedInstallerPath); } catch { }
                    _verifiedInstallerPath = null;
                    _verifiedInstallerVersion = null;
                    DownloadVerifyButton.Content = Localizer.T("upd_install");
                    StatusBadgeText.Text = Localizer.T("upd_download_failed");
                    StatusMessageText.Text = verifyMsg;
                    _services.RaiseError(verifyMsg);
                    return;
                }
                TryLaunchOrRevealInstaller(_verifiedInstallerPath, info.LatestVersion);
            }
            finally
            {
                CheckSpinner.IsActive = false;
                CheckSpinner.Visibility = Visibility.Collapsed;
                DownloadVerifyButton.IsEnabled = true;
            }
            return;
        }

        // P1 FIX #6: Download & verify ONLY — do NOT auto-launch the installer until the user clicks "Run Installer"!
        DownloadVerifyButton.IsEnabled = false;
        CheckSpinner.Visibility = Visibility.Visible;
        CheckSpinner.IsActive = true;
        StatusBadgeText.Text = Localizer.T("upd_downloading");
        StatusMessageText.Text = $"Downloading v{info.LatestVersion} and verifying SHA-256…";
        try
        {
            string stagingDir = System.IO.Path.Combine(_services.ConfigManager.DataDirectory, "Updates");
            var (verified, filePath, msg) = await _services.UpdateManager.DownloadAndVerifyAsync(info, stagingDir);
            StatusMessageText.Text = msg;

            if (verified && !string.IsNullOrEmpty(filePath))
            {
                _verifiedInstallerPath = filePath;
                _verifiedInstallerVersion = info.LatestVersion;
                StatusBadgeText.Text = Localizer.T("upd_verified_ready");
                DownloadVerifyButton.Content = Localizer.T("upd_run_installer");
                _services.RaiseStatus(msg, AppServices.StatusSeverity.Success);
            }
            else
            {
                StatusBadgeText.Text = Localizer.T("upd_download_failed");
                _services.RaiseError(msg);
            }
        }
        catch (Exception ex)
        {
            StatusBadgeText.Text = Localizer.T("upd_download_failed");
            StatusMessageText.Text = $"Update failed: {ex.Message}";
            _services.RaiseError($"Update failed: {ex.Message}");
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
            StatusBadgeText.Text = Localizer.T("upd_verified_ready");
            StatusMessageText.Text = $"Could not auto-start installer ({ex.Message}). Run it manually from: {filePath}";
            _services.RaiseWarning($"Installer verified, start it manually from: {filePath}");
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            }
            catch { }
        }
    }
}
