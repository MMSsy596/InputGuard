using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Threading;
using InputGuard.App.Interop;
using InputGuard.App.UI;
using InputGuard.Core.Configuration;
using InputGuard.Core.Persistence;
using InputGuard.Core.Productivity;
using InputGuard.Core.Runtime;

namespace InputGuard.App.Services;

/// <summary>
/// Orchestrates Dynamic Island (Media Player, Volume/Brightness/Mic HUD, Drop Shelf, Power/Network Alerts, Timer)
/// and all daily productivity utilities using on-demand lazy window instantiation so background RAM stays minimal.
/// Strictly enforces LockCoordinator's security boundary across every feature.
/// </summary>
public sealed class ProductivityHubCoordinator : IDisposable
{
    private readonly LockCoordinator _coordinator;
    private readonly Func<UnlockToastWindow> _fallbackToastFactory;
    private readonly Func<Task> _lockNowCallback;
    private readonly Func<Task> _openSettingsCallback;
    private readonly Action _unlockPromptWhenLockedCallback;

    private readonly AtomicJsonStore<StickyNoteState> _noteStore;
    private readonly bool _shouldRestoreStickyNoteOnStartup;

    private readonly ClipboardHistoryManager _clipboardHistory;
    private readonly ClipboardMonitorService _clipboardMonitor;
    private readonly SnippetExpanderService _snippetExpander;
    private readonly DropShelfManager _dropShelf;
    private readonly WindowUtilityService _windowUtility;
    private readonly WinRtOcrService _ocrService;
    private readonly SystemVolumeBrightnessService _volBrightService;
    private readonly GlobalMediaSessionService _mediaService;
    private readonly NotificationFeedBuffer _notificationFeed;
    private readonly UserNotificationListenerService _notificationListener;
    private readonly CustomAppPopupInterceptor _customPopupInterceptor;
    private readonly PowerAndNetworkAlertService _powerNetService;
    private readonly LanRemoteServerService _remoteServer;
    private readonly BotControlApiService _botApiServer;
    private readonly LightweightTelemetrySampler _telemetrySampler = new();

    // On-demand lazy UI windows (null until actually needed -> saves ~80-120 MB RAM in background)
    private readonly List<DynamicIslandWindow> _dynamicIslandWindows = new();
    private readonly List<ClipboardQuickActionWindow> _clipboardActionWindows = new();
    private readonly NotificationMuteRegistry _sharedMuteRegistry = new();
    private DesktopWidgetWindow? _desktopWidgetWindow;
    private StickyNoteWindow? _stickyNoteWindow;
    private ClipboardHubWindow? _clipboardHubWindow;
    private ScreenCaptureOverlayWindow? _captureOverlayWindow;
    private ScreenshotAnnotateWindow? _annotateWindow;
    private OcrResultWindow? _ocrResultWindow;
    private PrivacyCurtainWindow? _privacyCurtainWindow;
    private NightLightWindow? _nightLightWindow;
    private CommandPaletteWindow? _commandPaletteWindow;
    private MediaControlPopupWindow? _mediaControlPopupWindow;
    private QrToolWindow? _qrToolWindow;
    private RecorderWindow? _recorder;

    private readonly DispatcherTimer _pomodoroTimer;
    private readonly DispatcherTimer _alarmRingTimer;
    private readonly DispatcherTimer _smartAutomationTimer;
    private readonly DispatcherTimer _widgetTelemetryTimer;
    private DateTimeOffset? _pomodoroEndsAtUtc;
    private string _activeTimerLabel = "Pomodoro";
    private DateTimeOffset? _alarmAutoStopUtc;
    private string? _ringingAlarmLabel;
    private int _alarmTickCounter;
    private nint _captureTargetWindowBeforeOverlay;
    private bool _mutedByPrivacyCurtain;
    private bool _manualNightFilterActive;
    private bool _warnedIdleAutoLockSoon;

    public ProductivityHubCoordinator(
        string appDataDir,
        LockCoordinator coordinator,
        Func<UnlockToastWindow> fallbackToastFactory,
        Func<Task> lockNowCallback,
        Func<Task> openSettingsCallback,
        Action unlockPromptWhenLockedCallback)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _fallbackToastFactory = fallbackToastFactory ?? throw new ArgumentNullException(nameof(fallbackToastFactory));
        _lockNowCallback = lockNowCallback ?? throw new ArgumentNullException(nameof(lockNowCallback));
        _openSettingsCallback = openSettingsCallback ?? throw new ArgumentNullException(nameof(openSettingsCallback));
        _unlockPromptWhenLockedCallback = unlockPromptWhenLockedCallback ?? throw new ArgumentNullException(nameof(unlockPromptWhenLockedCallback));

        var clipStore = new AtomicJsonStore<ClipboardStoreSnapshot>(
            Path.Combine(appDataDir, "productivity-clipboard.json"),
            s => s.IsStructurallyValid());

        _noteStore = new AtomicJsonStore<StickyNoteState>(
            Path.Combine(appDataDir, "sticky-note.json"),
            s => s.IsStructurallyValid());

        var noteLoad = _noteStore.Load();
        _shouldRestoreStickyNoteOnStartup = noteLoad.Status == StoreLoadStatus.Found
            && noteLoad.Value?.IsVisibleOnDesktop == true;

        _clipboardHistory = new ClipboardHistoryManager(clipStore);
        _clipboardHistory.Initialize();

        _clipboardMonitor = new ClipboardMonitorService(_coordinator, _clipboardHistory);
        _clipboardMonitor.EnsureStarted();

        _snippetExpander = new SnippetExpanderService(
            _coordinator,
            _clipboardHistory,
            _clipboardMonitor,
            (title, sub) => ShowAppToast(title, sub, "⚡", 1500));

        _dropShelf = new DropShelfManager();
        _windowUtility = new WindowUtilityService();
        _ocrService = new WinRtOcrService();

        _volBrightService = new SystemVolumeBrightnessService();
        _volBrightService.EnsureInitialized();

        _mediaService = new GlobalMediaSessionService();
        _notificationFeed = new NotificationFeedBuffer(maxItems: 15);
        _sharedMuteRegistry.LoadPermanentBlockedApps(_coordinator.CurrentConfig.Productivity.Island.MutedNotificationApps);
        _notificationListener = new UserNotificationListenerService(_notificationFeed);
        _customPopupInterceptor = new CustomAppPopupInterceptor(_notificationFeed, _ocrService);
        _powerNetService = new PowerAndNetworkAlertService();

        WireServiceAlertEvents();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _remoteServer = new LanRemoteServerService(
            _coordinator,
            _windowUtility,
            _clipboardMonitor,
            _volBrightService,
            _dropShelf,
            msg => ShowAppToast("📱 Điện thoại", msg, "📱", 3400));

        _botApiServer = new BotControlApiService(_coordinator);

        _pomodoroTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pomodoroTimer.Tick += OnPomodoroTick;

        _alarmRingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _alarmRingTimer.Tick += OnAlarmRingTick;

        // Ultra-low-frequency 5-second automation tick (runs ONLY when Auto-Lock Idle or Night Schedule is enabled)
        _smartAutomationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _smartAutomationTimer.Tick += OnSmartAutomationTick;

