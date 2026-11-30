using System.Windows;
using System.Windows.Media;
using InputGuard.Core.Configuration;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

/// <summary>
/// Live hot-swappable theme &amp; accent engine.
/// Replaces ResourceDictionary palette entries with newly Frozen brushes computed via WCAG contrast-checked
/// ResolvedThemePalette so all DynamicResource bindings update instantaneously across windows with 0 overhead.
/// </summary>
public static class ThemeManager
{
    public static AppearanceConfig CurrentAppearance { get; private set; } = AppearanceConfig.CreateDefault();

    public static ResolvedThemePalette CurrentPalette { get; private set; } =
        ThemePaletteCatalog.ResolvePalette(AppThemePreset.ObsidianSapphire, AccentColorChoice.ThemeDefault);

    public static ThemePaletteDefinition CurrentTheme => CurrentPalette.Theme;

    public static RgbTriplet CurrentAccentPrimary => CurrentPalette.AccentPrimary;

    public static RgbTriplet CurrentAccentSecondary => CurrentPalette.AccentSecondary;

    public static RgbTriplet CurrentAccentText => CurrentPalette.AccentText;

    public static RgbTriplet CurrentTextOnAccent => CurrentPalette.TextOnAccent;

    public static event Action? ThemeChanged;

    public static void ApplyAppearance(AppearanceConfig? config)
    {
        AppearanceConfig normalized = (config ?? AppearanceConfig.CreateDefault()).Normalize();
        ResolvedThemePalette p = ThemePaletteCatalog.ResolvePalette(normalized.Theme, normalized.AccentOverride);
        ThemePaletteDefinition theme = p.Theme;

        CurrentAppearance = normalized;
        CurrentPalette = p;

        var res = System.Windows.Application.Current?.Resources;
        if (res is not null)
        {
            // Core Surfaces & Borders
            res["BgPrimaryBrush"] = FrozenSolid(theme.BgPrimary);
            res["BgCardBrush"] = FrozenSolid(theme.BgCardTop);
            res["BgInputBrush"] = FrozenSolid(theme.BgInput);
            res["BorderSubtleBrush"] = FrozenSolid(theme.BorderSubtle);
            res["SubtlePanelBgBrush"] = FrozenSolid(p.SubtlePanelBg);
            res["SubtlePanelHoverBgBrush"] = FrozenSolid(p.SubtlePanelHoverBg);
            res["SubtlePanelBorderBrush"] = FrozenSolid(p.SubtlePanelBorder);
            res["NavBarSurfaceBrush"] = FrozenSolid(p.NavBarSurface);

            // Typography
            res["TextPrimaryBrush"] = FrozenSolid(theme.TextPrimary);
            res["TextSecondaryBrush"] = FrozenSolid(theme.TextSecondary);
            res["TextMutedBrush"] = FrozenSolid(p.TextMuted);
            res["AccentTextBrush"] = FrozenSolid(p.AccentText);
            res["OnAccentTextBrush"] = FrozenSolid(p.TextOnAccent);

            // Accents & Soft Tints
            res["AccentBrush"] = FrozenSolid(p.AccentFillBottom);
            res["AccentHoverBrush"] = FrozenSolid(p.AccentFillTop);
            res["AccentGlowBrush"] = FrozenSolid(p.AccentText);
            res["AccentSoftBgBrush"] = FrozenSolid(ThemePaletteCatalog.Blend(theme.BgCardTop, p.AccentText, theme.IsLightTheme ? 0.13 : 0.22));
            res["AccentSoftBorderBrush"] = FrozenSolid(ThemePaletteCatalog.Blend(theme.BorderSubtle, p.AccentText, 0.68));

            // Card & Floating Overlay Gradients
            res["CardSurfaceGradientBrush"] = FrozenGradient(theme.BgCardTop, theme.BgCardBottom);
            res["CardBorderGradientBrush"] = FrozenThreeStopGradient(
                ThemePaletteCatalog.Blend(theme.BorderSubtle, p.AccentText, 0.34),
                theme.BorderSubtle,
                ThemePaletteCatalog.Blend(theme.BorderSubtle, p.AccentSecondary, 0.22));

            byte overlayAlphaTop = theme.IsLightTheme ? (byte)0xF5 : (byte)0xEA;
            byte overlayAlphaBottom = theme.IsLightTheme ? (byte)0xFA : (byte)0xF3;
            res["OverlaySurfaceGradientBrush"] = FrozenGradient(
                theme.IslandSurfaceTop,
                theme.IslandSurfaceBottom,
                overlayAlphaTop,
                overlayAlphaBottom);
            res["OverlayBorderGradientBrush"] = FrozenThreeStopGradient(
                p.GlassRimOuter,
                p.GlassRimMid,
                ThemePaletteCatalog.Blend(theme.BorderSubtle, p.AccentText, 0.65));

            // Buttons, Switches & Sliders
            res["PrimaryButtonGradientBrush"] = FrozenGradient(p.AccentFillTop, p.AccentFillBottom);
            res["PrimaryButtonHoverGradientBrush"] = FrozenGradient(p.AccentHoverTop, p.AccentHoverBottom);
            res["PrimaryButtonBorderBrush"] = FrozenSolid(ThemePaletteCatalog.Blend(p.AccentFillTop, p.TextOnAccent, 0.26));

            res["SecondaryButtonBgBrush"] = FrozenSolid(p.SecondaryButtonBg);
            res["SecondaryButtonHoverBgBrush"] = FrozenSolid(p.SecondaryButtonHoverBg);
            res["SecondaryButtonBorderBrush"] = FrozenSolid(p.SecondaryButtonBorder);

            res["SwitchOffTrackBrush"] = FrozenSolid(p.SwitchOffTrack);
            res["SliderTrackBgBrush"] = FrozenSolid(p.SliderTrackBg);
            res["SliderThumbFillBrush"] = FrozenSolid(p.SliderThumbFill);
            res["ScrollThumbBrush"] = FrozenSolid(theme.TextSecondary, 0x66);

            // Semantic Status Tokens (Light & Dark Contrast-Safe)
            res["SuccessBrush"] = FrozenSolid(p.SuccessSolid);
            res["SuccessSoftBgBrush"] = FrozenSolid(p.SuccessSoftBg);
            res["SuccessSoftBorderBrush"] = FrozenSolid(p.SuccessSoftBorder);
            res["SuccessTextBrush"] = FrozenSolid(p.SuccessText);

            res["WarningBrush"] = FrozenSolid(p.WarningSolid);
            res["WarningSoftBgBrush"] = FrozenSolid(p.WarningSoftBg);
            res["WarningSoftBorderBrush"] = FrozenSolid(p.WarningSoftBorder);
            res["WarningTextBrush"] = FrozenSolid(p.WarningText);

            res["DangerBrush"] = FrozenSolid(p.DangerSolid);
            res["DangerSoftBgBrush"] = FrozenSolid(p.DangerSoftBg);
            res["DangerSoftBorderBrush"] = FrozenSolid(p.DangerSoftBorder);
            res["DangerTextBrush"] = FrozenSolid(p.DangerText);

            res["InfoSoftBgBrush"] = FrozenSolid(p.InfoSoftBg);
            res["InfoSoftBorderBrush"] = FrozenSolid(p.InfoSoftBorder);
            res["InfoTextBrush"] = FrozenSolid(p.InfoText);
        }

        ThemeChanged?.Invoke();
    }

