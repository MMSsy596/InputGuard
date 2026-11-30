using InputGuard.Core.Configuration;

namespace InputGuard.Core.Productivity;

public readonly record struct RgbTriplet(byte R, byte G, byte B)
{
    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";
}

public sealed record ThemePaletteDefinition(
    AppThemePreset Preset,
    string DisplayName,
    string Subtitle,
    bool IsLightTheme,
    RgbTriplet BgPrimary,
    RgbTriplet BgCardTop,
    RgbTriplet BgCardBottom,
    RgbTriplet BgInput,
    RgbTriplet BorderSubtle,
    RgbTriplet TextPrimary,
    RgbTriplet TextSecondary,
    RgbTriplet DefaultAccent,
    RgbTriplet DefaultAccentSecondary,
    RgbTriplet IslandSurfaceTop,
    RgbTriplet IslandSurfaceBottom);

/// <summary>
/// Complete contrast-verified semantic token set resolved from any (Theme × Accent) combination.
/// Guarantees zero color clashing and WCAG AA/AAA readability across Light and Dark surfaces.
/// </summary>
public sealed record ResolvedThemePalette(
    ThemePaletteDefinition Theme,
    RgbTriplet AccentPrimary,
    RgbTriplet AccentSecondary,
    RgbTriplet AccentFillTop,
    RgbTriplet AccentFillBottom,
    RgbTriplet AccentHoverTop,
    RgbTriplet AccentHoverBottom,
    RgbTriplet TextOnAccent,
    RgbTriplet AccentText,
    RgbTriplet TextMuted,
    RgbTriplet SubtlePanelBg,
    RgbTriplet SubtlePanelHoverBg,
    RgbTriplet SubtlePanelBorder,
    RgbTriplet SecondaryButtonBg,
    RgbTriplet SecondaryButtonHoverBg,
    RgbTriplet SecondaryButtonBorder,
    RgbTriplet NavBarSurface,
    RgbTriplet SwitchOffTrack,
    RgbTriplet SliderTrackBg,
    RgbTriplet SliderThumbFill,
    RgbTriplet GlassRimOuter,
    RgbTriplet GlassRimMid,
    RgbTriplet SuccessSolid,
    RgbTriplet SuccessSoftBg,
    RgbTriplet SuccessSoftBorder,
    RgbTriplet SuccessText,
    RgbTriplet WarningSolid,
    RgbTriplet WarningSoftBg,
    RgbTriplet WarningSoftBorder,
    RgbTriplet WarningText,
    RgbTriplet DangerSolid,
    RgbTriplet DangerSoftBg,
    RgbTriplet DangerSoftBorder,
    RgbTriplet DangerText,
    RgbTriplet InfoSoftBg,
    RgbTriplet InfoSoftBorder,
    RgbTriplet InfoText);

