using InputGuard.Core.Auth;
using InputGuard.Core.Configuration;
using InputGuard.Core.Input;
using InputGuard.Core.Persistence;

namespace InputGuard.Core.Runtime;

public sealed class LockCoordinator : IDisposable
{
    private readonly AtomicJsonStore<AppConfig> _configStore;
    private readonly AtomicJsonStore<LockRuntimeState> _stateStore;
    private readonly IInputFilterService _inputFilterService;
    private readonly IShutdownBlocker _shutdownBlocker;
    private readonly IStartupRegistrationService _startupService;
    private readonly IUserSessionProvider _sessionProvider;
    private readonly IWindowsCredentialVerifier _windowsVerifier;
    private readonly UnlockAuthenticator _authenticator;
    private readonly UnlockChordTracker _chordTracker;
    private readonly InputFilterPolicy _filterPolicy;
    private readonly Action<string>? _diagLog;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile LockPhase _phase = LockPhase.Unlocked;
    private volatile AppConfig _currentConfig = AppConfig.CreateDefault();
    private volatile bool _isWindowsHelloPromptActive;
    private LockRuntimeState _runtimeState = LockRuntimeState.Unlocked;

    public LockCoordinator(
        AtomicJsonStore<AppConfig> configStore,
        AtomicJsonStore<LockRuntimeState> stateStore,
        IInputFilterService inputFilterService,
        IShutdownBlocker shutdownBlocker,
        IStartupRegistrationService startupService,
        IUserSessionProvider sessionProvider,
        IWindowsCredentialVerifier windowsVerifier,
        UnlockAuthenticator authenticator,
        Action<string>? diagnosticLogger = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _inputFilterService = inputFilterService ?? throw new ArgumentNullException(nameof(inputFilterService));
        _shutdownBlocker = shutdownBlocker ?? throw new ArgumentNullException(nameof(shutdownBlocker));
        _startupService = startupService ?? throw new ArgumentNullException(nameof(startupService));
        _sessionProvider = sessionProvider ?? throw new ArgumentNullException(nameof(sessionProvider));
        _windowsVerifier = windowsVerifier ?? throw new ArgumentNullException(nameof(windowsVerifier));
        _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        _diagLog = diagnosticLogger;

        _currentConfig = AppConfig.CreateDefault();
        _chordTracker = new UnlockChordTracker(_currentConfig.UnlockHotkey);
        _filterPolicy = new InputFilterPolicy(_chordTracker);
    }

    public event Action? StateChanged;

    public AppConfig CurrentConfig
    {
        get => _currentConfig;
        private set => _currentConfig = value;
    }

    public LockPhase Phase => _phase;

    public bool IsLocked => _phase != LockPhase.Unlocked;

    public bool IsFirstRunMissingConfig { get; private set; }

    public bool IsConfigCorrupted { get; private set; }

    public string? StartupDiagnosticWarning { get; private set; }

    public bool IsWindowsHelloPromptActive => _isWindowsHelloPromptActive;

    public InputFilterPolicy FilterPolicy => _filterPolicy;

    public UnlockChordTracker ChordTracker => _chordTracker;

    public AuthAttemptLimiter AttemptLimiter => _authenticator.Limiter;

    public LockRuntimeState CurrentRuntimeState => _runtimeState;

    public UserSessionIdentity CurrentSessionIdentity => _sessionProvider.GetCurrentSession();