        // Adaptive widget/clock sampler (runs ONLY when Desktop Widget or Island Clock/System Widget is active)
        _widgetTelemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _widgetTelemetryTimer.Tick += (_, _) => RefreshWidgetAndIslandTelemetry();
    }

    public LanRemoteServerService RemoteServer => _remoteServer;

    public BotControlApiService BotApiServer => _botApiServer;

    public WinRtOcrService OcrService => _ocrService;

    public WindowUtilityService WindowUtility => _windowUtility;

    public SystemVolumeBrightnessService VolumeBrightness => _volBrightService;

    public DynamicIslandWindow? IslandWindow => GetActiveMonitorIslandWindow();

    public async Task InitializeAsyncServices()
    {
        _powerNetService.Start();

        var islandCfg = _coordinator.CurrentConfig.Productivity.Island;
        bool listenNotifs = !_coordinator.IsLocked && islandCfg.EnableDynamicIsland && islandCfg.InterceptSystemNotifications;
        _notificationListener.SyncRunningState(listenNotifs);
        _customPopupInterceptor.SyncRunningState(listenNotifs);

        await _mediaService.InitializeAsync();
    }

    public void ExpandIslandOnActiveMonitor() => GetActiveMonitorIslandWindow()?.ExpandControlDeck();

    public void TransitionAllIslandsToRestingState(bool animatePop = false)
    {
        DynamicIslandConfig cfg = _coordinator.CurrentConfig.Productivity.Island;
        if (!cfg.EnableDynamicIsland)
        {
            foreach (var win in _dynamicIslandWindows)
            {
                win.TransitionToRestingState(animatePop: false);
            }
            return;
        }

        foreach (var win in EnsureIslandWindows())
        {
            win.TransitionToRestingState(animatePop);
        }
    }

    public bool TryShowBriefToastOnAllIslands(
        string title,
        string? body = null,
        string icon = "✨",
        int durationMs = 2100,
        bool recordInFeed = true)
    {
        var islands = EnsureIslandWindows();
        if (islands.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < islands.Count; i++)
        {
            islands[i].ShowBriefToast(title, body, icon, durationMs, recordInFeed: recordInFeed && i == 0);
        }

        return true;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            TransitionAllIslandsToRestingState(animatePop: false);
        });
    }

    private DynamicIslandWindow? GetActiveMonitorIslandWindow()
    {
        var islands = EnsureIslandWindows();
        if (islands.Count == 0)
        {
            return null;
        }

        nint cursorMonitor = NativeMethods.GetMonitorHandleAtCursor();
        if (cursorMonitor != 0)
        {
            foreach (var win in islands)
            {
                if (win.TargetMonitorHandle == cursorMonitor)
                {
                    return win;
                }
            }
        }

        return islands[0];
    }

    // ==================== LAZY WINDOW FACTORIES ====================

    private IReadOnlyList<DynamicIslandWindow> EnsureIslandWindows()
    {
        DynamicIslandConfig islandCfg = _coordinator.CurrentConfig.Productivity.Island;
        if (!islandCfg.EnableDynamicIsland)
        {
            foreach (var existing in _dynamicIslandWindows.ToList())
            {
                existing.Close();
            }
            _dynamicIslandWindows.Clear();
            return Array.Empty<DynamicIslandWindow>();
        }

        var allMonitors = NativeMethods.GetAllDisplayMonitors();
        var enabledMonitors = allMonitors.Where(m => islandCfg.IsMonitorEnabled(m.DeviceName)).ToList();
        var enabledDevices = enabledMonitors.Select(m => m.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (int i = _dynamicIslandWindows.Count - 1; i >= 0; i--)
        {
            var win = _dynamicIslandWindows[i];
            if (!enabledDevices.Contains(win.TargetMonitorDeviceName))
            {
                _dynamicIslandWindows.RemoveAt(i);
                win.Close();
            }
        }

        bool nightVisible = _nightLightWindow is { IsVisible: true };
        string? pomoText = FormatCurrentPomodoroBadge();
        SystemHealthSnapshot? telemetry = null;

        foreach (var mon in enabledMonitors)
        {
            var existing = _dynamicIslandWindows.FirstOrDefault(w =>
                string.Equals(w.TargetMonitorDeviceName, mon.DeviceName, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.UpdateTargetMonitor(mon);
                continue;
            }

            var win = new DynamicIslandWindow(
                _coordinator,
                _volBrightService,
                _mediaService,
                _notificationFeed,
                _dropShelf,
                _sharedMuteRegistry,
                mon);

            win.UnlockPromptRequestedWhenLocked += () => _unlockPromptWhenLockedCallback();
            win.AlarmDismissRequested += DismissActiveTimerAlarm;
            win.AlarmSnoozeRequested += SnoozeActiveTimerAlarm;
            win.OpenPaletteRequested += OpenCommandPalette;
            win.OpenClipboardRequested += () => OpenClipboardHub(false);
            win.StartScreenshotAnnotateRequested += BeginScreenshotAnnotateCapture;
            win.StartOcrRequested += BeginScreenOcrCapture;
            win.StartQrScanRequested += BeginQrScreenScan;
            win.OpenQrGeneratorRequested += () => OpenQrGenerator();
            win.StartColorPickerRequested += BeginColorPickerCapture;
            win.TogglePrivacyCurtainRequested += TogglePrivacyCurtain;
            win.ToggleNightFilterRequested += ToggleNightWarmFilter;
            win.ToggleKeepAwakeRequested += ToggleKeepAwake;
            win.TogglePomodoroRequested += TogglePomodoroTimer;
            win.ToggleMicMuteRequested += ToggleMicrophoneMute;
            win.CycleAudioOutputRequested += CycleAudioOutputDevice;
            win.OpenMediaPopupRequested += OpenMediaControlPopup;
            win.ToggleStickyNoteRequested += () => _ = ToggleStickyNoteAsync();
            win.ToggleDesktopWidgetRequested += () => _ = ToggleDesktopWidgetAsync();
            win.ToggleActiveWindowPinRequested += () => ToggleActiveWindowTopmost();
            win.TurnOffMonitorRequested += () => _ = WindowUtilityService.TurnOffMonitorsDelayedAsync();
            win.OpenSettingsRequested += () => _ = _openSettingsCallback();
            win.ControlCenterActionsUpdated += () =>
            {
                foreach (var other in _dynamicIslandWindows)
                {
                    if (!ReferenceEquals(other, win))
                    {
                        other.RebuildQuickActionsUi();
                    }
                }
            };
            win.QuickLockRequested += async () => await _lockNowCallback();

            _dynamicIslandWindows.Add(win);

            // Sync initial shared state immediately onto newly created monitor clone
            win.RefreshMicStatusUi();
            win.UpdateExternalBadges(_windowUtility.IsKeepAwakeActive, nightVisible, pomoText);
            if (_mediaService.CurrentSnapshot.HasActiveSession)
            {
                win.RefreshMediaUi(_mediaService.CurrentSnapshot, null);
            }

            telemetry ??= _telemetrySampler.Sample();
            win.UpdateIdleWidgetTelemetry(telemetry.Value);

            if (_alarmAutoStopUtc is { } alarmEndUtc)
            {
                TimeSpan remain = alarmEndUtc - DateTimeOffset.UtcNow;
                if (remain > TimeSpan.Zero)
                {
                    int snoozeMins = Math.Clamp(_coordinator.CurrentConfig.Productivity.TimerAlarmSnoozeMinutes, 1, 60);
                    win.ShowAlarmAlert(_ringingAlarmLabel ?? _activeTimerLabel, snoozeMins, remain, pulseVisual: false);
                }
            }
        }

        return _dynamicIslandWindows;
    }

    private StickyNoteWindow EnsureStickyNoteWindow()
    {
        if (_stickyNoteWindow is not null)
        {
            return _stickyNoteWindow;
        }

        var win = new StickyNoteWindow(_noteStore, _clipboardMonitor);
        win.InitializeFromDisk();
        _stickyNoteWindow = win;
        return win;
    }

    private DesktopWidgetWindow EnsureDesktopWidgetWindow()
    {
        if (_desktopWidgetWindow is not null)
        {
            return _desktopWidgetWindow;
        }

        var win = new DesktopWidgetWindow(
            _mediaService,
            SaveDesktopWidgetPositionAsync,
            () => _ = CycleDesktopWidgetStyleAsync());

        win.OpenPaletteRequested += OpenCommandPalette;
        win.StartOcrRequested += BeginScreenOcrCapture;
        win.StartColorPickerRequested += BeginColorPickerCapture;
        win.ToggleNoteRequested += () => _ = ToggleStickyNoteAsync();

        _desktopWidgetWindow = win;
        return win;
    }

    private ClipboardHubWindow EnsureClipboardHubWindow() =>
        _clipboardHubWindow ??= new ClipboardHubWindow(_clipboardHistory, _clipboardMonitor);

    private MediaControlPopupWindow EnsureMediaControlPopupWindow()
    {
        if (_mediaControlPopupWindow is not null)
        {
            return _mediaControlPopupWindow;
        }

        var win = new MediaControlPopupWindow(_mediaService, _volBrightService);
        win.AudioOutputDeviceChanged += () =>
        {
            foreach (var island in _dynamicIslandWindows)
            {
                island.RefreshAudioOutputButtonBadge();
            }
        };
        _mediaControlPopupWindow = win;
        return win;
    }

    private OcrResultWindow EnsureOcrResultWindow() =>
        _ocrResultWindow ??= new OcrResultWindow(_clipboardMonitor, _ocrService);

    private QrToolWindow EnsureQrToolWindow()
    {
        if (_qrToolWindow is not null)
        {
            return _qrToolWindow;
        }

        var win = new QrToolWindow(_clipboardMonitor);
        win.ScanScreenRequested += BeginQrScreenScan;
        _qrToolWindow = win;
        return win;
    }

    private ScreenCaptureOverlayWindow EnsureCaptureOverlayWindow()
    {
        if (_captureOverlayWindow is not null)
        {
            return _captureOverlayWindow;
        }

        var win = new ScreenCaptureOverlayWindow();
        win.OcrRegionCaptured += OnOcrRegionCaptured;
        win.QrRegionCaptured += OnQrRegionCaptured;
        win.AnnotateRegionCaptured += OnAnnotateRegionCaptured;
        win.ColorPicked += OnColorPicked;
        _captureOverlayWindow = win;
        return win;
    }

    private ScreenshotAnnotateWindow EnsureAnnotateWindow()
    {
        if (_annotateWindow is not null)
        {
            return _annotateWindow;
        }

        var win = new ScreenshotAnnotateWindow();
        win.CompletedToast += msg => ShowAppToast(msg, null, "📸", 2200);
        _annotateWindow = win;
        return win;
    }

    private PrivacyCurtainWindow EnsurePrivacyCurtainWindow()
    {
        if (_privacyCurtainWindow is not null)
        {
            return _privacyCurtainWindow;
        }

        var win = new PrivacyCurtainWindow();
        win.CurtainDismissed += OnPrivacyCurtainDismissed;
        _privacyCurtainWindow = win;
        return win;
    }

    private NightLightWindow EnsureNightLightWindow() =>
        _nightLightWindow ??= new NightLightWindow();

    private CommandPaletteWindow EnsureCommandPaletteWindow() =>
        _commandPaletteWindow ??= new CommandPaletteWindow(
            BuildPaletteCommands,
            StartCustomCountdown,
            _clipboardHistory,
            _clipboardMonitor,
            _remoteServer);

    // ==================== EVENT WIRING & STATE SYNC ====================

    private void WireServiceAlertEvents()
    {
        var disp = System.Windows.Application.Current.Dispatcher;

        _volBrightService.VolumeChanged += (snap, isExternal) => disp.BeginInvoke(() =>
        {
            if (isExternal && _coordinator.CurrentConfig.Productivity.Island.EnableDynamicIsland)
            {
                foreach (var island in EnsureIslandWindows())
                {
                    island.ShowVolumeHud(snap);
                }
            }

            if (_mediaControlPopupWindow is { IsVisible: true })
            {
                _mediaControlPopupWindow.RefreshVolumeAndMic(snap, _volBrightService.CurrentMic);
            }
        });

        _volBrightService.BrightnessChanged += (snap, isExternal) => disp.BeginInvoke(() =>
        {
            if (isExternal && _coordinator.CurrentConfig.Productivity.Island.EnableDynamicIsland)
            {
                foreach (var island in EnsureIslandWindows())
                {
                    island.ShowBrightnessHud(snap);
                }
            }
        });

        _volBrightService.MicStateChanged += mic => disp.BeginInvoke(() =>
        {
            foreach (var island in _dynamicIslandWindows)
            {
                island.RefreshMicStatusUi();
            }

            if (_mediaControlPopupWindow is { IsVisible: true })
            {
                _mediaControlPopupWindow.RefreshVolumeAndMic(_volBrightService.CurrentVolume, mic);
            }
        });

        _mediaService.MediaChanged += (snap, art) => disp.BeginInvoke(() =>
        {
            if (_coordinator.CurrentConfig.Productivity.Island.EnableDynamicIsland || _dynamicIslandWindows.Count > 0)
            {
                foreach (var island in EnsureIslandWindows())
                {
                    island.RefreshMediaUi(snap, art);
                }
            }

            _desktopWidgetWindow?.RefreshMedia(snap, art);
            if (_mediaControlPopupWindow is { IsVisible: true })
            {
                _mediaControlPopupWindow.RefreshMediaSnapshot(snap, art);
            }
        });

        _notificationListener.NotificationReceived += item => disp.BeginInvoke(() =>
        {
            if (_coordinator.CurrentConfig.Productivity.Island is { EnableDynamicIsland: true, InterceptSystemNotifications: true })
            {
                foreach (var island in EnsureIslandWindows())
                {
                    island.ShowNotificationItem(item);
                }
            }
        });

        _customPopupInterceptor.NotificationCaptured += item => disp.BeginInvoke(() =>
        {
            if (_coordinator.CurrentConfig.Productivity.Island is { EnableDynamicIsland: true, InterceptSystemNotifications: true })
            {
                foreach (var island in EnsureIslandWindows())
                {
                    island.ShowNotificationItem(item);
                }
            }
        });

        _powerNetService.PowerSummaryChanged += power => disp.BeginInvoke(() =>
        {
            foreach (var island in _dynamicIslandWindows)
            {
                island.RefreshPowerAndNetworkHeader(powerOverride: power);
            }
        });

        _powerNetService.NetworkSummaryChanged += net => disp.BeginInvoke(() =>
        {
            foreach (var island in _dynamicIslandWindows)
            {
                island.RefreshPowerAndNetworkHeader(networkOverride: net);
            }
        });

        _powerNetService.AlertRaised += (title, body, icon) => disp.BeginInvoke(() =>
        {
            if (_coordinator.CurrentConfig.Productivity.ShowBatteryAndNetworkAlerts)
            {
                ShowAppToast(title, body, icon, 3000);
            }
        });

        _clipboardMonitor.ExternalTextCopied += copiedText => disp.BeginInvoke(() =>
        {
            ShowClipboardQuickActionsOnAllMonitors(copiedText);
        });
    }

    private void ShowClipboardQuickActionsOnAllMonitors(string copiedText)
    {
        if (_coordinator.IsLocked || string.IsNullOrWhiteSpace(copiedText))
        {
            return;
        }

        var monitors = NativeMethods.GetAllDisplayMonitors();
        var activeDevices = monitors.Select(m => m.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (int i = _clipboardActionWindows.Count - 1; i >= 0; i--)
        {
            var win = _clipboardActionWindows[i];
            if (!activeDevices.Contains(win.TargetMonitorDeviceName))
            {
                _clipboardActionWindows.RemoveAt(i);
                win.Close();
            }
        }

        foreach (var mon in monitors)
        {
            var existing = _clipboardActionWindows.FirstOrDefault(w =>
                string.Equals(w.TargetMonitorDeviceName, mon.DeviceName, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new ClipboardQuickActionWindow(_clipboardMonitor, mon);
                existing.EditingStarted += activeEditor =>
                {
                    foreach (var other in _clipboardActionWindows)
                    {
                        if (!ReferenceEquals(other, activeEditor))
                        {
                            other.HideImmediately();
                        }
                    }
                };
                existing.DismissAllRequested += () =>
                {
                    foreach (var win in _clipboardActionWindows)
                    {
                        win.DismissAnimated();
                    }
                };
                existing.SavedToastRequested += msg => ShowAppToast("Clipboard", msg, "📋", 1800);
                _clipboardActionWindows.Add(existing);
            }
            else
            {
                existing.UpdateTargetMonitor(mon);
            }

            existing.PresentCopiedText(copiedText);
        }
    }

    public void HandleVolumeUpOverride() => _volBrightService.AdjustVolumeDelta(+2, triggerHud: true);

    public void HandleVolumeDownOverride() => _volBrightService.AdjustVolumeDelta(-2, triggerHud: true);

    public void HandleVolumeMuteOverride() => _volBrightService.ToggleMute(triggerHud: true);

    public void ToggleMicrophoneMute()
    {
        if (_coordinator.IsLocked)
        {
            return;
        }

        MicStateSnapshot mic = _volBrightService.ToggleMicMute();
        if (!mic.IsAvailable)
        {
            ShowAppToast("Không tìm thấy Microphone trên máy", null, "🎙️", 1900);
            return;
        }

        foreach (var island in _dynamicIslandWindows)
        {
            island.RefreshMicStatusUi();
        }
        ShowAppToast(
            mic.IsMuted ? "Đã TẮT tiếng Microphone" : "Đã BẬT lại Microphone",
            mic.IsMuted ? "Đèn báo 🎙️✕ đang hiện trên Dynamic Island" : "Microphone đang thu âm bình thường",
            "🎙️",
            1900);
    }

    public void CycleAudioOutputDevice()
    {
        if (_coordinator.IsLocked)
        {
            return;
        }

        var (switched, msg, _) = _volBrightService.CycleNextPlaybackEndpoint();
        foreach (var island in _dynamicIslandWindows)
        {
            island.RefreshAudioOutputButtonBadge();
        }
        ShowAppToast(
            switched ? "Đã chuyển đầu ra âm thanh" : "Thiết bị âm thanh",
            msg,
            "🎧",
            2200);
    }

    public async Task<(bool Success, string Message, bool WasCancelled)> ExportBackupDialogAsync(System.Windows.Window? owner = null)
    {
        if (_coordinator.IsLocked)
        {
            return (false, "Không thể xuất sao lưu khi đang khóa.", false);
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Xuất bản sao lưu Cấu hình & Mẫu gõ tắt InputGuard",
            FileName = $"InputGuard_Backup_{DateTime.Now:yyyyMMdd_HHmm}.json",
            Filter = "InputGuard Backup (*.json)|*.json",
            DefaultExt = ".json"
        };

        bool? chosen = owner is not null && owner.IsVisible ? dlg.ShowDialog(owner) : dlg.ShowDialog();
        if (chosen != true || string.IsNullOrWhiteSpace(dlg.FileName))
        {
            return (false, string.Empty, true);
        }

        try
        {
            var noteLoad = _noteStore.Load();
            StickyNoteState? noteState = noteLoad.Status == StoreLoadStatus.Found ? noteLoad.Value : null;

            string json = PortableBackupManager.CreateExportJson(
                _coordinator.CurrentConfig,
                _clipboardHistory.QuerySnippets(),
                _clipboardHistory.QueryEntries(),
                noteState);

            await File.WriteAllTextAsync(dlg.FileName, json);
            return (true, $"Đã xuất bản sao lưu an toàn ra {Path.GetFileName(dlg.FileName)}.", false);
        }
        catch (Exception ex)
        {
            return (false, $"Lỗi khi ghi file sao lưu: {ex.Message}", false);
        }
    }

    public async Task<(bool Success, string Message, bool WasCancelled)> ImportBackupDialogAsync(System.Windows.Window? owner = null)
    {
        if (_coordinator.IsLocked)
        {
            return (false, "Không thể khôi phục sao lưu khi đang khóa.", false);
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn file sao lưu InputGuard (.json)",
            Filter = "InputGuard Backup (*.json)|*.json",
            DefaultExt = ".json"
        };

        bool? chosen = owner is not null && owner.IsVisible ? dlg.ShowDialog(owner) : dlg.ShowDialog();
        if (chosen != true || string.IsNullOrWhiteSpace(dlg.FileName))
        {
            return (false, string.Empty, true);
        }

        string rawJson;
        try
        {
            var fileInfo = new FileInfo(dlg.FileName);
            if (!fileInfo.Exists || fileInfo.Length > PortableBackupManager.MaxBackupJsonChars)
            {
                return (false, "File sao lưu không tồn tại hoặc vượt quá dung lượng tối đa (4 MB).", false);
            }

            rawJson = await File.ReadAllTextAsync(dlg.FileName);
        }
        catch (Exception ex)
        {
            return (false, $"Không thể đọc file sao lưu: {ex.Message}", false);
        }

        ValidatedBackupImportPlan plan = PortableBackupManager.ValidateAndPrepareImport(rawJson, _coordinator.CurrentConfig);
        if (!plan.IsValid || plan.MergedConfig is null)
        {
            return (false, plan.ErrorMessage, false);
        }

        OperationResult cfgRes = await _coordinator.SaveConfigAsync(plan.MergedConfig);
        if (!cfgRes.Success)
        {
            return (false, cfgRes.Message, false);
        }

        var (importedSnippets, importedPinned) = await _clipboardHistory.ImportBackupItemsAsync(
            plan.Snippets,
            plan.PinnedEntries,
            plan.MergedConfig.Productivity.MaxClipboardItems);

        if (plan.StickyNote is not null)
        {
            await _noteStore.SaveAsync(plan.StickyNote);
            if (_stickyNoteWindow is not null)
            {
                _stickyNoteWindow.InitializeFromDisk();
            }
        }

        SyncWithAppState(isInitialLaunch: false);
        return (true, $"Đã khôi phục thành công cấu hình, {importedSnippets} mẫu gõ tắt & {importedPinned} mục ghim!", false);
    }

    public void ShowAppToast(string title, string? body = null, string icon = "✨", int durationMs = 2100)
    {
        if (!TryShowBriefToastOnAllIslands(title, body, icon, durationMs, recordInFeed: true))
        {
            string combined = string.IsNullOrWhiteSpace(body) ? title : $"{title} • {body}";
            _fallbackToastFactory().ShowBriefUnlockAnimation(combined, durationMs);
        }
    }

    public void SyncWithAppState(bool isInitialLaunch)
    {
        ProductivityConfig prod = _coordinator.CurrentConfig.Productivity;
        AppearanceConfig app = _coordinator.CurrentConfig.Appearance;

        ThemeManager.ApplyAppearance(app);

        if (isInitialLaunch)
        {
            _windowUtility.SetKeepAwake(prod.KeepSystemAwake);
            _manualNightFilterActive = prod.EnableNightWarmFilter;
        }

        _remoteServer.SyncWithConfig();
        _botApiServer.SyncWithConfig();
        _snippetExpander.RefreshCachedTriggersAndHookState();
        ApplyEffectiveNightFilterState();
        SyncAutomationTimerState();
        bool listenNotifs = !_coordinator.IsLocked && prod.Island.EnableDynamicIsland && prod.Island.InterceptSystemNotifications;
        _notificationListener.SyncRunningState(listenNotifs);
        _customPopupInterceptor.SyncRunningState(listenNotifs);

        if (_coordinator.IsLocked)
        {
            CloseRecorder();
            StopTimerAlarm(restoreResting: false);
            _widgetTelemetryTimer.Stop();
            HideAllProductivityOverlays();
            if (prod.Island.EnableDynamicIsland || _dynamicIslandWindows.Count > 0)
            {
                TransitionAllIslandsToRestingState(animatePop: false);
            }
            return;
        }

        if ((isInitialLaunch && _shouldRestoreStickyNoteOnStartup)
            || (_stickyNoteWindow is { ShouldRestoreVisibleOnStartup: true, IsVisible: false }))
        {
            _ = EnsureStickyNoteWindow().ShowNoteAsync();
        }

        if (app.EnableDesktopWidget)
        {
            EnsureDesktopWidgetWindow().PresentOrSync(app);
        }
        else if (_desktopWidgetWindow is not null)
        {
            _desktopWidgetWindow.HideWidget();
        }

        SyncWidgetTelemetryTimerState();

        if (prod.Island.EnableDynamicIsland)
        {
            RefreshIslandBadges();
            if (_alarmAutoStopUtc is not null)
            {
                BroadcastAlarmAlert(pulseVisual: false);
            }
            else
            {
                TransitionAllIslandsToRestingState(animatePop: false);
            }
        }
        else if (_dynamicIslandWindows.Count > 0)
        {
            TransitionAllIslandsToRestingState(animatePop: false);
        }
    }

    private void SyncWidgetTelemetryTimerState()
    {
        if (_coordinator.IsLocked)
        {
            _widgetTelemetryTimer.Stop();
            return;
        }

        AppearanceConfig app = ThemeManager.CurrentAppearance;
        bool needFastCpuRam = NeedsSystemMetrics(app);
        bool needClockOnly = app.EnableDesktopWidget || (_coordinator.CurrentConfig.Productivity.Island.EnableDynamicIsland
            && app.IslandWidgetMode is IslandIdleWidgetMode.DigitalClock or IslandIdleWidgetMode.ClockAndBattery);

        if (!needFastCpuRam && !needClockOnly)
        {
            _widgetTelemetryTimer.Stop();
            return;
        }

        _widgetTelemetryTimer.Interval = needFastCpuRam ? TimeSpan.FromSeconds(2.5) : TimeSpan.FromSeconds(15.0);
        RefreshWidgetAndIslandTelemetry();
        if (!_widgetTelemetryTimer.IsEnabled)
        {
            _widgetTelemetryTimer.Start();
        }
    }

    private bool NeedsSystemMetrics(AppearanceConfig app) =>
        (_coordinator.CurrentConfig.Productivity.Island.EnableDynamicIsland && app.IslandWidgetMode == IslandIdleWidgetMode.SystemCpuRam)
        || (app.EnableDesktopWidget && app.DesktopWidgetStyle is DesktopWidgetPreset.SystemPulse or DesktopWidgetPreset.BentoAllInOne);

    public void RefreshWidgetAndIslandTelemetry()
    {
        if (_coordinator.IsLocked) return;

        AppearanceConfig app = ThemeManager.CurrentAppearance;
        bool needBattery = app.EnableDesktopWidget || app.IslandWidgetMode == IslandIdleWidgetMode.ClockAndBattery;
        SystemHealthSnapshot snap = _telemetrySampler.Sample(NeedsSystemMetrics(app), needBattery);
        foreach (var island in _dynamicIslandWindows)
        {
            island.UpdateIdleWidgetTelemetry(snap);
        }
        if (_desktopWidgetWindow is { IsVisible: true })
        {
            _desktopWidgetWindow.RefreshClockText(FormatCurrentPomodoroBadge());
            _desktopWidgetWindow.UpdateSystemTelemetry(snap);
        }
    }

    public async Task CycleThemePresetAsync()
    {
        if (_coordinator.IsLocked) return;
        var cur = _coordinator.CurrentConfig.Appearance;
        int nextIdx = ((int)cur.Theme + 1) % ThemePaletteCatalog.AllThemes.Count;
        var updatedApp = cur with { Theme = (AppThemePreset)nextIdx };
        var res = await _coordinator.SaveConfigAsync(_coordinator.CurrentConfig with { Appearance = updatedApp });
        if (res.Success)
        {
            SyncWithAppState(isInitialLaunch: false);
            var def = ThemePaletteCatalog.GetTheme(updatedApp.Theme);
            ShowAppToast($"🎨 Chủ đề: {def.DisplayName}", def.Subtitle, "🎨", 2000);
        }
    }

    public async Task ToggleDesktopWidgetAsync()
    {
        if (_coordinator.IsLocked) return;
        var cur = _coordinator.CurrentConfig.Appearance;
        bool next = !cur.EnableDesktopWidget;
        var updatedApp = cur with { EnableDesktopWidget = next };
        var res = await _coordinator.SaveConfigAsync(_coordinator.CurrentConfig with { Appearance = updatedApp });
        if (res.Success)
        {
            SyncWithAppState(isInitialLaunch: false);
            ShowAppToast(next ? "Đã BẬT Widget màn hình nền" : "Đã ẩn Widget màn hình nền", null, "🧩", 1900);
        }
    }

    public async Task CycleDesktopWidgetStyleAsync()
    {
        if (_coordinator.IsLocked) return;
        var cur = _coordinator.CurrentConfig.Appearance;
        var nextStyle = (DesktopWidgetPreset)(((int)cur.DesktopWidgetStyle + 1) % 4);
        var updatedApp = cur with { EnableDesktopWidget = true, DesktopWidgetStyle = nextStyle };
        var res = await _coordinator.SaveConfigAsync(_coordinator.CurrentConfig with { Appearance = updatedApp });
        if (res.Success)
        {
            SyncWithAppState(isInitialLaunch: false);
        }
    }

    private async Task SaveDesktopWidgetPositionAsync(double leftDip, double topDip)
    {
        if (_coordinator.IsLocked) return;
        var updatedApp = _coordinator.CurrentConfig.Appearance with
        {
            DesktopWidgetLeftDip = Math.Round(leftDip, 1),
            DesktopWidgetTopDip = Math.Round(topDip, 1)
        };
        await _coordinator.SaveConfigAsync(_coordinator.CurrentConfig with { Appearance = updatedApp });
    }

    private void SyncAutomationTimerState()
    {
        ProductivityConfig prod = _coordinator.CurrentConfig.Productivity;
        bool needTimer = !_coordinator.IsLocked && (prod.AutoLockIdleMinutes > 0 || prod.AutoScheduleNightFilter);
        if (needTimer)
        {
            if (!_smartAutomationTimer.IsEnabled)
            {
                _warnedIdleAutoLockSoon = false;
                _smartAutomationTimer.Start();
            }
        }
        else
        {
            _smartAutomationTimer.Stop();
            _warnedIdleAutoLockSoon = false;
        }
    }

    private async void OnSmartAutomationTick(object? sender, EventArgs e)
    {
        if (_coordinator.IsLocked)
        {
            _smartAutomationTimer.Stop();
            return;
        }

        ProductivityConfig prod = _coordinator.CurrentConfig.Productivity;

        if (prod.AutoScheduleNightFilter)
        {
            ApplyEffectiveNightFilterState();
        }

        if (prod.AutoLockIdleMinutes > 0 && !_windowUtility.IsKeepAwakeActive)
        {
            double idleSec = WindowUtilityService.GetUserIdleSeconds();
            double thresholdSec = prod.AutoLockIdleMinutes * 60.0;

            if (idleSec >= thresholdSec)
            {
                _warnedIdleAutoLockSoon = false;
                await _lockNowCallback();
            }
            else if (thresholdSec - idleSec <= 12.0 && !_warnedIdleAutoLockSoon)
            {
                _warnedIdleAutoLockSoon = true;
                ShowAppToast("Sắp tự động khóa thao tác", "Cử động chuột hoặc bấm phím để tiếp tục làm việc", "🔒", 3500);
            }
            else if (thresholdSec - idleSec > 15.0)
            {
                _warnedIdleAutoLockSoon = false;
            }
        }
    }

    public void HideAllProductivityOverlays()
    {
        if (_commandPaletteWindow is { IsVisible: true }) WindowMotionHelper.HideImmediatelyCancellingMotion(_commandPaletteWindow);
        if (_clipboardHubWindow is { IsVisible: true }) WindowMotionHelper.HideImmediatelyCancellingMotion(_clipboardHubWindow);
        if (_captureOverlayWindow is { IsVisible: true }) _captureOverlayWindow.CancelAndHide();
        if (_annotateWindow is { IsVisible: true }) WindowMotionHelper.HideImmediatelyCancellingMotion(_annotateWindow);
        if (_ocrResultWindow is { IsVisible: true }) WindowMotionHelper.HideImmediatelyCancellingMotion(_ocrResultWindow);
        if (_privacyCurtainWindow is { IsVisible: true }) _privacyCurtainWindow.HideCurtain(immediate: true);
        if (_mediaControlPopupWindow is { IsVisible: true })
        {
            _mediaControlPopupWindow.StopTimers();
            WindowMotionHelper.HideImmediatelyCancellingMotion(_mediaControlPopupWindow);
        }
        if (_qrToolWindow is { IsVisible: true }) WindowMotionHelper.HideImmediatelyCancellingMotion(_qrToolWindow);
        foreach (var clipWin in _clipboardActionWindows)
        {
            clipWin.HideImmediately();
        }
        _desktopWidgetWindow?.HideWidget();
        _stickyNoteWindow?.HideTemporarilyForLock();
    }

    public void OpenMediaControlPopup()
    {
        if (_coordinator.IsLocked) return;

        var popup = EnsureMediaControlPopupWindow();
        if (popup.IsVisible)
        {
            popup.DismissAnimated();
            return;
        }

        popup.PresentPopup();
    }

    public void OpenCommandPalette()
    {
        if (_coordinator.IsLocked) return;

        var palette = EnsureCommandPaletteWindow();
        if (palette.IsVisible)
        {
            palette.DismissAnimated();
            return;
        }

        nint prevFg = NativeMethods.GetForegroundWindow();
        palette.PresentPalette(prevFg);
    }

    public void OpenClipboardHub(bool snippetsTab = false)
    {
        if (_coordinator.IsLocked) return;

        var hub = EnsureClipboardHubWindow();
        if (hub.IsVisible)
        {
            hub.DismissAnimated();
            return;
        }

        nint prevFg = NativeMethods.GetForegroundWindow();
        hub.PresentHub(prevFg, snippetsTab);
    }

    public void OpenRecorder(string source)
    {
        if (_coordinator.IsLocked) return;
        if (_recorder == null)
        {
            _recorder = new RecorderWindow(EnsureCaptureOverlayWindow, () => _coordinator.IsLocked);
            _recorder.Closed += (_, _) => _recorder = null;
        }
        _recorder.Present(source);
    }

    private void CloseRecorder()
    {
        _recorder?.StopAndClose();
    }

    public void BeginScreenshotAnnotateCapture()
    {
        if (_coordinator.IsLocked) return;
        if (_commandPaletteWindow is { IsVisible: true }) _commandPaletteWindow.Hide();

        if (!EnsureCaptureOverlayWindow().BeginCapture(CaptureOverlayMode.ScreenshotAnnotate))
        {
            ShowAppToast("Không thể chụp vùng màn hình lúc này", null, "⚠️", 1800);
        }
    }

    public void BeginScreenOcrCapture()
    {
        if (_coordinator.IsLocked) return;

        _captureTargetWindowBeforeOverlay = WindowUtilityService.NormalizeTargetUserWindow(NativeMethods.GetForegroundWindow());
        if (_commandPaletteWindow is { IsVisible: true }) _commandPaletteWindow.Hide();

        if (!EnsureCaptureOverlayWindow().BeginCapture(CaptureOverlayMode.OcrRegion))
        {
            ShowAppToast("Không thể chụp màn hình lúc này", null, "⚠️", 1800);
        }
    }

    public void BeginQrScreenScan()
    {
        if (_coordinator.IsLocked) return;

        if (_commandPaletteWindow is { IsVisible: true }) _commandPaletteWindow.Hide();
        if (_qrToolWindow is { IsVisible: true }) _qrToolWindow.Hide();

        if (!EnsureCaptureOverlayWindow().BeginCapture(CaptureOverlayMode.QrScan))
        {
            ShowAppToast("Không thể mở quét mã QR lúc này", null, "⚠️", 1800);
        }
    }

    public void OpenQrGenerator(string? initialText = null)
    {
        if (_coordinator.IsLocked) return;
        if (_commandPaletteWindow is { IsVisible: true }) _commandPaletteWindow.Hide();

        EnsureQrToolWindow().PresentGenerator(initialText);
    }

    public void BeginColorPickerCapture()
    {
        if (_coordinator.IsLocked) return;
        if (_commandPaletteWindow is { IsVisible: true }) _commandPaletteWindow.Hide();

        if (!EnsureCaptureOverlayWindow().BeginCapture(CaptureOverlayMode.ColorPicker))
        {
            ShowAppToast("Không thể mở kính lúp hút màu lúc này", null, "⚠️", 1800);
        }
    }

    public void SnapActiveWindow(WindowSnapPreset preset, nint explicitHwnd = 0)
    {
        if (_coordinator.IsLocked) return;

        nint target = explicitHwnd != 0 ? explicitHwnd : NativeMethods.GetForegroundWindow();
        var (ok, title) = _windowUtility.SnapWindow(target, preset);
        if (!ok)
        {
            ShowAppToast("Hãy chọn 1 cửa sổ ứng dụng trước khi chia bố cục", null, "🪟", 1700);
            return;
        }

        string label = preset switch
        {
            WindowSnapPreset.LeftHalf => "Chia 1/2 Trái",
            WindowSnapPreset.RightHalf => "Chia 1/2 Phải",
            WindowSnapPreset.LeftThird => "Chia 1/3 Trái",
            WindowSnapPreset.CenterThird => "Chia 1/3 Giữa",
            WindowSnapPreset.RightThird => "Chia 1/3 Phải",
            _ => "Căn giữa 78%"
        };

        string shortTitle = title.Length > 28 ? title[..28] + "…" : title;
        ShowAppToast(label, shortTitle, "🪟", 1500);
    }

    public void TogglePrivacyCurtain()
    {
        if (_coordinator.IsLocked) return;

        if (_privacyCurtainWindow is { IsVisible: true })
        {
            _privacyCurtainWindow.HideCurtain();
            return;
        }

        var prod = _coordinator.CurrentConfig.Productivity;
        if (prod.MuteAudioDuringPrivacyCurtain && !_volBrightService.CurrentVolume.IsMuted)
        {
            _volBrightService.ToggleMute(triggerHud: false);
            _mutedByPrivacyCurtain = true;
        }

        EnsurePrivacyCurtainWindow().ShowCurtain(prod.PrivacyCurtainHotkey.ToDisplayString());
    }

    private void OnPrivacyCurtainDismissed()
    {
        if (_mutedByPrivacyCurtain && _volBrightService.CurrentVolume.IsMuted)
        {
            _volBrightService.ToggleMute(triggerHud: false);
        }

        _mutedByPrivacyCurtain = false;
    }

    public void ToggleNightWarmFilter()
    {
        bool currentlyVisible = _nightLightWindow is { IsVisible: true };
        _manualNightFilterActive = !currentlyVisible;
        int strength = _coordinator.CurrentConfig.Productivity.NightWarmStrengthPercent;
        EnsureNightLightWindow().ApplyFilter(_manualNightFilterActive, strength);
        RefreshIslandBadges();
        ShowAppToast(
            _manualNightFilterActive ? $"Đã BẬT lọc ánh sáng xanh ({strength}%)" : "Đã tắt lọc ánh sáng xanh",
            _manualNightFilterActive ? "Màn hình dịu ấm bảo vệ mắt ban đêm" : null,
            "🌙",
            1900);
    }

    private void ApplyEffectiveNightFilterState()
    {
        ProductivityConfig prod = _coordinator.CurrentConfig.Productivity;
        bool scheduledNow = prod.AutoScheduleNightFilter
            && WindowLayoutCalculator.IsWithinNightSchedule(TimeOnly.FromDateTime(DateTime.Now));
        bool effective = _manualNightFilterActive || prod.EnableNightWarmFilter || scheduledNow;

        if (!effective && _nightLightWindow is null)
        {
            return; // Avoid allocating NightLightWindow when inactive
        }

        EnsureNightLightWindow().ApplyFilter(effective, prod.NightWarmStrengthPercent);
    }

    public void ToggleActiveWindowTopmost(nint explicitHwnd = 0)
    {
        if (_coordinator.IsLocked) return;

        nint target = explicitHwnd != 0 ? explicitHwnd : NativeMethods.GetForegroundWindow();
        var (ok, isTopmost, title) = _windowUtility.ToggleTopmost(target);
        if (!ok)
        {
            ShowAppToast("Hãy chọn 1 cửa sổ ứng dụng trước khi ghim nổi", null, "📌", 1800);
            return;
        }

        string shortTitle = title.Length > 34 ? title[..34] + "…" : title;
        ShowAppToast(
            isTopmost ? "Đã ghim nổi trên cùng" : "Đã bỏ ghim nổi",
            shortTitle,
            "📌",
            1900);
    }

    public void ApplyWindowOpacity(nint targetHwnd, int percent)
    {
        if (_coordinator.IsLocked) return;

        var (ok, title) = _windowUtility.SetWindowOpacityPercent(targetHwnd, percent);
        if (!ok)
        {
            ShowAppToast("Không tìm thấy cửa sổ mục tiêu", null, "🌗", 1800);
            return;
        }

        string shortTitle = title.Length > 30 ? title[..30] + "…" : title;
        ShowAppToast($"Độ rõ cửa sổ: {percent}%", shortTitle, "🌗", 1700);
    }

    public void ToggleKeepAwake()
    {
        bool next = !_windowUtility.IsKeepAwakeActive;
        _windowUtility.SetKeepAwake(next);
        RefreshIslandBadges();
        ShowAppToast(
            next ? "Đã BẬT chống ngủ màn hình" : "Đã tắt chống ngủ màn hình",
            next ? "Máy tính sẽ luôn sáng màn hình" : null,
            "☕",
            1900);
    }

    public async Task ToggleStickyNoteAsync()
    {
        if (_coordinator.IsLocked) return;

        var noteWin = EnsureStickyNoteWindow();
        if (noteWin.IsVisible)
        {
            await noteWin.HideNoteAsync(persistVisibility: true);
        }
        else
        {
            await noteWin.ShowNoteAsync();
        }
    }

    public void StartCustomCountdown(TimeSpan duration, string label)
    {
        if (_coordinator.IsLocked || duration <= TimeSpan.Zero)
        {
            return;
        }

        StopTimerAlarm(restoreResting: false);
        _activeTimerLabel = string.IsNullOrWhiteSpace(label) ? "Hẹn giờ" : label.Trim();
        _pomodoroEndsAtUtc = DateTimeOffset.UtcNow.Add(duration);
        _pomodoroTimer.Start();
        RefreshIslandBadges();

        string formatted = duration.TotalHours >= 1.0
            ? $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{(int)duration.TotalMinutes:00}:{duration.Seconds:00}";

        ShowAppToast($"⏱️ Đếm ngược {formatted}", _activeTimerLabel, "⏱️", 2300);
    }

    public void TogglePomodoroTimer()
    {
        if (_alarmAutoStopUtc is not null)
        {
            DismissActiveTimerAlarm();
            return;
        }

        if (_pomodoroEndsAtUtc is not null)
        {
            string stoppedName = _activeTimerLabel;
            _pomodoroEndsAtUtc = null;
            _pomodoroTimer.Stop();
            RefreshIslandBadges();
            ShowAppToast($"Đã dừng đồng hồ ({stoppedName})", null, "⏱️", 1800);
            return;
        }

        int mins = Math.Clamp(_coordinator.CurrentConfig.Productivity.PomodoroFocusMinutes, 1, 180);
        StartCustomCountdown(TimeSpan.FromMinutes(mins), "Pomodoro tập trung");
    }

    public static void OpenWindowsFocusAssistSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:quiethours") { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell URI errors
        }
    }

    public void SendFocusModeNotificationProbe()
    {
        if (_coordinator.IsLocked) return;

        _notificationListener.SyncRunningState(shouldListen: true);
        _customPopupInterceptor.SyncRunningState(shouldListen: true);
        bool focusOn = UserNotificationListenerService.IsWindowsFocusAssistActive();
        string detail = focusOn
            ? "Focus Assist đang BẬT — thông báo vẫn hiển thị mượt trên Dynamic Island!"
            : "Đã bắt thông báo hệ thống Windows trực tiếp lên Dynamic Island!";

        if (!UserNotificationListenerService.TrySendDiagnosticSystemToast("Kiểm tra Chế độ Tập trung", detail))
        {
            ShowAppToast("🔔 Kiểm tra Chế độ Tập trung", detail, "🔔", 3400);
        }
    }

    /// <summary>
    /// Simulates realistic multi-app notifications across Browser Web Push, Messenger/FMess, Telegram, and Zalo
    /// so the user can verify both WPN database interception (during Focus Assist) and sequential Island queueing.
    /// </summary>
    public async Task SimulateMultiAppNotificationsAsync()
    {
        if (_coordinator.IsLocked) return;

        _notificationListener.SyncRunningState(shouldListen: true);
        _customPopupInterceptor.SyncRunningState(shouldListen: true);

        (string? PreferredAumid, string FallbackAppName, string Title, string Body)[] probes =
        [
            ("MSEdge", "Microsoft Edge", "Facebook • Tin nhắn mới", "Bạn có 1 bình luận và tin nhắn mới trên trình duyệt"),
            ("io.github.toanbku.fmess", "Messenger (FMess)", "Nguyễn Minh Anh", "Chiều nay 16h30 mình họp nhanh trên dự án nhé!"),
            (null, "Zalo", "Zalo • Nhóm Dự Án (2)", "Đã gửi 2 tài liệu PDF báo cáo tháng 11/2026"),
            ("Chrome", "Google Chrome", "Gmail • Báo cáo hệ thống", "Build CI/CD Release v2.4 đã hoàn tất 100%")
        ];

        foreach (var (aumid, fallbackApp, title, body) in probes)
        {
            if (_coordinator.IsLocked) break;

            bool sentViaOsWpn = aumid is not null
                && UserNotificationListenerService.TrySendDiagnosticSystemToast(title, body, aumid);

            if (!sentViaOsWpn)
            {
                if (_notificationFeed.TryAccept(fallbackApp, title, body, out var accepted) && accepted is not null)
                {
                    foreach (var island in EnsureIslandWindows())
                    {
                        island.ShowNotificationItem(accepted);
                    }
                }
            }

            await Task.Delay(320);
        }
    }

    public Task<(bool Success, string Message)> DownloadVietnameseOcrPackAsync(Action<string>? onProgress = null) =>
        _ocrService.Addons.DownloadAndInstallPackAsync("vie", onProgress);

    public Task<(bool Success, string Message)> DownloadMultiLangOcrBundleAsync(Action<string>? onProgress = null) =>
        _ocrService.Addons.DownloadAndInstallPackBundleAsync(["vie", "chi_sim"], onProgress);

    private string? FormatCurrentPomodoroBadge()
    {
        if (_pomodoroEndsAtUtc is { } endUtc)
        {
            TimeSpan rem = endUtc - DateTimeOffset.UtcNow;
            if (rem > TimeSpan.Zero)
            {
                return rem.TotalHours >= 1.0
                    ? $"{(int)rem.TotalHours:00}:{rem.Minutes:00}:{rem.Seconds:00}"
                    : $"{(int)rem.TotalMinutes:00}:{rem.Seconds:00}";
            }
        }

        return null;
    }

    private void RefreshIslandBadges()
    {
        string? pomoText = FormatCurrentPomodoroBadge();
        _desktopWidgetWindow?.RefreshClockText(pomoText);

        if (_dynamicIslandWindows.Count == 0 && !_coordinator.CurrentConfig.Productivity.Island.EnableDynamicIsland)
        {
            return;
        }

        bool nightVisible = _nightLightWindow is { IsVisible: true };
        foreach (var island in EnsureIslandWindows())
        {
            island.UpdateExternalBadges(_windowUtility.IsKeepAwakeActive, nightVisible, pomoText);
        }
    }

    private void OnPomodoroTick(object? sender, EventArgs e)
    {
        if (_pomodoroEndsAtUtc is not { } endUtc)
        {
            _pomodoroTimer.Stop();
            RefreshIslandBadges();
            return;
        }

        if (DateTimeOffset.UtcNow >= endUtc)
        {
            string finishedLabel = _activeTimerLabel;
            _pomodoroEndsAtUtc = null;
            _pomodoroTimer.Stop();
            RefreshIslandBadges();
            if (!_coordinator.IsLocked)
            {
                StartTimerAlarm(finishedLabel);
            }
            return;
        }

        RefreshIslandBadges();
    }

    private void StartTimerAlarm(string label)
    {
        _ringingAlarmLabel = string.IsNullOrWhiteSpace(label) ? "Hẹn giờ" : label.Trim();
        _alarmAutoStopUtc = DateTimeOffset.UtcNow.AddMinutes(ProductivityConfig.MaxTimerAlarmRingMinutes);
        _alarmTickCounter = 0;

        _notificationFeed.TryAccept(
            "InputGuard",
            $"⏰ Hết giờ: {_ringingAlarmLabel}",
            "Báo thức đang reo trên Dynamic Island",
            out _);

        System.Media.SystemSounds.Exclamation.Play();
        if (!BroadcastAlarmAlert(pulseVisual: true))
        {
            _fallbackToastFactory().ShowBriefUnlockAnimation($"⏰ Hết giờ: {_ringingAlarmLabel}!", 4200);
        }

        _alarmRingTimer.Start();
    }

    private void OnAlarmRingTick(object? sender, EventArgs e)
    {
        if (_coordinator.IsLocked || _alarmAutoStopUtc is not { } stopUtc)
        {
            StopTimerAlarm(restoreResting: true);
            return;
        }

        TimeSpan remaining = stopUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            StopTimerAlarm(restoreResting: true);
            return;
        }

        _alarmTickCounter++;
        bool pulse = (_alarmTickCounter % 4) == 0;
        if (pulse)
        {
            System.Media.SystemSounds.Exclamation.Play();
        }

        BroadcastAlarmAlert(pulseVisual: pulse);
    }

    private bool BroadcastAlarmAlert(bool pulseVisual)
    {
        if (_alarmAutoStopUtc is not { } stopUtc)
        {
            return false;
        }

        TimeSpan remaining = stopUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return false;
        }

        var islands = EnsureIslandWindows();
        if (islands.Count == 0)
        {
            return false;
        }

        int snoozeMins = Math.Clamp(_coordinator.CurrentConfig.Productivity.TimerAlarmSnoozeMinutes, 1, 60);
        string label = _ringingAlarmLabel ?? _activeTimerLabel;
        foreach (var island in islands)
        {
            island.ShowAlarmAlert(label, snoozeMins, remaining, pulseVisual);
        }

        return true;
    }

    public void DismissActiveTimerAlarm()
    {
        StopTimerAlarm(restoreResting: true);
    }

    public void SnoozeActiveTimerAlarm()
    {
        string label = _ringingAlarmLabel ?? _activeTimerLabel;
        StopTimerAlarm(restoreResting: false);
        if (_coordinator.IsLocked)
        {
            return;
        }

        int snoozeMins = Math.Clamp(_coordinator.CurrentConfig.Productivity.TimerAlarmSnoozeMinutes, 1, 60);
        StartCustomCountdown(TimeSpan.FromMinutes(snoozeMins), label);
    }

    private void StopTimerAlarm(bool restoreResting)
    {
        bool wasActive = _alarmAutoStopUtc is not null || _alarmRingTimer.IsEnabled;
        _alarmRingTimer.Stop();
        _alarmAutoStopUtc = null;
        _ringingAlarmLabel = null;
        _alarmTickCounter = 0;

        if (wasActive && restoreResting)
        {
            foreach (var island in _dynamicIslandWindows)
            {
                island.DismissAlarmAlert();
            }
        }
    }

    private void OnAnnotateRegionCaptured(Bitmap croppedBitmap)
    {
        if (_coordinator.IsLocked)
        {
            croppedBitmap.Dispose();
            return;
        }

        EnsureAnnotateWindow().LoadCapturedBitmap(croppedBitmap);
    }

    private async void OnOcrRegionCaptured(OcrCapturedRegion captured)
    {
        using (captured.Bitmap)
        {
            if (_coordinator.IsLocked)
            {
                return;
            }

            string prefLang = _coordinator.CurrentConfig.Productivity.PreferredOcrLanguageTag;
            OcrRecognitionOutcome outcome = await _ocrService.RecognizeBitmapAsync(captured.Bitmap, prefLang);

            if (!outcome.Success)
            {
                ShowAppToast("Nhận diện OCR", outcome.DiagnosticMessage, "🔍", 2600);
                return;
            }

            await _clipboardMonitor.CopyTextToClipboardAsync(outcome.Text, recordInHistory: true, sourceTag: "OCR");
            EnsureOcrResultWindow().PresentResult(
                outcome.Text,
                outcome.DiagnosticMessage,
                _captureTargetWindowBeforeOverlay,
                captured,
                prefLang);
        }
    }

    private async void OnQrRegionCaptured(OcrCapturedRegion captured)
    {
        using (captured.Bitmap)
        {
            if (_coordinator.IsLocked)
            {
                return;
            }

            IReadOnlyList<QrDecodedResult> decoded = Array.Empty<QrDecodedResult>();
            try
            {
                var bmp = captured.Bitmap;
                int w = bmp.Width;
                int h = bmp.Height;
                var rect = new System.Drawing.Rectangle(0, 0, w, h);
                var bmpData = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                int stride = bmpData.Stride;
                byte[] bytes = new byte[stride * h];
                try
                {
                    System.Runtime.InteropServices.Marshal.Copy(bmpData.Scan0, bytes, 0, bytes.Length);
                }
                finally
                {
                    bmp.UnlockBits(bmpData);
                }

                decoded = await Task.Run(() => QrCodeDecoder.DecodeFromBgra32(bytes, w, h, stride));
            }
            catch
            {
                decoded = Array.Empty<QrDecodedResult>();
            }

            if (_coordinator.IsLocked)
            {
                return;
            }

            EnsureQrToolWindow().PresentScanResults(decoded, wasScanAttempted: true);
        }
    }

    private async void OnColorPicked(PickedColorResult picked, bool useRgbCss)
    {
        if (_coordinator.IsLocked)
        {
            return;
        }

        string valueToCopy = useRgbCss ? picked.RgbCss : picked.Hex;
        await _clipboardMonitor.CopyTextToClipboardAsync(valueToCopy, recordInHistory: true, sourceTag: "Color");
        ShowAppToast($"Đã chép mã màu {valueToCopy}", picked.RgbCss, "🎨", 2200);
    }

    private IReadOnlyList<PaletteCommandItem> BuildPaletteCommands(nint targetWindowHwnd)
    {
        ProductivityConfig prod = _coordinator.CurrentConfig.Productivity;
        string winTitle = targetWindowHwnd != 0 ? WindowUtilityService.GetWindowTitle(targetWindowHwnd) : "cửa sổ đang mở";
        if (winTitle.Length > 32) winTitle = winTitle[..32] + "…";

        string awakeTitle = _windowUtility.IsKeepAwakeActive
            ? "Tắt chống ngủ máy tính (Keep Awake đang BẬT)"
            : "Bật chống ngủ máy tính (Keep Awake / Caffeine)";

        bool nightActive = _nightLightWindow is { IsVisible: true };
        string nightTitle = nightActive
            ? "Tắt lọc ánh sáng xanh Bảo vệ mắt ban đêm"
            : $"Bật lọc ánh sáng xanh Bảo vệ mắt ({prod.NightWarmStrengthPercent}%)";

        var mic = _volBrightService.CurrentMic;
        string micTitle = mic is { IsAvailable: true, IsMuted: true }
            ? "Bật lại Microphone toàn hệ thống (Đang TẮT tiếng 🎙️✕)"
            : "Tắt tiếng Microphone toàn hệ thống (Zoom, Meet, Discord, Zalo...)";

        string pomoTitle = _pomodoroEndsAtUtc is { } endUtc
            ? $"Dừng đồng hồ {_activeTimerLabel} (còn {Math.Max(1, (int)Math.Ceiling((endUtc - DateTimeOffset.UtcNow).TotalMinutes))} phút)"
            : $"Bắt đầu đồng hồ tập trung Pomodoro ({prod.PomodoroFocusMinutes} phút)";

        bool noteVisible = _stickyNoteWindow is { IsVisible: true };

        return new List<PaletteCommandItem>
        {
            new("island", "🏝️", "Mở rộng Dynamic Island & Khay File tạm", "Bung bảng điều khiển Nhạc, Âm lượng, Mic, Độ sáng & Khay kéo thả file", "Island", "dynamic island nhac am luong do sang file drop", () => { ExpandIslandOnActiveMonitor(); return Task.CompletedTask; }),
            new("theme_cycle", "🎨", $"Đổi nhanh Chủ đề màu kế tiếp (Đang dùng: {ThemeManager.CurrentTheme.DisplayName})", "Xoay vòng qua 8 chủ đề kính Sáng/Tối: Sapphire, Cyber Violet, Emerald, Rose, Amber, Ruby, Frost, Pearl", "Theme", "theme mau chu de giao dien dark light", CycleThemePresetAsync),
            new("widget_toggle", "🧩", _coordinator.CurrentConfig.Appearance.EnableDesktopWidget ? "Ẩn Widget Liquid Glass trên màn hình nền" : "Bật Widget Liquid Glass trên màn hình nền (Đồng hồ, CPU/RAM, Đĩa nhạc)", "Tiện ích nổi trên Desktop với 4 kiểu bố cục Bento / StandBy / Vinyl / System", "Widget", "widget dong ho cpu ram bento desktop", ToggleDesktopWidgetAsync),
            new("widget_style", "✦", "Đổi kiểu bố cục Widget màn hình nền (StandBy / System / Vinyl / Bento)", "Chuyển đổi nhanh giữa 4 phong cách hiển thị Widget trên mặt bàn", "Style", "widget style layout kieu bo cuc vinyl clock", CycleDesktopWidgetStyleAsync),
            new("audio_switch", "🎧", "Chuyển đổi nhanh Loa ngoài ↔ Tai nghe", "Đổi thiết bị phát âm thanh mặc định của Windows chỉ với 1 chạm", "Audio Out", "audio speaker headphone loa tai nghe bluetooth doi loa", () => { CycleAudioOutputDevice(); return Task.CompletedTask; }),
            new("mic_mute", "🎙️", micTitle, "Khóa/mở thu âm toàn cục kèm đèn báo 🎙️✕ trên Dynamic Island", prod.MicMuteHotkey.ToDisplayString(), "mic microphone mute tat mic hop online zoom meet", () => { ToggleMicrophoneMute(); return Task.CompletedTask; }),
            new("record", "⏺", "Quay cửa sổ ứng dụng & ghi âm", "Chọn cửa sổ đang mở, vùng quay hoặc mic", "Ứng dụng", "quay app ghi am cua so mic record capture video audio", () => { OpenRecorder("window"); return Task.CompletedTask; }),
            new("record_display", "⏺", "Quay toàn màn hình", "Chọn màn hình và thu tiếng hệ thống hoặc mic", "Màn hình", "quay man hinh record monitor desktop fullscreen", () => { OpenRecorder("monitor"); return Task.CompletedTask; }),
            new("record_audio", "🎙", "Chỉ ghi âm", "Chọn tiếng ứng dụng, loa hoặc micro", "Âm thanh", "ghi am mic record audio", () => { OpenRecorder("audio"); return Task.CompletedTask; }),
            new("snap_shot", "📸", "Chụp màn hình Đánh dấu & Che mờ nhạy cảm", "Vẽ mũi tên, khung chữ nhật, bút dạ quang hoặc Pixelate che mật khẩu", prod.ScreenshotAnnotateHotkey.ToDisplayString(), "screenshot annotate chup man hinh ve mui ten che mo blur", () => { BeginScreenshotAnnotateCapture(); return Task.CompletedTask; }),
            new("ocr", "🔍", "Chụp vùng màn hình đọc chữ OCR", "Khoanh vùng bất kỳ trên màn hình để lấy văn bản vào Clipboard", prod.ScreenOcrHotkey.ToDisplayString(), "ocr text chu chup anh scan", () => { BeginScreenOcrCapture(); return Task.CompletedTask; }),
            new("qr_scan", "📷", "Quét mã QR trên màn hình (Kéo vùng / Chọn cửa sổ)", "Kéo chọn vùng hoặc click vào cửa sổ/tab chứa mã QR để Copy hoặc Mở link", "QR Scan", "qr quet ma scan barcode link copy mo", () => { BeginQrScreenScan(); return Task.CompletedTask; }),
            new("qr_gen", "📲", "Tạo mã QR từ văn bản / đường dẫn", "Nhập text hoặc URL để tạo mã QR, sao chép ảnh hoặc lưu file PNG", "QR Gen", "qr tao ma generate text url png", () => { OpenQrGenerator(); return Task.CompletedTask; }),
            new("color", "🎨", "Hút mã màu màn hình (Color Picker)", "Kính lúp phóng đại 9×9 pixel, lấy nhanh #HEX hoặc rgb()", prod.ColorPickerHotkey.ToDisplayString(), "color picker mau hex rgb", () => { BeginColorPickerCapture(); return Task.CompletedTask; }),
            new("privacy", "🛡️", "Che mờ màn hình riêng tư (Privacy Shield / Boss Key)", "Phủ kính mờ toàn màn hình & tạm tắt tiếng khi có người lại gần", prod.PrivacyCurtainHotkey.ToDisplayString(), "privacy blur boss key che man hinh rieng tu", () => { TogglePrivacyCurtain(); return Task.CompletedTask; }),
            new("snap_left", "◧", $"Chia cửa sổ 1/2 Trái ({winTitle})", "Căn sát mép trái màn hình chuẩn từng pixel (bù viền bóng DWM)", prod.SnapLeftHotkey.ToDisplayString(), "snap left chia trai 1/2 window", () => { SnapActiveWindow(WindowSnapPreset.LeftHalf, targetWindowHwnd); return Task.CompletedTask; }),
            new("snap_right", "◨", $"Chia cửa sổ 1/2 Phải ({winTitle})", "Căn sát mép phải màn hình chuẩn từng pixel", prod.SnapRightHotkey.ToDisplayString(), "snap right chia phai 1/2 window", () => { SnapActiveWindow(WindowSnapPreset.RightHalf, targetWindowHwnd); return Task.CompletedTask; }),
            new("snap_center", "▣", $"Căn giữa cửa sổ 78% tập trung ({winTitle})", "Đặt cửa sổ ngay chính giữa màn hình với tỷ lệ vàng dễ đọc", prod.SnapCenterHotkey.ToDisplayString(), "snap center can giua cua so 75 78", () => { SnapActiveWindow(WindowSnapPreset.Center78, targetWindowHwnd); return Task.CompletedTask; }),
            new("snap_t1", "◫", $"Chia cửa sổ 1/3 Trái ({winTitle})", "Bố cục 3 cột cho màn hình rộng", "1/3 Trái", "snap third 1/3 trai", () => { SnapActiveWindow(WindowSnapPreset.LeftThird, targetWindowHwnd); return Task.CompletedTask; }),
            new("snap_t2", "◫", $"Chia cửa sổ 1/3 Giữa ({winTitle})", "Bố cục 3 cột cho màn hình rộng", "1/3 Giữa", "snap third 1/3 giua", () => { SnapActiveWindow(WindowSnapPreset.CenterThird, targetWindowHwnd); return Task.CompletedTask; }),
            new("snap_t3", "◫", $"Chia cửa sổ 1/3 Phải ({winTitle})", "Bố cục 3 cột cho màn hình rộng", "1/3 Phải", "snap third 1/3 phai", () => { SnapActiveWindow(WindowSnapPreset.RightThird, targetWindowHwnd); return Task.CompletedTask; }),
            new("night", "🌙", nightTitle, "Giảm ánh sáng xanh gây mỏi mắt với lớp phủ siêu nhẹ 0% GPU", "Eye Care", "night light blue filter loc anh sang xanh bao ve mat dem", () => { ToggleNightWarmFilter(); return Task.CompletedTask; }),
            new("clip", "📋", "Mở Lịch sử Clipboard & Mẫu Gõ tắt", "Tìm lại văn bản đã copy, ghim mục quan trọng và dán tự động", prod.ClipboardHubHotkey.ToDisplayString(), "clipboard copy paste lich su snippet go tat", () => { OpenClipboardHub(false); return Task.CompletedTask; }),
            new("snippets", "⚡", "Quản lý Mẫu Gõ tắt tự bung (Text Expander)", "Tạo từ khóa (/mail, /stk, /sdt...) gõ ở đâu tự bung ở đó", "Snippets", "snippet go tat mau template expander", () => { OpenClipboardHub(true); return Task.CompletedTask; }),
            new("pin_top", "📌", $"Ghim / Bỏ ghim nổi trên cùng ({winTitle})", "Giữ cửa sổ luôn hiển thị phía trên mọi ứng dụng khác", prod.PinWindowTopmostHotkey.ToDisplayString(), "pin topmost ghim cua so tren cung", () => { ToggleActiveWindowTopmost(targetWindowHwnd); return Task.CompletedTask; }),
            new("note", "📝", noteVisible ? "Ẩn Ghi chú nổi Liquid Glass" : "Mở Ghi chú nổi Liquid Glass (Sticky Note)", "Nháp nhanh mã số, ý tưởng, việc cần làm ngay trên màn hình", "Note", "note ghi chu nhap sticky", ToggleStickyNoteAsync),
            new("awake", "☕", awakeTitle, "Ngăn Windows tự tắt màn hình hoặc ngủ khi treo tác vụ/thuyết trình", "Caffeine", "keep awake caffeine chong ngu man hinh", () => { ToggleKeepAwake(); return Task.CompletedTask; }),
            new("remote_qr", "📱", "Mở Mã QR điều khiển & Truyền File qua Điện thoại", "Touchpad, bàn phím, mở/khóa từ xa & AirDrop gửi ảnh/file không nén", "LAN Remote", "remote qr dien thoai wifi touchpad file airdrop", EnableAndShowInlineRemoteQrAsync, KeepPaletteOpen: true),
            new("opacity_80", "🌗", $"Làm trong suốt cửa sổ 80% ({winTitle})", "Xem xuyên qua cửa sổ để đối chiếu tài liệu phía dưới", "80%", "opacity trong suot mo cua so 80", () => { ApplyWindowOpacity(targetWindowHwnd, 80); return Task.CompletedTask; }),
            new("opacity_60", "🌗", $"Làm trong suốt cửa sổ 60% ({winTitle})", "Chế độ xuyên thấu cao cho cửa sổ tham chiếu", "60%", "opacity trong suot mo cua so 60", () => { ApplyWindowOpacity(targetWindowHwnd, 60); return Task.CompletedTask; }),
            new("opacity_100", "🌕", $"Khôi phục độ rõ 100% ({winTitle})", "Đưa cửa sổ trở về trạng thái hiển thị rõ nét ban đầu", "100%", "opacity 100 khoi phuc ro net", () => { ApplyWindowOpacity(targetWindowHwnd, 100); return Task.CompletedTask; }),
            new("pomo", "⏱️", pomoTitle, "Hoặc gõ trực tiếp '5m pha trà', '90s', '1h30m' ngay trên ô tìm kiếm", "Focus", "pomodoro timer dong ho tap trung hen gio", () => { TogglePomodoroTimer(); return Task.CompletedTask; }),
            new("backup_export", "📤", "Xuất file Sao lưu Cấu hình & Kho Gõ tắt (.json)", "Lưu toàn bộ phím tắt, mẫu Snippets & mục ghim ra file JSON an toàn", "Backup", "backup export sao luu xuat json", async () => { var (ok, msg, cancelled) = await ExportBackupDialogAsync(); if (!cancelled) ShowAppToast(ok ? "Xuất sao lưu thành công" : "Xuất sao lưu thất bại", msg, ok ? "📤" : "⚠️", 2600); }),
            new("backup_import", "📥", "Khôi phục từ file Sao lưu (.json)", "Nhập lại thiết lập & kho mẫu gõ tắt (giữ nguyên mật khẩu máy hiện tại)", "Restore", "backup import restore khoi phuc nhap json", async () => { var (ok, msg, cancelled) = await ImportBackupDialogAsync(); if (!cancelled) ShowAppToast(ok ? "Khôi phục thành công" : "Không thể khôi phục", msg, ok ? "📥" : "⚠️", 2800); }),
            new("mon_off", "🌙", "Tắt màn hình ngay lập tức", "Tiết kiệm điện & bảo vệ màn hình mà không dừng phần mềm đang chạy", "Display Off", "tat man hinh screen monitor off", async () => await WindowUtilityService.TurnOffMonitorsDelayedAsync()),
            new("lock_now", "🔒", "Khóa bàn phím / chuột ngay (InputGuard)", "Kích hoạt ngay chế độ khóa bảo vệ thao tác đã cấu hình", _coordinator.CurrentConfig.UnlockHotkey.ToDisplayString(), "lock khoa ban phim chuot", _lockNowCallback),
            new("settings", "⚙️", "Mở Cài đặt InputGuard & Tiện ích", "Tùy chỉnh phạm vi khóa, mã PIN, Dynamic Island và Phone Remote", _coordinator.CurrentConfig.UnlockHotkey.GetCompanionSettingsChord().ToDisplayString(), "settings cai dat cau hinh", _openSettingsCallback)
        };
    }

    private async Task EnableAndShowInlineRemoteQrAsync()
    {
        if (!_coordinator.CurrentConfig.Productivity.EnableLanRemote)
        {
            var updated = _coordinator.CurrentConfig with
            {
                Productivity = _coordinator.CurrentConfig.Productivity with { EnableLanRemote = true }
            };

            var res = await _coordinator.SaveConfigAsync(updated);
            if (!res.Success)
            {
                ShowAppToast("Không thể bật Phone Remote", res.Message, "⚠️", 2200);
                return;
            }
        }

        await EnsureCommandPaletteWindow().ShowInlineRemoteQrAsync();
    }

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _widgetTelemetryTimer.Stop();
        _smartAutomationTimer.Stop();
        _pomodoroTimer.Stop();
        _alarmRingTimer.Stop();
        foreach (var island in _dynamicIslandWindows.ToList())
        {
            try
            {
                island.Close();
            }
            catch
            {
                // Ignore window disposal exceptions on shutdown
            }
        }
        _dynamicIslandWindows.Clear();
        foreach (var clipWin in _clipboardActionWindows.ToList())
        {
            try
            {
                clipWin.Close();
            }
            catch
            {
                // Ignore window disposal exceptions on shutdown
            }
        }
        _clipboardActionWindows.Clear();
        CloseRecorder();
        _snippetExpander.Dispose();
        _powerNetService.Dispose();
        _customPopupInterceptor.Dispose();
        _notificationListener.Dispose();
        _mediaService.Dispose();
        _volBrightService.Dispose();
        _remoteServer.Dispose();
        _botApiServer.Dispose();
        _clipboardMonitor.Dispose();
        _clipboardHistory.Dispose();
        _windowUtility.Dispose();
    }
}
