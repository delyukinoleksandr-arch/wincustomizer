namespace WindowsCustomizer.Core.Spotlight;

public enum SpotlightCategory
{
    All = 0,
    Apps = 1,
    Files = 2,
    Actions = 3,
    Clipboard = 4,
    Calculator = 5,
    Web = 6
}

public sealed record SpotlightResult
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required SpotlightCategory Category { get; init; }
    public required string IconGlyph { get; init; }
    public string BadgeColorHex { get; init; } = "#0A84FF";
    public string? Path { get; init; }
    public string? CopyValue { get; init; }
    public string? ActionId { get; init; }
    public string? PreviewDetail { get; init; }
    public string? MetaLine { get; init; }
    public double Score { get; init; }
}

public sealed record ClipboardHistoryItem(string Text, DateTimeOffset CapturedUtc);
