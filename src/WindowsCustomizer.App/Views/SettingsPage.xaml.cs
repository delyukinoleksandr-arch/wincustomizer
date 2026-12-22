using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Integration;
using WindowsCustomizer.Core.Localization;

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
        SelectLanguageByTag(_services.Settings.Language);
        DataPathText.Text = _services.ConfigManager.DataDirectory;
        ApplyLocalization();
        _loading = false;
    }

    private void SelectLanguageByTag(string? code)
    {
        string normalized = Localizer.NormalizeCode(code);
        foreach (var item in LanguageCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, normalized, StringComparison.OrdinalIgnoreCase))
            {
                LanguageCombo.SelectedItem = item;
                return;
            }
        }
        LanguageCombo.SelectedIndex = 0;
    }

    private void ApplyLocalization()
    {
        PageTitleText.Text = Localizer.T("set_title");
        PageSubtitleText.Text = Localizer.T("set_subtitle");
        SecStartupText.Text = Localizer.T("set_sec_startup");
        StartWinTitle.Text = Localizer.T("set_start_win");
        StartWinDesc.Text = Localizer.T("set_start_win_desc");
        StartWithWindowsToggle.OnContent = Localizer.T("on");
        StartWithWindowsToggle.OffContent = Localizer.T("off");
        TrayTitle.Text = Localizer.T("set_tray");
        TrayDesc.Text = Localizer.T("set_tray_desc");
        MinimizeToTrayToggle.OnContent = Localizer.T("on");
        MinimizeToTrayToggle.OffContent = Localizer.T("off");
        CtxTitle.Text = Localizer.T("set_ctx");
        CtxDesc.Text = Localizer.T("set_ctx_desc");
        ContextMenuToggle.OnContent = Localizer.T("on");
        ContextMenuToggle.OffContent = Localizer.T("off");
        LangTitle.Text = Localizer.T("set_lang");
        LangDesc.Text = Localizer.T("set_lang_desc");
        SecBackupText.Text = Localizer.T("set_sec_backup");
        OpenDataBtn.Content = Localizer.T("set_open_data");
        RestoreAllBtn.Content = Localizer.T("set_restore_all");
        SecAppText.Text = Localizer.T("set_sec_app");
        ResetTitle.Text = Localizer.T("set_reset");
        ResetDesc.Text = Localizer.T("set_reset_desc");
        ResetSettingsBtn.Content = Localizer.T("set_reset_btn");
        QuitBtn.Content = Localizer.T("set_quit");
        RefreshBackupStats();
    }

    private void RefreshBackupStats()
    {
        int count = _services.BackupManager.EntryCount;
        BackupStatsText.Text = count == 1
            ? Localizer.T("set_backups_one")
            : Localizer.T("set_backups_many", count);
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (LanguageCombo.SelectedItem is ComboBoxItem item && item.Tag is string code)
        {
            _services.SetLanguage(code);
            ApplyLocalization();
            _services.RaiseStatus($"Language: {item.Content}");
        }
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
            Title = Localizer.T("dlg_restore_all_title"),
            Content = Localizer.T("dlg_restore_all_body"),
            PrimaryButtonText = Localizer.T("btn_restore_all"),
            CloseButtonText = Localizer.T("btn_cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            RestoreAllBtn.IsEnabled = false;
            try
            {
                var (fOk, sOk, aOk, fail) = await _services.RestoreEverythingAsync();
                RefreshBackupStats();
                string appsMsg = aOk > 0 ? $", {aOk} app(s)" : "";
                _services.RaiseStatus(fail == 0
                    ? $"Restored everything: {fOk} folder(s), {sOk} system icon(s){appsMsg}."
                    : $"Restored {fOk} folder(s), {sOk} system icon(s){appsMsg}; {fail} failed.");
            }
            finally
            {
                RestoreAllBtn.IsEnabled = true;
            }
        }
    }

    private async void OnResetSettingsClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = Localizer.T("set_reset"),
            Content = Localizer.T("set_reset_desc"),
            PrimaryButtonText = Localizer.T("set_reset_btn"),
            CloseButtonText = Localizer.T("btn_cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            _services.ResetAppSettingsOnly();
            _services.SetLanguage("en-US");
            _loading = true;
            StartWithWindowsToggle.IsOn = false;
            MinimizeToTrayToggle.IsOn = true;
            SelectLanguageByTag("en-US");
            ApplyLocalization();
            _loading = false;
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
