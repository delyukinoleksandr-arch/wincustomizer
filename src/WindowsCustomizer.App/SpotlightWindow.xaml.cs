using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Integration;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Spotlight;
using WinRT.Interop;

namespace WindowsCustomizer.App;

public sealed partial class SpotlightWindow : Window
{
    private readonly AppServices _services;
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hwnd;
    private SpotlightCategory _filter = SpotlightCategory.All;
    private List<SpotlightResult> _currentResults = new();
    private bool _isVisible;
    private int _searchVersion;

    public SpotlightWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        try
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        catch { }

        if (_appWindow.Presenter is OverlappedPresenter p)
        {
            p.SetBorderAndTitleBar(hasBorder: false, hasTitleBar: false);
            p.IsAlwaysOnTop = true;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
            p.IsResizable = false;
        }

        _appWindow.Resize(new SizeInt32(740, 440));
        CenterOnUpperThird();

        // Round Win32 window corners cleanly on Windows 11
        try
        {
            int pref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(_hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref pref, sizeof(int));
        }
        catch { }

        Activated += OnWindowActivated;
        ApplyLocalization();
    }

    public void ApplyLocalization()
    {
        SearchBox.PlaceholderText = Localizer.T("spot_placeholder");
        CatAllBtn.Content = Localizer.T("spot_cat_all");
        CatAppsBtn.Content = Localizer.T("spot_cat_apps");
        CatFilesBtn.Content = Localizer.T("spot_cat_files");
        CatActionsBtn.Content = Localizer.T("spot_cat_actions");
        CatClipBtn.Content = Localizer.T("spot_cat_clip");
        HintBarText.Text = Localizer.T("spot_hint");
        HotkeyChipText.Text = _services.Settings.SpotlightHotkey;
    }

    public void Toggle()
    {
        if (_isVisible) HideSpotlight();
        else ShowSpotlight();
    }

    public void ShowSpotlight()
    {
        ApplyLocalization();
        CenterOnUpperThird();
        _isVisible = true;
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        Activate();

        SearchBox.Text = string.Empty;
        SetFilter(SpotlightCategory.All);
        SearchBox.Focus(FocusState.Programmatic);
        RunSearchAsync(string.Empty);
    }

    public void HideSpotlight()
    {
        _isVisible = false;
        ShowWindow(_hwnd, SW_HIDE);
    }

    private void CenterOnUpperThird()
    {
        try
        {
            var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int w = 740, h = 440;
            int x = area.X + (area.Width - w) / 2;
            int y = area.Y + (int)(area.Height * 0.19);
            _appWindow.MoveAndResize(new RectInt32(x, y, w, h));
        }
        catch { }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && _isVisible)
        {
            HideSpotlight();
        }
    }

    private void SetFilter(SpotlightCategory cat)
    {
        _filter = cat;
        CatAllBtn.IsChecked = cat == SpotlightCategory.All;
        CatAppsBtn.IsChecked = cat == SpotlightCategory.Apps;
        CatFilesBtn.IsChecked = cat == SpotlightCategory.Files;
        CatActionsBtn.IsChecked = cat == SpotlightCategory.Actions;
        CatClipBtn.IsChecked = cat == SpotlightCategory.Clipboard;
    }

    private void OnCategoryClicked(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, CatAppsBtn)) SetFilter(SpotlightCategory.Apps);
        else if (ReferenceEquals(sender, CatFilesBtn)) SetFilter(SpotlightCategory.Files);
        else if (ReferenceEquals(sender, CatActionsBtn)) SetFilter(SpotlightCategory.Actions);
        else if (ReferenceEquals(sender, CatClipBtn)) SetFilter(SpotlightCategory.Clipboard);
        else SetFilter(SpotlightCategory.All);

        RunSearchAsync(SearchBox.Text);
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) =>
        RunSearchAsync(SearchBox.Text);

    private void RunSearchAsync(string query)
    {
        int ver = Interlocked.Increment(ref _searchVersion);
        var cat = _filter;
        var settings = _services.Settings;
        var clip = _services.ClipboardHistory.GetItems();

        Task.Run(() =>
        {
            var found = _services.SpotlightEngine.Search(query, cat, settings, clip);
            if (ver != Volatile.Read(ref _searchVersion)) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (ver != Volatile.Read(ref _searchVersion)) return;
                _currentResults = found;
                ResultsList.Items.Clear();

                foreach (var r in found)
                {
                    var row = new Grid { ColumnSpacing = 10 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var badge = new Border
                    {
                        Width = 30,
                        Height = 30,
                        CornerRadius = new CornerRadius(8),
                        Background = BitmapHelper.BrushFromHex(r.BadgeColorHex),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new FontIcon { Glyph = r.IconGlyph, FontSize = 14, Foreground = new SolidColorBrush(Colors.White) }
                    };
                    row.Children.Add(badge);

                    var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 0 };
                    text.Children.Add(new TextBlock
                    {
                        Text = r.Title,
                        FontSize = 13.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                        Foreground = new SolidColorBrush(Colors.White),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    text.Children.Add(new TextBlock
                    {
                        Text = r.Subtitle,
                        FontSize = 11,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(180, 255, 255, 255)),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    Grid.SetColumn(text, 1);
                    row.Children.Add(text);

                    ResultsList.Items.Add(new ListViewItem { Content = row, Tag = r });
                }

                if (ResultsList.Items.Count > 0)
                {
                    ResultsList.SelectedIndex = 0;
                    UpdatePreview(found[0]);
                }
                else
                {
                    PreviewBadge.Background = BitmapHelper.BrushFromHex("#64748B");
                    PreviewGlyph.Glyph = "\uE721";
                    PreviewTitle.Text = string.IsNullOrWhiteSpace(query) ? "Spotlight" : "No results";
                    PreviewMeta.Text = Localizer.T("spot_subtitle");
                    PreviewDetail.Text = string.Empty;
                }
            });
        });
    }

    private void OnResultSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is ListViewItem lvi && lvi.Tag is SpotlightResult r)
            UpdatePreview(r);
    }

    private void UpdatePreview(SpotlightResult r)
    {
        PreviewBadge.Background = BitmapHelper.BrushFromHex(r.BadgeColorHex);
        PreviewGlyph.Glyph = r.IconGlyph;
        PreviewTitle.Text = r.Title;
        PreviewMeta.Text = r.MetaLine ?? r.Subtitle;
        PreviewDetail.Text = r.PreviewDetail ?? r.Subtitle;
    }

    private void OnResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FrameworkElement fe && fe.Tag is SpotlightResult r)
            ExecuteResult(r);
        else if (ResultsList.SelectedItem is ListViewItem lvi && lvi.Tag is SpotlightResult sel)
            ExecuteResult(sel);
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            HideSpotlight();
            e.Handled = true;
            return;
        }

        bool ctrl = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (ctrl)
        {
            if (e.Key == VirtualKey.Number1) { SetFilter(SpotlightCategory.Apps); RunSearchAsync(SearchBox.Text); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number2) { SetFilter(SpotlightCategory.Files); RunSearchAsync(SearchBox.Text); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number3) { SetFilter(SpotlightCategory.Actions); RunSearchAsync(SearchBox.Text); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number4) { SetFilter(SpotlightCategory.Clipboard); RunSearchAsync(SearchBox.Text); e.Handled = true; return; }
            if (e.Key == VirtualKey.R && ResultsList.SelectedItem is ListViewItem lvi && lvi.Tag is SpotlightResult r && !string.IsNullOrWhiteSpace(r.Path))
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{r.Path}\"") { UseShellExecute = true }); } catch { }
                HideSpotlight();
                e.Handled = true;
            }
        }
    }

    private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down)
        {
            if (ResultsList.Items.Count > 0)
            {
                ResultsList.SelectedIndex = Math.Min(ResultsList.Items.Count - 1, ResultsList.SelectedIndex + 1);
                ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            }
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Up)
        {
            if (ResultsList.Items.Count > 0)
            {
                ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex - 1);
                ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            }
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            if (ResultsList.SelectedItem is ListViewItem lvi && lvi.Tag is SpotlightResult r)
            {
                ExecuteResult(r);
                e.Handled = true;
            }
        }
    }

    private void ExecuteResult(SpotlightResult r)
    {
        HideSpotlight();

        try
        {
            if (!string.IsNullOrWhiteSpace(r.CopyValue))
            {
                var dp = new DataPackage();
                dp.SetText(r.CopyValue);
                Clipboard.SetContent(dp);
                _services.RaiseStatus($"Copied: {r.Title}");
                return;
            }

            if (!string.IsNullOrWhiteSpace(r.Path))
            {
                Process.Start(new ProcessStartInfo(r.Path) { UseShellExecute = true });
                return;
            }

            if (!string.IsNullOrWhiteSpace(r.ActionId))
            {
                if (r.ActionId.StartsWith("WEB:", StringComparison.Ordinal))
                {
                    string q = Uri.EscapeDataString(r.ActionId["WEB:".Length..]);
                    Process.Start(new ProcessStartInfo($"https://www.google.com/search?q={q}") { UseShellExecute = true });
                    return;
                }

                switch (r.ActionId)
                {
                    case "NAV_FOLDERS": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("folders"); break;
                    case "NAV_SYSTEM": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("system"); break;
                    case "NAV_APPEARANCE": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("appearance"); break;
                    case "NAV_FONTS": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("fonts"); break;
                    case "NAV_UPDATES": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("updates"); break;
                    case "NAV_SETTINGS": App.MainWindowInstance?.ShowFromTray(); App.MainWindowInstance?.NavigateTo("settings"); break;
                    case "REFRESH_EXPLORER": Task.Run(() => _services.RefreshAllExplorerViews()); _services.RaiseStatus("Refreshed Explorer & Desktop."); break;
                    case "OPEN_WIN_SETTINGS": Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true }); break;
                    case "OPEN_TASK_MANAGER": Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); break;
                    case "OPEN_TERMINAL": Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true }); break;
                    case "EMPTY_RECYCLE_BIN": Task.Run(() => SHEmptyRecycleBin(IntPtr.Zero, null, 0x0001 | 0x0002 | 0x0004)); _services.RaiseStatus("Recycle Bin emptied."); break;
                    case "LOCK_PC": LockWorkStation(); break;
                }
            }
        }
        catch { }
    }

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
