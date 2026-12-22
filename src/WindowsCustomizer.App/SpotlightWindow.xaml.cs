using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Spotlight;
using WinRT.Interop;

namespace WindowsCustomizer.App;

/// <summary>
/// Authentic macOS Tahoe 26 Liquid Glass Spotlight:
/// - Idle: sleek 64px floating translucent glass pill with 4 circular category buttons
/// - Active: expands smoothly to show real native app/file icons &amp; inline Calculator card
/// - Real DesktopAcrylicBackdrop + dual-lobe specular rim + Win32 rounded capsule region
/// </summary>
public sealed partial class SpotlightWindow : Window
{
    private const int WindowWidthDip = 680;
    private const int PillHeightDip = 64;
    private const int MaxExpandedHeightDip = 438;

    private readonly AppServices _services;
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hwnd;
    private SpotlightCategory _filter = SpotlightCategory.All;
    private SpotlightResult? _calcResult;
    private bool _isVisible;
    private int _searchVersion;
    private int _lastHeightDip = PillHeightDip;

    public SpotlightWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        // Live translucent Desktop Acrylic blur behind the Liquid Glass pill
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

        // Remove standard WS_BORDER / WS_THICKFRAME residue and enable crisp Win11 glass rounding
        try
        {
            int pref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(_hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref pref, sizeof(int));
        }
        catch { }