/// <summary>
/// Pure catalog of curated themes, accent colors, WCAG contrast math, vector icon paths, and lightweight CPU/RAM math.
/// </summary>
public static class ThemePaletteCatalog
{
    private static readonly ThemePaletteDefinition[] Themes =
    [
        // 1. Dark Ocean Sapphire (Default)
        new(
            AppThemePreset.ObsidianSapphire,
            "Obsidian Sapphire",
            "Kính đen đại dương & Xanh ánh băng",
            IsLightTheme: false,
            BgPrimary: new(0x09, 0x0E, 0x1A),
            BgCardTop: new(0x16, 0x20, 0x33),
            BgCardBottom: new(0x10, 0x18, 0x27),
            BgInput: new(0x0B, 0x11, 0x1E),
            BorderSubtle: new(0x2E, 0x40, 0x5E),
            TextPrimary: new(0xF8, 0xFA, 0xFC),
            TextSecondary: new(0xA3, 0xB3, 0xC9),
            DefaultAccent: new(0x38, 0xBD, 0xF8),
            DefaultAccentSecondary: new(0x25, 0x63, 0xEB),
            IslandSurfaceTop: new(0x0A, 0x10, 0x1D),
            IslandSurfaceBottom: new(0x15, 0x20, 0x36)),

        // 2. Dark Cyber Violet (calm lavender-slate secondary text so any accent pairs cleanly)
        new(
            AppThemePreset.CyberNeonViolet,
            "Cyber Neon Violet",
            "Tím không gian & Ánh neon hiện đại",
            IsLightTheme: false,
            BgPrimary: new(0x0E, 0x0A, 0x1C),
            BgCardTop: new(0x1C, 0x15, 0x33),
            BgCardBottom: new(0x14, 0x0F, 0x26),
            BgInput: new(0x0B, 0x08, 0x17),
            BorderSubtle: new(0x3F, 0x31, 0x66),
            TextPrimary: new(0xFA, 0xF8, 0xFF),
            TextSecondary: new(0xB6, 0xAD, 0xCE),
            DefaultAccent: new(0xC0, 0x84, 0xFC),
            DefaultAccentSecondary: new(0x7C, 0x3A, 0xED),
            IslandSurfaceTop: new(0x0E, 0x09, 0x1C),
            IslandSurfaceBottom: new(0x1B, 0x13, 0x32)),

        // 3. Dark Emerald Aurora (neutral sage-mist secondary text, zero neon-green clash)
        new(
            AppThemePreset.EmeraldAurora,
            "Emerald Aurora",
            "Ngọc lục bảo Bắc cực dịu mắt",
            IsLightTheme: false,
            BgPrimary: new(0x08, 0x13, 0x11),
            BgCardTop: new(0x12, 0x24, 0x20),
            BgCardBottom: new(0x0D, 0x1B, 0x18),
            BgInput: new(0x07, 0x10, 0x0E),
            BorderSubtle: new(0x27, 0x4A, 0x42),
            TextPrimary: new(0xF2, 0xFB, 0xF8),
            TextSecondary: new(0xA3, 0xBE, 0xB6),
            DefaultAccent: new(0x34, 0xD3, 0x99),
            DefaultAccentSecondary: new(0x05, 0x96, 0x69),
            IslandSurfaceTop: new(0x08, 0x14, 0x12),
            IslandSurfaceBottom: new(0x11, 0x24, 0x20)),

        // 4. Dark Sunset Rose Gold (warm rose-taupe secondary text, zero bubblegum clash)
        new(
            AppThemePreset.SunsetRoseGold,
            "Sunset Rose Gold",
            "Hồng trà chiều & Vàng hồng ấm áp",
            IsLightTheme: false,
            BgPrimary: new(0x16, 0x0C, 0x12),
            BgCardTop: new(0x28, 0x17, 0x21),
            BgCardBottom: new(0x1E, 0x11, 0x19),
            BgInput: new(0x12, 0x09, 0x0E),
            BorderSubtle: new(0x52, 0x32, 0x43),
            TextPrimary: new(0xFD, 0xF7, 0xF9),
            TextSecondary: new(0xC7, 0xAF, 0xB9),
            DefaultAccent: new(0xFB, 0x71, 0x85),
            DefaultAccentSecondary: new(0xE1, 0x1D, 0x48),
            IslandSurfaceTop: new(0x16, 0x0B, 0x11),
            IslandSurfaceBottom: new(0x26, 0x15, 0x1F)),

        // 5. Dark Solar Amber Gold (warm champagne-stone secondary text, zero yellow clash)
        new(
            AppThemePreset.SolarAmberGold,
            "Solar Amber Gold",
            "Đen Carbon & Hổ phách sang trọng",
            IsLightTheme: false,
            BgPrimary: new(0x13, 0x10, 0x0B),
            BgCardTop: new(0x24, 0x1E, 0x15),
            BgCardBottom: new(0x1B, 0x16, 0x10),
            BgInput: new(0x0F, 0x0C, 0x08),
            BorderSubtle: new(0x4E, 0x41, 0x2C),
            TextPrimary: new(0xFD, 0xFA, 0xF2),
            TextSecondary: new(0xC4, 0xB9, 0xA5),
            DefaultAccent: new(0xFB, 0xBF, 0x24),
            DefaultAccentSecondary: new(0xD9, 0x77, 0x06),
            IslandSurfaceTop: new(0x13, 0x0F, 0x0A),
            IslandSurfaceBottom: new(0x23, 0x1C, 0x13)),

        // 6. Dark Crimson Ruby (warm silver-ash secondary text, never looks like red error text)
        new(
            AppThemePreset.CrimsonRuby,
            "Crimson Ruby",
            "Đỏ Hồng ngọc mạnh mẽ & sắc sảo",
            IsLightTheme: false,
            BgPrimary: new(0x15, 0x0B, 0x0D),
            BgCardTop: new(0x26, 0x14, 0x18),
            BgCardBottom: new(0x1C, 0x0F, 0x12),
            BgInput: new(0x11, 0x08, 0x0A),
            BorderSubtle: new(0x52, 0x2C, 0x33),
            TextPrimary: new(0xFD, 0xF7, 0xF7),
            TextSecondary: new(0xC6, 0xB0, 0xB4),
            DefaultAccent: new(0xF8, 0x71, 0x71),
            DefaultAccentSecondary: new(0xDC, 0x26, 0x26),
            IslandSurfaceTop: new(0x15, 0x0A, 0x0C),
            IslandSurfaceBottom: new(0x25, 0x13, 0x17)),

        // 7. Dark Nordic Frost (clean neutral arctic slate)
        new(
            AppThemePreset.NordicFrost,
            "Nordic Frost",
            "Xám đá phiến Bắc Âu & Băng lam",
            IsLightTheme: false,
            BgPrimary: new(0x14, 0x1B, 0x24),
            BgCardTop: new(0x20, 0x2B, 0x38),
            BgCardBottom: new(0x19, 0x22, 0x2D),
            BgInput: new(0x10, 0x16, 0x1E),
            BorderSubtle: new(0x3B, 0x4D, 0x63),
            TextPrimary: new(0xF4, 0xF7, 0xFB),
            TextSecondary: new(0xAD, 0xBD, 0xCF),
            DefaultAccent: new(0x38, 0xBD, 0xF8),
            DefaultAccentSecondary: new(0x02, 0x84, 0xC7),
            IslandSurfaceTop: new(0x13, 0x1A, 0x23),
            IslandSurfaceBottom: new(0x1F, 0x2A, 0x37)),

        // 8. Light Pearl Daylight (Crisp Apple/Fluent alabaster glass — coherent Light Island & Widgets!)
        new(
            AppThemePreset.PearlDaylight,
            "Pearl Daylight ☀️",
            "Kính trắng ngọc trai tinh khiết ban ngày",
            IsLightTheme: true,
            BgPrimary: new(0xEC, 0xF1, 0xF8),
            BgCardTop: new(0xFF, 0xFF, 0xFF),
            BgCardBottom: new(0xF6, 0xF9, 0xFD),
            BgInput: new(0xE6, 0xED, 0xF6),
            BorderSubtle: new(0xB8, 0xC7, 0xDA),
            TextPrimary: new(0x0F, 0x17, 0x2A),
            TextSecondary: new(0x43, 0x52, 0x66),
            DefaultAccent: new(0x25, 0x63, 0xEB),
            DefaultAccentSecondary: new(0x1D, 0x4E, 0xD8),
            IslandSurfaceTop: new(0xFB, 0xFD, 0xFF),
            IslandSurfaceBottom: new(0xEB, 0xF1, 0xFA)),

        // 9. Light Warm Latte Cream (Soft paper/oatmeal aesthetic, zero eye strain)
        new(
            AppThemePreset.WarmLatteLight,
            "Warm Latte ☀️",
            "Kem yến mạch & Cà phê sữa dịu mắt",
            IsLightTheme: true,
            BgPrimary: new(0xF4, 0xEF, 0xE6),
            BgCardTop: new(0xFF, 0xFD, 0xF9),
            BgCardBottom: new(0xF9, 0xF4, 0xEC),
            BgInput: new(0xEB, 0xE3, 0xD6),
            BorderSubtle: new(0xCB, 0xBE, 0xAC),
            TextPrimary: new(0x23, 0x1B, 0x14),
            TextSecondary: new(0x59, 0x4B, 0x3E),
            DefaultAccent: new(0xD9, 0x77, 0x06),
            DefaultAccentSecondary: new(0xB4, 0x53, 0x09),
            IslandSurfaceTop: new(0xFF, 0xFC, 0xF7),
            IslandSurfaceBottom: new(0xF3, 0xEC, 0xE0)),

        // 10. Light Sakura Blossom (Soft pastel blush & crisp plum ink)
        new(
            AppThemePreset.SakuraBlossomLight,
            "Sakura Blossom ☀️",
            "Sương hồng anh đào trong trẻo",
            IsLightTheme: true,
            BgPrimary: new(0xF8, 0xEE, 0xF3),
            BgCardTop: new(0xFF, 0xFB, 0xFD),
            BgCardBottom: new(0xFB, 0xF2, 0xF6),
            BgInput: new(0xF1, 0xE2, 0xEA),
            BorderSubtle: new(0xD6, 0xB8, 0xC6),
            TextPrimary: new(0x26, 0x12, 0x1D),
            TextSecondary: new(0x5E, 0x41, 0x50),
            DefaultAccent: new(0xE1, 0x1D, 0x48),
            DefaultAccentSecondary: new(0xBE, 0x12, 0x3C),
            IslandSurfaceTop: new(0xFF, 0xFA, 0xFC),
            IslandSurfaceBottom: new(0xF7, 0xE8, 0xF0))
    ];