    public async Task InitializeAsync(bool launchedFromAutoStart = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var configLoad = _configStore.Load();
            switch (configLoad.Status)
            {
                case StoreLoadStatus.Found when configLoad.Value is not null:
                    CurrentConfig = configLoad.Value.MigrateIfNeeded(out bool migrated);
                    IsFirstRunMissingConfig = false;
                    IsConfigCorrupted = false;
                    if (migrated)
                    {
                        try { await _configStore.SaveAsync(CurrentConfig, cancellationToken); } catch { /* ignore */ }
                    }
                    break;

                case StoreLoadStatus.Missing:
                    CurrentConfig = AppConfig.CreateDefault();
                    IsFirstRunMissingConfig = true;
                    IsConfigCorrupted = false;
                    break;

                case StoreLoadStatus.Corrupted:
                default:
                    CurrentConfig = AppConfig.CreateDefault();
                    IsFirstRunMissingConfig = false;
                    IsConfigCorrupted = true;
                    StartupDiagnosticWarning =
                        "Tệp cấu hình bị hỏng. Đã chuyển sang chế độ khôi phục an toàn (mở khóa bằng tài khoản Windows/Vân tay, phím tắt Ctrl + Alt + U).";
                    break;
            }

            _chordTracker.UpdateTargetChord(CurrentConfig.UnlockHotkey);

            var stateLoad = _stateStore.Load();
            bool shouldResumeLocked = false;

            if (stateLoad.Status == StoreLoadStatus.Found && stateLoad.Value is not null)
            {
                _runtimeState = stateLoad.Value;
                shouldResumeLocked = _runtimeState.IsLocked;
            }
            else if (stateLoad.Status == StoreLoadStatus.Corrupted)
            {
                if (launchedFromAutoStart)
                {
                    var session = _sessionProvider.GetCurrentSession();
                    _runtimeState = new LockRuntimeState
                    {
                        IsLocked = true,
                        LockedAtUtc = DateTimeOffset.UtcNow,
                        LockedByUserName = session.UserName,
                        LockedByDomain = session.Domain,
                        LockedByUserSid = session.UserSid
                    };
                    shouldResumeLocked = true;
                    IsConfigCorrupted = true;
                    StartupDiagnosticWarning =
                        "Tệp trạng thái khóa bị hỏng sau khi khởi động lại. Giữ trạng thái khóa an toàn (mở bằng xác thực Windows/Vân tay).";
                }
                else
                {
                    _runtimeState = LockRuntimeState.Unlocked;
                    StartupDiagnosticWarning ??= "Tệp trạng thái trước đó không hợp lệ và đã được đặt lại.";
                }
            }
            else
            {
                _runtimeState = LockRuntimeState.Unlocked;
            }

            if (shouldResumeLocked)
            {
                if (CurrentConfig.PersistAcrossReboot || CurrentConfig.StartInTrayWithWindows)
                {
                    try { _startupService.RegisterStartup(); } catch { /* ignore */ }
                }

                _authenticator.Limiter.RestoreState(
                    _runtimeState.ConsecutiveFailedAttempts,
                    _runtimeState.LockoutUntilUtc);

                _phase = LockPhase.LockedStealth;
                ActivateProtections();
            }
            else
            {
                _phase = LockPhase.Unlocked;
                SyncStartupRegistration();
            }
        }
        finally
        {
            _gate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task<OperationResult> SaveConfigAsync(AppConfig updatedConfig, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updatedConfig);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (IsLocked)
            {
                return OperationResult.Fail("Không thể thay đổi cài đặt khi thiết bị đang khóa.");
            }

            var normalized = updatedConfig with
            {
                SchemaVersion = AppConfig.CurrentSchemaVersion,
                BotApi = (updatedConfig.BotApi ?? BotApiConfig.CreateDefault()).Normalize()
            };
            var validation = normalized.Validate();
            if (!validation.IsValid)
            {
                return OperationResult.Fail(validation.ErrorMessage ?? "Cấu hình không hợp lệ.");
            }

            await _configStore.SaveAsync(normalized, cancellationToken);
            CurrentConfig = normalized;
            IsFirstRunMissingConfig = false;
            IsConfigCorrupted = false;
            StartupDiagnosticWarning = null;
            _chordTracker.UpdateTargetChord(CurrentConfig.UnlockHotkey);
            SyncStartupRegistration();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"Không thể lưu cấu hình: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }

        StateChanged?.Invoke();
        return OperationResult.Ok("Đã lưu cài đặt thành công.");
    }

