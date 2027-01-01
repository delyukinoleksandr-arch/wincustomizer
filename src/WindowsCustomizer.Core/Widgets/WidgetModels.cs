namespace WindowsCustomizer.Core.Widgets;

public enum TaskbarWidgetType
{
    MediaPlayer = 0,
    PhotoFrame = 1,
    VideoWidget = 2,
    SystemMonitor = 3,
    DiskMonitor = 4,
    NetworkMonitor = 5,
    ClockWidget = 6,
    FocusTimer = 7
}

public enum TaskbarWidgetSize
{
    /// <summary>Compact pill designed to sit inside the Windows 11 taskbar height (~36px).</summary>
    CompactPill = 0,
    /// <summary>Wide pill designed to sit inside the Windows 11 taskbar height (~36px).</summary>
    WidePill = 1,
    /// <summary>Square card floating cleanly right above the taskbar (~108x108).</summary>
    Square = 2,
    /// <summary>Rectangular card floating cleanly right above the taskbar (~236x108).</summary>
    Rectangle = 3,
    /// <summary>Large card floating cleanly right above the taskbar (~300x136).</summary>
    Large = 4
}

public enum TaskbarWidgetStyle
{
    /// <summary>Adapts automatically to Windows Light/Dark mode with classic subtle Fluent surface.</summary>
    VanillaFluent = 0,
    /// <summary>Almost completely transparent — blends seamlessly into TranslucentTB / clear taskbars.</summary>
    Transparent = 1,
    /// <summary>Live frosted backdrop blur — blends seamlessly into blurred/acrylic taskbars.</summary>
    FrostedBlur = 2,
    /// <summary>Signature Apple-inspired Liquid Glass with live refraction &amp; specular rim.</summary>
    LiquidGlass = 3,
    /// <summary>Clean opaque minimal card with hairline border.</summary>
    SolidMinimal = 4
}

public enum TaskbarWidgetAnchor
{
    TaskbarLeft = 0,
    TaskbarRight = 1,
    AboveLeft = 2,
    AboveRight = 3,
    Free = 4
}

public sealed class TaskbarWidgetConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public bool Enabled { get; set; } = true;
    public TaskbarWidgetType Type { get; set; } = TaskbarWidgetType.MediaPlayer;
    public TaskbarWidgetSize Size { get; set; } = TaskbarWidgetSize.WidePill;
    public TaskbarWidgetStyle Style { get; set; } = TaskbarWidgetStyle.FrostedBlur;
    public TaskbarWidgetAnchor Anchor { get; set; } = TaskbarWidgetAnchor.TaskbarLeft;

    public double Opacity { get; set; } = 0.94;
    public string? CustomTintHex { get; set; }
    public string? MediaPath { get; set; }
    public string DriveLetter { get; set; } = @"C:\";
    public bool ShowSeconds { get; set; } = false;
    public int FocusMinutes { get; set; } = 25;

    public int FreeX { get; set; } = 24;
    public int FreeY { get; set; } = 24;

    public static (int WidthDip, int HeightDip) GetDimensionsDip(TaskbarWidgetType type, TaskbarWidgetSize size)
    {
        return size switch
        {
            TaskbarWidgetSize.CompactPill => type switch
            {
                TaskbarWidgetType.ClockWidget => (92, 36),
                TaskbarWidgetType.FocusTimer => (100, 36),
                TaskbarWidgetType.PhotoFrame or TaskbarWidgetType.VideoWidget => (40, 36),
                TaskbarWidgetType.DiskMonitor => (116, 36),
                TaskbarWidgetType.NetworkMonitor => (124, 36),
                TaskbarWidgetType.SystemMonitor => (128, 36),
                _ => (176, 36) // MediaPlayer compact
            },
            TaskbarWidgetSize.WidePill => type switch
            {
                TaskbarWidgetType.ClockWidget => (148, 36),
                TaskbarWidgetType.FocusTimer => (148, 36),
                TaskbarWidgetType.PhotoFrame or TaskbarWidgetType.VideoWidget => (76, 36),
                TaskbarWidgetType.DiskMonitor => (186, 36),
                TaskbarWidgetType.NetworkMonitor => (188, 36),
                TaskbarWidgetType.SystemMonitor => (196, 36),
                _ => (256, 36) // MediaPlayer wide pill
            },
            TaskbarWidgetSize.Square => (116, 116),
            TaskbarWidgetSize.Rectangle => (248, 108),
            TaskbarWidgetSize.Large => (304, 140),
            _ => (200, 36)
        };
    }

    public static TaskbarWidgetConfig CreateDefault(TaskbarWidgetType type)
    {
        var cfg = new TaskbarWidgetConfig
        {
            Type = type,
            Style = TaskbarWidgetStyle.FrostedBlur,
            Opacity = 0.94
        };

        switch (type)
        {
            case TaskbarWidgetType.MediaPlayer:
                cfg.Size = TaskbarWidgetSize.WidePill;
                cfg.Anchor = TaskbarWidgetAnchor.TaskbarLeft;
                break;
            case TaskbarWidgetType.PhotoFrame:
            case TaskbarWidgetType.VideoWidget:
                cfg.Size = TaskbarWidgetSize.Square;
                cfg.Anchor = TaskbarWidgetAnchor.AboveRight;
                break;
            case TaskbarWidgetType.SystemMonitor:
                cfg.Size = TaskbarWidgetSize.CompactPill;
                cfg.Anchor = TaskbarWidgetAnchor.TaskbarLeft;
                break;
            case TaskbarWidgetType.DiskMonitor:
                cfg.Size = TaskbarWidgetSize.CompactPill;
                cfg.Anchor = TaskbarWidgetAnchor.TaskbarLeft;
                cfg.DriveLetter = @"C:\";
                break;
            case TaskbarWidgetType.NetworkMonitor:
                cfg.Size = TaskbarWidgetSize.CompactPill;
                cfg.Anchor = TaskbarWidgetAnchor.TaskbarRight;
                break;
            case TaskbarWidgetType.ClockWidget:
                cfg.Size = TaskbarWidgetSize.CompactPill;
                cfg.Anchor = TaskbarWidgetAnchor.TaskbarRight;
                break;
            case TaskbarWidgetType.FocusTimer:
                cfg.Size = TaskbarWidgetSize.CompactPill;
                cfg.Anchor = TaskbarWidgetAnchor.TaskbarRight;
                cfg.FocusMinutes = 25;
                break;
        }
        return cfg;
    }
}

public sealed record DiskEntry(string Name, double UsedGb, double TotalGb, double FreeGb, float UsedRatio);

public sealed class TelemetrySnapshot
{
    public float CpuPercent { get; init; }
    public float[] CpuHistory { get; init; } = [];
    public float RamPercent { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public double NetDownBps { get; init; }
    public double NetUpBps { get; init; }
    public bool HasBattery { get; init; }
    public int BatteryPercent { get; init; }
    public bool IsCharging { get; init; }
    public IReadOnlyList<DiskEntry> Disks { get; init; } = [];
}

public sealed class MediaSnapshot
{
    public static MediaSnapshot Empty { get; } = new();

    public bool HasSession { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Album { get; init; } = string.Empty;
    public string SourceAppId { get; init; } = string.Empty;
    public bool IsPlaying { get; init; }
    public bool IsSpotify { get; init; }
    public bool CanPlayPause { get; init; }
    public bool CanNext { get; init; }
    public bool CanPrevious { get; init; }
    public byte[]? ThumbnailBgra { get; init; }
    public int ThumbnailWidth { get; init; }
    public int ThumbnailHeight { get; init; }
}