        ApplyWindowSizeAndPosition(PillHeightDip, collapsed: true);
        Activated += OnWindowActivated;
        ApplyLocalization();
    }

    public void ApplyLocalization()
    {
        SearchBox.PlaceholderText = Localizer.T("spot_placeholder").TrimEnd('…', '.');
        ToolTipService.SetToolTip(CatAppsBtn, $"{Localizer.T("spot_cat_apps")} (Ctrl+1)");
        ToolTipService.SetToolTip(CatFilesBtn, $"{Localizer.T("spot_cat_files")} (Ctrl+2)");
        ToolTipService.SetToolTip(CatActionsBtn, $"{Localizer.T("spot_cat_actions")} (Ctrl+3)");
        ToolTipService.SetToolTip(CatClipBtn, $"{Localizer.T("spot_cat_clip")} (Ctrl+4)");
        CalcHintText.Text = Localizer.T("spot_calc_sub");
    }

    public void Toggle()
    {
        if (_isVisible) HideSpotlight();
        else ShowSpotlight();
    }

    public void ShowSpotlight()
    {
        ApplyLocalization();
        _filter = SpotlightCategory.All;
        UpdateCircleButtons();
        _calcResult = null;
        ResultsList.Items.Clear();
        CalcBanner.Visibility = Visibility.Collapsed;
        ResultsDivider.Visibility = Visibility.Collapsed;
        ResultsContainer.Visibility = Visibility.Collapsed;
        GlassShell.CornerRadius = new CornerRadius(32);

        ApplyWindowSizeAndPosition(PillHeightDip, collapsed: true);

        _isVisible = true;
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        Activate();

        SearchBox.Text = string.Empty;
        SearchBox.Focus(FocusState.Programmatic);
    }

    public void HideSpotlight()
    {
        _isVisible = false;
        ShowWindow(_hwnd, SW_HIDE);
    }

    private double GetDpiScale()
    {
        try
        {
            uint dpi = GetDpiForWindow(_hwnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch { return 1.0; }
    }

    private void ApplyWindowSizeAndPosition(int heightDip, bool collapsed)
    {
        try
        {
            double scale = GetDpiScale();
            int pxW = (int)Math.Round(WindowWidthDip * scale);
            int pxH = (int)Math.Round(heightDip * scale);
            int radiusDip = collapsed ? 32 : 26;
            int ellipsePx = (int)Math.Round(radiusDip * 2 * scale);

            var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int x = area.X + (area.Width - pxW) / 2;
            int y = area.Y + (int)(area.Height * 0.21);

            _appWindow.MoveAndResize(new RectInt32(x, y, pxW, pxH));

            // Clip exact capsule/pill silhouette cleanly so there are ZERO square blur corners!
            IntPtr rgn = CreateRoundRectRgn(0, 0, pxW + 1, pxH + 1, ellipsePx, ellipsePx);
            if (rgn != IntPtr.Zero)
            {
                SetWindowRgn(_hwnd, rgn, bRedraw: true);
            }

            _lastHeightDip = heightDip;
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

    private void UpdateCircleButtons()
    {
        CatAppsBtn.IsChecked = _filter == SpotlightCategory.Apps;
        CatFilesBtn.IsChecked = _filter == SpotlightCategory.Files;
        CatActionsBtn.IsChecked = _filter == SpotlightCategory.Actions;
        CatClipBtn.IsChecked = _filter == SpotlightCategory.Clipboard;
    }

    private void OnCategoryClicked(object sender, RoutedEventArgs e)
    {
        SpotlightCategory clicked = ReferenceEquals(sender, CatAppsBtn) ? SpotlightCategory.Apps
            : ReferenceEquals(sender, CatFilesBtn) ? SpotlightCategory.Files
            : ReferenceEquals(sender, CatActionsBtn) ? SpotlightCategory.Actions
            : SpotlightCategory.Clipboard;

        // Clicking an already-active circle toggles back to All (and collapses if empty!)
        _filter = _filter == clicked ? SpotlightCategory.All : clicked;
        UpdateCircleButtons();
        RefreshResultsOrCollapse();
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) =>
        RefreshResultsOrCollapse();

    private void RefreshResultsOrCollapse()
    {
        string q = (SearchBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q) && _filter == SpotlightCategory.All)
        {
            Interlocked.Increment(ref _searchVersion);
            _calcResult = null;
            ResultsList.Items.Clear();
            CalcBanner.Visibility = Visibility.Collapsed;
            ResultsDivider.Visibility = Visibility.Collapsed;
            ResultsContainer.Visibility = Visibility.Collapsed;
            GlassShell.CornerRadius = new CornerRadius(32);
            if (_lastHeightDip != PillHeightDip)
                ApplyWindowSizeAndPosition(PillHeightDip, collapsed: true);
            return;
        }

        RunSearchAsync(q);
    }

    private void RunSearchAsync(string query)
    {
        int ver = Interlocked.Increment(ref _searchVersion);
        var cat = _filter;
        var settings = _services.Settings;
        var clip = _services.ClipboardHistory.GetItems();

        Task.Run(() =>
        {
            var found = _services.SpotlightEngine.Search(query, cat, settings, clip, maxResults: 12);
            if (ver != Volatile.Read(ref _searchVersion)) return;

            // Pre-extract real native icons on background thread for crisp zero-jank UI!
            var iconData = found
                .Select(r => !string.IsNullOrWhiteSpace(r.Path) ? ShellIconExtractor.GetIcon(r.Path) : null)
                .ToList();

            if (ver != Volatile.Read(ref _searchVersion)) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isVisible || ver != Volatile.Read(ref _searchVersion)) return;

                _calcResult = found.FirstOrDefault(r => r.Category == SpotlightCategory.Calculator);
                var listItems = found.Where(r => r.Category != SpotlightCategory.Calculator).ToList();

                if (_calcResult is not null)
                {
                    CalcBanner.Visibility = Visibility.Visible;
                    CalcExprText.Text = _calcResult.PreviewDetail ?? query;
                    CalcResultText.Text = _calcResult.Title;
                }
                else
                {
                    CalcBanner.Visibility = Visibility.Collapsed;
                }

                ResultsList.Items.Clear();
                for (int i = 0; i < found.Count; i++)
                {
                    var r = found[i];
                    if (r.Category == SpotlightCategory.Calculator) continue;

                    var row = new Grid { ColumnSpacing = 11 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    // Authentic native shell icon when available; clean minimal glass glyph circle otherwise
                    var nativeIcon = iconData[i];
                    if (nativeIcon is not null)
                    {
                        row.Children.Add(new Image
                        {
                            Width = 28,
                            Height = 28,
                            Stretch = Stretch.Uniform,
                            VerticalAlignment = VerticalAlignment.Center,
                            Source = BitmapHelper.ToWriteableBitmap(nativeIcon)
                        });
                    }
                    else
                    {
                        row.Children.Add(new Border
                        {
                            Width = 28,
                            Height = 28,
                            CornerRadius = new CornerRadius(8),
                            Background = BitmapHelper.BrushFromHex(r.BadgeColorHex),
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = new FontIcon { Glyph = r.IconGlyph, FontSize = 13.5, Foreground = new SolidColorBrush(Colors.White) }
                        });
                    }

                    var titleBlock = new TextBlock
                    {
                        Text = r.Title,
                        FontSize = 13.5,
                        FontWeight = FontWeights.Normal,
                        Foreground = new SolidColorBrush(Colors.White),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Grid.SetColumn(titleBlock, 1);
                    row.Children.Add(titleBlock);

                    string rightTag = r.Category switch
                    {
                        SpotlightCategory.Apps => "App",
                        SpotlightCategory.Files => r.MetaLine ?? "File",
                        SpotlightCategory.Actions => "Action",
                        SpotlightCategory.Clipboard => r.Subtitle,
                        SpotlightCategory.Web => "Web",
                        _ => string.Empty
                    };
                    var metaBlock = new TextBlock
                    {
                        Text = rightTag,
                        FontSize = 11,
                        Foreground = new SolidColorBrush(Color.FromArgb(148, 255, 255, 255)),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(metaBlock, 2);
                    row.Children.Add(metaBlock);

                    ResultsList.Items.Add(new ListViewItem { Content = row, Tag = r });
                }

                // Only leave SelectedIndex=-1 when calc banner is shown so Enter copies math immediately;
                // pressing Down selects item 0!
                if (ResultsList.Items.Count > 0)
                    ResultsList.SelectedIndex = _calcResult is null ? 0 : -1;

                // Dynamically size height to fit ONLY the real results (exact Apple Spotlight behavior!)
                bool hasAny = _calcResult is not null || listItems.Count > 0;
                ResultsDivider.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
                ResultsContainer.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
                GlassShell.CornerRadius = new CornerRadius(hasAny ? 26 : 32);

                int calcH = _calcResult is not null ? 74 : 0;
                int rowsH = Math.Min(listItems.Count, 7) * 44;
                int targetH = hasAny ? Math.Clamp(PillHeightDip + 22 + calcH + rowsH + 22, 148, MaxExpandedHeightDip) : PillHeightDip;

                if (Math.Abs(targetH - _lastHeightDip) > 2)
                {
                    ApplyWindowSizeAndPosition(targetH, collapsed: !hasAny);
                }
            });
        });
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
            if (e.Key == VirtualKey.Number1) { _filter = _filter == SpotlightCategory.Apps ? SpotlightCategory.All : SpotlightCategory.Apps; UpdateCircleButtons(); RefreshResultsOrCollapse(); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number2) { _filter = _filter == SpotlightCategory.Files ? SpotlightCategory.All : SpotlightCategory.Files; UpdateCircleButtons(); RefreshResultsOrCollapse(); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number3) { _filter = _filter == SpotlightCategory.Actions ? SpotlightCategory.All : SpotlightCategory.Actions; UpdateCircleButtons(); RefreshResultsOrCollapse(); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number4) { _filter = _filter == SpotlightCategory.Clipboard ? SpotlightCategory.All : SpotlightCategory.Clipboard; UpdateCircleButtons(); RefreshResultsOrCollapse(); e.Handled = true; return; }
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
            else if (_calcResult is not null)
            {
                ExecuteResult(_calcResult);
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
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
