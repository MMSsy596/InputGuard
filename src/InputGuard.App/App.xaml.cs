using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using InputGuard.App.Interop;
using InputGuard.App.Services;
using InputGuard.App.UI;
using InputGuard.Core.Auth;
using InputGuard.Core.Configuration;
using InputGuard.Core.Input;
using InputGuard.Core.Persistence;
using InputGuard.Core.Productivity;
using InputGuard.Core.Runtime;

namespace InputGuard.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\InputGuard_SingleInstance_v1";
    private const string ShowWindowEventName = @"Local\InputGuard_ShowDashboard_v1";
    private const string ReplaceUnlockedEventName = @"Local\InputGuard_ReplaceIfUnlocked_v1";
    private const string ExitRequestedEventName = @"Local\InputGuard_ExitWithAuth_v1";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private EventWaitHandle? _replaceInstanceEvent;
    private EventWaitHandle? _exitInstanceEvent;
    private CancellationTokenSource? _ipcCts;
    private bool _ownsMutex;
    private bool _isOwnerVerificationInFlight;

    private InputFilterService? _inputFilterService;
    private RawInputDeviceTracker? _rawDeviceTracker;
    private WinBioFingerprintService? _fingerprintService;
    private WindowsAuthProvider? _windowsAuthProvider;
    private GlobalHotkeyService? _globalHotkeyService;
    private SessionShutdownGuard? _shutdownGuard;
    private TrayIconService? _trayService;
    private LockCoordinator? _coordinator;
    private StealthUnlockCoordinator? _stealthUnlockCoordinator;
    private ProductivityHubCoordinator? _productivityHub;
    private DispatcherTimer? _zOrderGuardTimer;

    // On-demand lazy windows (kept null during silent background uptime)
    private MainWindow? _mainWindow;
    private HoverShieldWindow? _hoverShieldWindow;
    private LockHudWindow? _hudWindow;
    private UnlockWindow? _unlockWindow;
    private UnlockToastWindow? _unlockToastWindow;

    private LockPhase _lastObservedPhase = LockPhase.Unlocked;
    private nint _savedUserForegroundHwnd;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InputGuard");

        var configStore = new AtomicJsonStore<AppConfig>(
            Path.Combine(appDataDir, "config.json"),
            cfg => cfg.Validate().IsValid);

        var stateStore = new AtomicJsonStore<LockRuntimeState>(
            Path.Combine(appDataDir, "lock-state.json"),
            st => st.IsStructurallyValid());

        bool forceReplace = e.Args.Any(a => string.Equals(a, "--replace", StringComparison.OrdinalIgnoreCase));
        bool requestExit = e.Args.Any(a => string.Equals(a, "--exit", StringComparison.OrdinalIgnoreCase));

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        _ownsMutex = createdNew;

        if (!createdNew)
        {
            if (requestExit)
            {
                SignalNamedEvent(ExitRequestedEventName);
                Shutdown(0);
                return;
            }

            if (!TryReplaceUnlockedExistingInstance(stateStore, forceReplace))
            {
                SignalNamedEvent(ShowWindowEventName);
                Shutdown(0);
                return;
            }

            _ownsMutex = true;
        }
        else if (requestExit)
        {
            Shutdown(0);
            return;
        }

        bool isAutoStart = e.Args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));

        _rawDeviceTracker = new RawInputDeviceTracker();
        _rawDeviceTracker.EnsureStarted();
        _inputFilterService = new InputFilterService(_rawDeviceTracker);
        _globalHotkeyService = new GlobalHotkeyService();
        _globalHotkeyService.EnsureInitialized();

        _shutdownGuard = new SessionShutdownGuard();
        _shutdownGuard.EnsureInitialized();

        var startupService = new StartupRegistrationService();
        _windowsAuthProvider = new WindowsAuthProvider();
        _fingerprintService = new WinBioFingerprintService();
        var limiter = new AuthAttemptLimiter();
        var authenticator = new UnlockAuthenticator(_windowsAuthProvider, limiter);

        _coordinator = new LockCoordinator(
            configStore,
            stateStore,
            _inputFilterService,
            _shutdownGuard,
            startupService,
            _windowsAuthProvider,
            _windowsAuthProvider,
            authenticator,
            msg => LockDiagnosticsLogger.Log("Core", msg));

        _inputFilterService.AttachCoordinator(_coordinator);

        _stealthUnlockCoordinator = new StealthUnlockCoordinator(
            _coordinator,
            _inputFilterService,
            _fingerprintService);

        _trayService = new TrayIconService();

        _productivityHub = new ProductivityHubCoordinator(
            appDataDir,
            _coordinator,
            EnsureUnlockToastWindow,
            TriggerQuickLockAsync,
            RequestOpenSettingsWithAuthAsync,
            HandleUnlockRequestedFromOverlay);

        _zOrderGuardTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1.8)
        };
        _zOrderGuardTimer.Tick += (_, _) => EnforceLockedOverlayZOrder();

        WireCoreEvents();
        StartSecondInstanceListener();

        await _coordinator.InitializeAsync(launchedFromAutoStart: isAutoStart);
        LockDiagnosticsLogger.Log(
            "Startup",
            $"PID={Environment.ProcessId}, autoStart={isAutoStart}, phase={_coordinator.Phase}, hookActive={_inputFilterService.IsActive}, exe={Environment.ProcessPath}");
        SyncWindowsWithLockState(initialLaunch: true, isAutoStart: isAutoStart);
        await _productivityHub.InitializeAsyncServices();

        // Compact cold-startup JIT/XAML buffers once steady-state is reached
        _ = Task.Run(async () =>
        {
            await Task.Delay(1800);
            MemoryOptimizer.TrimWorkingSetThrottled(minIntervalMs: 0);
        });
    }

    // ==================== LAZY SHELL & SECURITY WINDOWS ====================

    private MainWindow EnsureMainWindow()
    {
        if (_mainWindow is not null)
        {
            return _mainWindow;
        }

        var win = new MainWindow(_coordinator!, _windowsAuthProvider!, _fingerprintService!, _rawDeviceTracker!);
        if (_productivityHub is not null)
        {
            win.AttachProductivityHub(_productivityHub);
        }

        win.HotkeyRecordingStateChanged += isRecording =>
        {
            if (_globalHotkeyService is not null)
            {
                _globalHotkeyService.IsSuspended = isRecording;
            }
        };

        win.ExplicitExitRequested += async () => await RequestExitWithAuthAsync(isUpdatingBinary: false);
        win.MinimizedToTrayNotificationRequested += () =>
        {
            if (_coordinator is null || _trayService is null) return;
            string lockKey = _coordinator.CurrentConfig.UnlockHotkey.ToDisplayString();
            string settingsKey = _coordinator.CurrentConfig.UnlockHotkey.GetCompanionSettingsChord().ToDisplayString();
            if (_coordinator.CurrentConfig.HideFromSystemTray)
            {
                _productivityHub?.ShowAppToast(
                    "InputGuard đang chạy ngầm",
                    $"{lockKey} để khóa • {settingsKey} mở Cài đặt",
                    "🛡️",
                    2400);
            }
            else
            {
                _trayService.ShowBalloon(
                    "InputGuard đang chạy ngầm",
                    $"Nhấn {lockKey} để khóa nhanh, hoặc {settingsKey} để mở Cài đặt.");
            }

            MemoryOptimizer.TrimWorkingSetThrottled();
        };

        win.IsVisibleChanged += (_, _) =>
        {
            if (!win.IsVisible)
            {
                MemoryOptimizer.TrimWorkingSetThrottled();
            }
        };

        _mainWindow = win;
        return win;
    }

    private HoverShieldWindow EnsureHoverShieldWindow() =>
        _hoverShieldWindow ??= new HoverShieldWindow();

    private LockHudWindow EnsureHudWindow()
    {
        if (_hudWindow is not null)
        {
            return _hudWindow;
        }

        var win = new LockHudWindow(_inputFilterService!);
        win.UnlockRequested += HandleUnlockRequestedFromOverlay;
        _hudWindow = win;
        return win;
    }

    private UnlockWindow EnsureUnlockWindow() =>
        _unlockWindow ??= new UnlockWindow(_coordinator!, _inputFilterService!, _fingerprintService!, _windowsAuthProvider!);

    private UnlockToastWindow EnsureUnlockToastWindow() =>
        _unlockToastWindow ??= new UnlockToastWindow();

    private void HandleUnlockRequestedFromOverlay()
    {
        if (_coordinator is null) return;

        if (_coordinator.Phase == LockPhase.LockedStealth)
        {
            _coordinator.OpenUnlockPrompt();
        }
        else if (_coordinator.Phase == LockPhase.LockedPromptOpen)
        {
            EnsureUnlockWindow().PresentPrompt();
            EnforceLockedOverlayZOrder();
        }
    }

    // ==================== CORE EVENT WIRING ====================

    private void WireCoreEvents()
    {
        if (_coordinator is null || _inputFilterService is null || _globalHotkeyService is null
            || _shutdownGuard is null || _trayService is null)
        {
            return;
        }

        _coordinator.StateChanged += () => Dispatcher.Invoke(() => SyncWindowsWithLockState(initialLaunch: false, isAutoStart: false));

        _globalHotkeyService.HotkeyPressed += () => Dispatcher.BeginInvoke(async () =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                await TriggerQuickLockAsync();
            }
        });

        _globalHotkeyService.SettingsHotkeyPressed += () => Dispatcher.BeginInvoke(async () =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked)
            {
                await RequestOpenSettingsWithAuthAsync();
            }
        });

        _globalHotkeyService.CommandPaletteHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.OpenCommandPalette();
            }
        });

        _globalHotkeyService.ClipboardHubHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.OpenClipboardHub(false);
            }
        });

        _globalHotkeyService.ScreenOcrHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.BeginScreenOcrCapture();
            }
        });

        _globalHotkeyService.ColorPickerHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.BeginColorPickerCapture();
            }
        });

        _globalHotkeyService.PinTopmostHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.ToggleActiveWindowTopmost();
            }
        });

        _globalHotkeyService.ScreenshotAnnotateHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.BeginScreenshotAnnotateCapture();
            }
        });

        _globalHotkeyService.PrivacyCurtainHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.TogglePrivacyCurtain();
            }
        });

        _globalHotkeyService.SnapLeftHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.SnapActiveWindow(WindowSnapPreset.LeftHalf);
            }
        });

        _globalHotkeyService.SnapRightHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.SnapActiveWindow(WindowSnapPreset.RightHalf);
            }
        });

        _globalHotkeyService.SnapCenterHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.SnapActiveWindow(WindowSnapPreset.Center78);
            }
        });

        _globalHotkeyService.MicMuteHotkeyPressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked && !_isOwnerVerificationInFlight)
            {
                _productivityHub?.ToggleMicrophoneMute();
            }
        });

        _globalHotkeyService.VolumeUpOverridePressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked)
            {
                _productivityHub?.HandleVolumeUpOverride();
            }
        });

        _globalHotkeyService.VolumeDownOverridePressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked)
            {
                _productivityHub?.HandleVolumeDownOverride();
            }
        });

        _globalHotkeyService.VolumeMuteOverridePressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.Phase == LockPhase.Unlocked)
            {
                _productivityHub?.HandleVolumeMuteOverride();
            }
        });

        _inputFilterService.UnlockPromptRequested += HandleUnlockRequestedFromOverlay;
        _inputFilterService.UnlockPromptDismissRequested += () => _coordinator.DismissUnlockPrompt();

        _inputFilterService.BlockedInputAttempted += () =>
        {
            if (_coordinator.IsLocked)
            {
                if (_coordinator.CurrentConfig.ShowLockHud)
                {
                    EnsureHudWindow().PulseBlockedHint();
                }

                EnforceLockedOverlayZOrder();
            }
        };

        _shutdownGuard.BlockedShutdownAttempted += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator.IsLocked)
            {
                if (_coordinator.CurrentConfig.ShowLockHud)
                {
                    EnsureHudWindow().PulseBlockedHint();
                }

                EnforceLockedOverlayZOrder();
            }
        });

        _trayService.OpenCommandPaletteRequested += () => Dispatcher.BeginInvoke(() => _productivityHub?.OpenCommandPalette());
        _trayService.OpenDashboardRequested += () => Dispatcher.BeginInvoke(async () => await RequestOpenSettingsWithAuthAsync());
        _trayService.LockNowRequested += () => Dispatcher.BeginInvoke(async () => await TriggerQuickLockAsync());
        _trayService.ExitRequested += () => Dispatcher.BeginInvoke(async () => await RequestExitWithAuthAsync(isUpdatingBinary: false));
    }

    private async Task RequestOpenSettingsWithAuthAsync()
    {
        if (_coordinator is null || _coordinator.IsLocked)
        {
            return;
        }

        if (_mainWindow is { IsVisible: true })
        {
            ShowDashboardCore();
            return;
        }

        if (_coordinator.CurrentConfig.RequireAuthOnExitAndSettings && !_coordinator.IsFirstRunMissingConfig)
        {
            bool verified = await VerifyOwnerActionWithDialogAsync(
                "Mở Cài đặt InputGuard",
                "Xác thực mật khẩu đã cài, chạm vân tay hoặc Windows Hello");

            if (!verified)
            {
                return;
            }
        }

        ShowDashboardCore();
    }

    private async Task RequestExitWithAuthAsync(bool isUpdatingBinary)
    {
        if (_coordinator is null || _coordinator.IsLocked)
        {
            return;
        }

        if (_coordinator.CurrentConfig.RequireAuthOnExitAndSettings && !_coordinator.IsFirstRunMissingConfig)
        {
            string title = isUpdatingBinary ? "Xác nhận cập nhật ứng dụng" : "Xác nhận thoát ứng dụng";
            string subtitle = isUpdatingBinary
                ? "Xác thực mật khẩu, vân tay hoặc Windows Hello để đóng bản cũ và chạy bản mới"
                : "Nhập mật khẩu đã cài, chạm vân tay hoặc Windows Hello để tắt InputGuard";

            bool verified = await VerifyOwnerActionWithDialogAsync(title, subtitle);
            if (!verified)
            {
                return;
            }
        }

        ExitCleanlyImmediate();
    }

    private async Task<bool> VerifyOwnerActionWithDialogAsync(string title, string subtitle)
    {
        if (_coordinator is null || _coordinator.IsLocked)
        {
            return false;
        }

        _isOwnerVerificationInFlight = true;
        try
        {
            return await EnsureUnlockWindow().RequestOwnerVerificationAsync(title, subtitle);
        }
        finally
        {
            _isOwnerVerificationInFlight = false;
        }
    }

    private void CaptureUserForegroundBeforeLock()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        nint mainHwnd = _mainWindow is not null ? new WindowInteropHelper(_mainWindow).Handle : 0;
        if (fg != 0 && fg != mainHwnd)
        {
            _savedUserForegroundHwnd = fg;
        }
    }

    private async Task TriggerQuickLockAsync()
    {
        if (_coordinator is null || _coordinator.IsLocked)
        {
            return;
        }

        CaptureUserForegroundBeforeLock();
        _globalHotkeyService?.Unregister();

        OperationResult res = await _coordinator.EngageLockAsync();
        if (!res.Success)
        {
            LockDiagnosticsLogger.Log("QuickLock", $"Failed: {res.Message}");
            _globalHotkeyService?.Register(_coordinator.CurrentConfig.UnlockHotkey, _coordinator.CurrentConfig.Productivity);
            ShowDashboardCore();
            System.Windows.MessageBox.Show(
                res.Message,
                "InputGuard",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void SyncWindowsWithLockState(bool initialLaunch, bool isAutoStart)
    {
        if (_coordinator is null || _globalHotkeyService is null || _trayService is null || _stealthUnlockCoordinator is null)
        {
            return;
        }

        LockPhase previousPhase = _lastObservedPhase;
        LockPhase currentPhase = _coordinator.Phase;
        _lastObservedPhase = currentPhase;

        string hotkeyText = _coordinator.CurrentConfig.UnlockHotkey.ToDisplayString();
        _trayService.UpdateState(
            _coordinator.IsLocked,
            _coordinator.CurrentConfig.HideFromSystemTray,
            hotkeyText);

        switch (currentPhase)
        {
            case LockPhase.Unlocked:
                _zOrderGuardTimer?.Stop();
                _stealthUnlockCoordinator.SyncWithPhase();

                if (!_isOwnerVerificationInFlight && _unlockWindow is not null)
                {
                    _unlockWindow.HidePrompt();
                }

                if (_hudWindow is { IsVisible: true })
                {
                    _hudWindow.Hide();
                }

                if (_hoverShieldWindow is { IsVisible: true })
                {
                    _hoverShieldWindow.Hide();
                }

                bool lockHotkeyOk = _globalHotkeyService.Register(_coordinator.CurrentConfig.UnlockHotkey, _coordinator.CurrentConfig.Productivity);
                if (!lockHotkeyOk)
                {
                    LockDiagnosticsLogger.Log(
                        "Hotkey",
                        $"RegisterHotKey failed for {_coordinator.CurrentConfig.UnlockHotkey.ToDisplayString()} (already claimed by another app?).");
                }
                _productivityHub?.SyncWithAppState(initialLaunch);

                if (previousPhase != LockPhase.Unlocked && !initialLaunch)
                {
                    _productivityHub?.ShowAppToast("Đã mở khóa", null, "🔓", 1400);
                    if (_savedUserForegroundHwnd != 0 && NativeMethods.IsWindowVisible(_savedUserForegroundHwnd))
                    {
                        WindowFocusHelper.ForceForegroundWindow(_savedUserForegroundHwnd);
                    }
                }
                else if (initialLaunch && !isAutoStart)
                {
                    if (_coordinator.IsFirstRunMissingConfig || !_coordinator.CurrentConfig.RequireAuthOnExitAndSettings)
                    {
                        ShowDashboardCore();
                    }
                    else
                    {
                        string lockKey = _coordinator.CurrentConfig.UnlockHotkey.ToDisplayString();
                        string paletteKey = _coordinator.CurrentConfig.Productivity.CommandPaletteHotkey.ToDisplayString();
                        _productivityHub?.ShowAppToast(
                            "InputGuard sẵn sàng",
                            $"{lockKey} khóa • {paletteKey} Tiện ích",
                            "⚡",
                            2600);
                    }
                }
                break;

            case LockPhase.LockedStealth:
                if (previousPhase == LockPhase.Unlocked)
                {
                    CaptureUserForegroundBeforeLock();
                }

                _globalHotkeyService.Unregister();
                _productivityHub?.SyncWithAppState(isInitialLaunch: false);
                _unlockWindow?.HidePrompt();
                if (_mainWindow is { IsVisible: true })
                {
                    _mainWindow.Hide();
                }

                bool allClicksLocked = _coordinator.CurrentConfig.LockTargets.AreAllPointerClicksLocked;
                bool fullHoverBlock = allClicksLocked && _coordinator.CurrentConfig.SuppressMouseHover;
                bool needFocusAnchor = allClicksLocked && _coordinator.CurrentConfig.EnableBlindQuickUnlock;

                if (fullHoverBlock || needFocusAnchor)
                {
                    EnsureHoverShieldWindow().ShowShield(
                        fullScreenHoverBlock: fullHoverBlock,
                        claimForegroundFocus: true);
                }
                else if (_hoverShieldWindow is { IsVisible: true })
                {
                    _hoverShieldWindow.Hide();
                }

                if (_coordinator.CurrentConfig.ShowLockHud)
                {
                    bool briefOnly = _coordinator.CurrentConfig.AutoHideLockNotice;
                    EnsureHudWindow().ShowStealth(autoHideAfterBriefDelay: briefOnly);

                    // Flash a brief ~1.8s toast ONLY at lock transition when ShowLockHud is enabled,
                    // then let Dynamic Island auto-hide completely so nothing hangs on screen.
                    if (previousPhase == LockPhase.Unlocked && !initialLaunch)
                    {
                        if (_coordinator.CurrentConfig.Productivity.Island.EnableDynamicIsland
                            && _productivityHub is not null
                            && _productivityHub.TryShowBriefToastOnAllIslands("Đã khóa thao tác", null, "🔒", 1800, recordInFeed: false))
                        {
                            // Displayed on all enabled Dynamic Island monitors
                        }
                        else if (briefOnly)
                        {
                            EnsureUnlockToastWindow().ShowBriefUnlockAnimation("🔒 Đã khóa thao tác", 1600);
                        }
                    }
                }
                else if (_hudWindow is { IsVisible: true })
                {
                    _hudWindow.Hide();
                }

                EnforceLockedOverlayZOrder();
                _stealthUnlockCoordinator.SyncWithPhase();
                _zOrderGuardTimer?.Start();
                break;

            case LockPhase.LockedPromptOpen:
                _globalHotkeyService.Unregister();
                _productivityHub?.SyncWithAppState(isInitialLaunch: false);
                _stealthUnlockCoordinator.SyncWithPhase();

                if (_mainWindow is { IsVisible: true })
                {
                    _mainWindow.Hide();
                }

                bool fullHoverBlockInPrompt = _coordinator.CurrentConfig.LockTargets.AreAllPointerClicksLocked
                    && _coordinator.CurrentConfig.SuppressMouseHover;

                if (fullHoverBlockInPrompt)
                {
                    EnsureHoverShieldWindow().ShowShield(fullScreenHoverBlock: true, claimForegroundFocus: false);
                }
                else if (_hoverShieldWindow is { IsVisible: true })
                {
                    _hoverShieldWindow.Hide();
                }

                if (_coordinator.CurrentConfig.ShowLockHud && !_coordinator.CurrentConfig.AutoHideLockNotice)
                {
                    EnsureHudWindow().ShowStealth(autoHideAfterBriefDelay: false);
                }
                else if (_hudWindow is { IsVisible: true })
                {
                    _hudWindow.Hide();
                }

                EnsureUnlockWindow().PresentPrompt();
                EnforceLockedOverlayZOrder();
                _zOrderGuardTimer?.Start();
                break;
        }
    }

    private void EnforceLockedOverlayZOrder()
    {
        if (_coordinator is null
            || !_coordinator.IsLocked
            || _coordinator.IsWindowsHelloPromptActive
            || !NativeMethods.IsInteractiveUserDesktopActive())
        {
            return;
        }

        if (_hoverShieldWindow is { IsVisible: true })
        {
            _hoverShieldWindow.RaiseAboveTaskbar();
            if (_coordinator.Phase == LockPhase.LockedStealth && !NativeMethods.IsCurrentProcessForeground())
            {
                nint shieldHwnd = new WindowInteropHelper(_hoverShieldWindow).Handle;
                if (shieldHwnd != 0)
                {
                    WindowFocusHelper.ForceForegroundWindow(shieldHwnd);
                }
            }
        }

        if (_coordinator.CurrentConfig.ShowLockHud)
        {
            _hudWindow?.RaiseTopmostNoActivate();
        }

        if (_coordinator.Phase == LockPhase.LockedPromptOpen && _unlockWindow is { IsVisible: true })
        {
            _unlockWindow.RaiseTopmostNoActivate();
            if (!NativeMethods.IsCurrentProcessForeground())
            {
                nint unlockHwnd = new WindowInteropHelper(_unlockWindow).Handle;
                if (unlockHwnd != 0)
                {
                    WindowFocusHelper.ForceForegroundWindow(unlockHwnd);
                }
            }
        }
    }

    private void ShowDashboardCore()
    {
        if (_coordinator is null || _coordinator.IsLocked)
        {
            return;
        }

        MainWindow win = EnsureMainWindow();
        win.LoadFromCoordinator();
        if (!win.IsVisible)
        {
            win.Show();
        }

        if (win.WindowState == WindowState.Minimized)
        {
            win.WindowState = WindowState.Normal;
        }

        win.Activate();
    }

    private void ExitCleanlyImmediate()
    {
        if (_coordinator is not null && _coordinator.IsLocked)
        {
            return;
        }

        _mainWindow?.PrepareForExplicitExit();
        Shutdown(0);
    }

    private void StartSecondInstanceListener()
    {
        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _replaceInstanceEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ReplaceUnlockedEventName);
        _exitInstanceEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitRequestedEventName);
        _ipcCts = new CancellationTokenSource();
        CancellationToken token = _ipcCts.Token;

        _ = Task.Run(() =>
        {
            WaitHandle[] handles = { _showWindowEvent, _replaceInstanceEvent, _exitInstanceEvent, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                int index = WaitHandle.WaitAny(handles);
                if (index == 0)
                {
                    Dispatcher.BeginInvoke(async () => await RequestOpenSettingsWithAuthAsync());
                }
                else if (index == 1)
                {
                    Dispatcher.BeginInvoke(async () => await RequestExitWithAuthAsync(isUpdatingBinary: true));
                }
                else if (index == 2)
                {
                    Dispatcher.BeginInvoke(async () => await RequestExitWithAuthAsync(isUpdatingBinary: false));
                }
                else
                {
                    break;
                }
            }
        }, token);
    }

    private bool TryReplaceUnlockedExistingInstance(
        AtomicJsonStore<LockRuntimeState> stateStore,
        bool forceReplace)
    {
        if (_instanceMutex is null)
        {
            return false;
        }

        // Security invariant: NEVER replace an instance while Locked
        var stateLoad = stateStore.Load();
        if (stateLoad.Status == StoreLoadStatus.Corrupted
            || (stateLoad.Status == StoreLoadStatus.Found && stateLoad.Value?.IsLocked == true))
        {
            return false;
        }

        string? myPath = Environment.ProcessPath;
        DateTime myWriteUtc = !string.IsNullOrEmpty(myPath) && File.Exists(myPath)
            ? File.GetLastWriteTimeUtc(myPath)
            : DateTime.MinValue;

        int myPid = Environment.ProcessId;
        var otherProcesses = Process.GetProcessesByName("InputGuard")
            .Where(p => p.Id != myPid)
            .ToList();

        try
        {
            bool shouldReplace = forceReplace;
            if (!shouldReplace)
            {
                foreach (Process proc in otherProcesses)
                {
                    try
                    {
                        string? otherPath = proc.MainModule?.FileName;
                        if (string.IsNullOrEmpty(otherPath) || string.IsNullOrEmpty(myPath))
                        {
                            continue;
                        }

                        bool differentPath = !string.Equals(
                            Path.GetFullPath(otherPath),
                            Path.GetFullPath(myPath),
                            StringComparison.OrdinalIgnoreCase);

                        DateTime otherWriteUtc = File.Exists(otherPath)
                            ? File.GetLastWriteTimeUtc(otherPath)
                            : DateTime.MinValue;

                        if (differentPath || Math.Abs((myWriteUtc - otherWriteUtc).TotalSeconds) > 1.0)
                        {
                            shouldReplace = true;
                            break;
                        }
                    }
                    catch
                    {
                        // Ignore process inspection errors
                    }
                }
            }

            if (!shouldReplace)
            {
                return false;
            }

            // Ask existing running instance to authenticate owner (Password / Fingerprint / Windows Hello) before exiting
            if (SignalNamedEvent(ReplaceUnlockedEventName))
            {
                return WaitAcquireMutex(45_000);
            }

            return false;
        }
        finally
        {
            foreach (Process proc in otherProcesses)
            {
                proc.Dispose();
            }
        }
    }

    private bool WaitAcquireMutex(int timeoutMs)
    {
        if (_instanceMutex is null)
        {
            return false;
        }

        try
        {
            return _instanceMutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private static bool SignalNamedEvent(string eventName)
    {
        try
        {
            using EventWaitHandle evt = EventWaitHandle.OpenExisting(eventName);
            evt.Set();
            return true;
        }
        catch
        {
            return false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _zOrderGuardTimer?.Stop();
        _ipcCts?.Cancel();
        _ipcCts?.Dispose();
        _showWindowEvent?.Dispose();
        _replaceInstanceEvent?.Dispose();
        _exitInstanceEvent?.Dispose();

        _productivityHub?.Dispose();
        _stealthUnlockCoordinator?.Dispose();
        _fingerprintService?.Dispose();
        _globalHotkeyService?.Dispose();
        _trayService?.Dispose();
        _coordinator?.Dispose();
        _inputFilterService?.Dispose();
        _rawDeviceTracker?.Dispose();
        _shutdownGuard?.Dispose();

        if (_instanceMutex is not null)
        {
            if (_ownsMutex)
            {
                try { _instanceMutex.ReleaseMutex(); } catch { /* ignore */ }
            }
            _instanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
