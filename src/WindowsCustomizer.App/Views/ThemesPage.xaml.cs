using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WindowsCustomizer.App.Views;

public sealed partial class ThemesPage : Page
{
    public ThemesPage()
    {
        InitializeComponent();
    }

    private void OnGoToIconsClicked(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateTo("icons");
    }
}
