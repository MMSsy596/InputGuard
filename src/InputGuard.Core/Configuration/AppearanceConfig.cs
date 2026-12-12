namespace InputGuard.Core.Configuration;

public enum AppThemePreset
{
    ObsidianSapphire = 0,
    CyberNeonViolet = 1,
    EmeraldAurora = 2,
    SunsetRoseGold = 3,
    SolarAmberGold = 4,
    CrimsonRuby = 5,
    NordicFrost = 6,
    PearlDaylight = 7,
    WarmLatteLight = 8,
    SakuraBlossomLight = 9
}

public enum AccentColorChoice
{
    ThemeDefault = 0,
    SkyCyan = 1,
    RoyalBlue = 2,
    ElectricViolet = 3,
    RosePink = 4,
    EmeraldMint = 5,
    AmberGold = 6,
    CoralOrange = 7,
    IceSilver = 8
}

public enum IslandIconPack
{
    MinimalDot = 0,
    ShieldGuard = 1,
    CyberHex = 2,
    SparkStar = 3,
    CatNeko = 4,
    OrbitPlanet = 5
}

public enum IslandIdleWidgetMode
{
    BrandLabel = 0,
    DigitalClock = 1,
    ClockAndBattery = 2,
    SystemCpuRam = 3,
    CustomMotto = 4
}

public enum DesktopWidgetPreset
{
    StandByClock = 0,
    SystemPulse = 1,
    VinylMediaHub = 2,
    BentoAllInOne = 3
}

public sealed record AppearanceConfig
{
    public const int DefaultWidgetOpacityPercent = 92;
    public const int DefaultPopupOpacityPercent = 82;
    public const int MinPopupOpacityPercent = 25;
    public const int MaxPopupOpacityPercent = 100;
    public const int MaxMottoLength = 48;

    public AppThemePreset Theme { get; init; } = AppThemePreset.ObsidianSapphire;

    public AccentColorChoice AccentOverride { get; init; } = AccentColorChoice.ThemeDefault;

    public IslandIconPack IconPack { get; init; } = IslandIconPack.MinimalDot;

    public IslandIdleWidgetMode IslandWidgetMode { get; init; } = IslandIdleWidgetMode.BrandLabel;

    public string CustomIslandMotto { get; init; } = "Tập trung & Sáng tạo";

    public bool EnablePopupTransparency { get; init; } = false;

    public int PopupOpacityPercent { get; init; } = DefaultPopupOpacityPercent;

    public bool EnableDesktopWidget { get; init; } = false;

    public DesktopWidgetPreset DesktopWidgetStyle { get; init; } = DesktopWidgetPreset.BentoAllInOne;

    public bool DesktopWidgetClickThrough { get; init; } = false;

    public int DesktopWidgetOpacityPercent { get; init; } = DefaultWidgetOpacityPercent;

    public double? DesktopWidgetLeftDip { get; init; }

    public double? DesktopWidgetTopDip { get; init; }

    public static AppearanceConfig CreateDefault() => new();

    public AppearanceConfig Normalize()
    {
        string cleanMotto = (CustomIslandMotto ?? string.Empty).Trim();
        if (cleanMotto.Length == 0)
        {
            cleanMotto = "Tập trung & Sáng tạo";
        }
        else if (cleanMotto.Length > MaxMottoLength)
        {
            cleanMotto = cleanMotto[..MaxMottoLength].TrimEnd();
        }

        double? safeLeft = DesktopWidgetLeftDip is { } lx && double.IsFinite(lx) && lx is >= -16000 and <= 16000 ? lx : null;
        double? safeTop = DesktopWidgetTopDip is { } ty && double.IsFinite(ty) && ty is >= -16000 and <= 16000 ? ty : null;

        return this with
        {
            CustomIslandMotto = cleanMotto,
            PopupOpacityPercent = PopupOpacityPercent == 0
                ? DefaultPopupOpacityPercent
                : Math.Clamp(PopupOpacityPercent, MinPopupOpacityPercent, MaxPopupOpacityPercent),
            DesktopWidgetOpacityPercent = DesktopWidgetOpacityPercent == 0
                ? DefaultWidgetOpacityPercent
                : Math.Clamp(DesktopWidgetOpacityPercent, 40, 100),
            DesktopWidgetLeftDip = safeLeft,
            DesktopWidgetTopDip = safeTop
        };
    }

    public ConfigValidationResult Validate()
    {
        if (!Enum.IsDefined(Theme))
        {
            return ConfigValidationResult.Invalid("Chủ đề giao diện không hợp lệ.");
        }

        if (!Enum.IsDefined(AccentOverride))
        {
            return ConfigValidationResult.Invalid("Màu nhấn chủ đạo không hợp lệ.");
        }

        if (!Enum.IsDefined(IconPack))
        {
            return ConfigValidationResult.Invalid("Bộ biểu tượng không hợp lệ.");
        }

        if (!Enum.IsDefined(IslandWidgetMode))
        {
            return ConfigValidationResult.Invalid("Chế độ mini-widget trên Dynamic Island không hợp lệ.");
        }

        if (!Enum.IsDefined(DesktopWidgetStyle))
        {
            return ConfigValidationResult.Invalid("Kiểu Widget màn hình nền không hợp lệ.");
        }

        if (CustomIslandMotto is null || CustomIslandMotto.Length > MaxMottoLength)
        {
            return ConfigValidationResult.Invalid($"Khẩu hiệu trên Dynamic Island tối đa {MaxMottoLength} ký tự.");
        }

        if (PopupOpacityPercent is < MinPopupOpacityPercent or > MaxPopupOpacityPercent)
        {
            return ConfigValidationResult.Invalid($"Độ rõ của popup phải từ {MinPopupOpacityPercent}% đến {MaxPopupOpacityPercent}%.");
        }

        if (DesktopWidgetOpacityPercent is < 40 or > 100)
        {
            return ConfigValidationResult.Invalid("Độ rõ của Widget màn hình nền phải từ 40% đến 100%.");
        }

        if (DesktopWidgetLeftDip is { } lx && (!double.IsFinite(lx) || lx is < -16000 or > 16000))
        {
            return ConfigValidationResult.Invalid("Tọa độ ngang của Widget không hợp lệ.");
        }

        if (DesktopWidgetTopDip is { } ty && (!double.IsFinite(ty) || ty is < -16000 or > 16000))
        {
            return ConfigValidationResult.Invalid("Tọa độ dọc của Widget không hợp lệ.");
        }

        return ConfigValidationResult.Valid;
    }
}
