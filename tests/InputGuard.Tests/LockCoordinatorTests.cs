using InputGuard.Core.Auth;
using InputGuard.Core.Configuration;
using InputGuard.Core.Input;
using InputGuard.Core.Persistence;
using InputGuard.Core.Runtime;

namespace InputGuard.Tests;

public sealed class LockCoordinatorTests : IDisposable
{
    private readonly string _tempDir;

    public LockCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"InputGuardTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup race
        }
    }

    [Fact]
    public async Task EngageLock_BlocksSelfLockout_WhenBlankWindowsPasswordAndNoHelloAndNoAppPassword()
    {
        var harness = CreateHarness(
            helloAvailability: WindowsHelloAvailability.NotConfigured,
            blankWindowsPasswordWarning: true);

        await harness.Coordinator.InitializeAsync();

        var result = await harness.Coordinator.EngageLockAsync();
        Assert.False(result.Success);
        Assert.False(harness.Coordinator.IsLocked);
        Assert.False(harness.InputFilter.IsActive);
    }

    [Fact]
    public async Task FullLifecycle_Lock_SurviveSimulatedReboot_RateLimit_AndUnlockWithAppPassword()
    {
        var harness1 = CreateHarness();
        await harness1.Coordinator.InitializeAsync();

        var appPassConfig = AppConfig.CreateDefault() with
        {
            EnableWindowsAuth = false,
            EnableAppPassword = true,
            AppPasswordHash = PasswordHasher.HashPassword("Pin2468!"),
            PersistAcrossReboot = true
        };

        Assert.True((await harness1.Coordinator.SaveConfigAsync(appPassConfig)).Success);
        Assert.True((await harness1.Coordinator.EngageLockAsync()).Success);
        Assert.True(harness1.Coordinator.IsLocked);
        Assert.True(harness1.InputFilter.IsActive);
        Assert.True(harness1.ShutdownBlocker.IsBlocking);
        Assert.True(harness1.Startup.Registered);

        // Cannot mutate config while locked
        var illegalEdit = await harness1.Coordinator.SaveConfigAsync(AppConfig.CreateDefault());
        Assert.False(illegalEdit.Success);

        // Record 2 failed attempts before hard reboot
        Assert.Equal(UnlockStatus.InvalidCredentials, (await harness1.Coordinator.TryUnlockWithPasswordAsync("wrong1")).Status);
        Assert.Equal(UnlockStatus.InvalidCredentials, (await harness1.Coordinator.TryUnlockWithPasswordAsync("wrong2")).Status);

        harness1.Coordinator.Dispose();

        // Simulate PC reboot -> new coordinator instance loads persisted files
        var harness2 = CreateHarness();
        await harness2.Coordinator.InitializeAsync(launchedFromAutoStart: true);

        Assert.True(harness2.Coordinator.IsLocked);
        Assert.Equal(LockPhase.LockedStealth, harness2.Coordinator.Phase);
        Assert.Equal(2, harness2.Coordinator.AttemptLimiter.ConsecutiveFailures);
        Assert.True(harness2.InputFilter.IsActive);
        Assert.True(harness2.ShutdownBlocker.IsBlocking);

        // Unlock with valid App Password
        harness2.Coordinator.OpenUnlockPrompt();
        Assert.Equal(LockPhase.LockedPromptOpen, harness2.Coordinator.Phase);

        var unlockOutcome = await harness2.Coordinator.TryUnlockWithPasswordAsync("Pin2468!");
        Assert.Equal(UnlockStatus.Succeeded, unlockOutcome.Status);
        Assert.Equal(UnlockMethod.AppPassword, unlockOutcome.Method);
        Assert.False(harness2.Coordinator.IsLocked);
        Assert.False(harness2.InputFilter.IsActive);
        Assert.False(harness2.ShutdownBlocker.IsBlocking);
        Assert.True(harness2.Startup.Registered); // Keeps startup registered by default to preserve last state across reboot
        Assert.Equal(UnlockMethod.AppPassword, harness2.Coordinator.CurrentConfig.LastUsedUnlockMethod);

        harness2.Coordinator.Dispose();

        // Reboot again while last state was Unlocked -> stays Unlocked on startup!
        var harness3 = CreateHarness();
        await harness3.Coordinator.InitializeAsync(launchedFromAutoStart: true);
        Assert.False(harness3.Coordinator.IsLocked);
        Assert.Equal(LockPhase.Unlocked, harness3.Coordinator.Phase);
    }

    [Fact]
    public async Task DirectFingerprintUnlock_UnlocksWithoutPopup_RecordsMethod_AndRateLimitsFailures()
    {
        var harness = CreateHarness();
        await harness.Coordinator.InitializeAsync();
        Assert.True((await harness.Coordinator.EngageLockAsync()).Success);

        var mismatch = await harness.Coordinator.CompleteDirectFingerprintAttemptAsync(sensorMatched: false);
        Assert.Equal(UnlockStatus.InvalidCredentials, mismatch.Status);
        Assert.True(harness.Coordinator.IsLocked);
        Assert.Equal(1, harness.Coordinator.AttemptLimiter.ConsecutiveFailures);

        var match = await harness.Coordinator.CompleteDirectFingerprintAttemptAsync(sensorMatched: true);
        Assert.Equal(UnlockStatus.Succeeded, match.Status);
        Assert.Equal(UnlockMethod.DirectFingerprint, match.Method);
        Assert.False(harness.Coordinator.IsLocked);
        Assert.Equal(UnlockMethod.DirectFingerprint, harness.Coordinator.CurrentConfig.LastUsedUnlockMethod);
    }

    [Fact]
    public async Task LegacySchemaV1_MigratesCleanlyToV2_PreservingPasswordAndEnablingSystemAutoResume()
    {
        var hash = PasswordHasher.HashPassword("LegacyPass99");
        var v1Config = new AppConfig
        {
            SchemaVersion = 1,
            EnableWindowsAuth = false,
            EnableAppPassword = true,
            AppPasswordHash = hash,
            StartInTrayWithWindows = false
        };

        var store = new AtomicJsonStore<AppConfig>(Path.Combine(_tempDir, "config.json"), c => c.Validate().IsValid);
        await store.SaveAsync(v1Config);

        var harness = CreateHarness();
        await harness.Coordinator.InitializeAsync();

        Assert.False(harness.Coordinator.IsConfigCorrupted);
        Assert.Equal(AppConfig.CurrentSchemaVersion, harness.Coordinator.CurrentConfig.SchemaVersion);
        Assert.True(harness.Coordinator.CurrentConfig.StartInTrayWithWindows);
        Assert.True(harness.Coordinator.CurrentConfig.SuppressMouseHover);
        Assert.True(harness.Coordinator.CurrentConfig.ShowLockHud);
        Assert.True(harness.Coordinator.CurrentConfig.EnableBlindQuickUnlock);
        Assert.True(PasswordHasher.VerifyPassword("LegacyPass99", harness.Coordinator.CurrentConfig.AppPasswordHash));
    }

    [Fact]
    public async Task BlindQuickUnlock_UnlocksViaContinuousSuffixTyping_WithoutPenalizingPartialKeystrokes()
    {
        var harness = CreateHarness();
        await harness.Coordinator.InitializeAsync();

        var cfg = AppConfig.CreateDefault() with
        {
            EnableWindowsAuth = false,
            EnableAppPassword = true,
            AppPinKind = AppCredentialKind.Pin6Digits,
            AppPasswordHash = PasswordHasher.HashPassword("246810", AppCredentialKind.Pin6Digits),
            ShowLockHud = false,
            EnableBlindQuickUnlock = true
        };

        Assert.True((await harness.Coordinator.SaveConfigAsync(cfg)).Success);
        Assert.True((await harness.Coordinator.EngageLockAsync()).Success);

        // Simulate partial mid-word blind typing checks ("2468", "24681") -> must NOT trigger lockout
        for (int i = 0; i < 6; i++)
        {
            bool partial = await harness.Coordinator.TryBlindQuickUnlockAsync(new[] { "2468", "4681" }, checkWindowsPasswordOnPrimary: false);
            Assert.False(partial);
        }

        Assert.False(harness.Coordinator.AttemptLimiter.IsLockedOut(out _));
        Assert.True(harness.Coordinator.IsLocked);

        // Final keystroke completes suffix "246810" even with stray leading 'z' ("z246810")
        bool unlocked = await harness.Coordinator.TryBlindQuickUnlockAsync(new[] { "z246810", "246810" }, checkWindowsPasswordOnPrimary: false);
        Assert.True(unlocked);
        Assert.False(harness.Coordinator.IsLocked);
    }

    [Fact]
    public async Task OwnerVerificationWhileUnlocked_RequiresRealCredentials_ForExitOrSettings()
    {
        var harness = CreateHarness(helloAvailability: WindowsHelloAvailability.Available, validWindowsPassword: "OwnerWinPass!");
        await harness.Coordinator.InitializeAsync();

        var cfg = AppConfig.CreateDefault() with
        {
            EnableWindowsAuth = true,
            EnableAppPassword = true,
            AppPasswordHash = PasswordHasher.HashPassword("ExitPin#99")
        };
        Assert.True((await harness.Coordinator.SaveConfigAsync(cfg)).Success);
        Assert.False(harness.Coordinator.IsLocked);

        // Must NOT auto-succeed when Unlocked — wrong password must fail
        var wrong = await harness.Coordinator.VerifyOwnerPasswordAsync("WrongPin");
        Assert.Equal(UnlockStatus.InvalidCredentials, wrong.Status);

        // Correct App Password succeeds
        var okApp = await harness.Coordinator.VerifyOwnerPasswordAsync("ExitPin#99");
        Assert.Equal(UnlockStatus.Succeeded, okApp.Status);
        Assert.Equal(UnlockMethod.AppPassword, okApp.Method);

        // Direct Fingerprint & Windows Hello also verify cleanly while Unlocked
        var okFp = await harness.Coordinator.VerifyOwnerDirectFingerprintAsync(sensorMatched: true);
        Assert.Equal(UnlockStatus.Succeeded, okFp.Status);

        var okHello = await harness.Coordinator.VerifyOwnerWindowsHelloAsync(999);
        Assert.Equal(UnlockStatus.Succeeded, okHello.Status);
    }

    [Fact]
    public async Task CorruptedFilesOnAutoStart_FailsClosed_AndAllowsOwnerRecoveryViaWindowsAuth()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "config.json"), "{ invalid json");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "lock-state.json"), "corrupted!!!");

        var harness = CreateHarness(validWindowsPassword: "WinAccountPass123");
        await harness.Coordinator.InitializeAsync(launchedFromAutoStart: true);

        // Fails closed (remains locked) because auto-started with corrupted state
        Assert.True(harness.Coordinator.IsLocked);
        Assert.True(harness.Coordinator.IsConfigCorrupted);
        Assert.NotNull(harness.Coordinator.StartupDiagnosticWarning);

        // Wrong Windows password rejected
        var failTry = await harness.Coordinator.TryUnlockWithPasswordAsync("WrongPass");
        Assert.Equal(UnlockStatus.InvalidCredentials, failTry.Status);
        Assert.True(harness.Coordinator.IsLocked);

        // Genuine Windows owner password unlocks and heals corrupted config
        var okTry = await harness.Coordinator.TryUnlockWithPasswordAsync("WinAccountPass123");
        Assert.Equal(UnlockStatus.Succeeded, okTry.Status);
        Assert.Equal(UnlockMethod.WindowsPassword, okTry.Method);
        Assert.False(harness.Coordinator.IsLocked);
        Assert.False(harness.Coordinator.IsConfigCorrupted);
    }

    [Fact]
    public async Task HookActivationFailure_RollsBackLockStateAndShutdownBlockerCleanly()
    {
        var harness = CreateHarness(throwOnHookActivate: true);
        await harness.Coordinator.InitializeAsync();

        var result = await harness.Coordinator.EngageLockAsync();
        Assert.False(result.Success);
        Assert.False(harness.Coordinator.IsLocked);
        Assert.False(harness.ShutdownBlocker.IsBlocking);

        var savedState = harness.StateStore.Load();
        Assert.True(savedState.Status == StoreLoadStatus.Missing || savedState.Value?.IsLocked == false);
    }

    [Fact]
    public async Task ConcurrentDuplicateLockAndWindowsHelloUnlock_SerializesSafely()
    {
        var harness = CreateHarness(helloAvailability: WindowsHelloAvailability.Available);
        await harness.Coordinator.InitializeAsync();

        // Fire concurrent EngageLockAsync calls (duplicate user clicks / tray triggers)
        OperationResult[] lockResults = await Task.WhenAll(
            harness.Coordinator.EngageLockAsync(),
            harness.Coordinator.EngageLockAsync(),
            harness.Coordinator.EngageLockAsync());

        Assert.All(lockResults, r => Assert.True(r.Success));
        Assert.True(harness.Coordinator.IsLocked);

        // Unlock via Windows Hello
        var helloOutcome = await harness.Coordinator.TryUnlockWithWindowsHelloAsync(12345);
        Assert.Equal(UnlockStatus.Succeeded, helloOutcome.Status);
        Assert.Equal(UnlockMethod.WindowsHello, helloOutcome.Method);
        Assert.False(harness.Coordinator.IsLocked);
    }

    [Fact]
    public async Task UnlockFromPairedRemote_FailsClosedWhenRemoteDisabled_AndUnlocksCleanlyWhenEnabled()
    {
        var harness = CreateHarness();
        await harness.Coordinator.InitializeAsync();

        // Default config has EnableLanRemote == false -> remote unlock MUST fail closed
        Assert.True((await harness.Coordinator.EngageLockAsync()).Success);
        var blocked = await harness.Coordinator.UnlockFromPairedRemoteAsync();
        Assert.False(blocked.Success);
        Assert.True(harness.Coordinator.IsLocked);
        Assert.True(harness.InputFilter.IsActive);

        // Unlock normally, enable LAN remote, re-lock, then unlock from paired remote
        Assert.Equal(UnlockStatus.Succeeded, (await harness.Coordinator.TryUnlockWithPasswordAsync("WinPassword!")).Status);
        var remoteCfg = harness.Coordinator.CurrentConfig with
        {
            Productivity = harness.Coordinator.CurrentConfig.Productivity with { EnableLanRemote = true }
        };
        Assert.True((await harness.Coordinator.SaveConfigAsync(remoteCfg)).Success);

        Assert.True((await harness.Coordinator.EngageLockAsync()).Success);
        var okRemote = await harness.Coordinator.UnlockFromPairedRemoteAsync();
        Assert.True(okRemote.Success);
        Assert.False(harness.Coordinator.IsLocked);
        Assert.False(harness.InputFilter.IsActive);
        Assert.False(harness.StateStore.Load().Value!.IsLocked);
    }

    [Fact]
    public async Task PasswordUnlock_ReportsWindowsAccountLockedOut1909_WhileWindowsHelloRemainsFunctional()
    {
        var harness = CreateHarness(
            helloAvailability: WindowsHelloAvailability.Available,
            simulatedStatus: WindowsPasswordCheckStatus.AccountLockedOut);

        await harness.Coordinator.InitializeAsync();
        Assert.True((await harness.Coordinator.EngageLockAsync()).Success);

        var pwOutcome = await harness.Coordinator.TryUnlockWithPasswordAsync("WrongOrLockedPass");
        Assert.Equal(UnlockStatus.InvalidCredentials, pwOutcome.Status);
        Assert.Contains("1909", pwOutcome.Message, StringComparison.Ordinal);

        var helloOutcome = await harness.Coordinator.TryUnlockWithWindowsHelloAsync(0);
        Assert.Equal(UnlockStatus.Succeeded, helloOutcome.Status);
        Assert.Equal(UnlockMethod.WindowsHello, helloOutcome.Method);
        Assert.False(harness.Coordinator.IsLocked);
    }

    [Fact]
    public async Task UnlockFromBotApi_FailsClosedWhenDisabled_AndUnlocksCleanlyWhenEnabled()
    {
        var harness = CreateHarness();
        await harness.Coordinator.InitializeAsync();
        Assert.True((await harness.Coordinator.EngageLockAsync()).Success);

        // Must fail closed while Bot API is disabled
        var denied = await harness.Coordinator.UnlockFromBotApiAsync();
        Assert.False(denied.Success);
        Assert.True(harness.Coordinator.IsLocked);
        Assert.True(harness.InputFilter.IsActive);

        // Unlock normally, enable Bot API with token, re-lock, then unlock via Bot API
        Assert.Equal(UnlockStatus.Succeeded, (await harness.Coordinator.TryUnlockWithPasswordAsync("WinPassword!")).Status);
        var botCfg = harness.Coordinator.CurrentConfig with
        {
            BotApi = new BotApiConfig
            {
                Enabled = true,
                Port = 49825,
                LoopbackOnly = true,
                ApiToken = BotApiConfig.GenerateSecureToken()
            }
        };
        Assert.True((await harness.Coordinator.SaveConfigAsync(botCfg)).Success);

        Assert.True((await harness.Coordinator.EngageLockAsync()).Success);
        Assert.True(harness.Coordinator.IsLocked);

        var okBot = await harness.Coordinator.UnlockFromBotApiAsync();
        Assert.True(okBot.Success);
        Assert.False(harness.Coordinator.IsLocked);
        Assert.False(harness.InputFilter.IsActive);
        Assert.False(harness.StateStore.Load().Value!.IsLocked);
    }

    private TestHarness CreateHarness(
        WindowsHelloAvailability helloAvailability = WindowsHelloAvailability.Available,
        bool blankWindowsPasswordWarning = false,
        string validWindowsPassword = "WinPassword!",
        bool throwOnHookActivate = false,
        WindowsPasswordCheckStatus? simulatedStatus = null)
    {
        var configStore = new AtomicJsonStore<AppConfig>(
            Path.Combine(_tempDir, "config.json"),
            c => c.Validate().IsValid);

        var stateStore = new AtomicJsonStore<LockRuntimeState>(
            Path.Combine(_tempDir, "lock-state.json"),
            s => s.IsStructurallyValid());

        var inputFilter = new FakeInputFilterService { ThrowOnActivate = throwOnHookActivate };
        var shutdown = new FakeShutdownBlocker();
        var startup = new FakeStartupService();
        var session = new FakeSessionProvider(blankWindowsPasswordWarning);
        var winVerifier = new FakeWindowsVerifier(helloAvailability, validWindowsPassword) { SimulatedStatus = simulatedStatus };
        var limiter = new AuthAttemptLimiter();
        var authenticator = new UnlockAuthenticator(winVerifier, limiter);

        var coordinator = new LockCoordinator(
            configStore,
            stateStore,
            inputFilter,
            shutdown,
            startup,
            session,
            winVerifier,
            authenticator);

        return new TestHarness(coordinator, configStore, stateStore, inputFilter, shutdown, startup);
    }

    private sealed record TestHarness(
        LockCoordinator Coordinator,
        AtomicJsonStore<AppConfig> ConfigStore,
        AtomicJsonStore<LockRuntimeState> StateStore,
        FakeInputFilterService InputFilter,
        FakeShutdownBlocker ShutdownBlocker,
        FakeStartupService Startup);

    private sealed class FakeInputFilterService : IInputFilterService
    {
        public bool IsActive { get; private set; }
        public bool ThrowOnActivate { get; init; }

        public void Activate()
        {
            if (ThrowOnActivate)
            {
                throw new InvalidOperationException("Simulated Win32 hook registration failure.");
            }

            IsActive = true;
        }

        public void Deactivate() => IsActive = false;
    }

    private sealed class FakeShutdownBlocker : IShutdownBlocker
    {
        public bool IsBlocking { get; private set; }
        public void EnableBlock(string reason) => IsBlocking = true;
        public void DisableBlock() => IsBlocking = false;
    }

    private sealed class FakeStartupService : IStartupRegistrationService
    {
        public bool Registered { get; private set; }
        public bool IsRegistered() => Registered;
        public void RegisterStartup() => Registered = true;
        public void UnregisterStartup() => Registered = false;
    }

    private sealed class FakeSessionProvider(bool blankWarning) : IUserSessionProvider
    {
        public UserSessionIdentity GetCurrentSession() =>
            new("TestUser", "TESTPC", "S-1-5-21-1000", blankWarning);
    }

    private sealed class FakeWindowsVerifier(
        WindowsHelloAvailability availability,
        string expectedPassword) : IWindowsCredentialVerifier
    {
        public Task<WindowsAuthCapability> GetCapabilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new WindowsAuthCapability(availability, "TestUser", "TESTPC"));

        public bool VerifyAccountPassword(string password, string? targetUserName, string? targetDomain) =>
            string.Equals(password, expectedPassword, StringComparison.Ordinal);

        public WindowsPasswordCheckStatus VerifyAccountPasswordDetailed(string password, string? targetUserName, string? targetDomain) =>
            VerifyAccountPassword(password, targetUserName, targetDomain)
                ? WindowsPasswordCheckStatus.Succeeded
                : (SimulatedStatus ?? WindowsPasswordCheckStatus.InvalidCredentials);

        public WindowsPasswordCheckStatus? SimulatedStatus { get; init; }

        public Task<WindowsHelloVerifyStatus> VerifyWindowsHelloAsync(
            nint parentWindowHandle,
            string message,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(availability == WindowsHelloAvailability.Available
                ? WindowsHelloVerifyStatus.Verified
                : WindowsHelloVerifyStatus.NotAvailable);
    }
}
