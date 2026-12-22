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

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        InstalledVersionText.Text = $"Installed: v{GitHubUpdateManager.CurrentAppVersion}";
        RepoBox.Text = _services.Settings.GitHubRepository;

        if (_services.LastUpdateInfo is not null)
        {
            ApplyUpdateInfo(_services.LastUpdateInfo);
        }
    }

    private void OnSaveRepoClicked(object sender, RoutedEventArgs e)
    {
        _services.Settings.GitHubRepository = RepoBox.Text.Trim();
        _services.SaveSettings();
        _services.RaiseStatus("Saved GitHub repository source.");
    }

    private async void OnCheckUpdatesClicked(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        CheckSpinner.Visibility = Visibility.Visible;
        CheckSpinner.IsActive = true;
        StatusBadgeText.Text = "Checking…";

        try
        {
            string repo = RepoBox.Text.Trim();
            _services.Settings.GitHubRepository = repo;
            _services.SaveSettings();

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
            StatusBadgeText.Text = "No release found";
            DownloadVerifyButton.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(info.ReleaseNotes))
        {
            ReleaseNotesText.Text = info.ReleaseNotes;
        }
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
            }
        }
        finally
        {
            DownloadVerifyButton.IsEnabled = true;
        }
    }
}