    public static System.Windows.Media.Color ToMediaColor(RgbTriplet c, byte alpha = 0xFF) =>
        System.Windows.Media.Color.FromArgb(alpha, c.R, c.G, c.B);

    public static SolidColorBrush FrozenSolid(RgbTriplet c, byte alpha = 0xFF)
    {
        var b = new SolidColorBrush(ToMediaColor(c, alpha));
        b.Freeze();
        return b;
    }

    public static LinearGradientBrush FrozenGradient(RgbTriplet start, RgbTriplet end, byte alphaStart = 0xFF, byte alphaEnd = 0xFF)
    {
        var g = new LinearGradientBrush(
            ToMediaColor(start, alphaStart),
            ToMediaColor(end, alphaEnd),
            new System.Windows.Point(0, 0),
            new System.Windows.Point(1, 1));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush FrozenThreeStopGradient(RgbTriplet c0, RgbTriplet c1, RgbTriplet c2)
    {
        var g = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(1, 1) };
        g.GradientStops.Add(new GradientStop(ToMediaColor(c0), 0.0));
        g.GradientStops.Add(new GradientStop(ToMediaColor(c1), 0.55));
        g.GradientStops.Add(new GradientStop(ToMediaColor(c2), 1.0));
        g.Freeze();
        return g;
    }
}