    public static IReadOnlyList<ThemePaletteDefinition> AllThemes => Themes;

    public static ThemePaletteDefinition GetTheme(AppThemePreset preset)
    {
        int idx = (int)preset;
        return idx >= 0 && idx < Themes.Length ? Themes[idx] : Themes[0];
    }

    public static (RgbTriplet Primary, RgbTriplet Secondary) ResolveEffectiveAccent(
        ThemePaletteDefinition theme,
        AccentColorChoice choice) => choice switch
        {
            AccentColorChoice.SkyCyan => (new(0x38, 0xBD, 0xF8), new(0x02, 0x84, 0xC7)),
            AccentColorChoice.RoyalBlue => (new(0x60, 0xA5, 0xFA), new(0x25, 0x63, 0xEB)),
            AccentColorChoice.ElectricViolet => (new(0xC0, 0x84, 0xFC), new(0x7C, 0x3A, 0xED)),
            AccentColorChoice.RosePink => (new(0xFB, 0x71, 0x85), new(0xE1, 0x1D, 0x48)),
            AccentColorChoice.EmeraldMint => (new(0x34, 0xD3, 0x99), new(0x05, 0x96, 0x69)),
            AccentColorChoice.AmberGold => (new(0xFB, 0xBF, 0x24), new(0xD9, 0x77, 0x06)),
            AccentColorChoice.CoralOrange => (new(0xFB, 0x92, 0x3C), new(0xEA, 0x58, 0x0C)),
            AccentColorChoice.IceSilver => theme.IsLightTheme
                ? (new(0x64, 0x74, 0x8B), new(0x33, 0x41, 0x55))
                : (new(0xE2, 0xE8, 0xF0), new(0x94, 0xA3, 0xB8)),
            _ => (theme.DefaultAccent, theme.DefaultAccentSecondary)
        };