    public async Task<OperationResult> EngageLockAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (IsLocked)
            {
                return OperationResult.Ok("Thiết bị đang ở trạng thái khóa.");
            }

            var validation = CurrentConfig.Validate();
            if (!validation.IsValid)
            {
                return OperationResult.Fail(validation.ErrorMessage ?? "Cấu hình mở khóa chưa hợp lệ.");
            }

            var session = _sessionProvider.GetCurrentSession();
            bool hasAppPassword = CurrentConfig.EnableAppPassword
                && CurrentConfig.AppPasswordHash is not null
                && CurrentConfig.AppPasswordHash.IsStructurallyValid();

            if (!hasAppPassword && CurrentConfig.EnableWindowsAuth)
            {
                var capability = await _windowsVerifier.GetCapabilityAsync(cancellationToken);
                if (!capability.IsWindowsHelloReady && session.HasBlankWindowsPasswordWarning)
                {
                    return OperationResult.Fail(
                        "Tài khoản Windows hiện tại chưa có mật khẩu và chưa thiết lập Windows Hello / Vân tay. " +
                        "Vui lòng tạo Mật khẩu/PIN riêng trong ứng dụng trước khi khóa để tránh không thể mở khóa.");
                }
            }

            var lockedState = new LockRuntimeState
            {
                IsLocked = true,
                LockedAtUtc = DateTimeOffset.UtcNow,
                LockedByUserName = session.UserName,
                LockedByDomain = session.Domain,
                LockedByUserSid = session.UserSid,
                ConsecutiveFailedAttempts = 0,
                LockoutUntilUtc = null
            };

            _authenticator.Limiter.Reset();

