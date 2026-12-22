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
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Spotlight;
using WinRT.Interop;

namespace WindowsCustomizer.App;

/// <summary>
/// Pixel-faithful macOS Tahoe 26 Liquid Glass Spotlight:
/// - Idle state: 5 genuinely separate floating frosted glass islands (410×56 pill + 4× 56×56 circles)
///   clipped precisely via Win32 CombineRgn(RGN_OR) so desktop wallpaper breathes right through every gap.
/// - Expanded state: single unified Liquid Glass card with dynamic header icon, category chip,
///   inline ghost suggestion pill, real native Windows icons, and crisp 2-line rows.
/// - Automatically matches Light / Dark / System theme!
/// </summary>
public sealed partial class SpotlightWindow : Window
{
    private const int TotalWidthDip = 674;
    private const int IdleHeightDip = 56;
    private const int PillWidthDip = 410;
    private const int CircleSizeDip = 56;
    private const int CircleGapDip = 10;
    private const int MaxExpandedHeightDip = 442;

    private readonly AppServices _services;
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hwnd;
    private SpotlightCategory _filter = SpotlightCategory.All;
    private SpotlightResult? _calcResult;
    private bool _isVisible;
    private bool _isExpanded;
    private bool _syncingText;
    private bool _isDark = true;
    private int _searchVersion;
    private int _lastHeightDip = IdleHeightDip;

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