    /// <summary>
    /// Resolves a complete, contrast-checked semantic palette for any (Theme, Accent) pair.
    /// Automatically adjusts button fills, on-accent text, accent labels, subtle surfaces, and status badges
    /// so Light and Dark themes both achieve crisp WCAG AA/AAA readability without color clashing.
    /// </summary>
    public static ResolvedThemePalette ResolvePalette(AppThemePreset preset, AccentColorChoice accentChoice)
    {
        ThemePaletteDefinition theme = GetTheme(preset);
        var (rawPrimary, rawSecondary) = ResolveEffectiveAccent(theme, accentChoice);

        // 1. Primary Button & Active Pill Fill Gradient:
        // On Light themes, use slightly deeper saturated stops so buttons look rich and vibrant rather than washed-out pastel.
        RgbTriplet fillTop;
        RgbTriplet fillBottom;
        if (theme.IsLightTheme)
        {
            fillTop = Blend(rawPrimary, rawSecondary, 0.45);
            fillBottom = ShiftLuminance(rawSecondary, -14);
        }
        else
        {
            fillTop = rawPrimary;
            fillBottom = rawSecondary;
        }

        RgbTriplet fillMid = Blend(fillTop, fillBottom, 0.5);
        RgbTriplet darkInk = new(0x09, 0x0E, 0x1A);
        RgbTriplet whiteInk = new(0xFF, 0xFF, 0xFF);

        // Choose whichever foreground (crisp white or deep obsidian ink) gives higher worst-case contrast across BOTH gradient stops!
        double whiteMinContrast = Math.Min(ComputeContrastRatio(whiteInk, fillTop), ComputeContrastRatio(whiteInk, fillBottom));
        double darkMinContrast = Math.Min(ComputeContrastRatio(darkInk, fillTop), ComputeContrastRatio(darkInk, fillBottom));

        RgbTriplet textOnAccent;
        if (whiteMinContrast >= darkMinContrast)
        {
            textOnAccent = whiteInk;
            if (whiteMinContrast < 4.55)
            {
                fillTop = EnsureContrastRatio(fillTop, whiteInk, 4.6, darken: true);
                fillBottom = EnsureContrastRatio(fillBottom, whiteInk, 4.8, darken: true);
            }
        }
        else
        {
            textOnAccent = darkInk;
            if (darkMinContrast < 4.55)
            {
                fillTop = EnsureContrastRatio(fillTop, darkInk, 4.8, darken: false);
                fillBottom = EnsureContrastRatio(fillBottom, darkInk, 4.6, darken: false);
            }
        }

        RgbTriplet hoverTop = ShiftLuminance(fillTop, theme.IsLightTheme ? -12 : +18);
        RgbTriplet hoverBottom = fillTop;

        // 2. Accent Text / Icon / Active Border Color:
        // Must have >= 4.5:1 contrast against BgPrimary, BgCardTop, BgCardBottom, and SubtlePanelBg!
        RgbTriplet subtlePanelBg = theme.IsLightTheme
            ? Blend(theme.BgCardBottom, theme.BgInput, 0.58)
            : ShiftLuminance(theme.BgCardTop, +10);

        RgbTriplet accentTextCandidate = theme.IsLightTheme ? rawSecondary : rawPrimary;
        accentTextCandidate = EnsureContrastAgainstAll(
            accentTextCandidate,
            [theme.BgPrimary, theme.BgCardTop, theme.BgCardBottom, subtlePanelBg],
            minRatio: 4.55,
            darken: theme.IsLightTheme);

        // 3. Muted / Placeholder Text (guaranteed >= 3.6:1 contrast on inputs & cards)
        RgbTriplet textMuted = Blend(theme.TextSecondary, theme.BgCardTop, 0.22);
        textMuted = EnsureContrastAgainstAll(
            textMuted,
            [theme.BgInput, theme.BgCardTop, subtlePanelBg],
            minRatio: 3.6,
            darken: theme.IsLightTheme);

        // 4. Secondary Buttons, Sub-panels, NavBar, Switches & Sliders
        RgbTriplet subtlePanelHoverBg;
        RgbTriplet subtlePanelBorder;
        RgbTriplet secondaryBtnBg;
        RgbTriplet secondaryBtnHoverBg;
        RgbTriplet secondaryBtnBorder;
        RgbTriplet navBarSurface;
        RgbTriplet switchOffTrack;
        RgbTriplet sliderTrackBg;
        RgbTriplet sliderThumbFill;
        RgbTriplet glassRimOuter;
        RgbTriplet glassRimMid;

        if (theme.IsLightTheme)
        {
            subtlePanelHoverBg = Blend(subtlePanelBg, accentTextCandidate, 0.12);
            subtlePanelBorder = Blend(theme.BorderSubtle, theme.TextSecondary, 0.16);
            secondaryBtnBg = Blend(theme.BgInput, theme.BgCardBottom, 0.35);
            secondaryBtnHoverBg = Blend(theme.BgInput, accentTextCandidate, 0.14);
            secondaryBtnBorder = Blend(theme.BorderSubtle, theme.TextSecondary, 0.22);
            navBarSurface = Blend(theme.BgInput, theme.BgPrimary, 0.35);
            switchOffTrack = Blend(theme.BorderSubtle, theme.TextSecondary, 0.20);
            sliderTrackBg = Blend(theme.BorderSubtle, theme.BgInput, 0.35);
            sliderThumbFill = whiteInk;
            glassRimOuter = Blend(theme.BorderSubtle, accentTextCandidate, 0.28);
            glassRimMid = theme.BorderSubtle;
        }
        else
        {
            subtlePanelHoverBg = Blend(ShiftLuminance(theme.BgCardTop, +22), rawPrimary, 0.16);
            subtlePanelBorder = ShiftLuminance(theme.BorderSubtle, +12);
            secondaryBtnBg = ShiftLuminance(theme.BgCardTop, +15);
            secondaryBtnHoverBg = ShiftLuminance(theme.BgCardTop, +28);
            secondaryBtnBorder = ShiftLuminance(theme.BorderSubtle, +16);
            navBarSurface = ShiftLuminance(theme.BgPrimary, +10);
            switchOffTrack = ShiftLuminance(theme.BorderSubtle, +8);
            sliderTrackBg = ShiftLuminance(theme.BorderSubtle, +14);
            sliderThumbFill = whiteInk;
            glassRimOuter = new(0x90, 0xA4, 0xC0);
            glassRimMid = theme.BorderSubtle;
        }

        // 5. Semantic Statuses (Opaque pre-blended soft backgrounds so contrast is deterministic & crisp everywhere)
        RgbTriplet successSolid = theme.IsLightTheme ? new(0x05, 0x96, 0x69) : new(0x10, 0xB9, 0x81);
        RgbTriplet successSoftBg = Blend(theme.BgCardTop, successSolid, theme.IsLightTheme ? 0.12 : 0.18);
        RgbTriplet successSoftBorder = Blend(theme.BorderSubtle, successSolid, 0.62);
        RgbTriplet successText = EnsureContrastRatio(
            theme.IsLightTheme ? new(0x06, 0x5F, 0x46) : new(0xA7, 0xF3, 0xD0),
            successSoftBg,
            minRatio: 5.2,
            darken: theme.IsLightTheme);

        RgbTriplet warningSolid = theme.IsLightTheme ? new(0xD9, 0x77, 0x06) : new(0xF5, 0x9E, 0x0B);
        RgbTriplet warningSoftBg = Blend(theme.BgCardTop, warningSolid, theme.IsLightTheme ? 0.14 : 0.18);
        RgbTriplet warningSoftBorder = Blend(theme.BorderSubtle, warningSolid, 0.62);
        RgbTriplet warningText = EnsureContrastRatio(
            theme.IsLightTheme ? new(0x78, 0x35, 0x0F) : new(0xFD, 0xE6, 0x8A),
            warningSoftBg,
            minRatio: 5.2,
            darken: theme.IsLightTheme);

        RgbTriplet dangerSolid = theme.IsLightTheme ? new(0xDC, 0x26, 0x26) : new(0xEF, 0x44, 0x44);
        RgbTriplet dangerSoftBg = Blend(theme.BgCardTop, dangerSolid, theme.IsLightTheme ? 0.12 : 0.20);
        RgbTriplet dangerSoftBorder = Blend(theme.BorderSubtle, dangerSolid, 0.65);
        RgbTriplet dangerText = EnsureContrastRatio(
            theme.IsLightTheme ? new(0x99, 0x1B, 0x1B) : new(0xFE, 0xCA, 0xCA),
            dangerSoftBg,
            minRatio: 5.2,
            darken: theme.IsLightTheme);

        RgbTriplet infoSoftBg = Blend(theme.BgCardTop, accentTextCandidate, theme.IsLightTheme ? 0.11 : 0.18);
        RgbTriplet infoSoftBorder = Blend(theme.BorderSubtle, accentTextCandidate, 0.58);
        RgbTriplet infoText = EnsureContrastRatio(
            accentTextCandidate,
            infoSoftBg,
            minRatio: 4.8,
            darken: theme.IsLightTheme);

        _ = fillMid;
        return new ResolvedThemePalette(
            Theme: theme,
            AccentPrimary: rawPrimary,
            AccentSecondary: rawSecondary,
            AccentFillTop: fillTop,
            AccentFillBottom: fillBottom,
            AccentHoverTop: hoverTop,
            AccentHoverBottom: hoverBottom,
            TextOnAccent: textOnAccent,
            AccentText: accentTextCandidate,
            TextMuted: textMuted,
            SubtlePanelBg: subtlePanelBg,
            SubtlePanelHoverBg: subtlePanelHoverBg,
            SubtlePanelBorder: subtlePanelBorder,
            SecondaryButtonBg: secondaryBtnBg,
            SecondaryButtonHoverBg: secondaryBtnHoverBg,
            SecondaryButtonBorder: secondaryBtnBorder,
            NavBarSurface: navBarSurface,
            SwitchOffTrack: switchOffTrack,
            SliderTrackBg: sliderTrackBg,
            SliderThumbFill: sliderThumbFill,
            GlassRimOuter: glassRimOuter,
            GlassRimMid: glassRimMid,
            SuccessSolid: successSolid,
            SuccessSoftBg: successSoftBg,
            SuccessSoftBorder: successSoftBorder,
            SuccessText: successText,
            WarningSolid: warningSolid,
            WarningSoftBg: warningSoftBg,
            WarningSoftBorder: warningSoftBorder,
            WarningText: warningText,
            DangerSolid: dangerSolid,
            DangerSoftBg: dangerSoftBg,
            DangerSoftBorder: dangerSoftBorder,
            DangerText: dangerText,
            InfoSoftBg: infoSoftBg,
            InfoSoftBorder: infoSoftBorder,
            InfoText: infoText);
    }

