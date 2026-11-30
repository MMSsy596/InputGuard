using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using InputGuard.App.Interop;
using InputGuard.Core.Configuration;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

/// <summary>
/// Floating Liquid Glass Desktop Widget supporting 4 switchable presets (StandBy Clock, System Pulse,
/// Vinyl Media Hub, and All-in-One Bento Card), live theme/icon syncing, click-through mode,
/// and 1-drag = 1-logical-save position persistence.
/// </summary>
public partial class DesktopWidgetWindow : Window
{
    private readonly GlobalMediaSessionService _mediaService;
    private readonly Func<double, double, Task> _savePositionCallback;
    private readonly Action _cycleStyleCallback;

    private Storyboard? _vinylSpinStoryboard;
    private bool _isVinylSpinning;

    public DesktopWidgetWindow(
        GlobalMediaSessionService mediaService,
        Func<double, double, Task> savePositionCallback,
        Action cycleStyleCallback)
    {
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
        _savePositionCallback = savePositionCallback ?? throw new ArgumentNullException(nameof(savePositionCallback));
        _cycleStyleCallback = cycleStyleCallback ?? throw new ArgumentNullException(nameof(cycleStyleCallback));

        InitializeComponent();

        ThemeManager.ThemeChanged += ApplyCurrentThemeAndLayout;
        Closed += (_, _) =>
        {
            ThemeManager.ThemeChanged -= ApplyCurrentThemeAndLayout;
            UpdateVinylSpinState(false);
        };
    }

