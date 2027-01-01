using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WindowsCustomizer.App.Helpers;
using WindowsCustomizer.Core.Localization;
using WindowsCustomizer.Core.Widgets;

namespace WindowsCustomizer.App.Views;

public sealed partial class WidgetsPage : Page
{
    private bool _loading;

    public WidgetsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadState();
        Localizer.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) => Localizer.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string lang) =>
        DispatcherQueue.TryEnqueue(() => { ApplyLocalization(); RebuildWidgetCards(); });

    private void LoadState()
    {
        _loading = true;
        try
        {
            ApplyLocalization();
            var s = App.Services.Settings;
            EnableWidgetsToggle.IsOn = s.EnableTaskbarWidgets;
            LockPositionsToggle.IsOn = s.WidgetsLockPositions;
            AlwaysOnTopToggle.IsOn = s.WidgetsAlwaysOnTop;
            RebuildWidgetCards();
        }
        finally { _loading = false; }
    }

    private void ApplyLocalization()
    {
        WidTitleText.Text = Localizer.T("wid_title");
        WidSubtitleText.Text = Localizer.T("wid_subtitle");
        WidEnableTitle.Text = Localizer.T("wid_enable");
        WidEnableDesc.Text = Localizer.T("wid_enable_desc");
        EnableWidgetsToggle.OnContent = Localizer.T("on");
        EnableWidgetsToggle.OffContent = Localizer.T("off");
        WidLockTitle.Text = Localizer.T("wid_lock_positions");
        WidLockDesc.Text = Localizer.T("wid_lock_desc");
        WidTopTitle.Text = Localizer.T("wid_topmost");
        WidTopDesc.Text = Localizer.T("wid_topmost_desc");
        ResetLayoutBtn.Content = Localizer.T("wid_reset_layout");
        WidAddSection.Text = Localizer.T("wid_add_section");
        WidActiveSection.Text = Localizer.T("wid_active_section");
        WidEmptyText.Text = Localizer.T("wid_empty");

        AddMediaText.Text = Localizer.T("wid_type_media");
        AddPhotoText.Text = Localizer.T("wid_type_photo");
        AddVideoText.Text = Localizer.T("wid_type_video");
        AddSysText.Text = Localizer.T("wid_type_sys");
        AddDiskText.Text = Localizer.T("wid_type_disk");
        AddNetText.Text = Localizer.T("wid_type_net");
        AddClockText.Text = Localizer.T("wid_type_clock");
        AddFocusText.Text = Localizer.T("wid_type_focus");
    }

    private void OnEnableWidgetsToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.MainWindowInstance?.SetWidgetsEnabled(EnableWidgetsToggle.IsOn);
        RebuildWidgetCards();
    }

    private void OnLockToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Services.Settings.WidgetsLockPositions = LockPositionsToggle.IsOn;
        App.Services.SaveSettingsQuiet();
    }

    private void OnTopMostToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.MainWindowInstance?.SetWidgetsAlwaysOnTop(AlwaysOnTopToggle.IsOn);
    }

    private async void OnResetLayoutClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = Localizer.T("dlg_reset_wid_title"),
            Content = Localizer.T("dlg_reset_wid_body"),
            PrimaryButtonText = Localizer.T("btn_revert"),
            CloseButtonText = Localizer.T("btn_cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        foreach (var cfg in App.Services.Settings.Widgets)
        {
            if (cfg.Anchor == TaskbarWidgetAnchor.Free)
            {
                cfg.Anchor = cfg.Size is TaskbarWidgetSize.CompactPill or TaskbarWidgetSize.WidePill
                    ? TaskbarWidgetAnchor.TaskbarLeft : TaskbarWidgetAnchor.AboveRight;
            }
        }
        App.MainWindowInstance?.RebuildWidgetsAndSave();
        RebuildWidgetCards();
    }

    private void OnQuickAddClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string typeStr || !Enum.TryParse<TaskbarWidgetType>(typeStr, out var type))
            return;

        var cfg = TaskbarWidgetConfig.CreateDefault(type);
        App.Services.Settings.Widgets.Add(cfg);
        if (!App.Services.Settings.EnableTaskbarWidgets)
        {
            _loading = true;
            EnableWidgetsToggle.IsOn = true;
            _loading = false;
            App.MainWindowInstance?.SetWidgetsEnabled(true);
        }
        else
        {
            App.MainWindowInstance?.RebuildWidgetsAndSave();
        }
        RebuildWidgetCards();
    }

    private void RebuildWidgetCards()
    {
        bool prevLoading = _loading;
        _loading = true;
        try
        {
            WidgetsListPanel.Children.Clear();
            var list = App.Services.Settings.Widgets;
            WidEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var cfg in list)
            {
                WidgetsListPanel.Children.Add(BuildWidgetCard(cfg));
            }
        }
        finally { _loading = prevLoading; }
    }

    private Border BuildWidgetCard(TaskbarWidgetConfig cfg)
    {
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["SurfaceCardStyle"],
            Padding = new Thickness(18, 14, 18, 14)
        };

        var root = new StackPanel { Spacing = 10 };

        // Header row: icon + title + enabled toggle + remove button
        var hdr = new Grid { ColumnSpacing = 12 };
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(GetTypeColor(cfg.Type))
        };
        badge.Child = new FontIcon { Glyph = GetTypeGlyph(cfg.Type), FontSize = 12, Foreground = new SolidColorBrush(Colors.White) };
        titleStack.Children.Add(badge);
        titleStack.Children.Add(new TextBlock { Text = GetTypeName(cfg.Type), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        hdr.Children.Add(titleStack);

        var enToggle = new ToggleSwitch { IsOn = cfg.Enabled, MinWidth = 0, OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        enToggle.Toggled += (_, _) =>
        {
            if (_loading) return;
            cfg.Enabled = enToggle.IsOn;
            App.MainWindowInstance?.RebuildWidgetsAndSave();
        };
        Grid.SetColumn(enToggle, 1);
        hdr.Children.Add(enToggle);

        var delBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 13 },
            Padding = new Thickness(8, 6, 8, 6),
            CornerRadius = new CornerRadius(7)
        };
        delBtn.Click += (_, _) =>
        {
            App.Services.Settings.Widgets.Remove(cfg);
            App.MainWindowInstance?.RebuildWidgetsAndSave();
            RebuildWidgetCards();
        };
        Grid.SetColumn(delBtn, 2);
        hdr.Children.Add(delBtn);
        root.Children.Add(hdr);

        // Controls row: Size, Style, Position
        var controls = new Grid { ColumnSpacing = 10, RowSpacing = 8 };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var anchorCombo = new ComboBox { Header = Localizer.T("wid_position"), HorizontalAlignment = HorizontalAlignment.Stretch };
        anchorCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_pos_tbleft"), Tag = TaskbarWidgetAnchor.TaskbarLeft });
        anchorCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_pos_tbright"), Tag = TaskbarWidgetAnchor.TaskbarRight });
        anchorCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_pos_ableft"), Tag = TaskbarWidgetAnchor.AboveLeft });
        anchorCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_pos_abright"), Tag = TaskbarWidgetAnchor.AboveRight });
        anchorCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_pos_free"), Tag = TaskbarWidgetAnchor.Free });
        anchorCombo.SelectedIndex = (int)cfg.Anchor;

        var sizeCombo = new ComboBox { Header = Localizer.T("wid_size"), HorizontalAlignment = HorizontalAlignment.Stretch };
        sizeCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_size_compact"), Tag = TaskbarWidgetSize.CompactPill });
        sizeCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_size_wide"), Tag = TaskbarWidgetSize.WidePill });
        sizeCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_size_square"), Tag = TaskbarWidgetSize.Square });
        sizeCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_size_rect"), Tag = TaskbarWidgetSize.Rectangle });
        sizeCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_size_large"), Tag = TaskbarWidgetSize.Large });
        sizeCombo.SelectedIndex = (int)cfg.Size;
        sizeCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            if (sizeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is TaskbarWidgetSize sz)
            {
                cfg.Size = sz;
                App.MainWindowInstance?.UpdateWidgetInPlace(cfg.Id);
                if (anchorCombo.SelectedIndex != (int)cfg.Anchor)
                {
                    _loading = true;
                    anchorCombo.SelectedIndex = (int)cfg.Anchor;
                    _loading = false;
                }
            }
        };
        controls.Children.Add(sizeCombo);

        var styleCombo = new ComboBox { Header = Localizer.T("wid_style"), HorizontalAlignment = HorizontalAlignment.Stretch };
        styleCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_style_fluent"), Tag = TaskbarWidgetStyle.VanillaFluent });
        styleCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_style_clear"), Tag = TaskbarWidgetStyle.Transparent });
        styleCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_style_blur"), Tag = TaskbarWidgetStyle.FrostedBlur });
        styleCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_style_glass"), Tag = TaskbarWidgetStyle.LiquidGlass });
        styleCombo.Items.Add(new ComboBoxItem { Content = Localizer.T("wid_style_solid"), Tag = TaskbarWidgetStyle.SolidMinimal });
        styleCombo.SelectedIndex = (int)cfg.Style;
        styleCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            if (styleCombo.SelectedItem is ComboBoxItem ci && ci.Tag is TaskbarWidgetStyle st)
            {
                cfg.Style = st;
                App.MainWindowInstance?.UpdateWidgetInPlace(cfg.Id);
            }
        };
        Grid.SetColumn(styleCombo, 1);
        controls.Children.Add(styleCombo);

        anchorCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            if (anchorCombo.SelectedItem is ComboBoxItem ci && ci.Tag is TaskbarWidgetAnchor an)
            {
                cfg.Anchor = an;
                App.MainWindowInstance?.UpdateWidgetInPlace(cfg.Id);
            }
        };
        Grid.SetColumn(anchorCombo, 2);
        controls.Children.Add(anchorCombo);
        root.Children.Add(controls);

        // Opacity slider + type-specific option row
        var extra = new Grid { ColumnSpacing = 14 };
        extra.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        extra.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var opSlider = new Slider
        {
            Header = $"{Localizer.T("wid_opacity")}: {(int)Math.Round(cfg.Opacity * 100)}%",
            Minimum = 25, Maximum = 100, Value = Math.Round(cfg.Opacity * 100),
            StepFrequency = 5
        };
        opSlider.ValueChanged += (_, args) =>
        {
            if (_loading) return;
            cfg.Opacity = args.NewValue / 100.0;
            opSlider.Header = $"{Localizer.T("wid_opacity")}: {(int)Math.Round(cfg.Opacity * 100)}%";
            App.MainWindowInstance?.RedrawWidget(cfg.Id);
        };
        extra.Children.Add(opSlider);

        FrameworkElement? special = BuildTypeSpecificControl(cfg);
        if (special is not null)
        {
            special.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetColumn(special, 1);
            extra.Children.Add(special);
        }
        root.Children.Add(extra);

        card.Child = root;
        return card;
    }

    private FrameworkElement? BuildTypeSpecificControl(TaskbarWidgetConfig cfg)
    {
        if (cfg.Type == TaskbarWidgetType.PhotoFrame)
        {
            var btn = new Button
            {
                Content = string.IsNullOrWhiteSpace(cfg.MediaPath) ? Localizer.T("wid_pick_photo") : Path.GetFileName(cfg.MediaPath),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 6, 12, 6)
            };
            btn.Click += async (_, _) =>
            {
                if (App.MainWindowInstance is null) return;
                string? p = await FolderPickerHelper.PickImageAsync(App.MainWindowInstance);
                if (!string.IsNullOrWhiteSpace(p))
                {
                    cfg.MediaPath = p;
                    btn.Content = Path.GetFileName(p);
                    App.MainWindowInstance.RebuildWidgetsAndSave();
                }
            };
            return btn;
        }
        if (cfg.Type == TaskbarWidgetType.VideoWidget)
        {
            var btn = new Button
            {
                Content = string.IsNullOrWhiteSpace(cfg.MediaPath) ? Localizer.T("wid_pick_video") : Path.GetFileName(cfg.MediaPath),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 6, 12, 6)
            };
            btn.Click += async (_, _) =>
            {
                if (App.MainWindowInstance is null) return;
                string? p = await FolderPickerHelper.PickVideoAsync(App.MainWindowInstance);
                if (!string.IsNullOrWhiteSpace(p))
                {
                    cfg.MediaPath = p;
                    btn.Content = Path.GetFileName(p);
                    App.MainWindowInstance.RebuildWidgetsAndSave();
                }
            };
            return btn;
        }
        if (cfg.Type == TaskbarWidgetType.DiskMonitor)
        {
            var cb = new ComboBox { Header = Localizer.T("wid_drive"), MinWidth = 92 };
            var drives = SystemTelemetryService.GetAvailableDrives();
            foreach (var d in drives) cb.Items.Add(d);
            cb.SelectedItem = drives.FirstOrDefault(d => string.Equals(d, cfg.DriveLetter, StringComparison.OrdinalIgnoreCase)) ?? drives.FirstOrDefault();
            cb.SelectionChanged += (_, _) =>
            {
                if (cb.SelectedItem is string s)
                {
                    cfg.DriveLetter = s;
                    App.MainWindowInstance?.RebuildWidgetsAndSave();
                }
            };
            return cb;
        }
        if (cfg.Type == TaskbarWidgetType.ClockWidget)
        {
            var tg = new ToggleSwitch { Header = Localizer.T("wid_seconds"), IsOn = cfg.ShowSeconds, MinWidth = 0, OnContent = Localizer.T("on"), OffContent = Localizer.T("off") };
            tg.Toggled += (_, _) => { cfg.ShowSeconds = tg.IsOn; App.MainWindowInstance?.RebuildWidgetsAndSave(); };
            return tg;
        }
        if (cfg.Type == TaskbarWidgetType.FocusTimer)
        {
            var cb = new ComboBox { Header = Localizer.T("wid_minutes"), MinWidth = 88 };
            int[] opts = [15, 25, 45, 60];
            foreach (var m in opts) cb.Items.Add(m);
            cb.SelectedItem = opts.Contains(cfg.FocusMinutes) ? cfg.FocusMinutes : 25;
            cb.SelectionChanged += (_, _) =>
            {
                if (cb.SelectedItem is int m)
                {
                    cfg.FocusMinutes = m;
                    App.MainWindowInstance?.RebuildWidgetsAndSave();
                }
            };
            return cb;
        }
        return null;
    }

    private static string GetTypeName(TaskbarWidgetType t) => t switch
    {
        TaskbarWidgetType.MediaPlayer => Localizer.T("wid_type_media"),
        TaskbarWidgetType.PhotoFrame => Localizer.T("wid_type_photo"),
        TaskbarWidgetType.VideoWidget => Localizer.T("wid_type_video"),
        TaskbarWidgetType.SystemMonitor => Localizer.T("wid_type_sys"),
        TaskbarWidgetType.DiskMonitor => Localizer.T("wid_type_disk"),
        TaskbarWidgetType.NetworkMonitor => Localizer.T("wid_type_net"),
        TaskbarWidgetType.ClockWidget => Localizer.T("wid_type_clock"),
        _ => Localizer.T("wid_type_focus")
    };

    private static string GetTypeGlyph(TaskbarWidgetType t) => t switch
    {
        TaskbarWidgetType.MediaPlayer => "\uEC4F",
        TaskbarWidgetType.PhotoFrame => "\uE91B",
        TaskbarWidgetType.VideoWidget => "\uE714",
        TaskbarWidgetType.SystemMonitor => "\uE9D9",
        TaskbarWidgetType.DiskMonitor => "\uEDA2",
        TaskbarWidgetType.NetworkMonitor => "\uE701",
        TaskbarWidgetType.ClockWidget => "\uE823",
        _ => "\uE916"
    };

    private static Windows.UI.Color GetTypeColor(TaskbarWidgetType t) => t switch
    {
        TaskbarWidgetType.MediaPlayer => Windows.UI.Color.FromArgb(255, 236, 72, 153),
        TaskbarWidgetType.PhotoFrame => Windows.UI.Color.FromArgb(255, 245, 158, 11),
        TaskbarWidgetType.VideoWidget => Windows.UI.Color.FromArgb(255, 239, 68, 68),
        TaskbarWidgetType.SystemMonitor => Windows.UI.Color.FromArgb(255, 14, 165, 233),
        TaskbarWidgetType.DiskMonitor => Windows.UI.Color.FromArgb(255, 99, 102, 241),
        TaskbarWidgetType.NetworkMonitor => Windows.UI.Color.FromArgb(255, 16, 185, 129),
        TaskbarWidgetType.ClockWidget => Windows.UI.Color.FromArgb(255, 59, 130, 246),
        _ => Windows.UI.Color.FromArgb(255, 139, 92, 246)
    };
}
