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
        AlarmAlert,
        ExpandedDeck
    }

    private enum ActiveHudKind
    {
        Volume,
        Brightness
    }

    private enum ExpandedDeckPage
    {
        Notifications,
        ControlCenter
    }

    private ExpandedDeckPage _activeDeckPage = ExpandedDeckPage.ControlCenter;
    private readonly NotificationMuteRegistry _muteRegistry;
    private NativeMethods.DisplayMonitorBounds? _targetMonitor;
    private string? _lastSeenTopNotifId;
    private string _renderedNotifFingerprint = string.Empty;
    private string _renderedQuickActionsFingerprint = string.Empty;
    private int _pageTransitionToken;
    private bool _isCardHorizontalSwipeActive;
    private double _lastAppliedR = -1.0;

    private static T WithHighRefresh<T>(T timeline) where T : Timeline
    {
        Timeline.SetDesiredFrameRate(timeline, 120);
        return timeline;
    }

    public nint TargetMonitorHandle => _targetMonitor?.Handle ?? 0;

    public string TargetMonitorDeviceName => _targetMonitor?.DeviceName ?? string.Empty;

    internal void UpdateTargetMonitor(NativeMethods.DisplayMonitorBounds monitor)
    {
        _targetMonitor = monitor;
        PositionWindowViewportOnce();
    }

    private static readonly SolidColorBrush MutedBarBrush = CreateBrush(0xFF, 0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush BrightnessBarBrush = CreateBrush(0xFF, 0xF5, 0x9E, 0x0B);

    private readonly LockCoordinator _coordinator;
    private readonly SystemVolumeBrightnessService _volBrightService;
    private readonly GlobalMediaSessionService _mediaService;
    private readonly NotificationFeedBuffer _notificationFeed;
    private readonly DropShelfManager _dropShelf;

    private readonly DispatcherTimer _transientCollapseTimer;
    private readonly DispatcherTimer _fullscreenRecoveryTimer;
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
    private bool _isNightFilterActive;
    private bool _isQuickActionsEditMode;
    private System.Windows.Point _quickActionDragStart;
    private string? _draggingQuickActionId;
    private System.Windows.Media.Color _currentMediaAccent = System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8);
    private sealed record QueuedIslandToast(
        string Title,
        string? Body,
        string EmojiIcon,
        int DurationMs,
        string? IconSource,
        string? FallbackIconSource,
        string? PreviewImageSource,
        IslandNotificationItem? SourceItem = null);

    private readonly Queue<QueuedIslandToast> _pendingToasts = new();
    private long _currentToastShownTick;
    private bool _currentToastIsExternalNotif;
    private IslandNotificationItem? _currentToastItem;

    public DynamicIslandWindow(
        LockCoordinator coordinator,
        SystemVolumeBrightnessService volBrightService,
        GlobalMediaSessionService mediaService,
        NotificationFeedBuffer notificationFeed,
        DropShelfManager dropShelf)
        : this(coordinator, volBrightService, mediaService, notificationFeed, dropShelf, null, null)
    {
    }

    internal DynamicIslandWindow(
        LockCoordinator coordinator,
        SystemVolumeBrightnessService volBrightService,
        GlobalMediaSessionService mediaService,
        NotificationFeedBuffer notificationFeed,
        DropShelfManager dropShelf,
        NotificationMuteRegistry? sharedMuteRegistry,
        NativeMethods.DisplayMonitorBounds? targetMonitor)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _volBrightService = volBrightService ?? throw new ArgumentNullException(nameof(volBrightService));
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
        _notificationFeed = notificationFeed ?? throw new ArgumentNullException(nameof(notificationFeed));
        _dropShelf = dropShelf ?? throw new ArgumentNullException(nameof(dropShelf));
        _muteRegistry = sharedMuteRegistry ?? new NotificationMuteRegistry();
        _targetMonitor = targetMonitor;

        if (sharedMuteRegistry is null)
        {
            _muteRegistry.LoadPermanentBlockedApps(_coordinator.CurrentConfig.Productivity.Island.MutedNotificationApps);
        }

        _suppressSliderEvents = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _suppressSliderEvents = false;
        }

        void OnDropShelfChanged() => Dispatcher.BeginInvoke(() =>
        {
            if (_visualState == IslandVisualState.ExpandedDeck)
            {
                RebuildDropShelfUi();
                RetargetCapsuleToActivePanel(playContentFade: false);
            }
        });
        _dropShelf.Changed += OnDropShelfChanged;

        void OnSharedFeedOrMuteChanged() => Dispatcher.BeginInvoke(() =>
        {
            UpdateLatestNotifFooter(animateEntrance: false);
            if (_visualState == IslandVisualState.ExpandedDeck && _activeDeckPage == ExpandedDeckPage.Notifications)
            {
                RetargetCapsuleToActivePanel(playContentFade: false);
            }
        });
        _notificationFeed.Changed += OnSharedFeedOrMuteChanged;
        _muteRegistry.Changed += OnSharedFeedOrMuteChanged;

        _transientCollapseTimer = new DispatcherTimer();
        _fullscreenRecoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _fullscreenRecoveryTimer.Tick += (_, _) =>
        {
            if (_visualState != IslandVisualState.Hidden)
            {
                _fullscreenRecoveryTimer.Stop();
                return;
            }

            DynamicIslandConfig cfg = _coordinator.CurrentConfig.Productivity.Island;
            if (!cfg.IsMonitorEnabled(TargetMonitorDeviceName) || _coordinator.IsLocked)
            {
                _fullscreenRecoveryTimer.Stop();
                return;
            }

            if (!cfg.AutoHideInFullscreen || !NativeMethods.IsAnotherAppFullscreenOnMonitor(TargetMonitorHandle))
            {
                _fullscreenRecoveryTimer.Stop();
                TransitionToRestingState(animatePop: false);
            }
        };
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
                    nextToast.PreviewImageSource,
                    nextToast.SourceItem);
                return;
            }

            _currentToastIsExternalNotif = false;
            _currentToastItem = null;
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
            RebuildQuickActionsUi();
            RefreshPowerAndNetworkHeader();
        };
        ThemeManager.ThemeChanged += OnThemeChanged;
        void OnDisplayChanged(object? s, EventArgs ev) => Dispatcher.BeginInvoke(PositionWindowViewportOnce);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;

        Closed += (_, _) =>
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            _dropShelf.Changed -= OnDropShelfChanged;
            _notificationFeed.Changed -= OnSharedFeedOrMuteChanged;
            _muteRegistry.Changed -= OnSharedFeedOrMuteChanged;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            _fullscreenRecoveryTimer.Stop();
            DetachPhysicsLoop();
        };
    }

    private void OnThemeChanged()
    {
        ApplyThemeToCapsule();
        SyncSlidersSilently();
        RebuildQuickActionsUi(force: true);
        RefreshPowerAndNetworkHeader();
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

        byte alphaEdge = ThemeManager.ScaleIslandShellAlpha(theme.IsLightTheme ? (byte)0xFA : (byte)0xF0);
        byte alphaCenter = ThemeManager.ScaleIslandShellAlpha(theme.IsLightTheme ? (byte)0xFE : (byte)0xF6);

        IslandBgStop1.Color = ThemeManager.ToMediaColor(theme.IslandSurfaceTop, alphaEdge);
        IslandBgStop2.Color = ThemeManager.ToMediaColor(theme.IslandSurfaceBottom, alphaCenter);
        IslandBgStop3.Color = ThemeManager.ToMediaColor(theme.IslandSurfaceTop, alphaEdge);

        AmbientGlowShadow.Background = ThemeManager.FrozenSolid(theme.IslandSurfaceBottom, ThemeManager.CurrentAppearance.EnablePopupTransparency ? (byte)0x01 : (byte)0xFF);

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
    public event Action? AlarmDismissRequested;
    public event Action? AlarmSnoozeRequested;
    public event Action? OpenPaletteRequested;
    public event Action? OpenClipboardRequested;
    public event Action? StartScreenshotAnnotateRequested;
    public event Action? StartOcrRequested;
    public event Action? StartQrScanRequested;
    public event Action? OpenQrGeneratorRequested;
    public event Action? StartColorPickerRequested;
    public event Action? TogglePrivacyCurtainRequested;
    public event Action? ToggleNightFilterRequested;
    public event Action? ToggleKeepAwakeRequested;
    public event Action? TogglePomodoroRequested;
    public event Action? ToggleMicMuteRequested;
    public event Action? CycleAudioOutputRequested;
    public event Action? OpenMediaPopupRequested;
    public event Action? ToggleStickyNoteRequested;
    public event Action? ToggleDesktopWidgetRequested;
    public event Action? ToggleActiveWindowPinRequested;
    public event Action? TurnOffMonitorRequested;
    public event Action? OpenSettingsRequested;
    public event Action? ControlCenterActionsUpdated;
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
        _isNightFilterActive = nightFilterActive;
        _pomodoroBadgeText = pomodoroCountdown;
        if (!_isQuickActionsEditMode)
        {
            RebuildQuickActionsUi();
        }

        var mic = _volBrightService.CurrentMic;
        MicMutedPillBadge.Visibility = mic.IsAvailable && mic.IsMuted && !_coordinator.IsLocked
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_visualState is IslandVisualState.CompactPill or IslandVisualState.Hidden)
        {
            TransitionToRestingState(animatePop: false);
        }
    }

    public void RefreshPowerAndNetworkHeader(PowerStatusSummary? powerOverride = null, NetworkStatusSummary? networkOverride = null)
    {
        if (!IsLoaded)
        {
            return;
        }

        PowerStatusSummary power = powerOverride ?? PowerAndNetworkAlertService.ReadCurrentPowerSummary();
        NetworkStatusSummary net = networkOverride ?? PowerAndNetworkAlertService.ReadCurrentNetworkSummary();

        if (BatteryHeaderBadge is not null)
        {
            BatteryHeaderBadge.Text = power.HasBattery ? $"{power.BatteryPercent}%" : "AC";
        }

        if (BatteryFillBar is not null)
        {
            int pct = power.HasBattery ? power.BatteryPercent : 100;
            BatteryFillBar.Width = Math.Clamp(14.4 * pct / 100.0, 2.0, 14.4);
            if (power.IsPluggedIn)
            {
                BatteryFillBar.Background = CreateBrush(0xFF, 0x10, 0xB9, 0x81);
            }
            else if (pct <= 20)
            {
                BatteryFillBar.Background = CreateBrush(0xFF, 0xEF, 0x44, 0x44);
            }
            else
            {
                BatteryFillBar.SetResourceReference(Border.BackgroundProperty, "TextPrimaryBrush");
            }
        }

        if (BatteryChargingIcon is not null)
        {
            BatteryChargingIcon.Visibility = power.IsPluggedIn ? Visibility.Visible : Visibility.Collapsed;
        }

        if (BatteryHeaderBtn is not null)
        {
            BatteryHeaderBtn.ToolTip = power.HasBattery
                ? (power.IsPluggedIn ? $"Đang sạc ({power.BatteryPercent}%) • Nhấn mở cài đặt Pin" : $"Đang dùng Pin ({power.BatteryPercent}%) • Nhấn mở cài đặt Pin")
                : "Đang dùng nguồn AC • Nhấn mở cài đặt Nguồn";
        }

        if (WifiConnectedIcon is not null && EthernetConnectedIcon is not null && WifiDisconnectedIcon is not null)
        {
            WifiConnectedIcon.Visibility = net.IsConnected && net.IsWifi ? Visibility.Visible : Visibility.Collapsed;
            EthernetConnectedIcon.Visibility = net.IsConnected && !net.IsWifi ? Visibility.Visible : Visibility.Collapsed;
            WifiDisconnectedIcon.Visibility = !net.IsConnected ? Visibility.Visible : Visibility.Collapsed;
        }

        if (WifiHeaderBtn is not null)
        {
            WifiHeaderBtn.ToolTip = $"{net.TooltipText} • Nhấn mở danh sách Wi-Fi / Mạng";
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
            ExpandedTrackArtist.Text = "Không có nội dung đang phát";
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

        // Overscroll boundary rubber-band nudge at 0% or 100%
        if (vol.VolumePercent is 0 or 100)
        {
            TriggerBoundaryOvershoot(vol.VolumePercent == 100 ? +1 : -1);
        }

        if (_visualState == IslandVisualState.AlarmAlert)
        {
            return;
        }

        ShowOrRefreshHud(targetBarW);
    }

    private void ShowOrRefreshHud(double targetWidth)
    {
        if (_visualState == IslandVisualState.ExpandedDeck) return;

        if (_visualState != IslandVisualState.HudGauge)
        {
            MorphToPanel(IslandVisualState.HudGauge, targetCornerRadius: 22, playContentFade: true, playRimWave: false);
        }

        // Kéo trực tiếp bám sát con trỏ. Khi dùng phím, WPF nội suy từ mức đang hiển thị.
        double current = HudFillScale.ScaleX;
        double target = Math.Clamp(targetWidth / HudFillBar.Width, 0.025, 1.0);
        HudFillScale.ScaleX = target;
        DoubleAnimation? animation = _isScrubbingHudTrack ? null : WithHighRefresh(
            new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(145))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        HudFillScale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        RestartAutoCollapseTimer(1700);
    }

    public void ShowBrightnessHud(BrightnessStateSnapshot bright)
    {
        SyncSlidersSilently();
        if (!bright.IsSupported || !CanDisplayPassiveIslandHud()) return;

        if (_visualState == IslandVisualState.AlarmAlert)
        {
            return;
        }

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

        if (bright.BrightnessPercent is <= 5 or 100)
        {
            TriggerBoundaryOvershoot(bright.BrightnessPercent == 100 ? +1 : -1);
        }

        ShowOrRefreshHud(targetBarW);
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

        if (_visualState == IslandVisualState.AlarmAlert)
        {
            return;
        }

        if (_visualState == IslandVisualState.ExpandedDeck && CapsuleOuterHost.IsMouseOver)
        {
            PlaySiriRimSweepAnimation();
            return;
        }

        PresentToastImmediate(title, body, icon, durationMs, isExternalNotif: false);
    }

    public void ShowAlarmAlert(string timerLabel, int snoozeMinutes, TimeSpan remainingAutoStop, bool pulseVisual)
    {
        if (!CanDisplayPassiveIslandHud())
        {
            return;
        }

        _pendingToasts.Clear();
        _transientCollapseTimer.Stop();

        int minsLeft = Math.Max(0, (int)remainingAutoStop.TotalMinutes);
        int secsLeft = Math.Max(0, remainingAutoStop.Seconds);
        string cleanLabel = string.IsNullOrWhiteSpace(timerLabel) ? "Hẹn giờ" : timerLabel.Trim();
        int clampedSnooze = Math.Clamp(snoozeMinutes, 1, 60);

        AlarmTitleText.Text = $"⏰ Hết giờ: {cleanLabel}";
        AlarmSubtitleText.Text = $"Đang báo thức • Tự tắt sau {minsLeft:00}:{secsLeft:00}";
        AlarmSnoozeButton.Content = $"⏰ +{clampedSnooze}p";
        AlarmSnoozeButton.ToolTip = $"Nhắc lại sau {clampedSnooze} phút";

        IslandDropShadow.Color = ResolveEffectiveShadowColor(new RgbTriplet(0xEF, 0x44, 0x44));
        bool enteringAlarm = _visualState != IslandVisualState.AlarmAlert;
        MorphToPanel(IslandVisualState.AlarmAlert, targetCornerRadius: 24, playContentFade: enteringAlarm, playRimWave: pulseVisual);

        if (pulseVisual)
        {
            AnimateIconPop(AlarmIconScale);
            _scaleXSpring.AddImpulse(1.25);
            _scaleYSpring.AddImpulse(0.95);
            EnsurePhysicsLoopRunning();
        }
    }

    public void DismissAlarmAlert()
    {
        if (_visualState == IslandVisualState.AlarmAlert)
        {
            TransitionToRestingState(animatePop: false);
        }
    }

    public void ShowNotificationItem(IslandNotificationItem item)
    {
        NotificationMuteMode muteMode = _muteRegistry.GetMode(item.AppName);
        if (muteMode is NotificationMuteMode.Blocked or NotificationMuteMode.Snoozed)
        {
            _notificationFeed.RemoveById(item.Id);
            UpdateLatestNotifFooter(animateEntrance: false);
            return;
        }

        UpdateLatestNotifFooter(animateEntrance: _visualState == IslandVisualState.ExpandedDeck && _activeDeckPage == ExpandedDeckPage.Notifications);
        if (muteMode == NotificationMuteMode.Silent)
        {
            if (_visualState == IslandVisualState.ExpandedDeck && _activeDeckPage == ExpandedDeckPage.Notifications)
            {
                RetargetCapsuleToActivePanel(playContentFade: false);
            }
            return;
        }

        if (!CanDisplayPassiveIslandHud() || _visualState == IslandVisualState.AlarmAlert) return;

        if (_visualState == IslandVisualState.ExpandedDeck && CapsuleOuterHost.IsMouseOver)
        {
            PlaySiriRimSweepAnimation();
            RetargetCapsuleToActivePanel(playContentFade: false);
            return;
        }

        var (splitTitle, splitBody) = WpnToastPayloadParser.SplitDisplayTitleAndBody(item.AppName, item.Title, item.Body);
        string headline = splitTitle.StartsWith(item.AppName, StringComparison.OrdinalIgnoreCase)
            ? splitTitle
            : $"{item.AppName} • {splitTitle}";

        string? body = string.IsNullOrWhiteSpace(splitBody) ? null : splitBody;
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
                    item.PreviewImageSource,
                    item));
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
            item.PreviewImageSource,
            item);
    }

    private void PresentToastImmediate(
        string title,
        string? body,
        string icon,
        int durationMs,
        bool isExternalNotif,
        string? iconSource = null,
        string? fallbackIconSource = null,
        string? previewImageSource = null,
        IslandNotificationItem? sourceItem = null)
    {
        _currentToastShownTick = Environment.TickCount64;
        _currentToastIsExternalNotif = isExternalNotif;
        _currentToastItem = sourceItem;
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
            _targetMonitor?.WorkWidthDip ?? SystemParameters.WorkArea.Width,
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
        if (_isQuickActionsEditMode)
        {
            SetQuickActionsEditMode(false, retarget: false);
        }

        DynamicIslandConfig cfg = _coordinator.CurrentConfig.Productivity.Island;

        // While locked, never pin a permanent "Đang khóa thao tác" pill on screen;
        // any initial brief lock toast hides cleanly once its 1.8s banner finishes.
        if (!cfg.IsMonitorEnabled(TargetMonitorDeviceName) || _coordinator.IsLocked)
        {
            HideCompletely();
            return;
        }

        if (cfg.AutoHideInFullscreen && NativeMethods.IsAnotherAppFullscreenOnMonitor(TargetMonitorHandle))
        {
            HideCompletely(keepFullscreenRecovery: true);
            if (!_fullscreenRecoveryTimer.IsEnabled)
            {
                _fullscreenRecoveryTimer.Start();
            }
            return;
        }

        _fullscreenRecoveryTimer.Stop();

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

    public void ExpandControlDeck(bool openNotificationsPage = false)
    {
        if (_coordinator.IsLocked)
        {
            UnlockPromptRequestedWhenLocked?.Invoke();
            return;
        }

        _pendingToasts.Clear();
        _currentToastIsExternalNotif = false;
        _currentToastItem = null;
        _transientCollapseTimer.Stop();
        SyncSlidersSilently();
        if (!openNotificationsPage)
        {
            // Keep badge count updated; defer expensive card rebuild unless opening notifications tab directly
            var recentNotifs = _notificationFeed.GetRecent();
            if (DeckNotifCountBadge is not null && DeckNotifCountText is not null)
            {
                DeckNotifCountBadge.Visibility = recentNotifs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                DeckNotifCountText.Text = recentNotifs.Count > 99 ? "99+" : recentNotifs.Count.ToString();
            }
        }
        else
        {
            UpdateLatestNotifFooter();
        }
        UpdateEqualizerAnimationState(false);

        DeckBrightnessRow.Visibility = _volBrightService.CurrentBrightness.IsSupported
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_isQuickActionsEditMode)
        {
            SetQuickActionsEditMode(false, retarget: false);
        }
        RebuildQuickActionsUi();

        SetExpandedDeckPage(
            openNotificationsPage ? ExpandedDeckPage.Notifications : ExpandedDeckPage.ControlCenter,
            animateTransition: false);

        _scaleXSpring.SetTarget(1.0);
        _scaleYSpring.SetTarget(1.0);
        _offsetXSpring.SetTarget(0.0);
        _offsetYSpring.SetTarget(0.0);
        _scaleXSpring.AddImpulse(1.2);
        _scaleYSpring.AddImpulse(1.4);

        MorphToPanel(IslandVisualState.ExpandedDeck, targetCornerRadius: 26, playContentFade: true, playRimWave: false);

        // Query audio endpoints, network interfaces, and battery off the UI thread after the spring morph settles
        _ = Task.Run(async () =>
        {
            await Task.Delay(240).ConfigureAwait(false);
            PowerStatusSummary power = PowerAndNetworkAlertService.ReadCurrentPowerSummary();
            NetworkStatusSummary net = PowerAndNetworkAlertService.ReadCurrentNetworkSummary();
            IReadOnlyList<AudioOutputEndpointInfo> endpoints = _volBrightService.GetPlaybackEndpoints();

            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            {
                if (!IsLoaded) return;
                ApplyAudioOutputButtonBadge(endpoints);
                RefreshPowerAndNetworkHeader(power, net);
                if (DropShelfItemsHost.Children.Count != _dropShelf.GetItems().Count)
                {
                    int prevShelfCount = DropShelfItemsHost.Children.Count;
                    RebuildDropShelfUi();
                    if (DropShelfItemsHost.Children.Count != prevShelfCount
                        && _visualState == IslandVisualState.ExpandedDeck
                        && _activeDeckPage == ExpandedDeckPage.ControlCenter)
                    {
                        RetargetCapsuleToActivePanel(playContentFade: false);
                    }
                }
            });
        });
    }

    private void OnDeckTabControlClick(object sender, RoutedEventArgs e)
    {
        SetExpandedDeckPage(ExpandedDeckPage.ControlCenter, animateTransition: true);
    }

    private void OnDeckTabNotifClick(object sender, RoutedEventArgs e)
    {
        SetExpandedDeckPage(ExpandedDeckPage.Notifications, animateTransition: true);
    }

    private void SetExpandedDeckPage(ExpandedDeckPage nextPage, bool animateTransition)
    {
        bool changed = _activeDeckPage != nextPage;
        _activeDeckPage = nextPage;
        int token = ++_pageTransitionToken;

        bool isControl = nextPage == ExpandedDeckPage.ControlCenter;
        if (!isControl && _isQuickActionsEditMode)
        {
            SetQuickActionsEditMode(false, retarget: false);
        }

        if (DeckEditModeBtn is not null)
        {
            DeckEditModeBtn.Visibility = isControl ? Visibility.Visible : Visibility.Collapsed;
        }
        DeckTabControlBtn.SetResourceReference(
            FrameworkElement.StyleProperty,
            isControl ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        DeckTabNotifBtn.SetResourceReference(
            FrameworkElement.StyleProperty,
            isControl ? "SecondaryButtonStyle" : "PrimaryButtonStyle");

        if (!isControl)
        {
            UpdateLatestNotifFooter(animateEntrance: animateTransition && changed);
        }

        // Stop any running page transforms cleanly
        NotifPageTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        ControlPageTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        NotificationCenterPage.BeginAnimation(OpacityProperty, null);
        ControlCenterPage.BeginAnimation(OpacityProperty, null);

        if (!animateTransition || !changed || _visualState != IslandVisualState.ExpandedDeck)
        {
            ControlCenterPage.CacheMode = null;
            NotificationCenterPage.CacheMode = null;
            NotifPageTranslate.X = 0;
            ControlPageTranslate.X = 0;
            NotificationCenterPage.Opacity = 1.0;
            ControlCenterPage.Opacity = 1.0;
            ControlCenterPage.Visibility = isControl ? Visibility.Visible : Visibility.Collapsed;
            NotificationCenterPage.Visibility = isControl ? Visibility.Collapsed : Visibility.Visible;
            return;
        }

        // Measure target height cleanly with ONLY the incoming page visible first
        ControlCenterPage.Visibility = isControl ? Visibility.Visible : Visibility.Collapsed;
        NotificationCenterPage.Visibility = isControl ? Visibility.Collapsed : Visibility.Visible;
        RetargetCapsuleToActivePanel(playContentFade: false);

        // Now perform true iOS / HyperOS dual-page horizontal slide:
        // Left = Thông báo, Right = Điều khiển
        // Going Left -> Right (Notif -> Control): Notif slides 0 -> -W, Control slides +W -> 0
        // Going Right -> Left (Control -> Notif): Control slides 0 -> +W, Notif slides -W -> 0
        double slideDistance = Math.Max(360.0, ExpandedDeckPanel.Width);
        FrameworkElement incomingPage = isControl ? ControlCenterPage : NotificationCenterPage;
        FrameworkElement outgoingPage = isControl ? NotificationCenterPage : ControlCenterPage;
        TranslateTransform incomingTx = isControl ? ControlPageTranslate : NotifPageTranslate;
        TranslateTransform outgoingTx = isControl ? NotifPageTranslate : ControlPageTranslate;

        // Cache each fixed-size page independently so CapsuleBorder height morphing does not invalidate their GPU bitmaps
        incomingPage.CacheMode = new System.Windows.Media.BitmapCache { EnableClearType = true };
        outgoingPage.CacheMode = new System.Windows.Media.BitmapCache { EnableClearType = true };

        double incomingFromX = isControl ? slideDistance : -slideDistance;
        double outgoingToX = isControl ? -slideDistance : slideDistance;

        incomingPage.Visibility = Visibility.Visible;
        outgoingPage.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(245);

        incomingTx.X = incomingFromX;
        outgoingTx.X = 0;
        incomingPage.Opacity = 0.25;
        outgoingPage.Opacity = 1.0;

        var inSlideAnim = WithHighRefresh(new DoubleAnimation(incomingFromX, 0.0, duration) { EasingFunction = ease });
        var inFadeAnim = WithHighRefresh(new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
        var outSlideAnim = WithHighRefresh(new DoubleAnimation(0.0, outgoingToX, duration) { EasingFunction = ease });
        var outFadeAnim = WithHighRefresh(new DoubleAnimation(1.0, 0.12, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });

        outSlideAnim.Completed += (_, _) =>
        {
            if (_pageTransitionToken != token) return;
            ControlCenterPage.CacheMode = null;
            NotificationCenterPage.CacheMode = null;
            outgoingPage.Visibility = Visibility.Collapsed;
            outgoingTx.BeginAnimation(TranslateTransform.XProperty, null);
            outgoingTx.X = 0;
            outgoingPage.BeginAnimation(OpacityProperty, null);
            outgoingPage.Opacity = 1.0;
        };

        incomingTx.BeginAnimation(TranslateTransform.XProperty, inSlideAnim);
        incomingPage.BeginAnimation(OpacityProperty, inFadeAnim);
        outgoingTx.BeginAnimation(TranslateTransform.XProperty, outSlideAnim);
        outgoingPage.BeginAnimation(OpacityProperty, outFadeAnim);
    }

    private void MorphToPanel(IslandVisualState nextState, double targetCornerRadius, bool playContentFade, bool playRimWave)
    {
        bool wasHidden = !IsVisible || _visualState == IslandVisualState.Hidden;
        _visualState = nextState;

        CompactPillPanel.Visibility = nextState == IslandVisualState.CompactPill ? Visibility.Visible : Visibility.Collapsed;
        HudGaugePanel.Visibility = nextState == IslandVisualState.HudGauge ? Visibility.Visible : Visibility.Collapsed;
        ToastBannerPanel.Visibility = nextState == IslandVisualState.ToastBanner ? Visibility.Visible : Visibility.Collapsed;
        AlarmAlertPanel.Visibility = nextState == IslandVisualState.AlarmAlert ? Visibility.Visible : Visibility.Collapsed;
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
            IslandVisualState.AlarmAlert => AlarmAlertPanel,
            IslandVisualState.ExpandedDeck => ExpandedDeckPanel,
            _ => CompactPillPanel
        };

        double maxMeasureWidth = _visualState == IslandVisualState.ToastBanner
            ? Math.Clamp((_targetMonitor?.WorkWidthDip ?? SystemParameters.WorkArea.Width) - 64.0, 420.0, 700.0)
            : 492.0;

        if (_visualState == IslandVisualState.ExpandedDeck)
        {
            FrameworkElement activePage = _activeDeckPage == ExpandedDeckPage.ControlCenter
                ? ControlCenterPage
                : NotificationCenterPage;
            double pageWidth = double.IsNaN(ExpandedDeckPanel.Width) ? maxMeasureWidth : ExpandedDeckPanel.Width;
            activePage.Measure(new System.Windows.Size(pageWidth, double.PositiveInfinity));
            ExpandedDeckPageStage.InvalidateMeasure();
            ExpandedDeckPanel.InvalidateMeasure();
        }

        activePanel.Measure(new System.Windows.Size(maxMeasureWidth, 590));
        double desiredW = Math.Clamp(Math.Ceiling(activePanel.DesiredSize.Width) + 4, 152, maxMeasureWidth);
        double desiredH = Math.Clamp(Math.Ceiling(activePanel.DesiredSize.Height) + 2, 34, 590);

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

        // Bố trí nội dung một lần theo kích thước đích, rồi co giãn lớp vỏ khi chuyển trạng thái.
        CapsuleBorder.Width = desiredW;
        CapsuleBorder.Height = desiredH;
        _widthSpring.SetTarget(desiredW);
        _heightSpring.SetTarget(desiredH);
        ApplyMorphScale();
        EnsurePhysicsLoopRunning();

        if (playContentFade)
        {
            // Directional motion continuity: flow down (-6 -> 0) when expanding, tuck up (+6 -> 0) when collapsing
            double slideFromY = desiredH < _heightSpring.Position - 24 ? 6.0 : -6.0;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            InnerContentStage.BeginAnimation(OpacityProperty, WithHighRefresh(new DoubleAnimation(0.18, 1.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = ease }));
            ContentStageSlide.BeginAnimation(TranslateTransform.YProperty, WithHighRefresh(new DoubleAnimation(slideFromY, 0.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease }));
        }
    }

    // ==================== VSYNC SPRING PHYSICS ENGINE (0% IDLE CPU) ====================

    private void EnsurePhysicsLoopRunning()
    {
        if (_isPhysicsLoopAttached) return;
        _isPhysicsLoopAttached = true;
        // Disable expensive outer DropShadowEffect GPU blur while springs resize the capsule every frame
        if (AmbientGlowShadow.Visibility != Visibility.Collapsed)
        {
            AmbientGlowShadow.Visibility = Visibility.Collapsed;
        }
        InnerContentStage.CacheMode ??= new System.Windows.Media.BitmapCache { EnableClearType = true };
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

        InnerContentStage.CacheMode = null;

        if (_visualState != IslandVisualState.Hidden && AmbientGlowShadow.Visibility != Visibility.Visible)
        {
            AmbientGlowShadow.Visibility = Visibility.Visible;
        }
    }

    private void ApplyMorphScale()
    {
        double sx = Math.Max(80, _widthSpring.Position) / _widthSpring.Target;
        double sy = Math.Max(26, _heightSpring.Position) / _heightSpring.Target;
        MorphScale.ScaleX = sx;
        MorphScale.ScaleY = sy;
        // Bù tỷ lệ để chữ, ảnh và vùng tương tác bên trong giữ đúng kích thước.
        ContentCounterScale.ScaleX = 1 / sx;
        ContentCounterScale.ScaleY = 1 / sy;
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
        else
        {
            dt = Math.Clamp(dt, 1.0 / 240.0, 1.0 / 30.0);
        }

        bool anyMoving = false;
        anyMoving |= _widthSpring.Step(dt);
        anyMoving |= _heightSpring.Step(dt);
        anyMoving |= _cornerSpring.Step(dt);
        anyMoving |= _scaleXSpring.Step(dt);
        anyMoving |= _scaleYSpring.Step(dt);
        anyMoving |= _offsetXSpring.Step(dt);
        anyMoving |= _offsetYSpring.Step(dt);

        ApplyMorphScale();
        double nextR = Math.Max(10.0, Math.Min(_cornerSpring.Position, _heightSpring.Target * 0.5));
        if (Math.Abs(nextR - _lastAppliedR) > 0.05)
        {
            _lastAppliedR = nextR;
            CapsuleBorder.CornerRadius = new CornerRadius(nextR);
        }

        CapsuleScale.ScaleX = Math.Clamp(_scaleXSpring.Position, 0.6, 1.35);
        CapsuleScale.ScaleY = Math.Clamp(_scaleYSpring.Position, 0.6, 1.35);
        CapsuleTranslate.X = _offsetXSpring.Position;
        CapsuleTranslate.Y = _offsetYSpring.Position;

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
        if (_isPhysicsLoopAttached
            || _isPressingCompactPill
            || _isCardHorizontalSwipeActive
            || e.LeftButton == MouseButtonState.Pressed)
        {
            return;
        }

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
        TouchRippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, WithHighRefresh(new DoubleAnimation(0.25, 3.8, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease }));
        TouchRippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, WithHighRefresh(new DoubleAnimation(0.25, 3.8, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease }));
        TouchRippleEllipse.BeginAnimation(OpacityProperty, WithHighRefresh(new DoubleAnimation(0.36, 0.0, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease }));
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

    private void HideCompletely(bool keepFullscreenRecovery = false)
    {
        _transientCollapseTimer.Stop();
        if (!keepFullscreenRecovery)
        {
            _fullscreenRecoveryTimer.Stop();
        }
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

    private void UpdateLatestNotifFooter(bool animateEntrance = false)
    {
        if (RecentNotifListHost is null || RecentNotifHeaderText is null)
        {
            return;
        }

        var recent = _notificationFeed.GetRecent();
        int mutedCount = _muteRegistry.GetActiveRulesCount();
        var fpBuilder = new System.Text.StringBuilder(160);
        fpBuilder.Append(mutedCount).Append('#').Append(recent.Count);
        for (int i = 0; i < recent.Count; i++)
        {
            fpBuilder.Append('|').Append(recent[i].Id);
        }

        string fingerprint = fpBuilder.ToString();
        if (string.Equals(_renderedNotifFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }
        _renderedNotifFingerprint = fingerprint;

        RecentNotifListHost.Children.Clear();

        if (DeckNotifCountBadge is not null && DeckNotifCountText is not null)
        {
            DeckNotifCountBadge.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DeckNotifCountText.Text = recent.Count > 99 ? "99+" : recent.Count.ToString();
        }

        UpdateMutedAppsNoticeBar();

        if (recent.Count == 0)
        {
            RecentNotifHeaderText.Text = "🔔 Thông báo";
            if (ClearRecentNotifsBtn is not null) ClearRecentNotifsBtn.Visibility = Visibility.Collapsed;
            if (NotifEmptyStateCard is not null) NotifEmptyStateCard.Visibility = Visibility.Visible;
            if (NotifListScrollViewer is not null) NotifListScrollViewer.Visibility = Visibility.Collapsed;
            _lastSeenTopNotifId = null;
            return;
        }

        bool hasBrandNewTop = !string.Equals(_lastSeenTopNotifId, recent[0].Id, StringComparison.Ordinal);
        _lastSeenTopNotifId = recent[0].Id;

        RecentNotifHeaderText.Text = $"🔔 Thông báo ({recent.Count})";
        if (ClearRecentNotifsBtn is not null) ClearRecentNotifsBtn.Visibility = Visibility.Visible;
        if (NotifEmptyStateCard is not null) NotifEmptyStateCard.Visibility = Visibility.Collapsed;
        if (NotifListScrollViewer is not null) NotifListScrollViewer.Visibility = Visibility.Visible;

        for (int i = 0; i < recent.Count; i++)
        {
            IslandNotificationItem item = recent[i];
            FrameworkElement cardHost = BuildInteractiveNotificationCard(item, isNewest: i == 0, isLast: i == recent.Count - 1);
            RecentNotifListHost.Children.Add(cardHost);

            if ((animateEntrance && i < 6) || (hasBrandNewTop && i == 0 && _visualState == IslandVisualState.ExpandedDeck))
            {
                PlayNotificationCardAppearAnimation(cardHost, delayMs: animateEntrance ? i * 32 : 0);
            }
        }
    }

    private void UpdateMutedAppsNoticeBar()
    {
        if (MutedAppsNoticeBar is null || MutedAppsNoticeText is null)
        {
            return;
        }

        int mutedCount = _muteRegistry.GetActiveRulesCount();
        MutedAppsNoticeBar.Visibility = mutedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (mutedCount > 0)
        {
            MutedAppsNoticeText.Text = $"🔕 Đang im lặng / tắt {mutedCount} ứng dụng";
        }
    }

    private FrameworkElement BuildInteractiveNotificationCard(IslandNotificationItem item, bool isNewest, bool isLast)
    {
        const double trayRevealWidth = 236.0;
        const double fullDeleteThreshold = -275.0;

        string fallbackEmoji = WpnToastPayloadParser.PickIconForApp(item.AppName);
        string timeText = item.ReceivedAtUtc.ToLocalTime().ToString("HH:mm");
        ImageSource? rowIconBmp = AppIconResolver.ResolveAppIcon(item.IconSource, item.FallbackIconSource);
        ImageSource? previewBmp = AppIconResolver.ResolvePreviewImage(item.PreviewImageSource);

        var cardSlideTransform = new TranslateTransform(0, 0);
        var hostEntranceTransform = new TranslateTransform(0, 0);
        var hostScaleTransform = new ScaleTransform(1.0, 1.0);
        var hostTransformGroup = new TransformGroup();
        hostTransformGroup.Children.Add(hostScaleTransform);
        hostTransformGroup.Children.Add(hostEntranceTransform);

        var swipeHost = new Grid
        {
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, isLast ? 0 : 8),
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = hostTransformGroup
        };

        // 1. Back Swipe Action Tray (hidden while closed so translucent front cards never bleed through without layout thrash)
        var actionTray = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(6, 4, 6, 4),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0.0,
            IsHitTestVisible = false,
            Visibility = Visibility.Hidden
        };
        actionTray.SetResourceReference(Border.BackgroundProperty, "SubtlePanelBgBrush");
        actionTray.SetResourceReference(Border.BorderBrushProperty, "SubtlePanelBorderBrush");
        actionTray.BorderThickness = new Thickness(1);

        var actionButtonsRow = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        int trayAnimGen = 0;

        void UpdateActionTrayForDrag(double offsetX)
        {
            if (offsetX < -4.0)
            {
                if (actionTray.Visibility != Visibility.Visible)
                {
                    actionTray.Visibility = Visibility.Visible;
                }
                actionTray.Opacity = Math.Clamp((-offsetX - 6.0) / 130.0, 0.0, 1.0);
                actionTray.IsHitTestVisible = offsetX <= -48.0;
            }
            else
            {
                actionTray.Opacity = 0.0;
                actionTray.IsHitTestVisible = false;
                if (actionTray.Visibility != Visibility.Hidden)
                {
                    actionTray.Visibility = Visibility.Hidden;
                }
            }
        }

        Border? frontCard = null;

        void SnapCardTo(double targetX)
        {
            int gen = ++trayAnimGen;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            if (frontCard is not null)
            {
                frontCard.CacheMode ??= new System.Windows.Media.BitmapCache { EnableClearType = true };
            }
            actionTray.CacheMode ??= new System.Windows.Media.BitmapCache { EnableClearType = true };

            var slideAnim = WithHighRefresh(new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });

            if (targetX < -10.0)
            {
                slideAnim.Completed += (_, _) =>
                {
                    if (trayAnimGen == gen)
                    {
                        if (frontCard is not null)
                        {
                            frontCard.CacheMode = null;
                        }
                        actionTray.CacheMode = null;
                    }
                };
                cardSlideTransform.BeginAnimation(TranslateTransform.XProperty, slideAnim);
                actionTray.Visibility = Visibility.Visible;
                actionTray.IsHitTestVisible = true;
                actionTray.BeginAnimation(
                    OpacityProperty,
                    WithHighRefresh(new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease }));
            }
            else
            {
                cardSlideTransform.BeginAnimation(TranslateTransform.XProperty, slideAnim);
                actionTray.IsHitTestVisible = false;
                var hideTray = WithHighRefresh(new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
                hideTray.Completed += (_, _) =>
                {
                    if (trayAnimGen == gen)
                    {
                        actionTray.Visibility = Visibility.Hidden;
                        if (frontCard is not null)
                        {
                            frontCard.CacheMode = null;
                        }
                        actionTray.CacheMode = null;
                    }
                };
                actionTray.BeginAnimation(OpacityProperty, hideTray);
            }
        }

        System.Windows.Controls.Button CreateTrayActionButton(string icon, string label, SolidColorBrush bgBrush, string tooltip, Action onClick)
        {
            var stack = new StackPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = icon,
                FontSize = 13,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            });
            stack.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = System.Windows.Media.Brushes.White,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0)
            });

            var btn = new System.Windows.Controls.Button
            {
                Content = stack,
                Width = 52,
                Height = 52,
                Margin = new Thickness(2, 0, 2, 0),
                Background = bgBrush,
                Foreground = System.Windows.Media.Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = tooltip
            };

            var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
            borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
            });
            var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
            contentFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
            contentFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            borderFactory.AppendChild(contentFactory);
            template.VisualTree = borderFactory;
            btn.Template = template;

            btn.Click += (_, e) =>
            {
                e.Handled = true;
                onClick();
            };
            return btn;
        }

        actionButtonsRow.Children.Add(CreateTrayActionButton(
            "🔇",
            "Im lặng",
            CreateBrush(0xFF, 0xD9, 0x77, 0x06),
            $"Im lặng thông báo từ {item.AppName} trong 1 giờ (vẫn lưu vào danh sách, không bật banner)",
            () =>
            {
                _muteRegistry.SetSilent(item.AppName, TimeSpan.FromHours(1));
                UpdateMutedAppsNoticeBar();
                SnapCardTo(0);
                if (_visualState == IslandVisualState.ExpandedDeck)
                {
                    RetargetCapsuleToActivePanel(playContentFade: false);
                }
            }));

        actionButtonsRow.Children.Add(CreateTrayActionButton(
            "⏰",
            "Tạm tắt",
            CreateBrush(0xFF, 0x4F, 0x46, 0xE5),
            $"Tạm tắt hoàn toàn thông báo từ {item.AppName} trong 1 giờ",
            () =>
            {
                _muteRegistry.SetSnoozed(item.AppName, TimeSpan.FromHours(1));
                UpdateMutedAppsNoticeBar();
                AnimateAndRemoveNotificationCard(swipeHost, cardSlideTransform, item.Id);
            }));

        actionButtonsRow.Children.Add(CreateTrayActionButton(
            "🚫",
            "Tắt hẳn",
            CreateBrush(0xFF, 0xB9, 0x1C, 0x1C),
            $"Tắt vĩnh viễn thông báo từ {item.AppName} trên Dynamic Island",
            () =>
            {
                _muteRegistry.SetBlockedPermanently(item.AppName);
                UpdateMutedAppsNoticeBar();
                _ = PersistMutedAppsAsync();
                AnimateAndRemoveNotificationCard(swipeHost, cardSlideTransform, item.Id);
            }));

        actionButtonsRow.Children.Add(CreateTrayActionButton(
            "🗑️",
            "Xóa",
            CreateBrush(0xFF, 0xDC, 0x26, 0x26),
            "Xóa thông báo này",
            () => AnimateAndRemoveNotificationCard(swipeHost, cardSlideTransform, item.Id)));

        actionTray.Child = actionButtonsRow;
        swipeHost.Children.Add(actionTray);

        // 2. Front Interactive Notification Card (Prominent title on top, crisp body below, distinct elevation)
        var (displayTitle, displayBody) = WpnToastPayloadParser.SplitDisplayTitleAndBody(item.AppName, item.Title, item.Body);

        frontCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = isNewest ? new Thickness(1.2, 1.1, 1.2, 2.0) : new Thickness(1.1, 1.0, 1.1, 1.6),
            Padding = new Thickness(11, 10, 12, 11),
            Cursor = System.Windows.Input.Cursors.Hand,
            RenderTransform = cardSlideTransform,
            ToolTip = string.IsNullOrWhiteSpace(displayBody)
                ? $"{item.AppName} • {displayTitle}"
                : $"{item.AppName} • {displayTitle}\n{displayBody}"
        };
        frontCard.SetResourceReference(Border.BackgroundProperty, "PopupCardBgBrush");
        frontCard.SetResourceReference(Border.BorderBrushProperty, isNewest ? "AccentSoftBorderBrush" : "SubtlePanelBorderBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left Accent Strip + App Icon Badge (38x38)
        var leftCluster = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 10, 0)
        };

        var accentStrip = new Border
        {
            Width = 3.5,
            CornerRadius = new CornerRadius(2),
            MinHeight = 36,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 1, 8, 1)
        };
        accentStrip.SetResourceReference(Border.BackgroundProperty, isNewest ? "AccentBrush" : "AccentSoftBorderBrush");
        leftCluster.Children.Add(accentStrip);

        var iconBadge = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top
        };
        iconBadge.SetResourceReference(Border.BackgroundProperty, "AccentSoftBgBrush");
        if (rowIconBmp is not null)
        {
            iconBadge.Child = new System.Windows.Controls.Image
            {
                Source = rowIconBmp,
                Stretch = Stretch.UniformToFill
            };
        }
        else
        {
            iconBadge.Child = new TextBlock
            {
                Text = fallbackEmoji,
                FontSize = 18,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        leftCluster.Children.Add(iconBadge);
        Grid.SetColumn(leftCluster, 0);
        grid.Children.Add(leftCluster);

        // Center Content Stack: [App Badge + Time] -> [Tiêu đề bên trên] -> [Nội dung bên dưới]
        var contentStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var metaRow = new Grid();
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var appChip = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        appChip.SetResourceReference(Border.BackgroundProperty, "AccentSoftBgBrush");
        var appLabel = new TextBlock
        {
            Text = item.AppName,
            FontSize = 10.4,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        appLabel.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
        appChip.Child = appLabel;
        Grid.SetColumn(appChip, 0);
        metaRow.Children.Add(appChip);

        var timeLabel = new TextBlock
        {
            Text = timeText,
            FontSize = 10.8,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        timeLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Grid.SetColumn(timeLabel, 1);
        metaRow.Children.Add(timeLabel);
        contentStack.Children.Add(metaRow);

        var titleBlock = new TextBlock
        {
            Text = displayTitle,
            FontSize = 13.8,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 44,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 4, 0, 0)
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        contentStack.Children.Add(titleBlock);

        if (!string.IsNullOrWhiteSpace(displayBody))
        {
            var bodyBlock = new TextBlock
            {
                Text = displayBody,
                FontSize = 12.5,
                LineHeight = 18,
                Opacity = 0.88,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 58,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 4, 0, 0)
            };
            bodyBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            contentStack.Children.Add(bodyBlock);
        }

        Grid.SetColumn(contentStack, 1);
        grid.Children.Add(contentStack);

        // Right side: optional preview thumbnail (46x46) + tray toggle (⋯) button
        var rightStack = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(9, 0, 0, 0)
        };

        if (previewBmp is not null)
        {
            var previewBorder = new Border
            {
                Width = 46,
                Height = 46,
                CornerRadius = new CornerRadius(9),
                ClipToBounds = true,
                Margin = new Thickness(0, 0, 6, 0),
                Child = new System.Windows.Controls.Image
                {
                    Source = previewBmp,
                    Stretch = Stretch.UniformToFill
                }
            };
            rightStack.Children.Add(previewBorder);
        }

        bool isTrayOpen = false;
        var moreBtn = new System.Windows.Controls.Button
        {
            Content = "⋯",
            Padding = new Thickness(6, 1.5, 6, 1.5),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "Mở tùy chọn (Im lặng / Tạm tắt / Tắt hẳn / Xóa)"
        };
        moreBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
        moreBtn.Click += (_, e) =>
        {
            e.Handled = true;
            isTrayOpen = !isTrayOpen;
            SnapCardTo(isTrayOpen ? -trayRevealWidth : 0.0);
        };
        rightStack.Children.Add(moreBtn);

        Grid.SetColumn(rightStack, 2);
        grid.Children.Add(rightStack);
        frontCard.Child = grid;

        // 3. Horizontal Swipe-to-Action & Tap-to-Activate gesture handling on frontCard
        bool isTracking = false;
        bool isHorizontalDrag = false;
        System.Windows.Point dragStartPt = default;
        double startOffsetX = 0.0;

        frontCard.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject src && FindVisualParent<System.Windows.Controls.Button>(src) is not null)
            {
                return;
            }

            isTracking = true;
            isHorizontalDrag = false;
            dragStartPt = e.GetPosition(swipeHost);
            startOffsetX = cardSlideTransform.X;
            trayAnimGen++;
            double curTrayOpacity = actionTray.Opacity;
            actionTray.BeginAnimation(OpacityProperty, null);
            actionTray.Opacity = curTrayOpacity;
            cardSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            cardSlideTransform.X = startOffsetX;
            frontCard.CaptureMouse();
            e.Handled = true;
        };

        frontCard.MouseMove += (_, e) =>
        {
            if (!isTracking) return;
            System.Windows.Point pt = e.GetPosition(swipeHost);
            double dx = pt.X - dragStartPt.X;
            double dy = pt.Y - dragStartPt.Y;

            if (!isHorizontalDrag)
            {
                if (Math.Abs(dx) > 9 && Math.Abs(dx) > Math.Abs(dy) * 1.15)
                {
                    isHorizontalDrag = true;
                    _isCardHorizontalSwipeActive = true;
                    frontCard.CacheMode = new System.Windows.Media.BitmapCache { EnableClearType = true };
                    actionTray.CacheMode = new System.Windows.Media.BitmapCache { EnableClearType = true };
                }
                else if (Math.Abs(dy) > 14)
                {
                    isTracking = false;
                    _isCardHorizontalSwipeActive = false;
                    frontCard.ReleaseMouseCapture();
                    return;
                }
            }

            if (isHorizontalDrag)
            {
                double nextX = Math.Clamp(startOffsetX + dx, -320.0, 14.0);
                cardSlideTransform.X = nextX;
                UpdateActionTrayForDrag(nextX);
            }
        };

        frontCard.LostMouseCapture += (_, _) =>
        {
            if (!isTracking)
            {
                _isCardHorizontalSwipeActive = false;
                return;
            }

            isTracking = false;
            _isCardHorizontalSwipeActive = false;
            if (isHorizontalDrag)
            {
                double finalX = cardSlideTransform.X;
                if (finalX <= -78.0)
                {
                    isTrayOpen = true;
                    SnapCardTo(-trayRevealWidth);
                }
                else
                {
                    isTrayOpen = false;
                    SnapCardTo(0.0);
                }
            }
        };

        frontCard.MouseLeftButtonUp += (_, e) =>
        {
            if (!isTracking) return;
            isTracking = false;
            _isCardHorizontalSwipeActive = false;
            if (frontCard.IsMouseCaptured)
            {
                frontCard.ReleaseMouseCapture();
            }

            if (isHorizontalDrag)
            {
                double finalX = cardSlideTransform.X;
                if (finalX <= fullDeleteThreshold)
                {
                    AnimateAndRemoveNotificationCard(swipeHost, cardSlideTransform, item.Id);
                }
                else if (finalX <= -78.0)
                {
                    isTrayOpen = true;
                    SnapCardTo(-trayRevealWidth);
                }
                else
                {
                    isTrayOpen = false;
                    SnapCardTo(0.0);
                }
            }
            else
            {
                // Clean click / tap on notification card
                if (isTrayOpen || cardSlideTransform.X < -20.0)
                {
                    isTrayOpen = false;
                    SnapCardTo(0.0);
                }
                else
                {
                    ActivateNotificationItem(item);
                }
            }

            e.Handled = true;
        };

        swipeHost.Children.Add(frontCard);
        return swipeHost;
    }

    private static void PlayNotificationCardAppearAnimation(FrameworkElement cardHost, int delayMs)
    {
        if (cardHost.RenderTransform is not TransformGroup tg || tg.Children.Count < 2)
        {
            return;
        }

        var scaleTx = tg.Children[0] as ScaleTransform;
        var slideTx = tg.Children[1] as TranslateTransform;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var beginTime = TimeSpan.FromMilliseconds(delayMs);

        cardHost.Opacity = 0.0;
        cardHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(210))
        {
            BeginTime = beginTime,
            EasingFunction = ease
        });

        if (slideTx is not null)
        {
            slideTx.Y = -14.0;
            slideTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-14.0, 0.0, TimeSpan.FromMilliseconds(240))
            {
                BeginTime = beginTime,
                EasingFunction = ease
            });
        }

        if (scaleTx is not null)
        {
            scaleTx.ScaleX = 0.96;
            scaleTx.ScaleY = 0.96;
            scaleTx.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, TimeSpan.FromMilliseconds(230))
            {
                BeginTime = beginTime,
                EasingFunction = ease
            });
            scaleTx.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, TimeSpan.FromMilliseconds(230))
            {
                BeginTime = beginTime,
                EasingFunction = ease
            });
        }
    }

    private void AnimateAndRemoveNotificationCard(FrameworkElement swipeHost, TranslateTransform cardSlideTransform, string notificationId)
    {
        double currentHeight = swipeHost.ActualHeight > 0 ? swipeHost.ActualHeight : 76.0;
        swipeHost.Height = currentHeight;
        swipeHost.IsHitTestVisible = false;

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var slideOut = WithHighRefresh(new DoubleAnimation(-460.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        var fadeOut = WithHighRefresh(new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = ease });
        var collapseHeight = WithHighRefresh(new DoubleAnimation(currentHeight, 0.0, TimeSpan.FromMilliseconds(210))
        {
            BeginTime = TimeSpan.FromMilliseconds(60),
            EasingFunction = ease
        });

        collapseHeight.Completed += (_, _) =>
        {
            _renderedNotifFingerprint = string.Empty;
            _notificationFeed.RemoveById(notificationId);
            UpdateLatestNotifFooter(animateEntrance: false);
            if (_visualState == IslandVisualState.ExpandedDeck)
            {
                RetargetCapsuleToActivePanel(playContentFade: false);
            }
        };

        cardSlideTransform.BeginAnimation(TranslateTransform.XProperty, slideOut);
        swipeHost.BeginAnimation(OpacityProperty, fadeOut);
        swipeHost.BeginAnimation(HeightProperty, collapseHeight);
    }

    private void ActivateNotificationItem(IslandNotificationItem item, bool skipImmediateCollapse = false)
    {
        try
        {
            // 1. Safe HTTP/HTTPS link takes priority if present in toast launch or text
            if (!string.IsNullOrWhiteSpace(item.ActionUri)
                && Uri.TryCreate(item.ActionUri, UriKind.Absolute, out Uri? uri)
                && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                if (!skipImmediateCollapse) TransitionToRestingState();
                return;
            }

            // 2. Packaged Windows Store / UWP AUMID (e.g. 38833FF26BA1D.UnigramPreview_g9c9v27vpyspw!App)
            string? appId = !string.IsNullOrWhiteSpace(item.LaunchAppId) ? item.LaunchAppId : item.FallbackIconSource;
            if (!string.IsNullOrWhiteSpace(appId) && appId.Contains('!') && !appId.Contains(".."))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{appId}") { UseShellExecute = true });
                if (!skipImmediateCollapse) TransitionToRestingState();
                return;
            }

            // 3. Direct executable path if present
            if (!string.IsNullOrWhiteSpace(appId) && File.Exists(appId) && appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo(appId) { UseShellExecute = true });
                if (!skipImmediateCollapse) TransitionToRestingState();
                return;
            }

            // 4. Focus existing running process matching app name (Telegram, Unigram, Zalo, FMess, Discord, Chrome, Edge...)
            if (TryFocusRunningAppByName(item.AppName))
            {
                if (!skipImmediateCollapse) TransitionToRestingState();
                return;
            }
        }
        catch
        {
            // Best-effort launch; never crash Dynamic Island on invalid app target
        }

        if (!skipImmediateCollapse)
        {
            TransitionToRestingState();
        }
    }

    private static bool TryFocusRunningAppByName(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return false;

        string[] candidates = appName.Trim().ToLowerInvariant() switch
        {
            "unigram" => new[] { "Telegram", "Unigram" },
            "telegram" => new[] { "Telegram" },
            "zalo" => new[] { "Zalo" },
            "discord" => new[] { "Discord" },
            "messenger" => new[] { "Messenger", "FMess" },
            "messenger (fmess)" => new[] { "FMess", "Messenger" },
            "antigravity" => new[] { "Antigravity" },
            "slack" => new[] { "slack" },
            "microsoft teams" => new[] { "ms-teams", "Teams" },
            "google chrome" => new[] { "chrome" },
            "microsoft edge" => new[] { "msedge" },
            _ => new[] { appName.Replace(" ", string.Empty) }
        };

        foreach (string procName in candidates)
        {
            try
            {
                foreach (Process proc in Process.GetProcessesByName(procName))
                {
                    using (proc)
                    {
                        if (proc.MainWindowHandle != 0)
                        {
                            NativeMethods.ShowWindow(proc.MainWindowHandle, NativeMethods.SW_RESTORE);
                            WindowFocusHelper.ForceForegroundWindow(proc.MainWindowHandle);
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // Ignore restricted processes
            }
        }

        return false;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        DependencyObject? current = child;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnUnmuteAllAppsClick(object sender, RoutedEventArgs e)
    {
        _muteRegistry.UnmuteAll();
        _renderedNotifFingerprint = string.Empty;
        UpdateMutedAppsNoticeBar();
        _ = PersistMutedAppsAsync();
        if (_visualState == IslandVisualState.ExpandedDeck)
        {
            RetargetCapsuleToActivePanel(playContentFade: false);
        }
    }

    private async Task PersistMutedAppsAsync()
    {
        try
        {
            var current = _coordinator.CurrentConfig;
            var updated = current with
            {
                Productivity = current.Productivity with
                {
                    Island = current.Productivity.Island with
                    {
                        MutedNotificationApps = _muteRegistry.GetPermanentBlockedApps()
                    }
                }
            };
            await _coordinator.SaveConfigAsync(updated);
        }
        catch
        {
            // Non-fatal persistence failure
        }
    }

    private void OnClearRecentNotifsClick(object sender, RoutedEventArgs e)
    {
        _pendingToasts.Clear();
        _renderedNotifFingerprint = string.Empty;
        _notificationFeed.Clear();
        UpdateLatestNotifFooter(animateEntrance: false);
        if (_visualState == IslandVisualState.ExpandedDeck)
        {
            RetargetCapsuleToActivePanel(playContentFade: false);
        }
    }

    private bool CanDisplayPassiveIslandHud()
    {
        if (!_coordinator.CurrentConfig.Productivity.Island.IsMonitorEnabled(TargetMonitorDeviceName)) return false;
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
        if (_coordinator.IsLocked)
        {
            return;
        }

        if (_currentToastIsExternalNotif && _currentToastItem is { } activeNotif)
        {
            PlayNotificationAppLaunchEffectAndActivate(activeNotif);
            return;
        }

        ExpandControlDeck(openNotificationsPage: false);
    }

    private void PlayNotificationAppLaunchEffectAndActivate(IslandNotificationItem item)
    {
        _pendingToasts.Clear();
        _transientCollapseTimer.Stop();
        _currentToastIsExternalNotif = false;
        _currentToastItem = null;
        long launchTick = Environment.TickCount64;
        _currentToastShownTick = launchTick;

        // Open / focus target app or URL immediately
        ActivateNotificationItem(item, skipImmediateCollapse: true);

        // App-launch spring pop animation on Dynamic Island (replaces expanding Control Deck)
        PlaySiriRimSweepAnimation();
        AnimateIconPop(ToastBadgeScale);
        _scaleXSpring.SetTarget(1.07);
        _scaleYSpring.SetTarget(1.07);
        _scaleXSpring.AddImpulse(1.9);
        _scaleYSpring.AddImpulse(1.9);
        _offsetYSpring.AddImpulse(48.0);
        EnsurePhysicsLoopRunning();

        _ = Task.Run(async () =>
        {
            await Task.Delay(210).ConfigureAwait(false);
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded) return;
                _scaleXSpring.SetTarget(1.0);
                _scaleYSpring.SetTarget(1.0);
                if (_visualState == IslandVisualState.ToastBanner && _currentToastShownTick == launchTick)
                {
                    TransitionToRestingState(animatePop: false);
                }
            });
        });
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

        // Allow natural mouse-wheel scrolling inside the dedicated Notification Center list
        if (_visualState == IslandVisualState.ExpandedDeck && _activeDeckPage == ExpandedDeckPage.Notifications)
        {
            return;
        }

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
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, RaiseTopmostNoActivate);
        }
    }

    private void OnCollapseButtonClick(object sender, RoutedEventArgs e) => TransitionToRestingState();

    private void OnAlarmDismissClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        AlarmDismissRequested?.Invoke();
    }

    private void OnAlarmSnoozeClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        AlarmSnoozeRequested?.Invoke();
    }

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

    private void OnOpenMediaPopupClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        TransitionToRestingState();
        OpenMediaPopupRequested?.Invoke();
    }

    private void OnWifiHeaderClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo("ms-availablenetworks:") { UseShellExecute = true });
        }
        catch
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:network-wifi") { UseShellExecute = true }); } catch { /* ignore */ }
        }
    }

    private void OnBatteryHeaderClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:powersleep") { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell URI errors
        }
    }

    private void OnToggleDeckEditModeClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SetQuickActionsEditMode(!_isQuickActionsEditMode, retarget: true);
    }

    private void OnResetQuickActionsDefaultClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ApplyAndPersistQuickActions(DynamicIslandControlActions.DefaultIds.ToList());
    }

    private void SetQuickActionsEditMode(bool enabled, bool retarget)
    {
        _isQuickActionsEditMode = enabled;
        _renderedQuickActionsFingerprint = string.Empty;
        if (DeckEditModeBtn is not null)
        {
            DeckEditModeBtn.Content = enabled ? "✓" : "✎";
            DeckEditModeBtn.SetResourceReference(
                FrameworkElement.StyleProperty,
                enabled ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
            DeckEditModeBtn.ToolTip = enabled
                ? "Hoàn tất chỉnh sửa nút chức năng"
                : "Chỉnh sửa nút chức năng (Thêm / Xóa / Sắp xếp)";
        }

        if (QuickActionsEditTray is not null)
        {
            QuickActionsEditTray.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }

        if (DropShelfSection is not null)
        {
            DropShelfSection.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        }

        RebuildQuickActionsUi(force: true);
        if (retarget && _visualState == IslandVisualState.ExpandedDeck && _activeDeckPage == ExpandedDeckPage.ControlCenter)
        {
            ExpandedDeckPanel.InvalidateMeasure();
            RetargetCapsuleToActivePanel(playContentFade: false);
        }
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
        ApplyAudioOutputButtonBadge(_volBrightService.GetPlaybackEndpoints());
    }

    private void ApplyAudioOutputButtonBadge(IReadOnlyList<AudioOutputEndpointInfo> endpoints)
    {
        if (DeckAudioOutButton is null) return;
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

    public void RebuildQuickActionsUi(bool force = false, IReadOnlyList<string>? overrideIds = null)
    {
        if (QuickActionsGrid is null)
        {
            return;
        }

        IReadOnlyList<string> activeIds = DynamicIslandControlActions.Normalize(
            overrideIds ?? _coordinator.CurrentConfig.Productivity.Island.ControlCenterActions);

        var fpBuilder = new System.Text.StringBuilder(160);
        fpBuilder.Append(_isQuickActionsEditMode ? '1' : '0')
            .Append(_isNightFilterActive ? '1' : '0')
            .Append(_isKeepAwakeActive ? '1' : '0')
            .Append('|').Append(_pomodoroBadgeText ?? string.Empty)
            .Append('|').Append(activeIds.Count);
        for (int i = 0; i < activeIds.Count; i++)
        {
            fpBuilder.Append(',').Append(activeIds[i]);
        }

        string fingerprint = fpBuilder.ToString();
        if (!force && string.Equals(_renderedQuickActionsFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }
        _renderedQuickActionsFingerprint = fingerprint;

        QuickActionsGrid.Children.Clear();
        QuickActionsGrid.Visibility = (activeIds.Count > 0 || _isQuickActionsEditMode)
            ? Visibility.Visible
            : Visibility.Collapsed;

        for (int idx = 0; idx < activeIds.Count; idx++)
        {
            string actionId = activeIds[idx];
            var def = DynamicIslandControlActions.FindById(actionId);
            if (def is null)
            {
                continue;
            }

            if (!_isQuickActionsEditMode)
            {
                string displayText = actionId switch
                {
                    "night" => _isNightFilterActive ? "🌙 Bật" : "🌙 Đêm",
                    "awake" => _isKeepAwakeActive ? "☕ Bật" : "☕ Tỉnh",
                    "pomodoro" => _pomodoroBadgeText is not null ? $"⏱️ {_pomodoroBadgeText}" : "⏱️ Pomo",
                    _ => $"{def.Icon} {def.Label}"
                };

                var btn = new System.Windows.Controls.Button
                {
                    Content = displayText,
                    Padding = new Thickness(5, 8, 5, 8),
                    FontSize = 11.4,
                    Margin = new Thickness(2.5),
                    ToolTip = def.Description
                };
                btn.SetResourceReference(FrameworkElement.StyleProperty, def.IsPrimaryStyle ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
                string capturedId = actionId;
                btn.Click += (_, _) => ExecuteQuickAction(capturedId);
                QuickActionsGrid.Children.Add(btn);
            }
            else
            {
                int capturedIndex = idx;
                string capturedId = actionId;

                var tile = new Border
                {
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(4, 4, 4, 5),
                    Margin = new Thickness(2.5),
                    Cursor = System.Windows.Input.Cursors.SizeAll,
                    AllowDrop = true,
                    ToolTip = $"{def.Description} (Kéo thả để đổi vị trí)"
                };
                tile.SetResourceReference(Border.BackgroundProperty, "AccentSoftBgBrush");
                tile.SetResourceReference(Border.BorderBrushProperty, "AccentSoftBorderBrush");

                var stack = new StackPanel();

                var miniBar = new Grid { Margin = new Thickness(0, 0, 0, 2) };
                miniBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                miniBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                miniBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var leftBtn = new System.Windows.Controls.Button
                {
                    Content = "◀",
                    Padding = new Thickness(3, 0, 3, 0),
                    FontSize = 8.5,
                    IsEnabled = capturedIndex > 0,
                    ToolTip = "Chuyển sang trái"
                };
                leftBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
                leftBtn.Click += (_, ev) => { ev.Handled = true; MoveQuickAction(capturedIndex, capturedIndex - 1); };
                Grid.SetColumn(leftBtn, 0);
                miniBar.Children.Add(leftBtn);

                var removeBtn = new System.Windows.Controls.Button
                {
                    Content = "✕",
                    Padding = new Thickness(4, 0, 4, 0),
                    FontSize = 8.8,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    ToolTip = $"Xóa nút {def.Label}"
                };
                removeBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
                removeBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    var next = activeIds.ToList();
                    if (capturedIndex < next.Count)
                    {
                        next.RemoveAt(capturedIndex);
                        ApplyAndPersistQuickActions(next);
                    }
                };
                Grid.SetColumn(removeBtn, 1);
                miniBar.Children.Add(removeBtn);

                var rightBtn = new System.Windows.Controls.Button
                {
                    Content = "▶",
                    Padding = new Thickness(3, 0, 3, 0),
                    FontSize = 8.5,
                    IsEnabled = capturedIndex < activeIds.Count - 1,
                    ToolTip = "Chuyển sang phải"
                };
                rightBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
                rightBtn.Click += (_, ev) => { ev.Handled = true; MoveQuickAction(capturedIndex, capturedIndex + 1); };
                Grid.SetColumn(rightBtn, 2);
                miniBar.Children.Add(rightBtn);

                stack.Children.Add(miniBar);

                var label = new TextBlock
                {
                    Text = $"{def.Icon} {def.Label}",
                    FontSize = 10.6,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                stack.Children.Add(label);

                tile.Child = stack;

                tile.PreviewMouseLeftButtonDown += (_, me) =>
                {
                    if (me.OriginalSource is DependencyObject src && FindVisualParent<System.Windows.Controls.Button>(src) is not null)
                    {
                        return;
                    }

                    _quickActionDragStart = me.GetPosition(QuickActionsGrid);
                    _draggingQuickActionId = capturedId;
                };

                tile.MouseMove += (_, me) =>
                {
                    if (me.LeftButton != MouseButtonState.Pressed || string.IsNullOrEmpty(_draggingQuickActionId))
                    {
                        return;
                    }

                    System.Windows.Point cur = me.GetPosition(QuickActionsGrid);
                    if (Math.Abs(cur.X - _quickActionDragStart.X) > 6 || Math.Abs(cur.Y - _quickActionDragStart.Y) > 6)
                    {
                        string dragId = _draggingQuickActionId;
                        _draggingQuickActionId = null;
                        System.Windows.DragDrop.DoDragDrop(
                            tile,
                            new System.Windows.DataObject("InputGuard.QuickActionId", dragId),
                            System.Windows.DragDropEffects.Move);
                    }
                };

                tile.DragOver += (_, de) =>
                {
                    de.Effects = de.Data.GetDataPresent("InputGuard.QuickActionId")
                        ? System.Windows.DragDropEffects.Move
                        : System.Windows.DragDropEffects.None;
                    de.Handled = true;
                };

                tile.Drop += (_, de) =>
                {
                    de.Handled = true;
                    if (de.Data.GetData("InputGuard.QuickActionId") is not string sourceId)
                    {
                        return;
                    }

                    var list = activeIds.ToList();
                    int fromIdx = list.FindIndex(id => string.Equals(id, sourceId, StringComparison.OrdinalIgnoreCase));
                    if (fromIdx >= 0 && fromIdx != capturedIndex && capturedIndex < list.Count)
                    {
                        list.RemoveAt(fromIdx);
                        list.Insert(capturedIndex, sourceId);
                        ApplyAndPersistQuickActions(list);
                    }
                };

                QuickActionsGrid.Children.Add(tile);
            }
        }

        if (_isQuickActionsEditMode && AddableActionsWrap is not null)
        {
            AddableActionsWrap.Children.Clear();
            var activeSet = new HashSet<string>(activeIds, StringComparer.OrdinalIgnoreCase);
            int addableCount = 0;

            for (int i = 0; i < DynamicIslandControlActions.All.Count; i++)
            {
                var def = DynamicIslandControlActions.All[i];
                if (activeSet.Contains(def.Id))
                {
                    continue;
                }

                addableCount++;
                var addBtn = new System.Windows.Controls.Button
                {
                    Content = $"+ {def.Icon} {def.Label}",
                    Padding = new Thickness(5, 5, 5, 5),
                    FontSize = 10.8,
                    Margin = new Thickness(2.5),
                    ToolTip = $"Thêm vào Điều khiển: {def.Description}"
                };
                addBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
                string addId = def.Id;
                addBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    var next = activeIds.ToList();
                    next.Add(addId);
                    ApplyAndPersistQuickActions(next);
                };
                AddableActionsWrap.Children.Add(addBtn);
            }

            if (addableCount == 0)
            {
                var allAddedText = new TextBlock
                {
                    Text = "Đã thêm đầy đủ toàn bộ chức năng hiện có.",
                    FontSize = 10.8,
                    VerticalAlignment = VerticalAlignment.Center
                };
                allAddedText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                AddableActionsWrap.Children.Add(allAddedText);
            }
        }
    }

    private void MoveQuickAction(int fromIndex, int toIndex)
    {
        var list = DynamicIslandControlActions.Normalize(_coordinator.CurrentConfig.Productivity.Island.ControlCenterActions).ToList();
        if (fromIndex < 0 || fromIndex >= list.Count || toIndex < 0 || toIndex >= list.Count || fromIndex == toIndex)
        {
            return;
        }

        string moved = list[fromIndex];
        list.RemoveAt(fromIndex);
        list.Insert(toIndex, moved);
        ApplyAndPersistQuickActions(list);
    }

    private void ApplyAndPersistQuickActions(IReadOnlyList<string> nextIds)
    {
        var normalized = DynamicIslandControlActions.Normalize(nextIds);
        _renderedQuickActionsFingerprint = string.Empty;
        RebuildQuickActionsUi(force: true, overrideIds: normalized);
        _ = PersistControlCenterActionsAsync(normalized);
        if (_visualState == IslandVisualState.ExpandedDeck && _activeDeckPage == ExpandedDeckPage.ControlCenter)
        {
            ExpandedDeckPanel.InvalidateMeasure();
            RetargetCapsuleToActivePanel(playContentFade: false);
        }
    }

    private async Task PersistControlCenterActionsAsync(IReadOnlyList<string> normalizedIds)
    {
        try
        {
            var current = _coordinator.CurrentConfig;
            var updated = current with
            {
                Productivity = current.Productivity with
                {
                    Island = current.Productivity.Island with
                    {
                        ControlCenterActions = normalizedIds
                    }
                }
            };
            await _coordinator.SaveConfigAsync(updated);
            ControlCenterActionsUpdated?.Invoke();
        }
        catch
        {
            // Non-fatal persistence failure
        }
    }

    private void ExecuteQuickAction(string actionId)
    {
        switch (actionId)
        {
            case "palette":
                TransitionToRestingState();
                OpenPaletteRequested?.Invoke();
                break;
            case "screenshot":
                TransitionToRestingState();
                StartScreenshotAnnotateRequested?.Invoke();
                break;
            case "ocr":
                TransitionToRestingState();
                StartOcrRequested?.Invoke();
                break;
            case "color":
                TransitionToRestingState();
                StartColorPickerRequested?.Invoke();
                break;
            case "clipboard":
                TransitionToRestingState();
                OpenClipboardRequested?.Invoke();
                break;
            case "privacy":
                TransitionToRestingState();
                TogglePrivacyCurtainRequested?.Invoke();
                break;
            case "night":
                ToggleNightFilterRequested?.Invoke();
                break;
            case "awake":
                ToggleKeepAwakeRequested?.Invoke();
                break;
            case "pomodoro":
                TogglePomodoroRequested?.Invoke();
                break;
            case "lock":
                TransitionToRestingState();
                QuickLockRequested?.Invoke();
                break;
            case "note":
                TransitionToRestingState();
                ToggleStickyNoteRequested?.Invoke();
                break;
            case "widget":
                TransitionToRestingState();
                ToggleDesktopWidgetRequested?.Invoke();
                break;
            case "pin":
                TransitionToRestingState();
                ToggleActiveWindowPinRequested?.Invoke();
                break;
            case "screenoff":
                TransitionToRestingState();
                TurnOffMonitorRequested?.Invoke();
                break;
            case "settings":
                TransitionToRestingState();
                OpenSettingsRequested?.Invoke();
                break;
            case "qrscan":
                TransitionToRestingState();
                StartQrScanRequested?.Invoke();
                break;
            case "qrgen":
                TransitionToRestingState();
                OpenQrGeneratorRequested?.Invoke();
                break;
        }
    }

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
            : "📥 Khay tệp";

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
        if (_targetMonitor is { } mon)
        {
            double workLeftDip = mon.WorkRect.Left / mon.ScaleX;
            double workTopDip = mon.WorkRect.Top / mon.ScaleY;
            Left = workLeftDip + ((mon.WorkWidthDip - Width) / 2.0);
            Top = workTopDip + 2.0;

            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                int widthPx = (int)Math.Round(Width * mon.ScaleX);
                int targetLeftPx = mon.WorkRect.Left + ((mon.WorkWidthPx - widthPx) / 2);
                int targetTopPx = mon.WorkRect.Top + (int)Math.Round(2.0 * mon.ScaleY);
                NativeMethods.SetWindowPos(
                    hwnd,
                    0,
                    targetLeftPx,
                    targetTopPx,
                    0,
                    0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }

            return;
        }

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
