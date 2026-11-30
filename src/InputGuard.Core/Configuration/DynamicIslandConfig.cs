namespace InputGuard.Core.Configuration;

public enum DynamicIslandIdleMode
{
    CompactPill = 0,
    AutoHideWhenIdle = 1
}

public sealed record DynamicIslandConfig
{
    public bool EnableDynamicIsland { get; init; } = true;

    public DynamicIslandIdleMode IdleMode { get; init; } = DynamicIslandIdleMode.CompactPill;

    public bool ShowMediaPlayer { get; init; } = true;

    public bool OverrideVolumeAndBrightnessOsd { get; init; } = true;

    public bool InterceptSystemNotifications { get; init; } = true;

    public bool SuppressDuplicateSystemToastBanner { get; init; } = true;

    public bool AutoHideInFullscreen { get; init; } = true;

    public static DynamicIslandConfig CreateDefault() => new();

    public ConfigValidationResult Validate()
    {
        if (!Enum.IsDefined(IdleMode))
        {
            return ConfigValidationResult.Invalid("Chế độ hiển thị chờ của Dynamic Island không hợp lệ.");
        }

        return ConfigValidationResult.Valid;
    }
}
