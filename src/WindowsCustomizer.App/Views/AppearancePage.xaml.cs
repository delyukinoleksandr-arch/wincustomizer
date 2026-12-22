using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.App.Views;

public sealed partial class AppearancePage : Page
{
    private readonly AppServices _services;
    private bool _loading;

    public AppearancePage()
    {
        _services = App.Services;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        SelectByTag(ThemeCombo, _services.Settings.Theme.ToString());
        SelectByTag(BackdropCombo, _services.Settings.Backdrop.ToString());
        SelectByTag(DefaultMaterialCombo, _services.Settings.GlobalMaterial.ToString());
        GlobalSyncToggle.IsOn = _services.Settings.SyncWithWindowsAccent;
        _loading = false;
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ThemeCombo.SelectedItem is ComboBoxItem item && Enum.TryParse<AppThemePreference>(item.Tag as string, out var theme))
        {
            _services.Settings.Theme = theme;
            _services.SaveSettings();
            App.MainWindowInstance?.ApplyThemePreference(theme);
        }
    }

    private void OnBackdropChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (BackdropCombo.SelectedItem is ComboBoxItem item && Enum.TryParse<AppBackdropPreference>(item.Tag as string, out var backdrop))
        {
            _services.Settings.Backdrop = backdrop;
            _services.SaveSettings();
            App.MainWindowInstance?.ApplyBackdropPreference(backdrop);
        }
    }

    private void OnGlobalSyncToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.Settings.SyncWithWindowsAccent = GlobalSyncToggle.IsOn;
        if (GlobalSyncToggle.IsOn) _services.Settings.GlobalColorHex = _services.CurrentAccentHex;
        _services.SaveSettings();
    }

    private void OnDefaultMaterialChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DefaultMaterialCombo.SelectedItem is ComboBoxItem item && Enum.TryParse<FolderMaterial>(item.Tag as string, out var mat))
        {
            _services.Settings.GlobalMaterial = mat;
            _services.Settings.GlobalParameters = MaterialParameters.DefaultFor(mat);
            _services.SaveSettings();
        }
    }
}