    public event Action? OpenPaletteRequested;
    public event Action? StartOcrRequested;
    public event Action? StartColorPickerRequested;
    public event Action? ToggleNoteRequested;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        SyncExtendedWindowStyle();
    }

    public void PresentOrSync(AppearanceConfig cfg)
    {
        ApplyPositionFromConfig(cfg);
        ApplyCurrentThemeAndLayout();
        RefreshClockText();
        RefreshMedia(
            _mediaService.CurrentSnapshot,
            _mediaService.CurrentAlbumArt);

        bool wasHidden = !IsVisible;
        if (wasHidden)
        {
            Show();
            WindowMotionHelper.PlayEntranceBloom(this, WidgetScale, fromScale: 0.93, durationMs: 180);
        }

        SyncExtendedWindowStyle();
    }

    public void HideWidget()
    {
        UpdateVinylSpinState(false);
        if (IsVisible)
        {
            WindowMotionHelper.HideImmediatelyCancellingMotion(this);
        }
    }

    public void ApplyCurrentThemeAndLayout()
    {
        AppearanceConfig cfg = ThemeManager.CurrentAppearance;
        ResolvedThemePalette palette = ThemeManager.CurrentPalette;
        ThemePaletteDefinition theme = palette.Theme;

        byte cardAlpha1 = theme.IsLightTheme ? (byte)0xF5 : (byte)0xE2;
        byte cardAlpha2 = theme.IsLightTheme ? (byte)0xFA : (byte)0xEE;

        WidgetBgStop1.Color = ThemeManager.ToMediaColor(theme.BgCardTop, cardAlpha1);
        WidgetBgStop2.Color = ThemeManager.ToMediaColor(theme.BgCardBottom, cardAlpha2);
        WidgetRimStop1.Color = ThemeManager.ToMediaColor(palette.GlassRimOuter, theme.IsLightTheme ? (byte)0xEE : (byte)0xAA);
        WidgetRimMidStop.Color = ThemeManager.ToMediaColor(palette.GlassRimMid, theme.IsLightTheme ? (byte)0xCC : (byte)0x66);
        WidgetRimStop2.Color = ThemeManager.ToMediaColor(palette.AccentText, 0xAA);

        RgbTriplet shadowRgb = theme.IsLightTheme
            ? ThemePaletteCatalog.Blend(new RgbTriplet(0x0F, 0x17, 0x2A), palette.AccentPrimary, 0.25)
            : palette.AccentPrimary;
        WidgetGlowShadow.Color = ThemeManager.ToMediaColor(shadowRgb);

        WidgetCardBorder.Opacity = Math.Clamp(cfg.DesktopWidgetOpacityPercent / 100.0, 0.4, 1.0);
        WidgetHeaderLabel.Text = cfg.CustomIslandMotto;

        var (_, pathData) = ThemePaletteCatalog.GetIconPackMetadata(cfg.IconPack);
        WidgetHeaderIconPath.Data = Geometry.Parse(pathData);

        DesktopWidgetPreset style = cfg.DesktopWidgetStyle;
        ClockSection.Visibility = style is DesktopWidgetPreset.StandByClock or DesktopWidgetPreset.SystemPulse or DesktopWidgetPreset.BentoAllInOne
            ? Visibility.Visible
            : Visibility.Collapsed;

        BigClockText.FontSize = style == DesktopWidgetPreset.StandByClock ? 44 : 32;

        SystemPulseSection.Visibility = style is DesktopWidgetPreset.SystemPulse or DesktopWidgetPreset.BentoAllInOne
            ? Visibility.Visible
            : Visibility.Collapsed;

        MediaVinylSection.Visibility = style is DesktopWidgetPreset.VinylMediaHub or DesktopWidgetPreset.BentoAllInOne
            ? Visibility.Visible
            : Visibility.Collapsed;

        BentoQuickBar.Visibility = style == DesktopWidgetPreset.BentoAllInOne
            ? Visibility.Visible
            : Visibility.Collapsed;

        CycleLayoutBtn.Visibility = cfg.DesktopWidgetClickThrough ? Visibility.Collapsed : Visibility.Visible;
        SyncExtendedWindowStyle();
        UpdateVinylSpinState(IsVisible && MediaVinylSection.Visibility == Visibility.Visible && _mediaService.CurrentSnapshot.IsPlaying);
    }

    public void RefreshClockText(string? pomodoroCountdown = null)
    {
        DateTime now = DateTime.Now;
        BigClockText.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        string weekday = SnippetTemplateExpander.Expand("{{day}}", DateTimeOffset.Now);
        FullDateText.Text = $"{weekday}, {now:dd/MM/yyyy}";

        if (!string.IsNullOrEmpty(pomodoroCountdown))
        {
            WidgetPomoText.Text = $"⏱ {pomodoroCountdown}";
            PomodoroMiniPill.Visibility = Visibility.Visible;
        }
        else
        {
            PomodoroMiniPill.Visibility = Visibility.Collapsed;
        }
    }

    public void UpdateSystemTelemetry(SystemHealthSnapshot snap)
    {
        string batIcon = snap.IsCharging ? "⚡" : "🔋";
        WidgetBatteryText.Text = snap.HasBattery ? $"{batIcon} {snap.BatteryPercent}%" : "🔌 AC";

        if (SystemPulseSection.Visibility != Visibility.Visible)
        {
            return;
        }

        CpuValueLabel.Text = $"{snap.CpuPercent}%";
        RamValueLabel.Text = snap.TotalRamGb > 0
            ? $"{snap.UsedRamGb:0.0}/{snap.TotalRamGb:0.#}G"
            : $"{snap.RamPercent}%";

        double cpuBarMax = 180.0;
        double ramBarMax = 150.0;
        CpuFillBar.Width = Math.Max(6.0, cpuBarMax * snap.CpuPercent / 100.0);
        RamFillBar.Width = Math.Max(6.0, ramBarMax * snap.RamPercent / 100.0);
    }

    public void RefreshMedia(MediaPlaybackSnapshot snap, ImageSource? albumArt)
    {
        VinylArtBrush.ImageSource = albumArt;
        if (snap.HasActiveSession)
        {
            WidgetSongTitle.Text = snap.Title;
            WidgetSongArtist.Text = $"{snap.Artist} • {snap.SourceAppName}";
            WidgetPlayPauseBtn.Content = snap.IsPlaying ? "⏸" : "▶";
        }
        else
        {
            WidgetSongTitle.Text = "Chưa phát nhạc";
            WidgetSongArtist.Text = "Spotify • YouTube • Trình duyệt";
            WidgetPlayPauseBtn.Content = "⏯";
        }

        UpdateVinylSpinState(IsVisible && MediaVinylSection.Visibility == Visibility.Visible && snap.IsPlaying);
    }

    private void UpdateVinylSpinState(bool shouldSpin)
    {
        if (shouldSpin == _isVinylSpinning) return;
        _isVinylSpinning = shouldSpin;

        if (!shouldSpin)
        {
            _vinylSpinStoryboard?.Stop();
            return;
        }

        if (_vinylSpinStoryboard is null)
        {
            var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(sb, 15); // Ultra-light 15fps vinyl rotation
            var rot = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(7.5));
            Storyboard.SetTarget(rot, VinylSpinRotate);
            Storyboard.SetTargetProperty(rot, new PropertyPath(RotateTransform.AngleProperty));
            sb.Children.Add(rot);
            _vinylSpinStoryboard = sb;
        }

        _vinylSpinStoryboard.Begin();
    }

    private void SyncExtendedWindowStyle()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;

        if (ThemeManager.CurrentAppearance.DesktopWidgetClickThrough)
        {
            exStyle |= NativeMethods.WS_EX_TRANSPARENT;
        }
        else
        {
            exStyle &= ~NativeMethods.WS_EX_TRANSPARENT;
        }

        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, exStyle);
    }

    private void ApplyPositionFromConfig(AppearanceConfig cfg)
    {
        Rect work = SystemParameters.WorkArea;
        double left = cfg.DesktopWidgetLeftDip ?? (work.Right - Width - 22);
        double top = cfg.DesktopWidgetTopDip ?? (work.Top + 56);

        Left = Math.Clamp(left, work.Left, Math.Max(work.Left, work.Right - Width));
        Top = Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - 160));
    }

    private async void OnWidgetDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ThemeManager.CurrentAppearance.DesktopWidgetClickThrough) return;
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
        {
            double prevL = Left;
            double prevT = Top;
            try
            {
                DragMove();
            }
            catch
            {
                return;
            }

            if (Math.Abs(Left - prevL) > 1.0 || Math.Abs(Top - prevT) > 1.0)
            {
                await _savePositionCallback(Left, Top);
            }
        }
    }

    private void OnCycleLayoutClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _cycleStyleCallback();
    }

    private async void OnWidgetPrevClick(object sender, RoutedEventArgs e) => await _mediaService.SkipPreviousAsync();
    private async void OnWidgetPlayPauseClick(object sender, RoutedEventArgs e) => await _mediaService.TogglePlayPauseAsync();
    private async void OnWidgetNextClick(object sender, RoutedEventArgs e) => await _mediaService.SkipNextAsync();

    private void OnQuickPaletteClick(object sender, RoutedEventArgs e) => OpenPaletteRequested?.Invoke();
    private void OnQuickOcrClick(object sender, RoutedEventArgs e) => StartOcrRequested?.Invoke();
    private void OnQuickColorClick(object sender, RoutedEventArgs e) => StartColorPickerRequested?.Invoke();
    private void OnQuickNoteClick(object sender, RoutedEventArgs e) => ToggleNoteRequested?.Invoke();
}