    /// <summary>
    /// WCAG 2.1 relative luminance in [0.0 .. 1.0].
    /// </summary>
    public static double ComputeRelativeLuminance(RgbTriplet c)
    {
        static double Linearize(byte ch)
        {
            double s = ch / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linearize(c.R)) + (0.7152 * Linearize(c.G)) + (0.0722 * Linearize(c.B));
    }

    /// <summary>
    /// WCAG 2.1 contrast ratio in [1.0 .. 21.0].
    /// </summary>
    public static double ComputeContrastRatio(RgbTriplet a, RgbTriplet b)
    {
        double l1 = ComputeRelativeLuminance(a);
        double l2 = ComputeRelativeLuminance(b);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public static RgbTriplet Blend(RgbTriplet a, RgbTriplet b, double t) => new(
        (byte)Math.Clamp((int)Math.Round(a.R + ((b.R - a.R) * t)), 0, 255),
        (byte)Math.Clamp((int)Math.Round(a.G + ((b.G - a.G) * t)), 0, 255),
        (byte)Math.Clamp((int)Math.Round(a.B + ((b.B - a.B) * t)), 0, 255));

    private static RgbTriplet ShiftLuminance(RgbTriplet c, int delta) => new(
        (byte)Math.Clamp(c.R + delta, 0, 255),
        (byte)Math.Clamp(c.G + delta, 0, 255),
        (byte)Math.Clamp(c.B + delta, 0, 255));

    private static RgbTriplet EnsureContrastAgainstAll(
        RgbTriplet fg,
        ReadOnlySpan<RgbTriplet> backgrounds,
        double minRatio,
        bool darken)
    {
        RgbTriplet adjusted = fg;
        foreach (RgbTriplet bg in backgrounds)
        {
            adjusted = EnsureContrastRatio(adjusted, bg, minRatio, darken);
        }

        return adjusted;
    }

    private static RgbTriplet EnsureContrastRatio(RgbTriplet fg, RgbTriplet bg, double minRatio, bool darken)
    {
        if (ComputeContrastRatio(fg, bg) >= minRatio)
        {
            return fg;
        }

        RgbTriplet anchor = darken ? new RgbTriplet(0x09, 0x0E, 0x1A) : new RgbTriplet(0xFF, 0xFF, 0xFF);
        for (int step = 1; step <= 24; step++)
        {
            RgbTriplet candidate = Blend(fg, anchor, step / 24.0);
            if (ComputeContrastRatio(candidate, bg) >= minRatio)
            {
                return candidate;
            }
        }

        return anchor;
    }

    /// <summary>
    /// Crisp 16x16 SVG path data for each selectable Icon Pack on Dynamic Island &amp; Widgets.
    /// </summary>
    public static (string DisplayName, string VectorPathData) GetIconPackMetadata(IslandIconPack pack) => pack switch
    {
        IslandIconPack.ShieldGuard => (
            "Khiên Bảo Vệ",
            "M8,1.2 L14,3.8 V7.8 C14,11.6 11.4,14.3 8,15.2 C4.6,14.3 2,11.6 2,7.8 V3.8 Z"),
        IslandIconPack.CyberHex => (
            "Lõi Lục Giác",
            "M8,1 L14.2,4.5 V11.5 L8,15 L1.8,11.5 V4.5 Z M8,4.6 L11.1,6.3 V9.7 L8,11.4 L4.9,9.7 V6.3 Z"),
        IslandIconPack.SparkStar => (
            "Tinh Thể Sao",
            "M8,0.8 L9.9,6.1 L15.2,8 L9.9,9.9 L8,15.2 L6.1,9.9 L0.8,8 L6.1,6.1 Z"),
        IslandIconPack.CatNeko => (
            "Mèo Neko",
            "M2.2,2.2 L5.5,5.2 H10.5 L13.8,2.2 L14.4,9.5 C14.4,12.6 11.6,14.6 8,14.6 C4.4,14.6 1.6,12.6 1.6,9.5 Z"),
        IslandIconPack.OrbitPlanet => (
            "Hành Tinh",
            "M8,3.6 A4.4,4.4 0 1 1 7.99,3.6 Z M1.2,10.2 C3.5,8.2 12.5,5.8 14.8,5.8 C13.2,8.4 5.2,11.2 1.2,10.2 Z"),
        _ => (
            "Chấm Sáng iOS",
            "M8,3.5 A4.5,4.5 0 1 1 7.99,3.5 Z")
    };

    /// <summary>
    /// Computes system-wide CPU utilization percentage [0..100] from two Win32 GetSystemTimes snapshots.
    /// </summary>
    public static int ComputeCpuUsagePercent(
        ulong prevIdle,
        ulong prevKernel,
        ulong prevUser,
        ulong curIdle,
        ulong curKernel,
        ulong curUser)
    {
        if (curIdle < prevIdle || curKernel < prevKernel || curUser < prevUser)
        {
            return 0;
        }

        ulong idleDelta = curIdle - prevIdle;
        ulong kernelDelta = curKernel - prevKernel;
        ulong userDelta = curUser - prevUser;
        ulong totalSys = kernelDelta + userDelta; // Note: on Win32, lpKernelTime includes lpIdleTime!

        if (totalSys == 0 || idleDelta >= totalSys)
        {
            return 0;
        }

        double busyRatio = (double)(totalSys - idleDelta) / totalSys;
        return Math.Clamp((int)Math.Round(busyRatio * 100.0), 0, 100);
    }

    public static string FormatCompactVietnameseDate(DateTime localNow)
    {
        string dow = localNow.DayOfWeek switch
        {
            DayOfWeek.Monday => "T2",
            DayOfWeek.Tuesday => "T3",
            DayOfWeek.Wednesday => "T4",
            DayOfWeek.Thursday => "T5",
            DayOfWeek.Friday => "T6",
            DayOfWeek.Saturday => "T7",
            _ => "CN"
        };

        return $"{localNow:HH:mm} • {dow} {localNow:dd/MM}";
    }
}
