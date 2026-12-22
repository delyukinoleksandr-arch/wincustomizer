using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Integration;

namespace WindowsCustomizer.App.Views;

public sealed partial class SettingsPage : Page
{
    private readonly AppServices _services;
    private bool _loading;

    public SettingsPage()
    {
        _services = App.Services;
        InitializeComponent();
        Loaded += OnLoaded;
        SizeChanged += OnPageSizeChanged;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 640;
        if (narrow)
        {
            BackupBtnCol.Width = new GridLength(0);
            Grid.SetColumn(BackupActionsPanel, 0);
            Grid.SetRow(BackupActionsPanel, 1);

            ResetBtnCol.Width = new GridLength(0);
            Grid.SetColumn(ResetActionsPanel, 0);
            Grid.SetRow(ResetActionsPanel, 1);
        }
        else
        {
            BackupBtnCol.Width = GridLength.Auto;
            Grid.SetColumn(BackupActionsPanel, 1);
            Grid.SetRow(BackupActionsPanel, 0);

            ResetBtnCol.Width = GridLength.Auto;
            Grid.SetColumn(ResetActionsPanel, 1);
            Grid.SetRow(ResetActionsPanel, 0);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        StartWithWindowsToggle.IsOn = StartupManager.IsEnabled();
        MinimizeToTrayToggle.IsOn = _services.Settings.MinimizeToTray;
        ContextMenuToggle.IsOn = ContextMenuManager.IsRegistered();
        DataPathText.Text = _services.ConfigManager.DataDirectory;
        RefreshBackupStats();
        _loading = false;
    }

    private void RefreshBackupStats()
    {
        int count = _services.BackupManager.EntryCount;
        BackupStatsText.Text = count == 1
            ? "1 original folder backup saved"
            : $"{count} original folder backups saved";
    }

    private void OnStartWithWindowsToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool ok = StartupManager.SetEnabled(StartWithWindowsToggle.IsOn);
        _services.Settings.StartWithWindows = StartWithWindowsToggle.IsOn && ok;
        _services.SaveSettings();
        _services.RaiseStatus(ok
            ? (StartWithWindowsToggle.IsOn ? "Enabled Start with Windows (background mode)." : "Disabled Start with Windows.")
            : "Could not update Windows startup registry entry.");
    }

    private void OnMinimizeToTrayToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.Settings.MinimizeToTray = MinimizeToTrayToggle.IsOn;
        _services.SaveSettings();
    }

    private void OnContextMenuToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool ok = ContextMenuManager.SetEnabled(ContextMenuToggle.IsOn);
        _services.Settings.EnableExplorerContextMenu = ContextMenuToggle.IsOn && ok;
        if (ok && ContextMenuToggle.IsOn)
            _services.Settings.ContextMenuSchemaVersion = ContextMenuManager.CurrentSchemaVersion;
        _services.SaveSettings();
        _services.RaiseStatus(ok
            ? (ContextMenuToggle.IsOn
                ? "Added cascading \"Windows Customizer ▸\" menu (Win11: Right-click → Show more options)."
                : "Removed Explorer right-click menu entry.")
            : "Could not update Explorer context menu.");
    }

    private void OnOpenDataFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_services.ConfigManager.DataDirectory}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private async void OnRestoreAllClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Restore all folders to defaults?",
            Content = "This restores every customized folder back to its exact original Windows 11 appearance using saved backups.",
            PrimaryButtonText = "Restore All",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var (ok, fail) = await _services.RestoreAllFoldersAsync();
            RefreshBackupStats();
            _services.RaiseStatus(fail == 0
                ? $"Restored {ok} folder(s) to defaults."
                : $"Restored {ok} folder(s); {fail} failed.");
        }
    }

    private async void OnResetSettingsClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Reset app settings?",
            Content = "UI preferences will revert to defaults. Your customized folders and backups remain safe.",
            PrimaryButtonText = "Reset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            _services.ResetAppSettingsOnly();
            StartWithWindowsToggle.IsOn = false;
            MinimizeToTrayToggle.IsOn = true;
            App.MainWindowInstance?.ApplyThemePreference(_services.Settings.Theme);
            App.MainWindowInstance?.ApplyBackdropPreference(_services.Settings.Backdrop);
            _services.RaiseStatus("Application settings reset to defaults.");
        }
    }

    private void OnQuitAppClicked(object sender, RoutedEventArgs e)
    {
        ((App)Application.Current).RequestExit();
    }
}
