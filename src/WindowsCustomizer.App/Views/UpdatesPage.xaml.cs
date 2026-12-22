using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Updates;

namespace WindowsCustomizer.App.Views;

public sealed partial class UpdatesPage : Page
{
    private readonly AppServices _services;

    public UpdatesPage()
    {
        _services = App.Services;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        InstalledVersionText.Text = $"Installed: v{GitHubUpdateManager.CurrentAppVersion}";

        if (_services.LastUpdateInfo is not null)
        {
            ApplyUpdateInfo(_services.LastUpdateInfo);
        }
        else
        {
            await CheckNowAsync();
        }
    }

    private async void OnCheckUpdatesClicked(object sender, RoutedEventArgs e)
    {
        await CheckNowAsync();
    }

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

        if (info.IsUpdateAvailable)
        {
            StatusBadgeText.Text = "Update available";
            DownloadVerifyButton.Visibility = string.IsNullOrWhiteSpace(info.InstallerDownloadUrl)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        else if (info.Succeeded)
        {
            StatusBadgeText.Text = "Up to date";
            DownloadVerifyButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            StatusBadgeText.Text = "Check failed";
            DownloadVerifyButton.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(info.ReleaseNotes))
        {
            ReleaseNotesText.Text = info.ReleaseNotes;
        }
    }

    private void OnOpenReleasePageClicked(object sender, RoutedEventArgs e)
    {
        string? url = _services.LastUpdateInfo?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private async void OnDownloadClicked(object sender, RoutedEventArgs e)
    {
        var info = _services.LastUpdateInfo;
        if (info is null) return;

        DownloadVerifyButton.IsEnabled = false;
        try
        {
            string stagingDir = System.IO.Path.Combine(_services.ConfigManager.DataDirectory, "Updates");
            var (verified, filePath, msg) = await _services.UpdateManager.DownloadAndVerifyAsync(info, stagingDir);
            StatusMessageText.Text = msg;
            _services.RaiseStatus(msg);

            if (verified && !string.IsNullOrEmpty(filePath))
            {
                StatusBadgeText.Text = "Verified";
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
                }
                catch { }
            }
        }
        finally
        {
            DownloadVerifyButton.IsEnabled = true;
        }
    }
}