        ApplyThemePalette();
        ApplyIdleIslandsGeometry();
        Activated += OnWindowActivated;
        ApplyLocalization();
    }

    private bool ResolveIsDark()
    {
        return _services.Settings.Theme switch
        {
            AppThemePreference.Light => false,
            AppThemePreference.Dark => true,
            _ => App.MainWindowInstance?.RootGridRequestedThemeIsDark() ?? true
        };
    }

    private void ApplyThemePalette()
    {
        _isDark = ResolveIsDark();
        RootGrid.RequestedTheme = _isDark ? ElementTheme.Dark : ElementTheme.Light;

        Brush glassFill;
        Brush glassBorder;
        Brush fgPrimary;
        Brush fgSecondary;
        Brush fgPlaceholder;
        Brush dividerBrush;
        Brush chipBg;
        Brush calcBg;

        if (_isDark)
        {
            // Dark smoky Liquid Glass (matches Screenshot 4!)
            glassFill = MakeDiagGradient(Color.FromArgb(88, 22, 34, 48), Color.FromArgb(108, 12, 20, 32));
            glassBorder = MakeDiagGradient(Color.FromArgb(115, 255, 255, 255), Color.FromArgb(36, 255, 255, 255));
            fgPrimary = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255));
            fgSecondary = new SolidColorBrush(Color.FromArgb(170, 226, 234, 246));
            fgPlaceholder = new SolidColorBrush(Color.FromArgb(150, 210, 220, 235));
            dividerBrush = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255));
            chipBg = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255));
            calcBg = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255));
        }
        else
        {
            // Luminous frosted white-cream Liquid Glass (matches Screenshots 1, 2, 3, 5!)
            glassFill = MakeDiagGradient(Color.FromArgb(182, 255, 255, 255), Color.FromArgb(150, 240, 244, 250));
            glassBorder = MakeDiagGradient(Color.FromArgb(215, 255, 255, 255), Color.FromArgb(95, 195, 205, 220));
            fgPrimary = new SolidColorBrush(Color.FromArgb(238, 28, 30, 36));
            fgSecondary = new SolidColorBrush(Color.FromArgb(175, 76, 80, 92));
            fgPlaceholder = new SolidColorBrush(Color.FromArgb(145, 92, 96, 108));
            dividerBrush = new SolidColorBrush(Color.FromArgb(36, 0, 0, 0));
            chipBg = new SolidColorBrush(Color.FromArgb(28, 0, 0, 0));
            calcBg = new SolidColorBrush(Color.FromArgb(22, 0, 0, 0));
        }

        // Apply to Idle Pill + 4 Floating Circles
        IdlePillBorder.Background = glassFill;
        IdlePillBorder.BorderBrush = glassBorder;
        IdleSearchGlyph.Foreground = fgSecondary;
        IdleSearchBox.Foreground = fgPrimary;
        IdleSearchBox.PlaceholderForeground = fgPlaceholder;

        foreach (var btn in new[] { CircleAppsBtn, CircleFilesBtn, CircleActionsBtn, CircleClipBtn })
        {
            btn.Background = glassFill;
            btn.BorderBrush = glassBorder;
        }
        foreach (var icon in new[] { CircleAppsIcon, CircleFilesIcon, CircleActionsIcon, CircleClipIcon })
        {
            icon.Foreground = fgSecondary;
        }

        // Apply to Expanded Card
        ExpandedCard.Background = glassFill;
        ExpandedCard.BorderBrush = glassBorder;
        ExpLeadingGlyph.Foreground = fgSecondary;
        ExpSearchBox.Foreground = fgPrimary;
        ExpSearchBox.PlaceholderForeground = fgPlaceholder;
        ExpClearGlyph.Foreground = fgSecondary;
        ExpDivider.Fill = dividerBrush;
        ExpCategoryChip.Background = chipBg;
        ExpCategoryChipText.Foreground = fgPrimary;
        GhostPill.Background = chipBg;
        GhostPillText.Foreground = fgSecondary;
        CalcBanner.Background = calcBg;
        CalcBanner.BorderBrush = dividerBrush;
        CalcExprText.Foreground = fgSecondary;
        CalcHintText.Foreground = fgPlaceholder;
        CalcResultText.Foreground = fgPrimary;
    }

    private static LinearGradientBrush MakeDiagGradient(Color c0, Color c1)
    {
        var b = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        b.GradientStops.Add(new GradientStop { Color = c0, Offset = 0.0 });
        b.GradientStops.Add(new GradientStop { Color = c1, Offset = 1.0 });
        return b;
    }

    public void ApplyLocalization()
    {
        string ph = Localizer.T("spot_placeholder").TrimEnd('…', '.');
        IdleSearchBox.PlaceholderText = ph;
        ExpSearchBox.PlaceholderText = ph;
        ToolTipService.SetToolTip(CircleAppsBtn, $"{Localizer.T("spot_cat_apps")} (Ctrl+1)");
        ToolTipService.SetToolTip(CircleFilesBtn, $"{Localizer.T("spot_cat_files")} (Ctrl+2)");
        ToolTipService.SetToolTip(CircleActionsBtn, $"{Localizer.T("spot_cat_actions")} (Ctrl+3)");
        ToolTipService.SetToolTip(CircleClipBtn, $"{Localizer.T("spot_cat_clip")} (Ctrl+4)");
        CalcHintText.Text = Localizer.T("spot_calc_sub");
    }

    public void Toggle()
    {
        if (_isVisible) HideSpotlight();
        else ShowSpotlight();
    }

    public void ShowSpotlight()
    {
        ApplyThemePalette();
        ApplyLocalization();
        SwitchToIdleMode();

        _isVisible = true;
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        Activate();
        IdleSearchBox.Focus(FocusState.Programmatic);
    }

    public void HideSpotlight()
    {
        _isVisible = false;
        ShowWindow(_hwnd, SW_HIDE);
    }

    private void SwitchToIdleMode()
    {
        Interlocked.Increment(ref _searchVersion);
        _isExpanded = false;
        _filter = SpotlightCategory.All;
        _calcResult = null;
        ResultsList.Items.Clear();

        _syncingText = true;
        IdleSearchBox.Text = string.Empty;
        ExpSearchBox.Text = string.Empty;
        _syncingText = false;

        ExpandedCard.Visibility = Visibility.Collapsed;
        IdleIslandsGrid.Visibility = Visibility.Visible;
        GhostPill.Visibility = Visibility.Collapsed;
        ExpCategoryChip.Visibility = Visibility.Collapsed;
        CalcBanner.Visibility = Visibility.Collapsed;

        ApplyIdleIslandsGeometry();
    }

    private void SwitchToExpandedMode(SpotlightCategory category, string initialText)
    {
        _isExpanded = true;
        _filter = category;
        UpdateExpandedHeaderVisuals();

        _syncingText = true;
        ExpSearchBox.Text = initialText;
        ExpSearchBox.SelectionStart = initialText.Length;
        _syncingText = false;

        IdleIslandsGrid.Visibility = Visibility.Collapsed;
        ExpandedCard.Visibility = Visibility.Visible;
        ExpandedCard.Height = Math.Max(148, _lastHeightDip);

        ApplyExpandedCardGeometry(Math.Max(148, _lastHeightDip));
        ExpSearchBox.Focus(FocusState.Programmatic);
        RunSearchAsync(initialText);
    }

    private void UpdateExpandedHeaderVisuals()
    {
        switch (_filter)
        {
            case SpotlightCategory.Apps:
                ExpLeadingGlyph.Glyph = "\uE71D";
                ExpCategoryChip.Visibility = Visibility.Visible;
                ExpCategoryChipText.Text = Localizer.T("spot_cat_apps");
                break;
            case SpotlightCategory.Files:
                ExpLeadingGlyph.Glyph = "\uE8B7";
                ExpCategoryChip.Visibility = Visibility.Visible;
                ExpCategoryChipText.Text = Localizer.T("spot_cat_files");
                break;
            case SpotlightCategory.Actions:
                ExpLeadingGlyph.Glyph = "\uE81E";
                ExpCategoryChip.Visibility = Visibility.Visible;
                ExpCategoryChipText.Text = Localizer.T("spot_cat_actions");
                break;
            case SpotlightCategory.Clipboard:
                ExpLeadingGlyph.Glyph = "\uE8C8";
                ExpCategoryChip.Visibility = Visibility.Visible;
                ExpCategoryChipText.Text = Localizer.T("spot_cat_clip");
                break;
            default:
                ExpLeadingGlyph.Glyph = "\uE721";
                ExpCategoryChip.Visibility = Visibility.Collapsed;
                break;
        }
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

    /// <summary>
    /// Creates 5 genuinely SEPARATE floating Win32 regions (pill + 4 circles)
    /// combined via RGN_OR so desktop wallpaper is 100% visible through every gap!
    /// </summary>
    private void ApplyIdleIslandsGeometry()
    {
        try
        {
            double s = GetDpiScale();
            int pxW = (int)Math.Round(TotalWidthDip * s);
            int pxH = (int)Math.Round(IdleHeightDip * s);

            var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int x = area.X + (area.Width - pxW) / 2;
            int y = area.Y + (int)(area.Height * 0.22);
            _appWindow.MoveAndResize(new RectInt32(x, y, pxW, pxH));

            int pillW = (int)Math.Round(PillWidthDip * s);
            int circ = (int)Math.Round(CircleSizeDip * s);
            int gap = (int)Math.Round(CircleGapDip * s);

            IntPtr combined = CreateRoundRectRgn(0, 0, pillW + 1, pxH + 1, pxH + 1, pxH + 1);
            int curX = pillW + gap;
            for (int i = 0; i < 4; i++)
            {
                IntPtr circleRgn = CreateEllipticRgn(curX, 0, curX + circ + 1, circ + 1);
                CombineRgn(combined, combined, circleRgn, RGN_OR);
                DeleteObject(circleRgn);
                curX += circ + gap;
            }

            SetWindowRgn(_hwnd, combined, bRedraw: true);
            _lastHeightDip = IdleHeightDip;
        }
        catch { }
    }

    private void ApplyExpandedCardGeometry(int heightDip)
    {
        try
        {
            double s = GetDpiScale();
            int pxW = (int)Math.Round(TotalWidthDip * s);
            int pxH = (int)Math.Round(heightDip * s);
            int ellipse = (int)Math.Round(26 * 2 * s);

            var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int x = area.X + (area.Width - pxW) / 2;
            int y = area.Y + (int)(area.Height * 0.22);
            _appWindow.MoveAndResize(new RectInt32(x, y, pxW, pxH));
            ExpandedCard.Height = heightDip;

            IntPtr rgn = CreateRoundRectRgn(0, 0, pxW + 1, pxH + 1, ellipse, ellipse);
            SetWindowRgn(_hwnd, rgn, bRedraw: true);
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

    private void OnIdleSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingText) return;
        string txt = IdleSearchBox.Text ?? string.Empty;
        if (!string.IsNullOrEmpty(txt))
        {
            SwitchToExpandedMode(SpotlightCategory.All, txt);
        }
    }

    private void OnIdleSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            HideSpotlight();
            e.Handled = true;
        }
    }

    private void OnCircleCategoryClicked(object sender, RoutedEventArgs e)
    {
        var cat = ReferenceEquals(sender, CircleAppsBtn) ? SpotlightCategory.Apps
            : ReferenceEquals(sender, CircleFilesBtn) ? SpotlightCategory.Files
            : ReferenceEquals(sender, CircleActionsBtn) ? SpotlightCategory.Actions
            : SpotlightCategory.Clipboard;
        SwitchToExpandedMode(cat, string.Empty);
    }

    private void OnExpSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingText) return;
        string txt = ExpSearchBox.Text ?? string.Empty;
        if (string.IsNullOrEmpty(txt) && _filter == SpotlightCategory.All)
        {
            SwitchToIdleMode();
            IdleSearchBox.Focus(FocusState.Programmatic);
            return;
        }
        RunSearchAsync(txt);
    }

    private void OnClearToIdleClicked(object sender, RoutedEventArgs e)
    {
        SwitchToIdleMode();
        IdleSearchBox.Focus(FocusState.Programmatic);
    }

    private void RunSearchAsync(string query)
    {
        int ver = Interlocked.Increment(ref _searchVersion);
        var cat = _filter;
        var settings = _services.Settings;
        var clip = _services.ClipboardHistory.GetItems();

        Task.Run(() =>
        {
            var found = _services.SpotlightEngine.Search(query, cat, settings, clip, maxResults: 10);
            if (ver != Volatile.Read(ref _searchVersion)) return;

            var icons = found
                .Select(r => !string.IsNullOrWhiteSpace(r.Path) ? ShellIconExtractor.GetIcon(r.Path) : null)
                .ToList();

            if (ver != Volatile.Read(ref _searchVersion)) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isVisible || !_isExpanded || ver != Volatile.Read(ref _searchVersion)) return;

                _calcResult = found.FirstOrDefault(r => r.Category == SpotlightCategory.Calculator);
                var listItems = found.Where(r => r.Category != SpotlightCategory.Calculator).ToList();

                // Inline ghost suggestion pill (matches "— Make Archive" in Screenshot 5!)
                var topMatch = listItems.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(query) && topMatch is not null && _calcResult is null)
                {
                    GhostPill.Visibility = Visibility.Visible;
                    GhostPillText.Text = $"— {topMatch.Title}";
                }
                else
                {
                    GhostPill.Visibility = Visibility.Collapsed;
                }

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

                Brush fgPrimary = new SolidColorBrush(_isDark ? Color.FromArgb(245, 255, 255, 255) : Color.FromArgb(238, 28, 30, 36));
                Brush fgSub = new SolidColorBrush(_isDark ? Color.FromArgb(165, 214, 224, 240) : Color.FromArgb(160, 84, 88, 100));
                Brush pillBg = new SolidColorBrush(_isDark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0));

                ResultsList.Items.Clear();
                for (int i = 0; i < found.Count; i++)
                {
                    var r = found[i];
                    if (r.Category == SpotlightCategory.Calculator) continue;

                    var row = new Grid { ColumnSpacing = 12 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    // Native icon or crisp rounded badge
                    var native = icons[i];
                    if (native is not null)
                    {
                        row.Children.Add(new Image
                        {
                            Width = 30,
                            Height = 30,
                            Stretch = Stretch.Uniform,
                            VerticalAlignment = VerticalAlignment.Center,
                            Source = BitmapHelper.ToWriteableBitmap(native)
                        });
                    }
                    else
                    {
                        row.Children.Add(new Border
                        {
                            Width = 30,
                            Height = 30,
                            CornerRadius = new CornerRadius(8),
                            Background = BitmapHelper.BrushFromHex(r.BadgeColorHex),
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = new FontIcon { Glyph = r.IconGlyph, FontSize = 14.5, Foreground = new SolidColorBrush(Colors.White) }
                        });
                    }

                    // Crisp 2-line layout matching Screenshots 4 & 5!
                    var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
                    info.Children.Add(new TextBlock
                    {
                        Text = r.Title,
                        FontSize = 14,
                        FontWeight = FontWeights.Medium,
                        Foreground = fgPrimary,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    info.Children.Add(new TextBlock
                    {
                        Text = r.Subtitle,
                        FontSize = 11.5,
                        Foreground = fgSub,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    Grid.SetColumn(info, 1);
                    row.Children.Add(info);

                    // Subtle right tag pill (matches Screenshot 5!)
                    string tagText = r.Category switch
                    {
                        SpotlightCategory.Apps => "App",
                        SpotlightCategory.Files => r.MetaLine ?? "File",
                        SpotlightCategory.Actions => "Action",
                        SpotlightCategory.Clipboard => "Copy",
                        SpotlightCategory.Web => "Web",
                        _ => string.Empty
                    };
                    if (!string.IsNullOrEmpty(tagText))
                    {
                        var tag = new Border
                        {
                            CornerRadius = new CornerRadius(7),
                            Padding = new Thickness(9, 3, 9, 3),
                            Background = pillBg,
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = new TextBlock { Text = tagText, FontSize = 11, Foreground = fgSub }
                        };
                        Grid.SetColumn(tag, 2);
                        row.Children.Add(tag);
                    }

                    ResultsList.Items.Add(new ListViewItem { Content = row, Tag = r });
                }

                if (ResultsList.Items.Count > 0)
                    ResultsList.SelectedIndex = _calcResult is null ? 0 : -1;

                int calcH = _calcResult is not null ? 78 : 0;
                int rowsH = Math.Min(listItems.Count, 6) * 56;
                int targetH = Math.Clamp(58 + 20 + calcH + Math.Max(rowsH, listItems.Count == 0 && _calcResult is null ? 58 : 0), 136, MaxExpandedHeightDip);
                if (Math.Abs(targetH - _lastHeightDip) > 2)
                {
                    ApplyExpandedCardGeometry(targetH);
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
            if (_isExpanded)
            {
                SwitchToIdleMode();
                IdleSearchBox.Focus(FocusState.Programmatic);
            }
            else
            {
                HideSpotlight();
            }
            e.Handled = true;
            return;
        }

        bool ctrl = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (ctrl)
        {
            if (e.Key == VirtualKey.Number1) { SwitchToExpandedMode(SpotlightCategory.Apps, ExpSearchBox.Text); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number2) { SwitchToExpandedMode(SpotlightCategory.Files, ExpSearchBox.Text); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number3) { SwitchToExpandedMode(SpotlightCategory.Actions, ExpSearchBox.Text); e.Handled = true; return; }
            if (e.Key == VirtualKey.Number4) { SwitchToExpandedMode(SpotlightCategory.Clipboard, ExpSearchBox.Text); e.Handled = true; return; }
            if (e.Key == VirtualKey.R && ResultsList.SelectedItem is ListViewItem lvi && lvi.Tag is SpotlightResult r && !string.IsNullOrWhiteSpace(r.Path))
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{r.Path}\"") { UseShellExecute = true }); } catch { }
                HideSpotlight();
                e.Handled = true;
            }
        }
    }

    private void OnExpSearchKeyDown(object sender, KeyRoutedEventArgs e)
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
    private const int RGN_OR = 2;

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

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateEllipticRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
