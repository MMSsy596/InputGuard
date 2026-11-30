using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InputGuard.App.Interop;
using InputGuard.Core.Configuration;
using InputGuard.Core.Productivity;
using InputGuard.Core.Runtime;

namespace InputGuard.App.UI;

/// <summary>
/// Flagship Dynamic Island overlay combining Apple CASpringAnimation physics (smooth width/height/radius morphing,
/// tactile press squish, elastic rubber-band drag, overscroll boundary bounce, cursor specular glare)
/// with Android 15 Material Motion (touch ripple, dynamic album-art color theming, 5-bar harmonic waveform).
/// Automatically detaches CompositionTarget.Rendering once springs settle -> 0.00% CPU when resting.
/// </summary>
public partial class DynamicIslandWindow : Window
{
    private enum IslandVisualState
    {
        Hidden,
        CompactPill,
        HudGauge,
        ToastBanner,
        ExpandedDeck
    }

    private enum ActiveHudKind
    {
        Volume,
        Brightness
    }

    private static readonly SolidColorBrush MutedBarBrush = CreateBrush(0xFF, 0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush BrightnessBarBrush = CreateBrush(0xFF, 0xF5, 0x9E, 0x0B);

    private readonly LockCoordinator _coordinator;
    private readonly SystemVolumeBrightnessService _volBrightService;
    private readonly GlobalMediaSessionService _mediaService;
    private readonly NotificationFeedBuffer _notificationFeed;
    private readonly DropShelfManager _dropShelf;

    private readonly DispatcherTimer _transientCollapseTimer;
    private readonly Stopwatch _physicsClock = new();
    private Storyboard? _equalizerStoryboard;

    // Coupled Damped Harmonic Springs (detaches from VSync the instant all springs settle)
    private SpringValue _widthSpring = new(168, stiffness: 410, damping: 28);
    private SpringValue _heightSpring = new(36, stiffness: 410, damping: 28);
    private SpringValue _cornerSpring = new(18, stiffness: 420, damping: 30);
    private SpringValue _scaleXSpring = new(1.0, stiffness: 520, damping: 24);
    private SpringValue _scaleYSpring = new(1.0, stiffness: 520, damping: 24);
    private SpringValue _offsetXSpring = new(0.0, stiffness: 460, damping: 22);
    private SpringValue _offsetYSpring = new(0.0, stiffness: 460, damping: 22);
    private SpringValue _hudFillWidthSpring = new(90.0, stiffness: 480, damping: 32);

    private bool _isPhysicsLoopAttached;
    private double _lastFrameTimeSec;

    // Tactile drag & HUD scrub state
    private bool _isPressingCompactPill;
    private bool _didPullExceedTapThreshold;
    private System.Windows.Point _pillPressOrigin;
    private bool _isScrubbingHudTrack;
    private ActiveHudKind _activeHudKind = ActiveHudKind.Volume;

    private IslandVisualState _visualState = IslandVisualState.Hidden;
    private bool _suppressSliderEvents;
    private bool _isEqualizerAnimating;
    private string? _pomodoroBadgeText;
    private string _lastTrackTitle = string.Empty;
    private string? _cachedIdleTelemetryText;
    private double _lastSpotX = -1.0;
    private double _lastSpotY = -1.0;
    private bool _isKeepAwakeActive;
    private System.Windows.Media.Color _currentMediaAccent = System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8);
    private sealed record QueuedIslandToast(
        string Title,
        string? Body,
        string EmojiIcon,
        int DurationMs,
        string? IconSource,
        string? FallbackIconSource,
        string? PreviewImageSource);

    private readonly Queue<QueuedIslandToast> _pendingToasts = new();
    private long _currentToastShownTick;
    private bool _currentToastIsExternalNotif;

    public DynamicIslandWindow(
        LockCoordinator coordinator,
        SystemVolumeBrightnessService volBrightService,
        GlobalMediaSessionService mediaService,
        NotificationFeedBuffer notificationFeed,
        DropShelfManager dropShelf)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _volBrightService = volBrightService ?? throw new ArgumentNullException(nameof(volBrightService));
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
        _notificationFeed = notificationFeed ?? throw new ArgumentNullException(nameof(notificationFeed));
        _dropShelf = dropShelf ?? throw new ArgumentNullException(nameof(dropShelf));

