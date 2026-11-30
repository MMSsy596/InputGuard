using InputGuard.App.Interop;
using InputGuard.Core.Auth;
using InputGuard.Core.Input;
using InputGuard.Core.Runtime;

namespace InputGuard.App.Services;

/// <summary>
/// Manages zero-UI blind quick-unlock while in LockedStealth:
/// 1) Continuous blind password typing (debounced, IME-safe).
/// 2) Direct hardware fingerprint touch (via WinBio while HoverShieldWindow holds foreground focus).
/// </summary>
public sealed class StealthUnlockCoordinator : IDisposable
{
    private readonly LockCoordinator _coordinator;
    private readonly InputFilterService _inputFilterService;
    private readonly IFingerprintSensorService _fingerprintService;

    private CancellationTokenSource? _stealthBioCts;
    private CancellationTokenSource? _typingDebounceCts;

    public StealthUnlockCoordinator(
        LockCoordinator coordinator,
        InputFilterService inputFilterService,
        IFingerprintSensorService fingerprintService)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _inputFilterService = inputFilterService ?? throw new ArgumentNullException(nameof(inputFilterService));
        _fingerprintService = fingerprintService ?? throw new ArgumentNullException(nameof(fingerprintService));

        _inputFilterService.BlindPasswordTyped += OnBlindPasswordTyped;
    }

    public void SyncWithPhase()
    {
        var cfg = _coordinator.CurrentConfig;
        bool shouldRunStealthBio = _coordinator.Phase == LockPhase.LockedStealth
            && cfg.EnableBlindQuickUnlock
            && (cfg.EnableWindowsAuth || _coordinator.IsConfigCorrupted)
            && _fingerprintService.IsSensorEnrolledForCurrentUser();

        if (!shouldRunStealthBio)
        {
            StopStealthFingerprintLoop();
        }
        else if (_stealthBioCts is null || _stealthBioCts.IsCancellationRequested)
        {
            StartStealthFingerprintLoop();
        }

        if (_coordinator.Phase != LockPhase.LockedStealth)
        {
            CancelTypingDebounce();
        }
    }

    private void OnBlindPasswordTyped(IReadOnlyList<string> candidates, bool explicitEnterPressed)
    {
        if (_coordinator.Phase != LockPhase.LockedStealth || !_coordinator.CurrentConfig.EnableBlindQuickUnlock)
        {
            return;
        }

        CancelTypingDebounce();
        var cts = new CancellationTokenSource();
        _typingDebounceCts = cts;
        _ = EvaluateBlindTypingAsync(candidates, explicitEnterPressed, cts.Token);
    }

    private async Task EvaluateBlindTypingAsync(
        IReadOnlyList<string> candidates,
        bool explicitEnterPressed,
        CancellationToken token)
    {
        try
        {
            if (!explicitEnterPressed)
            {
                // Minimal debounce so rapid blind typing unlocks almost instantaneously right on the final character
                await Task.Delay(75, token);
            }

            if (token.IsCancellationRequested || _coordinator.Phase != LockPhase.LockedStealth)
            {
                return;
            }

            // First try fast in-memory App Password match (supports instant continuous unlock without Enter)
            bool unlockedByAppPass = await Task.Run(
                () => _coordinator.TryBlindQuickUnlockAsync(candidates, checkWindowsPasswordOnPrimary: false, token),
                token);

            if (unlockedByAppPass)
            {
                _inputFilterService.ResetStealthBuffer();
                return;
            }

            // Only verify Windows OS password (LogonUserW) when the owner explicitly presses Enter,
            // NEVER silently on partial paused keystrokes (which can trip Windows Account Lockout 1909).
            if (!explicitEnterPressed || (!_coordinator.CurrentConfig.EnableWindowsAuth && !_coordinator.IsConfigCorrupted))
            {
                return;
            }

            if (token.IsCancellationRequested || _coordinator.Phase != LockPhase.LockedStealth)
            {
                return;
            }

            await Task.Run(
                () => _coordinator.TryBlindQuickUnlockAsync(candidates, checkWindowsPasswordOnPrimary: true, token),
                token);

            _inputFilterService.ResetStealthBuffer();
        }
        catch (OperationCanceledException)
        {
            // Superseded by next keystroke
        }
    }

    private void StartStealthFingerprintLoop()
    {
        StopStealthFingerprintLoop();
        var cts = new CancellationTokenSource();
        _stealthBioCts = cts;
        _ = RunStealthFingerprintLoopAsync(cts.Token);
    }

    private void StopStealthFingerprintLoop()
    {
        if (_stealthBioCts is not null)
        {
            try { _stealthBioCts.Cancel(); } catch { /* ignore */ }
            _stealthBioCts.Dispose();
            _stealthBioCts = null;
        }
    }

    private async Task RunStealthFingerprintLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(120, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!token.IsCancellationRequested && _coordinator.Phase == LockPhase.LockedStealth)
        {
            if (_coordinator.AttemptLimiter.IsLockedOut(out _))
            {
                try { await Task.Delay(600, token); } catch (OperationCanceledException) { return; }
                continue;
            }

            string? sid = _coordinator.CurrentRuntimeState.LockedByUserSid;
            DirectFingerprintResult result = await _fingerprintService.CaptureAndVerifyAsync(
                sid,
                requireForegroundFocus: false,
                token);

            if (token.IsCancellationRequested || _coordinator.Phase != LockPhase.LockedStealth)
            {
                return;
            }

            switch (result)
            {
                case DirectFingerprintResult.Matched:
                {
                    UnlockOutcome outcome = await _coordinator.CompleteDirectFingerprintAttemptAsync(sensorMatched: true, token);
                    if (outcome.Status == UnlockStatus.Succeeded)
                    {
                        return;
                    }
                    break;
                }

                case DirectFingerprintResult.NoMatch:
                    await _coordinator.CompleteDirectFingerprintAttemptAsync(sensorMatched: false, token);
                    break;

                case DirectFingerprintResult.BadCapture:
                    // Immediately re-arm sensor
                    break;

                case DirectFingerprintResult.TransientRetry:
                    try { await Task.Delay(500, token); } catch (OperationCanceledException) { return; }
                    break;

                default:
                    return;
            }
        }
    }

    private void CancelTypingDebounce()
    {
        if (_typingDebounceCts is not null)
        {
            try { _typingDebounceCts.Cancel(); } catch { /* ignore */ }
            _typingDebounceCts.Dispose();
            _typingDebounceCts = null;
        }
    }

    public void Dispose()
    {
        _inputFilterService.BlindPasswordTyped -= OnBlindPasswordTyped;
        StopStealthFingerprintLoop();
        CancelTypingDebounce();
    }
}