            try
            {
                if (CurrentConfig.PersistAcrossReboot || CurrentConfig.StartInTrayWithWindows)
                {
                    _startupService.RegisterStartup();
                }

                await _stateStore.SaveAsync(lockedState, cancellationToken);
                _runtimeState = lockedState;

                _chordTracker.Reset();
                _phase = LockPhase.LockedStealth;
                ActivateProtections();
                _diagLog?.Invoke($"EngageLock succeeded: hookActive={_inputFilterService.IsActive}, kbDevices={CurrentConfig.LockTargets.KeyboardDevices}, kbZones={(int)CurrentConfig.LockTargets.KeyboardZones}, pointer={CurrentConfig.LockTargets.PointerTargets}");
            }
            catch (Exception ex)
            {
                _diagLog?.Invoke($"EngageLock FAILED ({ex.GetType().Name}: {ex.Message}); rolling back.");
                await RollbackFailedLockAsync(cancellationToken);
                return OperationResult.Fail($"Không thể kích hoạt khóa: {ex.Message}");
            }
        }
        finally
        {
            _gate.Release();
        }

        StateChanged?.Invoke();
        return OperationResult.Ok("Đã bật chế độ khóa thao tác.");
    }

    public void OpenUnlockPrompt()
    {
        if (_phase == LockPhase.LockedStealth)
        {
            _chordTracker.Reset();
            _phase = LockPhase.LockedPromptOpen;
            StateChanged?.Invoke();
        }
    }

    public void DismissUnlockPrompt()
    {
        if (_phase == LockPhase.LockedPromptOpen && !_isWindowsHelloPromptActive)
        {
            _chordTracker.Reset();
            _phase = LockPhase.LockedStealth;
            StateChanged?.Invoke();
        }
    }

    public async Task<UnlockOutcome> TryUnlockWithPasswordAsync(
        string? passwordInput,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        UnlockOutcome outcome;
        try
        {
            if (!IsLocked)
            {
                return new UnlockOutcome(UnlockStatus.Succeeded, UnlockMethod.None, "Thiết bị đã được mở khóa.");
            }

            outcome = _authenticator.VerifyPasswordInput(
                passwordInput,
                CurrentConfig,
                IsConfigCorrupted,
                _runtimeState.LockedByUserName,
                _runtimeState.LockedByDomain);

            if (outcome.Status == UnlockStatus.Succeeded)
            {
                await RecordLastUsedMethodAndUnlockAsync(outcome.Method, cancellationToken);
            }
            else if (outcome.Status is UnlockStatus.InvalidCredentials or UnlockStatus.LockedOut)
            {
                await PersistLimiterStateBestEffortAsync(cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }

        if (outcome.Status == UnlockStatus.Succeeded)
        {
            StateChanged?.Invoke();
        }

        return outcome;
    }

    public async Task<UnlockOutcome> CompleteDirectFingerprintAttemptAsync(
        bool sensorMatched,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        UnlockOutcome outcome;
        try
        {
            if (!IsLocked)
            {
                return new UnlockOutcome(UnlockStatus.Succeeded, UnlockMethod.None, "Thiết bị đã được mở khóa.");
            }

            outcome = _authenticator.EvaluateDirectFingerprintAttempt(
                sensorMatched,
                CurrentConfig,
                IsConfigCorrupted);

            if (outcome.Status == UnlockStatus.Succeeded)
            {
                await RecordLastUsedMethodAndUnlockAsync(outcome.Method, cancellationToken);
            }
            else if (outcome.Status is UnlockStatus.InvalidCredentials or UnlockStatus.LockedOut)
            {
                await PersistLimiterStateBestEffortAsync(cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }

        if (outcome.Status == UnlockStatus.Succeeded)
        {
            StateChanged?.Invoke();
        }

        return outcome;
    }

    public async Task<UnlockOutcome> TryUnlockWithWindowsHelloAsync(
        nint parentWindowHandle,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        UnlockOutcome outcome;
        try
        {
            if (!IsLocked)
            {
                return new UnlockOutcome(UnlockStatus.Succeeded, UnlockMethod.None, "Thiết bị đã được mở khóa.");
            }

            _isWindowsHelloPromptActive = true;
            try
            {
                outcome = await _authenticator.VerifyWindowsHelloAsync(
                    parentWindowHandle,
                    CurrentConfig,
                    IsConfigCorrupted,
                    cancellationToken);
            }
            finally
            {
                _isWindowsHelloPromptActive = false;
                _chordTracker.Reset();
            }

            if (outcome.Status == UnlockStatus.Succeeded)
            {
                await RecordLastUsedMethodAndUnlockAsync(outcome.Method, cancellationToken);
            }
            else if (outcome.Status is UnlockStatus.InvalidCredentials or UnlockStatus.LockedOut)
            {
                await PersistLimiterStateBestEffortAsync(cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }

        if (outcome.Status == UnlockStatus.Succeeded)
        {
            StateChanged?.Invoke();
        }

        return outcome;
    }

    /// <summary>
    /// Unlocks the session from an already-authenticated owner Phone Web Remote session.
    /// Enforces EnableLanRemote invariant so disabled remote endpoints can never unlock.
    /// </summary>
    public async Task<OperationResult> UnlockFromPairedRemoteAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        bool unlockedNow = false;
        try
        {
            if (!CurrentConfig.Productivity.EnableLanRemote)
            {
                return OperationResult.Fail("Tính năng điều khiển từ xa qua LAN đang tắt.");
            }

            if (!IsLocked)
            {
                return OperationResult.Ok("Máy tính đã ở trạng thái mở khóa.");
            }

            _authenticator.Limiter.Reset();
            await CompleteUnlockInternalAsync(cancellationToken);
            _diagLog?.Invoke("Unlocked via LanRemote.");
            unlockedNow = true;
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"Không thể mở khóa từ xa: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }

        if (unlockedNow)
        {
            StateChanged?.Invoke();
        }

        return OperationResult.Ok("Đã mở khóa máy tính từ xa.");
    }

    /// <summary>
    /// Unlocks the session via the dedicated Bot Control API after bearer/API-key verification.
    /// Enforces BotApi.Enabled and valid ApiToken invariants so a disabled API can never unlock.
    /// </summary>
    public async Task<OperationResult> UnlockFromBotApiAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        bool unlockedNow = false;
        try
        {
            if (!CurrentConfig.BotApi.Enabled || string.IsNullOrWhiteSpace(CurrentConfig.BotApi.ApiToken))
            {
                return OperationResult.Fail("Bot Control API đang tắt hoặc chưa có Token.");
            }

            if (!IsLocked)
            {
                return OperationResult.Ok("Máy tính đang ở trạng thái mở khóa.");
            }

            _authenticator.Limiter.Reset();
            await CompleteUnlockInternalAsync(cancellationToken);
            _diagLog?.Invoke("Unlocked via BotApi.");
            unlockedNow = true;
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"Không thể mở khóa qua Bot API: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }

        if (unlockedNow)
        {
            StateChanged?.Invoke();
        }

        return OperationResult.Ok("Đã mở khóa máy tính qua Bot API.");
    }

    /// <summary>
    /// Evaluates blind continuous-typing candidates in LockedStealth without opening the unlock dialog.
    /// Does not penalize partial mid-word typing so legitimate owners can type multi-character passwords seamlessly.
    /// </summary>
    public async Task<bool> TryBlindQuickUnlockAsync(
        IReadOnlyList<string> candidates,
        bool checkWindowsPasswordOnPrimary,
        CancellationToken cancellationToken = default)
    {
        if (candidates is null || candidates.Count == 0)
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken);
        bool unlocked = false;
        try
        {
            if (_phase != LockPhase.LockedStealth
                || !CurrentConfig.EnableBlindQuickUnlock
                || _authenticator.Limiter.IsLockedOut(out _))
            {
                return false;
            }

            // 1. Fast in-memory PBKDF2 check against App Password, prioritizing exact configured PIN length first
            if (!IsConfigCorrupted
                && CurrentConfig.EnableAppPassword
                && CurrentConfig.AppPasswordHash is not null
                && CurrentConfig.AppPasswordHash.IsStructurallyValid())
            {
                int? preferredLen = CurrentConfig.AppPinKind switch
                {
                    AppCredentialKind.Pin4Digits => 4,
                    AppCredentialKind.Pin6Digits => 6,
                    _ => null
                };

                IEnumerable<string> ordered = preferredLen is int targetLen
                    ? candidates.OrderByDescending(c => c.Length == targetLen)
                    : candidates;

                foreach (string candidate in ordered)
                {
                    if (PasswordHasher.VerifyPassword(candidate, CurrentConfig.AppPasswordHash))
                    {
                        _authenticator.Limiter.Reset();
                        await RecordLastUsedMethodAndUnlockAsync(UnlockMethod.AppPassword, cancellationToken);
                        unlocked = true;
                        break;
                    }
                }
            }

            // 2. Optional Windows password check on primary burst (only after pause or explicit Enter)
            if (!unlocked
                && checkWindowsPasswordOnPrimary
                && (CurrentConfig.EnableWindowsAuth || IsConfigCorrupted))
            {
                string primary = candidates[0];
                if (_windowsVerifier.VerifyAccountPassword(
                    primary,
                    _runtimeState.LockedByUserName,
                    _runtimeState.LockedByDomain))
                {
                    _authenticator.Limiter.Reset();
                    await RecordLastUsedMethodAndUnlockAsync(UnlockMethod.WindowsPassword, cancellationToken);
                    unlocked = true;
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        if (unlocked)
        {
            StateChanged?.Invoke();
        }

        return unlocked;
    }

    /// <summary>
    /// Verifies owner password even while Unlocked (e.g. before exiting/killing the app or opening hidden Settings).
    /// </summary>
    public async Task<UnlockOutcome> VerifyOwnerPasswordAsync(
        string? passwordInput,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var session = _sessionProvider.GetCurrentSession();
            return _authenticator.VerifyPasswordInput(
                passwordInput,
                CurrentConfig,
                IsConfigCorrupted,
                session.UserName,
                session.Domain);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Verifies owner direct fingerprint even while Unlocked (before exiting/killing or opening hidden Settings).
    /// </summary>
    public async Task<UnlockOutcome> VerifyOwnerDirectFingerprintAsync(
        bool sensorMatched,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _authenticator.EvaluateDirectFingerprintAttempt(
                sensorMatched,
                CurrentConfig,
                IsConfigCorrupted);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Verifies owner via Windows Hello dialog even while Unlocked (fallback if neither App Password nor Fingerprint is used).
    /// </summary>
    public async Task<UnlockOutcome> VerifyOwnerWindowsHelloAsync(
        nint parentWindowHandle,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await _authenticator.VerifyWindowsHelloAsync(
                parentWindowHandle,
                CurrentConfig,
                IsConfigCorrupted,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ActivateProtections()
    {
        if (CurrentConfig.BlockSoftShutdown)
        {
            _shutdownBlocker.EnableBlock("InputGuard đang khóa thao tác. Vui lòng mở khóa trước khi khởi động lại hoặc tắt máy.");
        }

        _inputFilterService.Activate();
    }

    private async Task RollbackFailedLockAsync(CancellationToken cancellationToken)
    {
        try { _inputFilterService.Deactivate(); } catch { /* ignore */ }
        try { _shutdownBlocker.DisableBlock(); } catch { /* ignore */ }

        _runtimeState = LockRuntimeState.Unlocked;
        try { await _stateStore.SaveAsync(_runtimeState, cancellationToken); } catch { /* ignore */ }

        SyncStartupRegistration();
        _phase = LockPhase.Unlocked;
    }

    private async Task RecordLastUsedMethodAndUnlockAsync(UnlockMethod usedMethod, CancellationToken cancellationToken)
    {
        if (usedMethod != UnlockMethod.None && CurrentConfig.LastUsedUnlockMethod != usedMethod)
        {
            CurrentConfig = CurrentConfig with
            {
                SchemaVersion = AppConfig.CurrentSchemaVersion,
                LastUsedUnlockMethod = usedMethod
            };

            if (!IsConfigCorrupted)
            {
                try { await _configStore.SaveAsync(CurrentConfig, cancellationToken); } catch { /* ignore */ }
            }
        }

        await CompleteUnlockInternalAsync(cancellationToken);
        _diagLog?.Invoke($"Unlocked via {usedMethod}.");
    }

    private async Task CompleteUnlockInternalAsync(CancellationToken cancellationToken)
    {
        _inputFilterService.Deactivate();
        _shutdownBlocker.DisableBlock();
        _chordTracker.Reset();

        _runtimeState = LockRuntimeState.Unlocked;
        await _stateStore.SaveAsync(_runtimeState, cancellationToken);

        if (IsConfigCorrupted)
        {
            await _configStore.SaveAsync(CurrentConfig, cancellationToken);
            IsConfigCorrupted = false;
            StartupDiagnosticWarning = null;
        }

        SyncStartupRegistration();
        _phase = LockPhase.Unlocked;
    }

    private async Task PersistLimiterStateBestEffortAsync(CancellationToken cancellationToken)
    {
        _runtimeState = _runtimeState with
        {
            ConsecutiveFailedAttempts = _authenticator.Limiter.ConsecutiveFailures,
            LockoutUntilUtc = _authenticator.Limiter.LockoutUntilUtc
        };

        try
        {
            await _stateStore.SaveAsync(_runtimeState, cancellationToken);
        }
        catch
        {
            // Keep in-memory rate limit active
        }
    }

    private void SyncStartupRegistration()
    {
        try
        {
            if (CurrentConfig.StartInTrayWithWindows)
            {
                _startupService.RegisterStartup();
            }
            else
            {
                _startupService.UnregisterStartup();
            }
        }
        catch
        {
            // Non-fatal during passive startup sync
        }
    }

    public void Dispose()
    {
        _inputFilterService.Deactivate();
        _shutdownBlocker.DisableBlock();
        _gate.Dispose();
    }
}