        _suppressSliderEvents = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _suppressSliderEvents = false;
        }

        _dropShelf.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_visualState == IslandVisualState.ExpandedDeck)
            {
                RebuildDropShelfUi();
                RetargetCapsuleToActivePanel(playContentFade: false);
            }
        });

        _transientCollapseTimer = new DispatcherTimer();
        _transientCollapseTimer.Tick += (_, _) =>
        {
            _transientCollapseTimer.Stop();
            if (_visualState == IslandVisualState.ToastBanner && _pendingToasts.TryDequeue(out var nextToast))
            {
                PresentToastImmediate(
                    nextToast.Title,
                    nextToast.Body,
                    nextToast.EmojiIcon,
                    nextToast.DurationMs,
                    isExternalNotif: true,
                    nextToast.IconSource,
                    nextToast.FallbackIconSource,
                    nextToast.PreviewImageSource);
                return;
            }

            _currentToastIsExternalNotif = false;
            if (_visualState is IslandVisualState.HudGauge or IslandVisualState.ToastBanner)
            {
                TransitionToRestingState();
            }
            else if (_visualState == IslandVisualState.ExpandedDeck && !CapsuleOuterHost.IsMouseOver)
            {
                TransitionToRestingState();
            }
        };

        // Trigger Android Material You ripple on any interactive button click inside the Island
        AddHandler(System.Windows.Controls.Primitives.ButtonBase.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnAnyChildButtonMouseDown), handledEventsToo: true);
        CompactPillPanel.LostMouseCapture += (_, _) => CancelPillGestureSafely();
        HudTrackInteractiveArea.LostMouseCapture += (_, _) => _isScrubbingHudTrack = false;

        Loaded += (_, _) =>
        {
            PositionWindowViewportOnce();
            ApplyThemeToCapsule();
        };
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            DetachPhysicsLoop();
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(PositionWindowViewportOnce);
    }

    private void OnThemeChanged()
    {
        ApplyThemeToCapsule();
        SyncSlidersSilently();
        if (!_mediaService.CurrentSnapshot.HasActiveSession)
        {
            _currentMediaAccent = ThemeManager.ToMediaColor(ThemeManager.CurrentAccentText);
            ApplyDynamicMediaTheme(_currentMediaAccent, isPlaying: false);
        }

        if (_visualState == IslandVisualState.ExpandedDeck && _dropShelf.GetItems().Count > 0)
        {
            RebuildDropShelfUi();
        }
        else if (_visualState == IslandVisualState.CompactPill)
        {
            TransitionToRestingState(animatePop: false);
        }
    }

    private void ApplyThemeToCapsule()
    {
        var palette = ThemeManager.CurrentPalette;
        var theme = palette.Theme;

        byte alphaEdge = theme.IsLightTheme ? (byte)0xFA : (byte)0xF0;
        byte alphaCenter = theme.IsLightTheme ? (byte)0xFE : (byte)0xF6;

        IslandBgStop1.Color = ThemeManager.ToMediaColor(theme.IslandSurfaceTop, alphaEdge);
        IslandBgStop2.Color = ThemeManager.ToMediaColor(theme.IslandSurfaceBottom, alphaCenter);
        IslandBgStop3.Color = ThemeManager.ToMediaColor(theme.IslandSurfaceTop, alphaEdge);

        RimTopStop.Color = ThemeManager.ToMediaColor(palette.GlassRimOuter, theme.IsLightTheme ? (byte)0xDD : (byte)0x99);
        RimMidStop.Color = ThemeManager.ToMediaColor(palette.GlassRimMid, theme.IsLightTheme ? (byte)0xBB : (byte)0x66);
        RimAccentStop.Color = ThemeManager.ToMediaColor(palette.AccentText, 0xAA);
        SpotlightAccentStop.Color = ThemeManager.ToMediaColor(palette.AccentPrimary, theme.IsLightTheme ? (byte)0x16 : (byte)0x26);
        TouchRippleEllipse.Fill = ThemeManager.FrozenSolid(palette.AccentText, theme.IsLightTheme ? (byte)0x28 : (byte)0x42);

        IslandDropShadow.Color = ResolveEffectiveShadowColor(palette.AccentPrimary);

        var (_, pathData) = ThemePaletteCatalog.GetIconPackMetadata(ThemeManager.CurrentAppearance.IconPack);
        CompactIdleVectorPath.Data = Geometry.Parse(pathData);
    }

    private static System.Windows.Media.Color ResolveEffectiveShadowColor(RgbTriplet accentHint)
    {
        if (ThemeManager.CurrentTheme.IsLightTheme)
        {
            // Dark slate-tinted shadow on Light themes so the pearl capsule pops cleanly over pure white web pages
            RgbTriplet shadowRgb = ThemePaletteCatalog.Blend(new RgbTriplet(0x0F, 0x17, 0x2A), accentHint, 0.25);
            return ThemeManager.ToMediaColor(shadowRgb);
        }

        return ThemeManager.ToMediaColor(accentHint);
    }

    public void UpdateIdleWidgetTelemetry(SystemHealthSnapshot snap)
    {
        IslandIdleWidgetMode mode = ThemeManager.CurrentAppearance.IslandWidgetMode;
        _cachedIdleTelemetryText = mode switch
        {
            IslandIdleWidgetMode.DigitalClock => ThemePaletteCatalog.FormatCompactVietnameseDate(DateTime.Now),
            IslandIdleWidgetMode.ClockAndBattery => snap.HasBattery
                ? $"{DateTime.Now:HH:mm} • {(snap.IsCharging ? "⚡" : "🔋")} {snap.BatteryPercent}%"
                : ThemePaletteCatalog.FormatCompactVietnameseDate(DateTime.Now),
            IslandIdleWidgetMode.SystemCpuRam => $"CPU {snap.CpuPercent}% • RAM {snap.RamPercent}%",
            IslandIdleWidgetMode.CustomMotto => ThemeManager.CurrentAppearance.CustomIslandMotto,
            _ => null
        };

        if (_visualState == IslandVisualState.CompactPill && !_coordinator.IsLocked && !_mediaService.CurrentSnapshot.HasActiveSession && string.IsNullOrEmpty(_pomodoroBadgeText))
        {
            string nextLabel = ResolveIdlePillLabel();
            if (CompactLabelText.Text != nextLabel)
            {
                CompactLabelText.Text = nextLabel;
                RetargetCapsuleToActivePanel(playContentFade: false);
            }
        }
    }

    private string ResolveIdlePillLabel()
    {
        AppearanceConfig app = ThemeManager.CurrentAppearance;
        string prefix = _isKeepAwakeActive ? "☕ " : string.Empty;
        return app.IslandWidgetMode switch
        {
            IslandIdleWidgetMode.DigitalClock => prefix + (_cachedIdleTelemetryText ?? ThemePaletteCatalog.FormatCompactVietnameseDate(DateTime.Now)),
            IslandIdleWidgetMode.ClockAndBattery => prefix + (_cachedIdleTelemetryText ?? ThemePaletteCatalog.FormatCompactVietnameseDate(DateTime.Now)),
            IslandIdleWidgetMode.SystemCpuRam => prefix + (_cachedIdleTelemetryText ?? "CPU --% • RAM --%"),
            IslandIdleWidgetMode.CustomMotto => prefix + app.CustomIslandMotto,
            _ => _isKeepAwakeActive ? "☕ InputGuard • Tỉnh" : "InputGuard"
        };
    }

    public event Action? UnlockPromptRequestedWhenLocked;
    public event Action? OpenPaletteRequested;
    public event Action? OpenClipboardRequested;
    public event Action? StartScreenshotAnnotateRequested;
    public event Action? StartOcrRequested;
    public event Action? StartColorPickerRequested;
    public event Action? TogglePrivacyCurtainRequested;
    public event Action? ToggleNightFilterRequested;
    public event Action? ToggleKeepAwakeRequested;
    public event Action? TogglePomodoroRequested;
    public event Action? ToggleMicMuteRequested;
    public event Action? CycleAudioOutputRequested;
    public event Action? QuickLockRequested;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLongPtr(
                hwnd,
                NativeMethods.GWL_EXSTYLE,
                exStyle | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
        }

        PositionWindowViewportOnce();
    }

    public void RefreshMicStatusUi()
    {
        SyncSlidersSilently();
        var mic = _volBrightService.CurrentMic;
        MicMutedPillBadge.Visibility = mic.IsAvailable && mic.IsMuted && !_coordinator.IsLocked
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_visualState == IslandVisualState.CompactPill)
        {
            RetargetCapsuleToActivePanel(playContentFade: false);
        }
    }

    public void UpdateExternalBadges(bool keepAwakeActive, bool nightFilterActive, string? pomodoroCountdown)
    {
        _isKeepAwakeActive = keepAwakeActive;
        _pomodoroBadgeText = pomodoroCountdown;
        QuickAwakeBtn.Content = keepAwakeActive ? "☕ Bật" : "☕ Tỉnh";
        QuickNightBtn.Content = nightFilterActive ? "🌙 Bật" : "🌙 Đêm";
        QuickPomoBtn.Content = pomodoroCountdown is not null ? $"⏱️ {pomodoroCountdown}" : "⏱️ Pomo";

        var mic = _volBrightService.CurrentMic;
        MicMutedPillBadge.Visibility = mic.IsAvailable && mic.IsMuted && !_coordinator.IsLocked
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_visualState is IslandVisualState.CompactPill or IslandVisualState.Hidden)
        {
            TransitionToRestingState(animatePop: false);
        }
    }

    public void RefreshMediaUi(MediaPlaybackSnapshot snap, ImageSource? albumArt)
    {
        CompactAlbumArtImage.Source = albumArt;
        ExpandedAlbumArtImage.Source = albumArt;

        if (snap.HasActiveSession)
        {
            bool trackChanged = !string.Equals(_lastTrackTitle, snap.Title, StringComparison.Ordinal);
            _lastTrackTitle = snap.Title;

            ExpandedTrackTitle.Text = snap.Title;
            ExpandedTrackArtist.Text = $"{snap.Artist} • {snap.SourceAppName}";
            MediaPlayPauseBtn.Content = snap.IsPlaying ? "⏸" : "▶";

            _currentMediaAccent = TryExtractAccentFromImage(albumArt);
            ApplyDynamicMediaTheme(_currentMediaAccent, snap.IsPlaying);

            if (trackChanged && IsVisible)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                ExpandedTrackTitle.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
                CompactLabelText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            }
        }
        else
        {
            _lastTrackTitle = string.Empty;
            ExpandedTrackTitle.Text = "Chưa phát nhạc";
            ExpandedTrackArtist.Text = "Mở Spotify, YouTube, Edge/Chrome để điều khiển";
            MediaPlayPauseBtn.Content = "⏯";
            _currentMediaAccent = ThemeManager.ToMediaColor(ThemeManager.CurrentAccentText);
            ApplyDynamicMediaTheme(_currentMediaAccent, isPlaying: false);
        }

        if (_visualState is IslandVisualState.CompactPill or IslandVisualState.Hidden)
        {
            TransitionToRestingState(animatePop: snap.IsPlaying);
        }
        else
        {
            UpdateEqualizerAnimationState(shouldAnimate: false);
        }
    }

    public void ShowVolumeHud(VolumeStateSnapshot vol)
    {
        SyncSlidersSilently();
        if (!CanDisplayPassiveIslandHud()) return;

        _activeHudKind = ActiveHudKind.Volume;
        string nextIcon = vol.IsMuted || vol.VolumePercent == 0
            ? "🔇"
            : vol.VolumePercent < 45 ? "🔉" : "🔊";

        if (HudIconText.Text != nextIcon)
        {
            HudIconText.Text = nextIcon;
            AnimateIconPop(HudIconScale);
        }

        string nextValText = vol.IsMuted ? "Tắt" : $"{vol.VolumePercent}%";
        if (HudValueText.Text != nextValText)
        {
            HudValueText.Text = nextValText;
        }
        if (vol.IsMuted)
        {
            HudFillBar.Background = MutedBarBrush;
            IslandDropShadow.Color = ResolveEffectiveShadowColor(new RgbTriplet(0xEF, 0x44, 0x44));
        }
        else
        {
            HudFillBar.SetResourceReference(Border.BackgroundProperty, "PrimaryButtonGradientBrush");
            IslandDropShadow.Color = ResolveEffectiveShadowColor(ThemeManager.CurrentAccentPrimary);
        }

        double targetBarW = Math.Max(5.0, 158.0 * (vol.IsMuted ? 0 : vol.VolumePercent) / 100.0);
        _hudFillWidthSpring.SetTarget(targetBarW);

        // Overscroll boundary rubber-band nudge at 0% or 100%
        if (vol.VolumePercent is 0 or 100)
        {
            TriggerBoundaryOvershoot(vol.VolumePercent == 100 ? +1 : -1);
        }

        if (_visualState == IslandVisualState.ExpandedDeck)
        {
            EnsurePhysicsLoopRunning();
            return;
        }

        bool firstEnter = _visualState != IslandVisualState.HudGauge;
        MorphToPanel(IslandVisualState.HudGauge, targetCornerRadius: 22, playContentFade: firstEnter, playRimWave: false);
        EnsurePhysicsLoopRunning();
        RestartAutoCollapseTimer(1700);
    }

    public void ShowBrightnessHud(BrightnessStateSnapshot bright)
    {
        SyncSlidersSilently();
        if (!bright.IsSupported || !CanDisplayPassiveIslandHud()) return;

        _activeHudKind = ActiveHudKind.Brightness;
        string nextIcon = bright.BrightnessPercent < 40 ? "🔅" : "☀️";
        if (HudIconText.Text != nextIcon)
        {
            HudIconText.Text = nextIcon;
            AnimateIconPop(HudIconScale);
        }

        string nextBrightText = $"{bright.BrightnessPercent}%";
        if (HudValueText.Text != nextBrightText)
        {
            HudValueText.Text = nextBrightText;
        }
        HudFillBar.Background = BrightnessBarBrush;
        IslandDropShadow.Color = ResolveEffectiveShadowColor(new RgbTriplet(0xF5, 0x9E, 0x0B));

        double targetBarW = Math.Max(6.0, 158.0 * bright.BrightnessPercent / 100.0);
        _hudFillWidthSpring.SetTarget(targetBarW);

        if (bright.BrightnessPercent is <= 5 or 100)
        {
            TriggerBoundaryOvershoot(bright.BrightnessPercent == 100 ? +1 : -1);
        }

        if (_visualState == IslandVisualState.ExpandedDeck)
        {
            EnsurePhysicsLoopRunning();
            return;
        }

        bool firstEnter = _visualState != IslandVisualState.HudGauge;
        MorphToPanel(IslandVisualState.HudGauge, targetCornerRadius: 22, playContentFade: firstEnter, playRimWave: false);
        EnsurePhysicsLoopRunning();
        RestartAutoCollapseTimer(1700);
    }

    public void ShowBriefToast(string title, string? body = null, string icon = "✨", int durationMs = 2200, bool recordInFeed = true)
    {
        if (_coordinator.IsLocked && !_coordinator.CurrentConfig.ShowLockHud)
        {
            return;
        }

        if (recordInFeed)
        {
            _notificationFeed.TryAccept("InputGuard", title, body ?? string.Empty, out _);
        }

        UpdateLatestNotifFooter();

        if (_visualState == IslandVisualState.ExpandedDeck && CapsuleOuterHost.IsMouseOver)
        {
            PlaySiriRimSweepAnimation();
            return;
        }

        PresentToastImmediate(title, body, icon, durationMs, isExternalNotif: false);
    }

    public void ShowNotificationItem(IslandNotificationItem item)
    {
        UpdateLatestNotifFooter();
        if (!CanDisplayPassiveIslandHud()) return;

        if (_visualState == IslandVisualState.ExpandedDeck && CapsuleOuterHost.IsMouseOver)
        {
            PlaySiriRimSweepAnimation();
            RetargetCapsuleToActivePanel(playContentFade: false);
            return;
        }

        string headline = item.Title.StartsWith(item.AppName, StringComparison.OrdinalIgnoreCase)
            ? item.Title
            : $"{item.AppName} • {item.Title}";

        string? body = string.IsNullOrWhiteSpace(item.Body) ? null : item.Body;
        string icon = WpnToastPayloadParser.PickIconForApp(item.AppName);

        // Burst queue: if another notification is actively shown, queue sequentially instead of overwriting in 0ms
        long elapsedCurrentMs = Environment.TickCount64 - _currentToastShownTick;
        if (_visualState == IslandVisualState.ToastBanner
            && (_currentToastIsExternalNotif || elapsedCurrentMs < 1400)
            && !string.Equals(ToastTitleText.Text, headline, StringComparison.Ordinal))
        {
            if (_pendingToasts.Count < 12)
            {
                _pendingToasts.Enqueue(new QueuedIslandToast(
                    headline,
                    body,
                    icon,
                    3200,
                    item.IconSource,
                    item.FallbackIconSource,
                    item.PreviewImageSource));
            }

            long remainAccelerated = Math.Clamp(1800 - elapsedCurrentMs, 400, 1800);
            RestartAutoCollapseTimer((int)remainAccelerated);
            return;
        }

        PresentToastImmediate(
            headline,
            body,
            icon,
            3800,
            isExternalNotif: true,
            item.IconSource,
            item.FallbackIconSource,
            item.PreviewImageSource);
    }

    private void PresentToastImmediate(
        string title,
        string? body,
        string icon,
        int durationMs,
        bool isExternalNotif,
        string? iconSource = null,
        string? fallbackIconSource = null,
        string? previewImageSource = null)
    {
        _currentToastShownTick = Environment.TickCount64;
        _currentToastIsExternalNotif = isExternalNotif;
        StopToastMarquees();

        // 1. Resolve real App Icon bitmap (with clean emoji fallback)
        ImageSource? resolvedIcon = AppIconResolver.ResolveAppIcon(iconSource, fallbackIconSource);
        if (resolvedIcon is not null)
        {
            ToastAppIconImage.Source = resolvedIcon;
            ToastAppIconImage.Visibility = Visibility.Visible;
            ToastIconText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ToastAppIconImage.Source = null;
            ToastAppIconImage.Visibility = Visibility.Collapsed;
            ToastIconText.Text = icon;
            ToastIconText.Visibility = Visibility.Visible;
        }

        // 2. Resolve optional Notification Hero / Popup Preview thumbnail
        ImageSource? resolvedPreview = AppIconResolver.ResolvePreviewImage(previewImageSource, fallbackIconSource ?? iconSource);
        bool hasPreview = resolvedPreview is not null;
        if (hasPreview)
        {
            ToastPreviewImage.Source = resolvedPreview;
            ToastPreviewBorder.Visibility = Visibility.Visible;
        }
        else
        {
            ToastPreviewImage.Source = null;
            ToastPreviewBorder.Visibility = Visibility.Collapsed;
        }

        // 3. Measure unconstrained title & body widths, then expand capsule & scroll smoothly to end if still longer
        string displayTitle = _pendingToasts.Count > 0 ? $"{title} (+{_pendingToasts.Count})" : title;
        ToastTitleText.Text = displayTitle;
        ToastTitleText.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double titleNaturalW = ToastTitleText.DesiredSize.Width;

        double bodyNaturalW = 0.0;
        if (!string.IsNullOrWhiteSpace(body))
        {
            ToastBodyText.Text = body;
            ToastBodyViewport.Visibility = Visibility.Visible;
            ToastBodyText.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            bodyNaturalW = ToastBodyText.DesiredSize.Width;
        }
        else
        {
            ToastBodyText.Text = string.Empty;
            ToastBodyViewport.Visibility = Visibility.Collapsed;
        }

        IslandToastLayoutPlan plan = IslandToastLayoutCalculator.ComputePlan(
            titleNaturalW,
            bodyNaturalW,
            hasPreview,
            SystemParameters.WorkArea.Width,
            durationMs,
            hasQueuedBurst: _pendingToasts.Count > 0);

        ToastBannerPanel.Width = plan.TargetPanelWidthDip;
        ToastTitleViewport.Width = plan.TextViewportWidthDip;
        ToastBodyViewport.Width = plan.TextViewportWidthDip;

        IslandDropShadow.Color = ResolveEffectiveShadowColor(ThemeManager.CurrentAccentPrimary);
        AnimateIconPop(ToastBadgeScale);
        _scaleXSpring.AddImpulse(1.4);
        _scaleYSpring.AddImpulse(1.1);

        MorphToPanel(IslandVisualState.ToastBanner, targetCornerRadius: 24, playContentFade: true, playRimWave: true);

        StartMarqueeIfNeeded(ToastTitleScrollTranslate, plan.TitleOverflowPx, plan);
        StartMarqueeIfNeeded(ToastBodyScrollTranslate, plan.BodyOverflowPx, plan);

        RestartAutoCollapseTimer(plan.DisplayDurationMs);
    }

    private static void StartMarqueeIfNeeded(TranslateTransform transform, double overflowPx, IslandToastLayoutPlan plan)
    {
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.X = 0;

        if (overflowPx <= 2.0 || plan.ScrollDurationMs <= 0)
        {
            return;
        }

        double targetX = -(overflowPx + 14.0);
        int t0 = plan.InitialPauseMs;
        int t1 = t0 + plan.ScrollDurationMs;
        int t2 = t1 + plan.EndHoldMs;

        var anim = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(t2)
        };
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t0))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(targetX, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t1))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(targetX, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t2))));

        transform.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    private void StopToastMarquees()
    {
        ToastTitleScrollTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        ToastTitleScrollTranslate.X = 0;
        ToastBodyScrollTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        ToastBodyScrollTranslate.X = 0;
    }

    public void TransitionToRestingState(bool animatePop = false)
    {
        DynamicIslandConfig cfg = _coordinator.CurrentConfig.Productivity.Island;

        // While locked, never pin a permanent "Đang khóa thao tác" pill on screen;
        // any initial brief lock toast hides cleanly once its 1.8s banner finishes.
        if (!cfg.EnableDynamicIsland || _coordinator.IsLocked)
        {
            HideCompletely();
            return;
        }

        if (cfg.AutoHideInFullscreen && NativeMethods.IsAnotherAppFullscreen())
        {
            HideCompletely();
            return;
        }

        MediaPlaybackSnapshot media = _mediaService.CurrentSnapshot;
        bool showMusicOnPill = cfg.ShowMediaPlayer && media.HasActiveSession;
        bool showPomodoroOnPill = !string.IsNullOrEmpty(_pomodoroBadgeText);
        bool showMicMutedWarning = _volBrightService.CurrentMic is { IsAvailable: true, IsMuted: true };

        MicMutedPillBadge.Visibility = showMicMutedWarning ? Visibility.Visible : Visibility.Collapsed;

        if (!showMusicOnPill && !showPomodoroOnPill && !showMicMutedWarning && cfg.IdleMode == DynamicIslandIdleMode.AutoHideWhenIdle)
        {
            HideCompletely();
            return;
        }

        System.Windows.Media.Color themeShadow = ResolveEffectiveShadowColor(ThemeManager.CurrentAccentPrimary);

        if (showMusicOnPill)
        {
            CompactIdleIconHost.Visibility = Visibility.Collapsed;
            CompactArtClip.Visibility = Visibility.Visible;
            CompactLabelText.Text = media.Title;
            IslandDropShadow.Color = ResolveEffectiveShadowColor(new RgbTriplet(_currentMediaAccent.R, _currentMediaAccent.G, _currentMediaAccent.B));
            UpdateEqualizerAnimationState(media.IsPlaying);
        }
        else if (showPomodoroOnPill)
        {
            CompactIdleIconHost.Visibility = Visibility.Visible;
            CompactIdleVectorPath.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentTextBrush");
            CompactArtClip.Visibility = Visibility.Collapsed;
            CompactLabelText.Text = $"⏱ Tập trung {_pomodoroBadgeText}";
            IslandDropShadow.Color = themeShadow;
            UpdateEqualizerAnimationState(false);
        }
        else
        {
            CompactIdleIconHost.Visibility = Visibility.Visible;
            CompactIdleVectorPath.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentTextBrush");
            CompactArtClip.Visibility = Visibility.Collapsed;
            CompactLabelText.Text = ResolveIdlePillLabel();
            IslandDropShadow.Color = themeShadow;
            UpdateEqualizerAnimationState(false);
        }

        _scaleXSpring.SetTarget(1.0);
        _scaleYSpring.SetTarget(1.0);
        _offsetXSpring.SetTarget(0.0);
        _offsetYSpring.SetTarget(0.0);

        bool changedPanel = _visualState != IslandVisualState.CompactPill;
        MorphToPanel(IslandVisualState.CompactPill, targetCornerRadius: 18, playContentFade: changedPanel, playRimWave: animatePop);
    }

    public void ExpandControlDeck()
    {
        if (_coordinator.IsLocked)
        {
            UnlockPromptRequestedWhenLocked?.Invoke();
            return;
        }

        _pendingToasts.Clear();
        _currentToastIsExternalNotif = false;
        _transientCollapseTimer.Stop();
        SyncSlidersSilently();
        RefreshAudioOutputButtonBadge();
        UpdateLatestNotifFooter();
        UpdateEqualizerAnimationState(false);

        BatteryHeaderBadge.Text = PowerAndNetworkAlertService.ReadCurrentPowerSummary().BadgeText;
        RebuildDropShelfUi();

        DeckBrightnessRow.Visibility = _volBrightService.CurrentBrightness.IsSupported
            ? Visibility.Visible
            : Visibility.Collapsed;

        _scaleXSpring.SetTarget(1.0);
        _scaleYSpring.SetTarget(1.0);
        _offsetXSpring.SetTarget(0.0);
        _offsetYSpring.SetTarget(0.0);
        _scaleXSpring.AddImpulse(1.2);
        _scaleYSpring.AddImpulse(1.4);

        MorphToPanel(IslandVisualState.ExpandedDeck, targetCornerRadius: 26, playContentFade: true, playRimWave: true);
    }

    private void MorphToPanel(IslandVisualState nextState, double targetCornerRadius, bool playContentFade, bool playRimWave)
    {
        bool wasHidden = !IsVisible || _visualState == IslandVisualState.Hidden;
        _visualState = nextState;

        if (nextState == IslandVisualState.ExpandedDeck && Height < 580)
        {
            Height = 588;
        }

        CompactPillPanel.Visibility = nextState == IslandVisualState.CompactPill ? Visibility.Visible : Visibility.Collapsed;
        HudGaugePanel.Visibility = nextState == IslandVisualState.HudGauge ? Visibility.Visible : Visibility.Collapsed;
        ToastBannerPanel.Visibility = nextState == IslandVisualState.ToastBanner ? Visibility.Visible : Visibility.Collapsed;
        ExpandedDeckPanel.Visibility = nextState == IslandVisualState.ExpandedDeck ? Visibility.Visible : Visibility.Collapsed;

        if (nextState != IslandVisualState.ToastBanner)
        {
            StopToastMarquees();
        }

        if (!IsVisible)
        {
            PositionWindowViewportOnce();
            Show();
        }

        RaiseTopmostNoActivate();

        _cornerSpring.SetTarget(targetCornerRadius);
        RetargetCapsuleToActivePanel(playContentFade, snapInitialIfFromHidden: wasHidden);

        if (playRimWave)
        {
            PlaySiriRimSweepAnimation();
        }
    }

    private void RetargetCapsuleToActivePanel(bool playContentFade, bool snapInitialIfFromHidden = false)
    {
        FrameworkElement activePanel = _visualState switch
        {
            IslandVisualState.HudGauge => HudGaugePanel,
            IslandVisualState.ToastBanner => ToastBannerPanel,
            IslandVisualState.ExpandedDeck => ExpandedDeckPanel,
            _ => CompactPillPanel
        };

        double maxMeasureWidth = _visualState == IslandVisualState.ToastBanner
            ? Math.Clamp(SystemParameters.WorkArea.Width - 64.0, 420.0, 700.0)
            : 436.0;

        activePanel.Measure(new System.Windows.Size(maxMeasureWidth, 430));
        double desiredW = Math.Clamp(Math.Ceiling(activePanel.DesiredSize.Width) + 4, 152, maxMeasureWidth);
        double desiredH = Math.Clamp(Math.Ceiling(activePanel.DesiredSize.Height) + 2, 34, 430);

        if (snapInitialIfFromHidden)
        {
            _widthSpring.SnapTo(desiredW * 0.82);
            _heightSpring.SnapTo(desiredH * 0.82);
            _scaleXSpring.SnapTo(0.88);
            _scaleYSpring.SnapTo(0.88);
            _scaleXSpring.SetTarget(1.0);
            _scaleYSpring.SetTarget(1.0);
        }
        else if (desiredH < _heightSpring.Position - 60)
        {
            // Collapsing from Expanded Deck back to Pill: subtle upward magnetic tuck toward top bezel
            _offsetYSpring.AddImpulse(-38.0);
        }
        else if (desiredW > _widthSpring.Position + 50 && desiredH <= _heightSpring.Position + 30)
        {
            // Horizontal morph (Pill -> HUD / Toast): subtle liquid horizontal stretch impulse
            _scaleXSpring.AddImpulse(0.55);
        }

        _widthSpring.SetTarget(desiredW);
        _heightSpring.SetTarget(desiredH);
        EnsurePhysicsLoopRunning();

        if (playContentFade)
        {
            // Directional motion continuity: flow down (-6 -> 0) when expanding, tuck up (+6 -> 0) when collapsing
            double slideFromY = desiredH < _heightSpring.Position - 24 ? 6.0 : -6.0;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            InnerContentStage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.18, 1.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = ease });
            ContentStageSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slideFromY, 0.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
        }
    }

    // ==================== VSYNC SPRING PHYSICS ENGINE (0% IDLE CPU) ====================

    private void EnsurePhysicsLoopRunning()
    {
        if (_isPhysicsLoopAttached) return;
        _isPhysicsLoopAttached = true;
        _physicsClock.Restart();
        _lastFrameTimeSec = 0.0;
        CompositionTarget.Rendering += OnPhysicsRenderingFrame;
    }

    private void DetachPhysicsLoop()
    {
        if (!_isPhysicsLoopAttached) return;
        _isPhysicsLoopAttached = false;
        _physicsClock.Stop();
        CompositionTarget.Rendering -= OnPhysicsRenderingFrame;

        // Shrink DirectX surface height back to compact 126 DIPs when not showing ExpandedDeck -> saves ~73% VRAM/RAM
        if (_visualState != IslandVisualState.ExpandedDeck && Height > 130)
        {
            Height = 126;
        }
    }

    private void OnPhysicsRenderingFrame(object? sender, EventArgs e)
    {
        double nowSec = _physicsClock.Elapsed.TotalSeconds;
        double dt = nowSec - _lastFrameTimeSec;
        _lastFrameTimeSec = nowSec;

        if (dt <= 0.0)
        {
            dt = 1.0 / 60.0;
        }

        bool anyMoving = false;
        anyMoving |= _widthSpring.Step(dt);
        anyMoving |= _heightSpring.Step(dt);
        anyMoving |= _cornerSpring.Step(dt);
        anyMoving |= _scaleXSpring.Step(dt);
        anyMoving |= _scaleYSpring.Step(dt);
        anyMoving |= _offsetXSpring.Step(dt);
        anyMoving |= _offsetYSpring.Step(dt);
        anyMoving |= _hudFillWidthSpring.Step(dt);

        CapsuleBorder.Width = Math.Max(80.0, _widthSpring.Position);
        CapsuleBorder.Height = Math.Max(26.0, _heightSpring.Position);
        double r = Math.Max(10.0, Math.Min(_cornerSpring.Position, CapsuleBorder.Height * 0.5));
        CapsuleBorder.CornerRadius = new CornerRadius(r);

        CapsuleScale.ScaleX = Math.Clamp(_scaleXSpring.Position, 0.6, 1.35);
        CapsuleScale.ScaleY = Math.Clamp(_scaleYSpring.Position, 0.6, 1.35);
        CapsuleTranslate.X = _offsetXSpring.Position;
        CapsuleTranslate.Y = _offsetYSpring.Position;

        if (_visualState == IslandVisualState.HudGauge)
        {
            HudFillBar.Width = Math.Clamp(_hudFillWidthSpring.Position, 4.0, 158.0);
        }

        if (!anyMoving)
        {
            DetachPhysicsLoop();
        }
    }

    private void TriggerBoundaryOvershoot(int directionSign)
    {
        _offsetXSpring.AddImpulse(directionSign * 195.0);
        _scaleXSpring.AddImpulse(1.55);
        _scaleYSpring.AddImpulse(-0.95);
        EnsurePhysicsLoopRunning();
    }

    // ==================== VISUAL MICRO-INTERACTIONS (GLARE, RIPPLE, WAVE, THEME) ====================

    private void OnCapsuleMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (CapsuleBorder.ActualWidth <= 1 || CapsuleBorder.ActualHeight <= 1) return;

        System.Windows.Point pt = e.GetPosition(CapsuleBorder);
        double nx = Math.Clamp(pt.X / CapsuleBorder.ActualWidth, 0.0, 1.0);
        double ny = Math.Clamp(pt.Y / CapsuleBorder.ActualHeight, 0.0, 1.0);

        if (Math.Abs(nx - _lastSpotX) < 0.008 && Math.Abs(ny - _lastSpotY) < 0.008)
        {
            return;
        }

        _lastSpotX = nx;
        _lastSpotY = ny;
        var relPt = new System.Windows.Point(nx, ny);
        CursorSpotlightBrush.Center = relPt;
        CursorSpotlightBrush.GradientOrigin = relPt;
    }

    private void OnAnyChildButtonMouseDown(object sender, MouseButtonEventArgs e)
    {
        System.Windows.Point pt = e.GetPosition(TouchRippleCanvas);
        SpawnMaterialRippleAt(pt);
    }

    private void SpawnMaterialRippleAt(System.Windows.Point pt)
    {
        Canvas.SetLeft(TouchRippleEllipse, pt.X - 18);
        Canvas.SetTop(TouchRippleEllipse, pt.Y - 18);

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        TouchRippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.25, 3.8, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
        TouchRippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.25, 3.8, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
        TouchRippleEllipse.BeginAnimation(OpacityProperty, new DoubleAnimation(0.36, 0.0, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
    }

    private void PlaySiriRimSweepAnimation()
    {
        RimWaveRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(920))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        var fade = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(920) };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(0.0)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.92, KeyTime.FromPercent(0.18)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.55, KeyTime.FromPercent(0.65)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0)));
        SiriRimWaveBorder.BeginAnimation(OpacityProperty, fade);
    }

    private static void AnimateIconPop(ScaleTransform target)
    {
        var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 };
        target.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.68, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = spring });
        target.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.68, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = spring });
    }

    private void ApplyDynamicMediaTheme(System.Windows.Media.Color accent, bool isPlaying)
    {
        var raw = new RgbTriplet(accent.R, accent.G, accent.B);
        if (ThemeManager.CurrentTheme.IsLightTheme
            && ThemePaletteCatalog.ComputeContrastRatio(raw, ThemeManager.CurrentTheme.IslandSurfaceBottom) < 3.2)
        {
            raw = ThemePaletteCatalog.Blend(raw, new RgbTriplet(0x0F, 0x17, 0x2A), 0.38);
        }

        RimAccentStop.Color = System.Windows.Media.Color.FromArgb(0xAA, raw.R, raw.G, raw.B);
        var barPrimary = CreateBrush(0xFF, raw.R, raw.G, raw.B);
        int shift = ThemeManager.CurrentTheme.IsLightTheme ? -24 : +35;
        var barSecondary = CreateBrush(
            0xCC,
            (byte)Math.Clamp(raw.R + shift, 0, 255),
            (byte)Math.Clamp(raw.G + shift, 0, 255),
            (byte)Math.Clamp(raw.B + shift, 0, 255));

        EqRect1.Fill = barSecondary;
        EqRect2.Fill = barPrimary;
        EqRect3.Fill = barSecondary;
        EqRect4.Fill = barPrimary;
        EqRect5.Fill = barSecondary;

        MediaDeckCard.BorderBrush = CreateBrush(0x88, raw.R, raw.G, raw.B);

        // Subtle iOS-style album art scale lift when playing vs recessed when paused
        double artScale = isPlaying ? 1.0 : 0.90;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ExpandedArtScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(artScale, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        ExpandedArtScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(artScale, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        CompactArtScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(artScale, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        CompactArtScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(artScale, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
    }

    private static System.Windows.Media.Color TryExtractAccentFromImage(ImageSource? img)
    {
        if (img is not BitmapSource bmp)
        {
            return ThemeManager.ToMediaColor(ThemeManager.CurrentAccentText);
        }

        try
        {
            BitmapSource bgra = bmp.Format == PixelFormats.Bgra32 || bmp.Format == PixelFormats.Pbgra32
                ? bmp
                : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);

            int stride = bgra.PixelWidth * 4;
            byte[] pixels = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(pixels, stride, 0);
            var (r, g, b) = MediaColorExtractor.ExtractVibrantAccent(pixels);
            return System.Windows.Media.Color.FromRgb(r, g, b);
        }
        catch
        {
            return ThemeManager.ToMediaColor(ThemeManager.CurrentAccentText);
        }
    }

    // ==================== TACTILE PILL PRESS, ELASTIC PULL & HUD SCRUBBING ====================

    private void OnCompactPillMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _isPressingCompactPill = true;
        _didPullExceedTapThreshold = false;
        _pillPressOrigin = e.GetPosition(this);
        CompactPillPanel.CaptureMouse();

        SpawnMaterialRippleAt(e.GetPosition(TouchRippleCanvas));

        // iPhone rubber capsule tactile compression
        _scaleXSpring.SetTarget(1.065);
        _scaleYSpring.SetTarget(0.925);
        EnsurePhysicsLoopRunning();
    }

    private void OnCompactPillMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPressingCompactPill) return;

        System.Windows.Point cur = e.GetPosition(this);
        double dx = cur.X - _pillPressOrigin.X;
        double dy = cur.Y - _pillPressOrigin.Y;

        if (Math.Abs(dx) > 7 || Math.Abs(dy) > 7)
        {
            _didPullExceedTapThreshold = true;
        }

        // Rubber-band resistance curve
        double pullX = Math.Clamp(dx * 0.24, -22.0, 22.0);
        double pullY = Math.Clamp(dy * 0.24, -10.0, 24.0);
        double stretchX = 1.04 + Math.Min(0.10, Math.Abs(dx) * 0.0012);
        double stretchY = 0.94 + Math.Min(0.12, Math.Max(0, dy) * 0.0015);

        _offsetXSpring.SetTarget(pullX);
        _offsetYSpring.SetTarget(pullY);
        _scaleXSpring.SetTarget(stretchX);
        _scaleYSpring.SetTarget(stretchY);
        EnsurePhysicsLoopRunning();
    }

    private void OnCompactPillMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPressingCompactPill) return;
        _isPressingCompactPill = false;
        CompactPillPanel.ReleaseMouseCapture();
        e.Handled = true;

        System.Windows.Point cur = e.GetPosition(this);
        double dy = cur.Y - _pillPressOrigin.Y;

        _offsetXSpring.SetTarget(0.0);
        _offsetYSpring.SetTarget(0.0);
        _scaleXSpring.SetTarget(1.0);
        _scaleYSpring.SetTarget(1.0);
        EnsurePhysicsLoopRunning();

        // Expand if tapped OR pulled downward intentionally (like pulling down Android/iOS shade!)
        if (!_didPullExceedTapThreshold || dy > 16)
        {
            ExpandControlDeck();
        }
    }

    private void CancelPillGestureSafely()
    {
        if (!_isPressingCompactPill) return;
        _isPressingCompactPill = false;
        _offsetXSpring.SetTarget(0.0);
        _offsetYSpring.SetTarget(0.0);
        _scaleXSpring.SetTarget(1.0);
        _scaleYSpring.SetTarget(1.0);
        EnsurePhysicsLoopRunning();
    }

    private void OnHudTrackScrubDown(object sender, MouseButtonEventArgs e)
    {
        if (_coordinator.IsLocked) return;
        e.Handled = true;
        _isScrubbingHudTrack = true;
        HudTrackInteractiveArea.CaptureMouse();
        ApplyHudScrubAtPoint(e.GetPosition(HudTrackInteractiveArea));
    }

    private void OnHudTrackScrubMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isScrubbingHudTrack) return;
        ApplyHudScrubAtPoint(e.GetPosition(HudTrackInteractiveArea));
    }

    private void OnHudTrackScrubUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isScrubbingHudTrack) return;
        _isScrubbingHudTrack = false;
        HudTrackInteractiveArea.ReleaseMouseCapture();
        RestartAutoCollapseTimer(1500);
    }

    private void ApplyHudScrubAtPoint(System.Windows.Point pt)
    {
        double trackW = Math.Max(1.0, HudTrackInteractiveArea.ActualWidth);
        int pct = Math.Clamp((int)Math.Round((pt.X / trackW) * 100.0), 0, 100);
        RestartAutoCollapseTimer(1800);

        if (_activeHudKind == ActiveHudKind.Brightness && _volBrightService.CurrentBrightness.IsSupported)
        {
            int safeBright = Math.Max(5, pct);
            _volBrightService.SetBrightnessPercent(safeBright, triggerHud: false);
            ShowBrightnessHud(_volBrightService.CurrentBrightness);
        }
        else
        {
            _volBrightService.SetVolumePercent(pct, raiseHudIfExternal: false);
            ShowVolumeHud(_volBrightService.CurrentVolume);
        }
    }

    // ==================== EQUALIZER & LIFECYCLE ====================

    private void HideCompletely()
    {
        _transientCollapseTimer.Stop();
        StopToastMarquees();
        UpdateEqualizerAnimationState(false);
        DetachPhysicsLoop();
        _visualState = IslandVisualState.Hidden;
        if (IsVisible)
        {
            Hide();
        }
    }

    private void UpdateEqualizerAnimationState(bool shouldAnimate)
    {
        EqualizerHost.Visibility = _mediaService.CurrentSnapshot.HasActiveSession && !_coordinator.IsLocked
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (shouldAnimate == _isEqualizerAnimating) return;
        _isEqualizerAnimating = shouldAnimate;

        if (!shouldAnimate)
        {
            _equalizerStoryboard?.Stop();
            EqBar1.ScaleY = 0.25;
            EqBar2.ScaleY = 0.42;
            EqBar3.ScaleY = 0.55;
            EqBar4.ScaleY = 0.38;
            EqBar5.ScaleY = 0.25;
            return;
        }

        if (_equalizerStoryboard is null)
        {
            var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(sb, 20); // Smooth organic 20fps wave (<0.1% GPU)

            AddBarBounce(sb, EqBar1, 0.24, 0.88, 390);
            AddBarBounce(sb, EqBar2, 0.92, 0.32, 310);
            AddBarBounce(sb, EqBar3, 0.36, 1.00, 440);
            AddBarBounce(sb, EqBar4, 0.85, 0.28, 350);
            AddBarBounce(sb, EqBar5, 0.28, 0.78, 470);
            _equalizerStoryboard = sb;
        }

        _equalizerStoryboard.Begin();
    }

    private static void AddBarBounce(Storyboard sb, ScaleTransform target, double from, double to, int ms)
    {
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, new PropertyPath(ScaleTransform.ScaleYProperty));
        sb.Children.Add(anim);
    }

    private void SyncSlidersSilently()
    {
        _suppressSliderEvents = true;
        try
        {
            var v = _volBrightService.CurrentVolume;
            DeckVolumeSlider.Value = v.IsMuted ? 0 : v.VolumePercent;
            DeckVolumeLabel.Text = v.IsMuted ? "Tắt" : $"{v.VolumePercent}%";
            DeckMuteButton.Content = v.IsMuted || v.VolumePercent == 0 ? "🔇" : "🔊";

            var mic = _volBrightService.CurrentMic;
            DeckMicMuteButton.Visibility = mic.IsAvailable ? Visibility.Visible : Visibility.Collapsed;
            DeckMicMuteButton.Content = mic.IsMuted ? "🎙️ Tắt" : "🎙️ Bật";
            DeckMicMuteButton.SetResourceReference(
                System.Windows.Controls.Control.ForegroundProperty,
                mic.IsMuted ? "DangerTextBrush" : "TextPrimaryBrush");

            var b = _volBrightService.CurrentBrightness;
            if (b.IsSupported)
            {
                DeckBrightnessSlider.Value = Math.Clamp(b.BrightnessPercent, 5, 100);
                DeckBrightnessLabel.Text = $"{b.BrightnessPercent}%";
            }
        }
        finally
        {
            _suppressSliderEvents = false;
        }
    }

    private void UpdateLatestNotifFooter()
    {
        if (RecentNotifSection is null || RecentNotifListHost is null)
        {
            return;
        }

        RecentNotifListHost.Children.Clear();
        var recent = _notificationFeed.GetRecent();
        if (recent.Count == 0)
        {
            RecentNotifSection.Visibility = Visibility.Collapsed;
            return;
        }

        RecentNotifHeaderText.Text = $"🔔 Thông báo gần đây ({recent.Count})";
        int shown = Math.Min(recent.Count, 6);
        for (int i = 0; i < shown; i++)
        {
            IslandNotificationItem item = recent[i];
            string icon = WpnToastPayloadParser.PickIconForApp(item.AppName);
            string head = item.Title.StartsWith(item.AppName, StringComparison.OrdinalIgnoreCase)
                ? item.Title
                : $"{item.AppName} • {item.Title}";
            string summary = string.IsNullOrWhiteSpace(item.Body)
                ? $"[{item.ReceivedAtUtc.ToLocalTime():HH:mm}] {head}"
                : $"[{item.ReceivedAtUtc.ToLocalTime():HH:mm}] {head} — {item.Body}";

            ImageSource? rowIconBmp = AppIconResolver.ResolveAppIcon(item.IconSource, item.FallbackIconSource);
            var rowPanel = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, i == shown - 1 ? 0 : 4),
                ToolTip = string.IsNullOrWhiteSpace(item.Body) ? head : $"{head}\n{item.Body}"
            };

            if (rowIconBmp is not null)
            {
                rowPanel.Children.Add(new System.Windows.Controls.Image
                {
                    Source = rowIconBmp,
                    Width = 14,
                    Height = 14,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            else
            {
                rowPanel.Children.Add(new TextBlock
                {
                    Text = icon,
                    FontSize = 11.1,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            var row = new TextBlock
            {
                Text = summary,
                FontSize = 11.1,
                MaxWidth = 342,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.SetResourceReference(TextBlock.ForegroundProperty, i == 0 ? "TextPrimaryBrush" : "TextSecondaryBrush");
            rowPanel.Children.Add(row);
            RecentNotifListHost.Children.Add(rowPanel);
        }

        RecentNotifSection.Visibility = Visibility.Visible;
    }

    private void OnClearRecentNotifsClick(object sender, RoutedEventArgs e)
    {
        _pendingToasts.Clear();
        _notificationFeed.Clear();
        UpdateLatestNotifFooter();
        if (_visualState == IslandVisualState.ExpandedDeck)
        {
            RetargetCapsuleToActivePanel(playContentFade: false);
        }
    }

    private bool CanDisplayPassiveIslandHud()
    {
        if (!_coordinator.CurrentConfig.Productivity.Island.EnableDynamicIsland) return false;
        if (_coordinator.IsLocked && !_coordinator.CurrentConfig.ShowLockHud) return false;
        return true;
    }

    private void RestartAutoCollapseTimer(int ms)
    {
        _transientCollapseTimer.Stop();
        _transientCollapseTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _transientCollapseTimer.Start();
    }

    private void OnToastBannerClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SpawnMaterialRippleAt(e.GetPosition(TouchRippleCanvas));
        if (!_coordinator.IsLocked)
        {
            ExpandControlDeck();
        }
    }

    private void OnIslandMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && !_coordinator.IsLocked)
        {
            e.Handled = true;
            _scaleXSpring.AddImpulse(1.3);
            _scaleYSpring.AddImpulse(-1.1);
            EnsurePhysicsLoopRunning();
            _volBrightService.ToggleMute(triggerHud: true);
        }
    }

    private void OnIslandMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_coordinator.IsLocked) return;

        e.Handled = true;
        int step = e.Delta > 0 ? 4 : -4;
        System.Windows.Point pt = e.GetPosition(CapsuleBorder);

        if (_volBrightService.CurrentBrightness.IsSupported && pt.X < CapsuleBorder.ActualWidth * 0.42 && _visualState != IslandVisualState.ExpandedDeck)
        {
            _volBrightService.AdjustBrightnessDelta(step);
        }
        else
        {
            _volBrightService.AdjustVolumeDelta(step, triggerHud: true);
        }
    }

    private void OnIslandMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        CursorSpotlightLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
        IslandDropShadow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, new DoubleAnimation(0.46, TimeSpan.FromMilliseconds(180)));

        if (_visualState == IslandVisualState.CompactPill && !_isPressingCompactPill)
        {
            // Gentle iOS magnetic hover lift
            _scaleXSpring.SetTarget(1.045);
            _scaleYSpring.SetTarget(1.045);
            _offsetYSpring.SetTarget(1.5);
            EnsurePhysicsLoopRunning();
        }
        else if (_visualState is IslandVisualState.ExpandedDeck or IslandVisualState.ToastBanner)
        {
            _transientCollapseTimer.Stop();
        }
    }

    private void OnIslandMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        CursorSpotlightLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
        IslandDropShadow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, new DoubleAnimation(0.26, TimeSpan.FromMilliseconds(220)));

        if (_visualState == IslandVisualState.CompactPill && !_isPressingCompactPill)
        {
            _scaleXSpring.SetTarget(1.0);
            _scaleYSpring.SetTarget(1.0);
            _offsetXSpring.SetTarget(0.0);
            _offsetYSpring.SetTarget(0.0);
            EnsurePhysicsLoopRunning();
        }
        else if (_visualState is IslandVisualState.ExpandedDeck or IslandVisualState.ToastBanner)
        {
            RestartAutoCollapseTimer(1600);
        }
    }

    private void OnIslandDeactivated(object? sender, EventArgs e)
    {
        if (_visualState == IslandVisualState.ExpandedDeck)
        {
            TransitionToRestingState();
        }
    }

    private void OnCollapseButtonClick(object sender, RoutedEventArgs e) => TransitionToRestingState();

    private async void OnMediaPrevClick(object sender, RoutedEventArgs e)
    {
        _offsetXSpring.AddImpulse(-110);
        EnsurePhysicsLoopRunning();
        await _mediaService.SkipPreviousAsync();
    }

    private async void OnMediaPlayPauseClick(object sender, RoutedEventArgs e)
    {
        _scaleXSpring.AddImpulse(0.95);
        _scaleYSpring.AddImpulse(0.95);
        EnsurePhysicsLoopRunning();
        await _mediaService.TogglePlayPauseAsync();
    }

    private async void OnMediaNextClick(object sender, RoutedEventArgs e)
    {
        _offsetXSpring.AddImpulse(+110);
        EnsurePhysicsLoopRunning();
        await _mediaService.SkipNextAsync();
    }

    private void OnDeckMuteClick(object sender, RoutedEventArgs e)
    {
        _volBrightService.ToggleMute(triggerHud: false);
        SyncSlidersSilently();
    }

    private void OnDeckMicMuteClick(object sender, RoutedEventArgs e)
    {
        ToggleMicMuteRequested?.Invoke();
        SyncSlidersSilently();
    }

    private void OnDeckAudioOutClick(object sender, RoutedEventArgs e)
    {
        CycleAudioOutputRequested?.Invoke();
        SyncSlidersSilently();
        RefreshAudioOutputButtonBadge();
    }

    public void RefreshAudioOutputButtonBadge()
    {
        if (DeckAudioOutButton is null) return;
        var endpoints = _volBrightService.GetPlaybackEndpoints();
        var active = endpoints.FirstOrDefault(d => d.IsDefault) ?? endpoints.FirstOrDefault();
        if (active is null)
        {
            DeckAudioOutButton.Visibility = Visibility.Collapsed;
            return;
        }

        DeckAudioOutButton.Visibility = Visibility.Visible;
        DeckAudioOutButton.Content = $"🎧 {active.ShortLabel}";
        DeckAudioOutButton.ToolTip = endpoints.Count > 1
            ? $"Đang phát qua: {active.FriendlyName}\nBấm để chuyển sang thiết bị kế tiếp ({endpoints.Count} thiết bị)"
            : $"Đầu ra âm thanh hiện tại: {active.FriendlyName}";
    }

    private void OnDeckVolumeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvents || !IsInitialized || DeckVolumeLabel is null) return;
        int pct = (int)Math.Round(e.NewValue);
        _volBrightService.SetVolumePercent(pct, raiseHudIfExternal: false);
        DeckVolumeLabel.Text = $"{pct}%";
        DeckMuteButton.Content = pct == 0 ? "🔇" : "🔊";
    }

    private void OnDeckBrightnessSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvents || !IsInitialized || DeckBrightnessLabel is null) return;
        int pct = (int)Math.Round(e.NewValue);
        _volBrightService.SetBrightnessPercent(pct, triggerHud: false);
        DeckBrightnessLabel.Text = $"{pct}%";
    }

    private void OnQuickPaletteClick(object sender, RoutedEventArgs e) { TransitionToRestingState(); OpenPaletteRequested?.Invoke(); }
    private void OnQuickScreenshotClick(object sender, RoutedEventArgs e) { TransitionToRestingState(); StartScreenshotAnnotateRequested?.Invoke(); }
    private void OnQuickClipboardClick(object sender, RoutedEventArgs e) { TransitionToRestingState(); OpenClipboardRequested?.Invoke(); }
    private void OnQuickOcrClick(object sender, RoutedEventArgs e) { TransitionToRestingState(); StartOcrRequested?.Invoke(); }
    private void OnQuickColorClick(object sender, RoutedEventArgs e) { TransitionToRestingState(); StartColorPickerRequested?.Invoke(); }
    private void OnQuickPrivacyClick(object sender, RoutedEventArgs e) { TransitionToRestingState(); TogglePrivacyCurtainRequested?.Invoke(); }
    private void OnQuickNightFilterClick(object sender, RoutedEventArgs e) { ToggleNightFilterRequested?.Invoke(); }
    private void OnQuickAwakeClick(object sender, RoutedEventArgs e) { ToggleKeepAwakeRequested?.Invoke(); }
    private void OnQuickPomoClick(object sender, RoutedEventArgs e) { TogglePomodoroRequested?.Invoke(); }
    private void OnQuickLockClick(object sender, RoutedEventArgs e) { TransitionToRestingState(); QuickLockRequested?.Invoke(); }

    private void OnClearShelfClick(object sender, RoutedEventArgs e) => _dropShelf.Clear();

    private void OnIslandPreviewDragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (_coordinator.IsLocked || !e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = System.Windows.DragDropEffects.Copy;
        e.Handled = true;

        if (_visualState != IslandVisualState.ToastBanner || ToastTitleText.Text != "Thả file vào Khay tạm & AirDrop")
        {
            _transientCollapseTimer.Stop();
            ToastIconText.Text = "📥";
            ToastTitleText.Text = "Thả file vào Khay tạm & AirDrop";
            ToastBodyText.Text = "Giữ tạm trên Đảo để kéo sang cửa sổ khác hoặc tải về Điện thoại";
            ToastBodyText.Visibility = Visibility.Visible;
            _scaleXSpring.SetTarget(1.04);
            _scaleYSpring.SetTarget(1.04);
            MorphToPanel(IslandVisualState.ToastBanner, targetCornerRadius: 24, playContentFade: true, playRimWave: true);
        }
    }

    private void OnIslandPreviewDragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (_visualState == IslandVisualState.ToastBanner && ToastTitleText.Text == "Thả file vào Khay tạm & AirDrop")
        {
            _scaleXSpring.SetTarget(1.0);
            _scaleYSpring.SetTarget(1.0);
            EnsurePhysicsLoopRunning();
            RestartAutoCollapseTimer(350);
        }
    }

    private void OnIslandPreviewDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (_coordinator.IsLocked || !e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            return;
        }

        e.Handled = true;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            int count = _dropShelf.AddExistingFiles(files, "Khay kéo thả");
            if (count > 0)
            {
                ExpandControlDeck();
            }
            else
            {
                TransitionToRestingState();
            }
        }
    }

    private void RebuildDropShelfUi()
    {
        DropShelfItemsHost.Children.Clear();
        var items = _dropShelf.GetItems();
        ClearShelfBtn.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DropShelfTitleText.Text = items.Count > 0
            ? $"📥 Khay File tạm ({items.Count}) • Kéo ra cửa sổ bất kỳ hoặc tải trên Điện thoại"
            : "📥 Khay File tạm (Kéo file thả vào Đảo để giữ hoặc gửi sang Điện thoại)";

        foreach (var item in items)
        {
            var row = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = "Nhấn giữ chuột và kéo ra ngoài để thả file vào ứng dụng khác"
            };
            row.SetResourceReference(Border.BackgroundProperty, "BgInputBrush");
            row.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameText = new TextBlock
            {
                Text = $"📄 {item.FileName}  ({item.FormattedSize})",
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            string capturedPath = item.FullPath;
            string capturedId = item.Id;

            row.MouseMove += (_, me) =>
            {
                if (me.LeftButton == MouseButtonState.Pressed && File.Exists(capturedPath))
                {
                    var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { capturedPath });
                    System.Windows.DragDrop.DoDragDrop(row, data, System.Windows.DragDropEffects.Copy);
                }
            };

            var openFolderBtn = new System.Windows.Controls.Button
            {
                Content = "📂",
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Padding = new Thickness(5, 2, 5, 2),
                FontSize = 10.5,
                Margin = new Thickness(6, 0, 4, 0)
            };
            openFolderBtn.Click += (_, _) =>
            {
                try
                {
                    if (File.Exists(capturedPath))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{capturedPath}\"") { UseShellExecute = true });
                    }
                }
                catch { /* ignore */ }
            };

            var rmBtn = new System.Windows.Controls.Button
            {
                Content = "✕",
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Padding = new Thickness(5, 2, 5, 2),
                FontSize = 10.5
            };
            rmBtn.Click += (_, _) => _dropShelf.RemoveItem(capturedId);

            Grid.SetColumn(nameText, 0);
            Grid.SetColumn(openFolderBtn, 1);
            Grid.SetColumn(rmBtn, 2);
            grid.Children.Add(nameText);
            grid.Children.Add(openFolderBtn);
            grid.Children.Add(rmBtn);
            row.Child = grid;
            DropShelfItemsHost.Children.Add(row);
        }
    }

    public void RaiseTopmostNoActivate()
    {
        if (!IsVisible) return;
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    private void PositionWindowViewportOnce()
    {
        Rect work = SystemParameters.WorkArea;
        Left = work.Left + ((work.Width - Width) / 2.0);
        Top = work.Top + 2;
    }

    private static SolidColorBrush CreateBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
