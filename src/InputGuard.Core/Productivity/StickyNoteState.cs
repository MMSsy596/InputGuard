namespace InputGuard.Core.Productivity;

public sealed record StickyNoteState
{
    public const int CurrentVersion = 1;
    public const int MaxNoteLength = 32_768;

    public int SchemaVersion { get; init; } = CurrentVersion;

    public string Content { get; init; } = string.Empty;

    public double? LeftDip { get; init; }

    public double? TopDip { get; init; }

    public bool IsVisibleOnDesktop { get; init; }

    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool IsStructurallyValid() =>
        SchemaVersion == CurrentVersion
        && Content is not null
        && Content.Length <= MaxNoteLength
        && (LeftDip is null || (!double.IsNaN(LeftDip.Value) && !double.IsInfinity(LeftDip.Value)))
        && (TopDip is null || (!double.IsNaN(TopDip.Value) && !double.IsInfinity(TopDip.Value)));
}
