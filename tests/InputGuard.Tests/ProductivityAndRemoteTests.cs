using InputGuard.Core.Auth;
using InputGuard.Core.Configuration;
using InputGuard.Core.Input;
using InputGuard.Core.Persistence;
using InputGuard.Core.Productivity;
using InputGuard.Core.Remote;

namespace InputGuard.Tests;

public sealed class ProductivityAndRemoteTests : IDisposable
{
    private readonly string _tempDir;

    public ProductivityAndRemoteTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"InputGuardProdTests_{Guid.NewGuid():N}");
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
    public void ProductivityConfig_ValidatesCollisionsRanges_AndMigratesFromV5()
    {
        var def = AppConfig.CreateDefault();
        Assert.True(def.Validate().IsValid);
        Assert.Equal("Ctrl + Alt + Space", def.Productivity.CommandPaletteHotkey.ToDisplayString());

        // Collision with UnlockHotkey (Ctrl + Alt + U) must fail validation
        var collidesUnlock = def with
        {
            Productivity = def.Productivity with { ScreenOcrHotkey = HotkeyChord.Default }
        };
        Assert.False(collidesUnlock.Validate().IsValid);

        // Collision with Companion Settings shortcut (Ctrl + Alt + Shift + U) must fail validation
        var collidesSettings = def with
        {
            Productivity = def.Productivity with { ColorPickerHotkey = HotkeyChord.Default.GetCompanionSettingsChord() }
        };
        Assert.False(collidesSettings.Validate().IsValid);

        // Duplicate between two productivity shortcuts must fail validation
        var duplicateInternal = def with
        {
            Productivity = def.Productivity with { ClipboardHubHotkey = def.Productivity.ScreenOcrHotkey }
        };
        Assert.False(duplicateInternal.Validate().IsValid);

        // Out-of-range port, clipboard limit, pomodoro and alarm snooze must fail
        Assert.False((def with { Productivity = def.Productivity with { LanRemotePort = 80 } }).Validate().IsValid);
        Assert.False((def with { Productivity = def.Productivity with { MaxClipboardItems = 5 } }).Validate().IsValid);
        Assert.False((def with { Productivity = def.Productivity with { PomodoroFocusMinutes = 0 } }).Validate().IsValid);
        Assert.False((def with { Productivity = def.Productivity with { TimerAlarmSnoozeMinutes = 0 } }).Validate().IsValid);
        Assert.False((def with { Productivity = def.Productivity with { TimerAlarmSnoozeMinutes = 61 } }).Validate().IsValid);

        Assert.Equal(10, ProductivityConfig.MaxTimerAlarmRingMinutes);
        Assert.Equal(10, def.Productivity.TimerAlarmSnoozeMinutes);
        Assert.Equal(10, (def.Productivity with { TimerAlarmSnoozeMinutes = 0 }).Normalize().TimerAlarmSnoozeMinutes);
        Assert.Equal(60, (def.Productivity with { TimerAlarmSnoozeMinutes = 999 }).Normalize().TimerAlarmSnoozeMinutes);
        Assert.True((def with { Productivity = def.Productivity with { TimerAlarmSnoozeMinutes = 15 } }).Validate().IsValid);

        // Schema v5 -> v6 migration populates clean defaults
        var v5Config = def with { SchemaVersion = 5, Productivity = null! };
        var migrated = v5Config.MigrateIfNeeded(out bool didMigrate);
        Assert.True(didMigrate);
        Assert.Equal(AppConfig.CurrentSchemaVersion, migrated.SchemaVersion);
        Assert.NotNull(migrated.Productivity);
        Assert.True(migrated.Validate().IsValid);
    }

    [Fact]
    public void QuickExpressionEvaluator_HandlesMathFunctionsAndHex_RejectsInvalidAndDivideByZero()
    {
        var r1 = QuickExpressionEvaluator.TryEvaluate("(1250 + 250) * 2");
        Assert.True(r1.IsValid);
        Assert.Equal(3000, r1.NumericValue, precision: 6);
        Assert.Equal("3,000", r1.FormattedDecimal);
        Assert.Equal("0xBB8", r1.FormattedHex);

        var r2 = QuickExpressionEvaluator.TryEvaluate("sqrt(144) + 0xFF");
        Assert.True(r2.IsValid);
        Assert.Equal(267, r2.NumericValue, precision: 6);

        var r3 = QuickExpressionEvaluator.TryEvaluate("2 ^ 10");
        Assert.True(r3.IsValid);
        Assert.Equal(1024, r3.NumericValue, precision: 6);

        // Plain non-math search words or standalone numbers must NOT trigger math banner
        Assert.False(QuickExpressionEvaluator.TryEvaluate("ocr").IsValid);
        Assert.False(QuickExpressionEvaluator.TryEvaluate("12345").IsValid);
        Assert.False(QuickExpressionEvaluator.TryEvaluate(string.Empty).IsValid);

        // Division by zero, negative sqrt, trailing tokens, and deep recursion rejected safely
        Assert.False(QuickExpressionEvaluator.TryEvaluate("100 / (5 - 5)").IsValid);
        Assert.False(QuickExpressionEvaluator.TryEvaluate("sqrt(-9)").IsValid);
        Assert.False(QuickExpressionEvaluator.TryEvaluate("10 + 20 abc").IsValid);
        Assert.False(QuickExpressionEvaluator.TryEvaluate(new string('(', 70) + "1+1" + new string(')', 70)).IsValid);
    }

    [Fact]
    public async Task ClipboardHistoryManager_Deduplicates_PreservesPinned_PersistsSnippets_AndRejectsCorruptData()
    {
        string path = Path.Combine(_tempDir, "clip.json");
        var store = new AtomicJsonStore<ClipboardStoreSnapshot>(path, s => s.IsStructurallyValid());

        using (var mgr = new ClipboardHistoryManager(store))
        {
            mgr.Initialize();

            // Blank/whitespace ignored
            Assert.False(await mgr.RecordClipboardTextAsync("   ", 10));

            await mgr.RecordClipboardTextAsync("First item", 10);
            await mgr.RecordClipboardTextAsync("Second item", 10);

            // Pin "First item"
            string firstId = mgr.QueryEntries().Last().Id;
            Assert.True(await mgr.TogglePinAsync(firstId));

            // Deduplicate "Second item" -> stays 2 entries total, "Second item" moves above unpinned
            await mgr.RecordClipboardTextAsync("Second item", 10, "OCR");
            Assert.Equal(2, mgr.QueryEntries().Count);

            // Fill 12 more unpinned items with maxUnpinned = 10 -> pinned "First item" MUST survive!
            for (int i = 1; i <= 12; i++)
            {
                await mgr.RecordClipboardTextAsync($"Item #{i}", maxUnpinnedItems: 10);
            }

            var all = mgr.QueryEntries();
            Assert.Equal(11, all.Count); // 1 pinned + 10 unpinned
            Assert.True(all[0].IsPinned);
            Assert.Equal("First item", all[0].Text);

            // Upsert & validate snippets
            var badSnippet = await mgr.UpsertSnippetAsync(null, "", "/x", "body");
            Assert.False(badSnippet.Success);

            var okSnippet = await mgr.UpsertSnippetAsync(null, "Work Email", "/mail", "hello@company.vn");
            Assert.True(okSnippet.Success);
        }

        // Reload in fresh manager instance -> verifies atomic persistence
        using (var reloaded = new ClipboardHistoryManager(store))
        {
            reloaded.Initialize();
            Assert.Equal(11, reloaded.QueryEntries().Count);
            Assert.Single(reloaded.QuerySnippets("/mail"));
            await reloaded.ClearUnpinnedEntriesAsync();
            Assert.Single(reloaded.QueryEntries()); // Pinned item remains
        }

        // Corrupt file on disk -> store reports Corrupted and manager starts clean without throwing
        await File.WriteAllTextAsync(path, "{ broken json");
        Assert.Equal(StoreLoadStatus.Corrupted, store.Load().Status);

        // Duplicate entry IDs fail structural referential integrity validation
        var dupIdSnapshot = new ClipboardStoreSnapshot
        {
            Entries = new[]
            {
                new ClipboardEntryRecord { Id = "same", Text = "A" },
                new ClipboardEntryRecord { Id = "same", Text = "B" }
            }
        };
        Assert.False(dupIdSnapshot.IsStructurallyValid());
    }

    [Fact]
    public void QrCodeMatrix_EncodesPairingUrls_PreservesFinderInvariants_AndRejectsOversizedPayload()
    {
        var qrShort = QrCodeMatrix.Encode("http://192.168.1.15:49820/?pair=0123456789abcdef0123456789abcdef");
        Assert.InRange(qrShort.Size, 21, 49);
        Assert.Equal(1, qrShort.Size % 4); // 17 + 4*v is always congruent to 1 mod 4

        // Top-left, top-right, bottom-left finder centers (3,3), (size-4,3), (3,size-4) are always dark
        Assert.True(qrShort[3, 3]);
        Assert.True(qrShort[qrShort.Size - 4, 3]);
        Assert.True(qrShort[3, qrShort.Size - 4]);
        // Always-dark module at (8, size - 8)
        Assert.True(qrShort[8, qrShort.Size - 8]);
        // Out-of-bounds indexer returns false safely
        Assert.False(qrShort[-1, 0]);
        Assert.False(qrShort[qrShort.Size, qrShort.Size]);

        // Version 7+ (payload ~120 bytes) exercises version info blocks
        var qrV7 = QrCodeMatrix.Encode(new string('A', 120));
        Assert.Equal(45, qrV7.Size);

        // Payload > MaxByteCapacity (666 bytes) rejected deterministically
        Assert.Throws<ArgumentOutOfRangeException>(() => QrCodeMatrix.Encode(new string('X', QrCodeMatrix.MaxByteCapacity + 1)));
    }

    [Fact]
    public void RemoteSessionGate_EnforcesPairingExpiry_RateLimiting_SlidingTokens_AndSafeCommandBounds()
    {
        DateTimeOffset fakeNow = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        var limiter = new AuthAttemptLimiter(() => fakeNow);
        var gate = new RemoteSessionGate(limiter, () => fakeNow);

        string secret = gate.GetOrRefreshPairingSecret();
        Assert.Equal(32, secret.Length);

        // Wrong pairing secret rejected and counted toward brute-force lockout
        Assert.False(gate.TryVerifyPairingSecretAndIssueSession("deadbeef", out _, out _));

        // Valid pairing secret issues 64-char hex Bearer token
        Assert.True(gate.TryVerifyPairingSecretAndIssueSession(secret, out string token, out _));
        Assert.Equal(64, token.Length);
        Assert.True(gate.ValidateSessionToken($"Bearer {token}"));
        Assert.Equal(1, gate.ActiveSessionCount);

        // Advance 9 hours without activity -> session expires cleanly
        fakeNow = fakeNow.AddHours(9);
        Assert.False(gate.ValidateSessionToken(token));
        Assert.Equal(0, gate.ActiveSessionCount);

        // RevokeAllSessions invalidates active tokens and rotates QR secret
        string token2 = gate.RecordVerifiedPasswordAndIssueSession();
        Assert.True(gate.ValidateSessionToken(token2));
        gate.RevokeAllSessions();
        Assert.False(gate.ValidateSessionToken(token2));

        // Clamp and whitelist checks
        Assert.Equal((-1500, 1500), RemoteSessionGate.ClampMouseDelta(-99999, 99999));
        Assert.Equal(2400, RemoteSessionGate.ClampWheelDelta(50000));
        Assert.True(RemoteSessionGate.TryParseSafeKey("MediaPlayPause", out var parsedKey));
        Assert.Equal(RemoteKeyCommand.MediaPlayPause, parsedKey);
        Assert.False(RemoteSessionGate.TryParseSafeKey("ArbitraryShellExec", out _));
        Assert.False(RemoteSessionGate.TryParseSafeKey("999", out _));
    }

    [Fact]
    public void DynamicIslandModels_DeduplicateNotifications_EnforceRingCapacity_AndFormatMediaSources()
    {
        DateTimeOffset now = new(2026, 11, 25, 14, 0, 0, TimeSpan.Zero);
        var feed = new NotificationFeedBuffer(maxItems: 4, dedupeWindow: TimeSpan.FromSeconds(5), clock: () => now);

        // Blank rejected
        Assert.False(feed.TryAccept("App", "   ", "", out _));

        // First accepted, identical within 5s deduplicated
        Assert.True(feed.TryAccept("InputGuard", "Đã mở khóa", "", out var first));
        Assert.NotNull(first);
        Assert.False(feed.TryAccept("InputGuard", "Đã mở khóa", "", out _));

        // After 6s, same message accepted again
        now = now.AddSeconds(6);
        Assert.True(feed.TryAccept("InputGuard", "Đã mở khóa", "", out _));

        // Ring buffer caps at maxItems = 4
        for (int i = 1; i <= 5; i++)
        {
            Assert.True(feed.TryAccept("System", $"Msg {i}", "Body", out _));
        }

        var recent = feed.GetRecent();
        Assert.Equal(4, recent.Count);
        Assert.Equal("Msg 5", recent[0].Title);

        // Single-item dismissal for Notification Center screen
        Assert.True(feed.RemoveById(recent[1].Id));
        Assert.False(feed.RemoveById("missing-id"));
        Assert.False(feed.RemoveById(null));
        Assert.Equal(3, feed.GetRecent().Count);

        // Badge fallback must only fire when unread count strictly increases and no recent toast arrived
        Assert.False(WpnToastPayloadParser.ShouldEmitBadgeFallback(32, 32, hasRecentToast: false));
        Assert.False(WpnToastPayloadParser.ShouldEmitBadgeFallback(32, 28, hasRecentToast: false));
        Assert.False(WpnToastPayloadParser.ShouldEmitBadgeFallback(0, 0, hasRecentToast: false));
        Assert.False(WpnToastPayloadParser.ShouldEmitBadgeFallback(32, 33, hasRecentToast: true));
        Assert.True(WpnToastPayloadParser.ShouldEmitBadgeFallback(32, 33, hasRecentToast: false));
        Assert.True(WpnToastPayloadParser.ShouldEmitBadgeFallback(0, 1, hasRecentToast: false));

        // Safe URL extraction from toast launch attribute or notification text
        Assert.True(WpnToastPayloadParser.TryExtractSafeActionUrl("action=open;url=https://github.com/org/repo)", "Title", "Body", out string? launchUrl));
        Assert.Equal("https://github.com/org/repo", launchUrl);
        Assert.True(WpnToastPayloadParser.TryExtractSafeActionUrl(null, "Check this", "Open https://example.com/test?a=1.", out string? bodyUrl));
        Assert.Equal("https://example.com/test?a=1", bodyUrl);
        Assert.False(WpnToastPayloadParser.TryExtractSafeActionUrl("javascript:alert(1)", "file:///C:/Windows/win.ini", "no links", out _));

        // Per-app mute registry: silent, snoozed (auto-expire), permanent block, unmute
        var muteClock = now;
        var muteReg = new NotificationMuteRegistry(() => muteClock);
        muteReg.SetSilent("Unigram", TimeSpan.FromMinutes(30));
        muteReg.SetSnoozed("Zalo", TimeSpan.FromHours(1));
        muteReg.SetBlockedPermanently("Discord");
        Assert.Equal(NotificationMuteMode.Silent, muteReg.GetMode("unigram"));
        Assert.Equal(NotificationMuteMode.Snoozed, muteReg.GetMode("Zalo"));
        Assert.Equal(NotificationMuteMode.Blocked, muteReg.GetMode("Discord"));
        Assert.Equal(3, muteReg.GetActiveRulesCount());
        Assert.Equal(new[] { "Discord" }, muteReg.GetPermanentBlockedApps());

        muteClock = muteClock.AddMinutes(31);
        Assert.Equal(NotificationMuteMode.Active, muteReg.GetMode("Unigram"));
        Assert.Equal(NotificationMuteMode.Snoozed, muteReg.GetMode("Zalo"));
        Assert.Equal(NotificationMuteMode.Blocked, muteReg.GetMode("Discord"));

        int muteChangedCount = 0;
        muteReg.Changed += () => muteChangedCount++;
        muteReg.UnmuteAll();
        Assert.Equal(1, muteChangedCount);
        Assert.Equal(0, muteReg.GetActiveRulesCount());
        Assert.Equal(NotificationMuteMode.Active, muteReg.GetMode("Discord"));

        int feedChangedCount = 0;
        feed.Changed += () => feedChangedCount++;
        feed.Clear();
        Assert.Equal(1, feedChangedCount);
        Assert.Empty(feed.GetRecent());

        // Per-monitor enable/disable matching (supports any number of monitors)
        var defaultIslandCfg = DynamicIslandConfig.CreateDefault();
        Assert.True(defaultIslandCfg.IsMonitorEnabled(@"\\.\DISPLAY1"));
        Assert.True(defaultIslandCfg.IsMonitorEnabled(@"\\.\DISPLAY2"));
        Assert.True(defaultIslandCfg.IsMonitorEnabled(@"\\.\DISPLAY3"));

        var secondDisabledCfg = defaultIslandCfg with
        {
            DisabledMonitorDeviceNames = new[] { @"\\.\DISPLAY2" }
        };
        Assert.True(secondDisabledCfg.IsMonitorEnabled(@"\\.\DISPLAY1"));
        Assert.False(secondDisabledCfg.IsMonitorEnabled(@"\\.\display2"));
        Assert.True(secondDisabledCfg.IsMonitorEnabled(@"\\.\DISPLAY3"));

        var masterOffCfg = secondDisabledCfg with { EnableDynamicIsland = false };
        Assert.False(masterOffCfg.IsMonitorEnabled(@"\\.\DISPLAY1"));
        Assert.False(masterOffCfg.IsMonitorEnabled(@"\\.\DISPLAY3"));

        // Media source friendly formatting & config validation
        Assert.Equal("Spotify", MediaPlaybackSnapshot.FormatSourceAppName("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"));
        Assert.Equal("Google Chrome", MediaPlaybackSnapshot.FormatSourceAppName(@"C:\Program Files\Google\Chrome\Application\chrome.exe"));
        Assert.Equal("Trình phát nhạc", MediaPlaybackSnapshot.FormatSourceAppName(null));

        var badIslandCfg = AppConfig.CreateDefault() with
        {
            Productivity = ProductivityConfig.CreateDefault() with
            {
                Island = new DynamicIslandConfig { IdleMode = (DynamicIslandIdleMode)99 }
            }
        };
        Assert.False(badIslandCfg.Validate().IsValid);

        // Global popup transparency config normalization & validation
        var normalizedTransparent = (AppearanceConfig.CreateDefault() with
        {
            EnablePopupTransparency = true,
            PopupOpacityPercent = 10
        }).Normalize();
        Assert.True(normalizedTransparent.EnablePopupTransparency);
        Assert.Equal(AppearanceConfig.MinPopupOpacityPercent, normalizedTransparent.PopupOpacityPercent);
        Assert.True(normalizedTransparent.Validate().IsValid);
        Assert.False((AppearanceConfig.CreateDefault() with { PopupOpacityPercent = 10 }).Validate().IsValid);
    }

    [Fact]
    public async Task DropShelfManager_SanitizesTraversalAndReservedNames_PrunesDeletedFiles_AndResolvesCollisions()
    {
        // Path traversal & reserved DOS names stripped safely
        Assert.Equal("secret.pdf", DropShelfManager.SanitizeIncomingFileName("../../etc/secret.pdf"));
        Assert.Equal("photo.jpg", DropShelfManager.SanitizeIncomingFileName(@"C:\Windows\System32\photo.jpg"));
        Assert.Equal("_CON.txt", DropShelfManager.SanitizeIncomingFileName("CON.txt"));
        Assert.Equal("_NUL", DropShelfManager.SanitizeIncomingFileName("NUL"));
        Assert.StartsWith("file_", DropShelfManager.SanitizeIncomingFileName(".."));

        // Unique target path avoids overwriting existing user files
        string dropDir = Path.Combine(_tempDir, "airdrop");
        string p1 = DropShelfManager.ResolveUniqueTargetPath(dropDir, "report.pdf");
        await File.WriteAllTextAsync(p1, "v1");
        string p2 = DropShelfManager.ResolveUniqueTargetPath(dropDir, "report.pdf");
        Assert.NotEqual(p1, p2);
        Assert.EndsWith("report (1).pdf", p2);

        // Shelf referential integrity: ignores non-existent files and auto-prunes deleted ones
        var shelf = new DropShelfManager();
        Assert.Equal(0, shelf.AddExistingFiles(new[] { Path.Combine(_tempDir, "missing.txt") }));
        Assert.Equal(1, shelf.AddExistingFiles(new[] { p1 }, "Phone AirDrop"));

        var items = shelf.GetItems();
        Assert.Single(items);
        Assert.NotNull(shelf.TryGetItemById(items[0].Id));
        Assert.Null(shelf.TryGetItemById("../../bad"));

        // Deleting underlying file removes orphan from shelf automatically
        File.Delete(p1);
        Assert.Empty(shelf.GetItems());
    }

    [Fact]
    public void WindowLayoutCalculator_HandlesDwmShadowCompensation_MultiMonitor_NightSchedule_AndConfigBounds()
    {
        // Primary monitor 1920x1040 work area with 7px invisible DWM shadow border on Left/Right/Bottom
        var work = new ScreenRect(0, 0, 1920, 1040);
        var shadow = new FrameShadowPadding(7, 0, 7, 7);

        ScreenRect left = WindowLayoutCalculator.ComputeSnappedBounds(work, WindowSnapPreset.LeftHalf, shadow);
        Assert.Equal(-7, left.Left);
        Assert.Equal(0, left.Top);
        Assert.Equal(967, left.Right);
        Assert.Equal(1047, left.Bottom);

        // Secondary monitor with negative coordinates (-1920..0)
        var leftMonitor = new ScreenRect(-1920, 0, 0, 1080);
        ScreenRect rightHalfOnLeftMon = WindowLayoutCalculator.ComputeSnappedBounds(leftMonitor, WindowSnapPreset.RightHalf);
        Assert.Equal(-960, rightHalfOnLeftMon.Left);
        Assert.Equal(0, rightHalfOnLeftMon.Right);

        // Night schedule 21:00 -> 06:00
        Assert.True(WindowLayoutCalculator.IsWithinNightSchedule(new TimeOnly(22, 30)));
        Assert.True(WindowLayoutCalculator.IsWithinNightSchedule(new TimeOnly(5, 15)));
        Assert.False(WindowLayoutCalculator.IsWithinNightSchedule(new TimeOnly(14, 0)));

        // Auto-lock & Night filter bounds validation
        var def = AppConfig.CreateDefault();
        Assert.True(def.Validate().IsValid);
        Assert.Equal("Ctrl + Alt + Left", def.Productivity.SnapLeftHotkey.ToDisplayString());
        Assert.False((def with { Productivity = def.Productivity with { AutoLockIdleMinutes = -1 } }).Validate().IsValid);
        Assert.False((def with { Productivity = def.Productivity with { NightWarmStrengthPercent = 95 } }).Validate().IsValid);
    }

    [Fact]
    public void SpringValue_ConvergesSmoothly_HandlesImpulsesAndOvershoot_AndStaysFiniteOnExtremeDeltas()
    {
        var spring = new SpringValue(initialValue: 168.0, stiffness: 410.0, damping: 24.0);
        Assert.True(spring.IsAtRest);

        spring.SetTarget(416.0);
        Assert.False(spring.IsAtRest);

        bool sawOvershoot = false;
        int frames = 0;
        while (spring.Step(1.0 / 60.0) && frames < 300)
        {
            frames++;
            Assert.False(double.IsNaN(spring.Position));
            Assert.False(double.IsInfinity(spring.Position));
            if (spring.Position > 416.05)
            {
                sawOvershoot = true;
            }
        }

        Assert.True(sawOvershoot); // Under-damped spring exhibits subtle organic iPhone bounce
        Assert.True(spring.IsAtRest);
        Assert.Equal(416.0, spring.Position);
        Assert.Equal(0.0, spring.Velocity);

        // Impulse kick & safety against NaN / negative / massive sleep-resume dt
        spring.AddImpulse(250.0);
        Assert.False(spring.IsAtRest);
        spring.SetTarget(double.NaN); // Ignored safely
        Assert.Equal(416.0, spring.Target);

        _ = spring.Step(-5.0);
        _ = spring.Step(double.PositiveInfinity);
        _ = spring.Step(15.0); // Clamped safely to MaxFrameDeltaSeconds
        Assert.True(double.IsFinite(spring.Position));

        spring.SnapTo(200.0);
        Assert.True(spring.IsAtRest);
        Assert.Equal(200.0, spring.Position);
    }

    [Fact]
    public void MediaColorExtractor_ExtractsVibrantAlbumAccent_AndFallsBackGracefullyOnGrayOrEmptyInput()
    {
        // Empty or truncated buffers -> signature cyan (#38BDF8)
        Assert.Equal(((byte)0x38, (byte)0xBD, (byte)0xF8), MediaColorExtractor.ExtractVibrantAccent(ReadOnlySpan<byte>.Empty));
        Assert.Equal(((byte)0x38, (byte)0xBD, (byte)0xF8), MediaColorExtractor.ExtractVibrantAccent(new byte[] { 1, 2 }));

        // Pure black, white, and neutral gray pixels -> falls back to default cyan
        byte[] achromaticBgra =
        [
            0, 0, 0, 255,
            255, 255, 255, 255,
            120, 120, 120, 255,
            122, 120, 121, 255
        ];
        Assert.Equal(((byte)0x38, (byte)0xBD, (byte)0xF8), MediaColorExtractor.ExtractVibrantAccent(achromaticBgra));

        // Album cover with dark background + vivid coral-crimson artwork (BGRA: B=40, G=55, R=190, A=255)
        byte[] crimsonCover =
        [
            10, 10, 10, 255,
            12, 12, 12, 255,
            40, 55, 190, 255,
            35, 50, 185, 255
        ];
        var (r, g, b) = MediaColorExtractor.ExtractVibrantAccent(crimsonCover);
        Assert.True(r > 210); // Boosted luminance for high visibility on obsidian island
        Assert.True(r > g + 100);
        Assert.True(r > b + 100);
    }

    [Fact]
    public void SnippetTriggerMatcher_EnforcesWordBoundaries_SupportsBackspaceFix_AndPrefersLongestTrigger()
    {
        var snippets = new List<TextSnippetRecord>
        {
            new() { Title = "Personal Mail", Trigger = "/mail", Content = "me@example.com" },
            new() { Title = "Work Mail", Trigger = "/email", Content = "work@company.vn" },
            new() { Title = "Greeting", Trigger = "hi", Content = "Xin chào!" },
            new() { Title = "Too Short", Trigger = "/", Content = "ignored" }
        };

        var matcher = new SnippetTriggerMatcher();

        // 1. URL containing "/mail" without word boundary MUST NOT false-fire
        foreach (char c in "https://github.com/mail") matcher.AppendChar(c);
        Assert.False(matcher.EvaluateOnWordDelimiter(snippets).IsMatch);

        // 2. Mid-word substring "sushi" MUST NOT match "hi"
        foreach (char c in "sushi") matcher.AppendChar(c);
        Assert.False(matcher.EvaluateOnWordDelimiter(snippets).IsMatch);

        // 3. Word-boundary after space + typo fixed with Backspace ("/maik" -> BS -> "l")
        foreach (char c in "/maik") matcher.AppendChar(c);
        matcher.HandleBackspace();
        matcher.AppendChar('l');
        SnippetMatchResult m1 = matcher.EvaluateOnWordDelimiter(snippets);
        Assert.True(m1.IsMatch);
        Assert.Equal("me@example.com", m1.Content);
        Assert.Equal(5, m1.BackspaceCount);

        // 4. Longest trigger wins when "/email" is typed
        foreach (char c in "/email") matcher.AppendChar(c);
        SnippetMatchResult m2 = matcher.EvaluateOnWordDelimiter(snippets);
        Assert.True(m2.IsMatch);
        Assert.Equal("work@company.vn", m2.Content);
        Assert.Equal(6, m2.BackspaceCount);
    }

    [Fact]
    public void QuickTimerParser_ParsesFlexibleDurationsAndLabels_WhileRejectingMathUnitsAndInvalidBounds()
    {
        var t1 = QuickTimerParser.TryParse("5m pha trà");
        Assert.True(t1.IsValid);
        Assert.Equal(TimeSpan.FromMinutes(5), t1.Duration);
        Assert.Equal("pha trà", t1.Label);
        Assert.Equal("05:00", t1.FormattedDuration);

        var t2 = QuickTimerParser.TryParse("1h30m đọc tài liệu");
        Assert.True(t2.IsValid);
        Assert.Equal(TimeSpan.FromMinutes(90), t2.Duration);
        Assert.Equal("01:30:00", t2.FormattedDuration);

        var t3 = QuickTimerParser.TryParse("hẹn giờ 20 phút nghỉ mắt");
        Assert.True(t3.IsValid);
        Assert.Equal(TimeSpan.FromMinutes(20), t3.Duration);
        Assert.Equal("nghỉ mắt", t3.Label);

        var t4 = QuickTimerParser.TryParse("90s");
        Assert.True(t4.IsValid);
        Assert.Equal(TimeSpan.FromSeconds(90), t4.Duration);

        // Rejects too short, too long, unit conversions, math, and normal search queries
        Assert.False(QuickTimerParser.TryParse("2s").IsValid);
        Assert.False(QuickTimerParser.TryParse("0m").IsValid);
        Assert.False(QuickTimerParser.TryParse("24h").IsValid);
        Assert.False(QuickTimerParser.TryParse("10m to ft").IsValid);
        Assert.False(QuickTimerParser.TryParse("5m * 2").IsValid);
        Assert.False(QuickTimerParser.TryParse("mp3 player").IsValid);
        Assert.False(QuickTimerParser.TryParse("42").IsValid); // Bare number without "timer" prefix is not a timer
    }

    [Fact]
    public void QuickExpressionEvaluator_HandlesMoneySuffixes_NaturalPercentages_Units_Colors_AndConfigMigration()
    {
        // Money / magnitude suffixes
        Assert.Equal(1_400_000, QuickExpressionEvaluator.TryEvaluate("350k * 4").NumericValue);
        Assert.Equal(1_220_000, QuickExpressionEvaluator.TryEvaluate("1.5tr - 280k").NumericValue);
        Assert.Equal(200_000_000, QuickExpressionEvaluator.TryEvaluate("2.4ty / 12").NumericValue);

        // Natural percentages ("of" / "của" & additive/subtractive tax/discount)
        Assert.Equal(360_000, QuickExpressionEvaluator.TryEvaluate("15% of 2.4tr").NumericValue);
        Assert.Equal(100_000, QuickExpressionEvaluator.TryEvaluate("20% của 500k").NumericValue);
        Assert.Equal(550_000, QuickExpressionEvaluator.TryEvaluate("500k + 10%").NumericValue);
        Assert.Equal(1_020_000, QuickExpressionEvaluator.TryEvaluate("1.2tr - 15%").NumericValue);

        // Binary modulo invariant MUST remain intact!
        Assert.Equal(2, QuickExpressionEvaluator.TryEvaluate("17 % 5").NumericValue);

        // Offline unit & color conversions
        var gb = QuickExpressionEvaluator.TryEvaluate("2048 mb to gb");
        Assert.True(gb.IsValid);
        Assert.Equal("2 GB", gb.FormattedDecimal);

        var rem = QuickExpressionEvaluator.TryEvaluate("24px to rem");
        Assert.True(rem.IsValid);
        Assert.Equal("1.5rem", rem.FormattedDecimal);

        var tempF = QuickExpressionEvaluator.TryEvaluate("100c to f");
        Assert.True(tempF.IsValid);
        Assert.Equal("212 °F", tempF.FormattedDecimal);

        var hexCol = QuickExpressionEvaluator.TryEvaluate("#38BDF8");
        Assert.True(hexCol.IsValid);
        Assert.Equal("rgb(56, 189, 248)", hexCol.FormattedDecimal);

        // Never invent live currency exchange rates offline
        Assert.False(QuickExpressionEvaluator.TryEvaluate("100 usd to vnd").IsValid);

        // Legacy config migration where MicMuteHotkey is null and Ctrl+Alt+M was already used by another slot
        var legacyProd = ProductivityConfig.CreateDefault() with
        {
            ColorPickerHotkey = new(InputGuard.Core.Input.HotkeyModifiers.Ctrl | InputGuard.Core.Input.HotkeyModifiers.Alt, InputGuard.Core.Input.VirtualKeys.M),
            MicMuteHotkey = null!
        };
        var migrated = (AppConfig.CreateDefault() with { Productivity = legacyProd }).MigrateIfNeeded(out _);
        Assert.True(migrated.Validate().IsValid);
        Assert.NotEqual(migrated.Productivity.ColorPickerHotkey, migrated.Productivity.MicMuteHotkey);
    }

    [Fact]
    public void SnippetTemplateExpander_ExpandsDateTimeAndClipboardSinglePass_WithoutRecursiveInjectionOrBreakingMustacheCode()
    {
        var sampleTime = new DateTimeOffset(2026, 11, 25, 23, 55, 0, TimeSpan.FromHours(7)); // Wednesday

        string out1 = SnippetTemplateExpander.Expand(
            "Hôm nay {{day}}, {{date}} ({{isodate}}) lúc {{time}} — {{clip}}",
            sampleTime,
            "https://example.com");

        Assert.Equal("Hôm nay Thứ Tư, 25/11/2026 (2026-11-25) lúc 23:55 — https://example.com", out1);

        // Adversarial test: clipboard containing "{{clip}}" or "{{date}}" MUST NOT expand recursively!
        string adversarial = SnippetTemplateExpander.Expand(
            "Paste: {{clip}}",
            sampleTime,
            "{{clip}} and {{date}}");
        Assert.Equal("Paste: {{clip}} and {{date}}", adversarial);

        // Vue / Mustache / Handlebars code snippets with custom variables must remain untouched
        string codeTemplate = "<div>{{user.name}} - {{ date }}</div>";
        Assert.Equal("<div>{{user.name}} - 25/11/2026</div>", SnippetTemplateExpander.Expand(codeTemplate, sampleTime, null));
    }

    [Fact]
    public async Task PortableBackupManager_RoundTripsValidData_NeverLeaksPasswordsOrUnpinnedHistory_AndRejectsUntrustedPayloads()
    {
        var storePath = Path.Combine(_tempDir, "clip-backup-test.json");
        var clipStore = new AtomicJsonStore<ClipboardStoreSnapshot>(storePath, s => s.IsStructurallyValid());
        using var history = new ClipboardHistoryManager(clipStore);
        history.Initialize();

        await history.RecordClipboardTextAsync("Secret temporary copied OTP 991203", 40, "Copy");
        await history.RecordClipboardTextAsync("Pinned company tax ID 0101234567", 40, "Copy");
        var pinnedItem = history.QueryEntries().First(e => e.Text.Contains("0101234567"));
        await history.TogglePinAsync(pinnedItem.Id);
        await history.UpsertSnippetAsync(null, "Ngày báo cáo", "/ngay", "Báo cáo ngày {{date}}");

        var sourcePinHash = PasswordHasher.HashPassword("2468", AppCredentialKind.Pin4Digits);
        var sourceConfig = AppConfig.CreateDefault() with
        {
            EnableAppPassword = true,
            AppPinKind = AppCredentialKind.Pin4Digits,
            AppPasswordHash = sourcePinHash
        };

        var sourceNote = new StickyNoteState { Content = "Nhớ gửi báo cáo", IsVisibleOnDesktop = true };

        string exportedJson = PortableBackupManager.CreateExportJson(
            sourceConfig,
            history.QuerySnippets(),
            history.QueryEntries(),
            sourceNote);

        // Security checks on exported JSON: never contains password salt/hash or unpinned clipboard items!
        Assert.DoesNotContain(sourcePinHash.HashBase64, exportedJson);
        Assert.DoesNotContain("991203", exportedJson);
        Assert.Contains("0101234567", exportedJson);
        Assert.Contains("/ngay", exportedJson);

        // Destination machine has its own complex password — importing backup MUST preserve destination auth!
        var destHash = PasswordHasher.HashPassword("MyDestSecret#99", AppCredentialKind.AlphanumericSymbols);
        var destConfig = AppConfig.CreateDefault() with
        {
            EnableAppPassword = true,
            AppPinKind = AppCredentialKind.AlphanumericSymbols,
            AppPasswordHash = destHash
        };

        var plan = PortableBackupManager.ValidateAndPrepareImport(exportedJson, destConfig);
        Assert.True(plan.IsValid);
        Assert.NotNull(plan.MergedConfig);
        Assert.Equal(destHash.HashBase64, plan.MergedConfig!.AppPasswordHash!.HashBase64);
        Assert.Single(plan.Snippets);
        Assert.Single(plan.PinnedEntries);
        Assert.Equal("Nhớ gửi báo cáo", plan.StickyNote?.Content);

        // Merge into fresh ClipboardHistoryManager
        var destStore = new AtomicJsonStore<ClipboardStoreSnapshot>(Path.Combine(_tempDir, "dest-clip.json"), s => s.IsStructurallyValid());
        using var destHistory = new ClipboardHistoryManager(destStore);
        destHistory.Initialize();
        var (impSnip, impPin) = await destHistory.ImportBackupItemsAsync(plan.Snippets, plan.PinnedEntries);
        Assert.Equal(1, impSnip);
        Assert.Equal(1, impPin);

        // Reject untrusted / corrupted / bypass payloads (fail-closed)
        Assert.False(PortableBackupManager.ValidateAndPrepareImport("{ bad json", destConfig).IsValid);
        Assert.False(PortableBackupManager.ValidateAndPrepareImport("""{"FormatId":"WrongApp","SchemaVersion":1}""", destConfig).IsValid);
        Assert.False(PortableBackupManager.ValidateAndPrepareImport(exportedJson.Replace("\"SchemaVersion\": 1", "\"SchemaVersion\": 99"), destConfig).IsValid);

        // Empty LockTargets bypass attempt rejected
        var emptyScopeDoc = System.Text.Json.JsonSerializer.Deserialize<PortableBackupDocument>(exportedJson)! with
        {
            LockTargets = new InputGuard.Core.Input.LockTargetRules
            {
                KeyboardDevices = InputGuard.Core.Input.KeyboardDeviceTargets.None,
                KeyboardZones = InputGuard.Core.Input.KeyboardZoneTargets.None,
                PointerTargets = InputGuard.Core.Input.PointerDeviceTargets.None
            }
        };
        Assert.False(PortableBackupManager.ValidateAndPrepareImport(
            System.Text.Json.JsonSerializer.Serialize(emptyScopeDoc), destConfig).IsValid);
    }

    [Fact]
    public void ThemePaletteCatalog_AndAppearanceConfig_ValidateThemesIconsCpuMathAndBackupRoundTrip()
    {
        Assert.Equal(10, ThemePaletteCatalog.AllThemes.Count);
        Assert.True(ThemePaletteCatalog.GetTheme(AppThemePreset.PearlDaylight).IsLightTheme);
        Assert.True(ThemePaletteCatalog.GetTheme(AppThemePreset.WarmLatteLight).IsLightTheme);
        Assert.True(ThemePaletteCatalog.GetTheme(AppThemePreset.SakuraBlossomLight).IsLightTheme);
        Assert.False(ThemePaletteCatalog.GetTheme(AppThemePreset.CyberNeonViolet).IsLightTheme);

        // Contrast invariant across all 10 themes (7 Dark + 3 Light)
        foreach (var theme in ThemePaletteCatalog.AllThemes)
        {
            int bgLum = (theme.BgPrimary.R * 299 + theme.BgPrimary.G * 587 + theme.BgPrimary.B * 114) / 1000;
            int fgLum = (theme.TextPrimary.R * 299 + theme.TextPrimary.G * 587 + theme.TextPrimary.B * 114) / 1000;
            Assert.True(Math.Abs(fgLum - bgLum) >= 150, $"Low contrast on theme {theme.DisplayName}");
        }

        // Icon pack vector definitions non-empty
        foreach (IslandIconPack pack in Enum.GetValues<IslandIconPack>())
        {
            var (name, svgPath) = ThemePaletteCatalog.GetIconPackMetadata(pack);
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.StartsWith("M", svgPath);
        }

        // CPU delta math (Win32 GetSystemTimes: lpKernelTime includes lpIdleTime)
        Assert.Equal(25, ThemePaletteCatalog.ComputeCpuUsagePercent(100, 120, 30, 175, 205, 45));
        Assert.Equal(0, ThemePaletteCatalog.ComputeCpuUsagePercent(100, 120, 30, 200, 220, 30));
        Assert.Equal(100, ThemePaletteCatalog.ComputeCpuUsagePercent(100, 120, 30, 100, 170, 80));
        Assert.Equal(0, ThemePaletteCatalog.ComputeCpuUsagePercent(500, 500, 500, 100, 100, 100)); // Retrograde safe

        // Appearance validation & normalization
        var normalized = new AppearanceConfig
        {
            CustomIslandMotto = "   ",
            DesktopWidgetOpacityPercent = 10,
            DesktopWidgetLeftDip = double.NaN,
            DesktopWidgetTopDip = double.PositiveInfinity
        }.Normalize();

        Assert.Equal("Tập trung & Sáng tạo", normalized.CustomIslandMotto);
        Assert.Equal(40, normalized.DesktopWidgetOpacityPercent);
        Assert.Null(normalized.DesktopWidgetLeftDip);
        Assert.Null(normalized.DesktopWidgetTopDip);
        Assert.True(normalized.Validate().IsValid);

        Assert.False((normalized with { Theme = (AppThemePreset)99 }).Validate().IsValid);
        Assert.False((normalized with { DesktopWidgetOpacityPercent = 15 }).Validate().IsValid);

        // Backup round-trip preserves custom Theme, Accent, Icon Pack & Widget style
        var customCfg = AppConfig.CreateDefault() with
        {
            Appearance = new AppearanceConfig
            {
                Theme = AppThemePreset.CyberNeonViolet,
                AccentOverride = AccentColorChoice.RosePink,
                IconPack = IslandIconPack.CatNeko,
                IslandWidgetMode = IslandIdleWidgetMode.ClockAndBattery,
                EnableDesktopWidget = true,
                DesktopWidgetStyle = DesktopWidgetPreset.VinylMediaHub,
                CustomIslandMotto = "Hoàn thành mục tiêu 🚀"
            }
        };

        string backupJson = PortableBackupManager.CreateExportJson(customCfg, Array.Empty<TextSnippetRecord>(), Array.Empty<ClipboardEntryRecord>(), null);
        var restored = PortableBackupManager.ValidateAndPrepareImport(backupJson, AppConfig.CreateDefault());
        Assert.True(restored.IsValid);
        Assert.Equal(AppThemePreset.CyberNeonViolet, restored.MergedConfig!.Appearance.Theme);
        Assert.Equal(AccentColorChoice.RosePink, restored.MergedConfig.Appearance.AccentOverride);
        Assert.Equal(IslandIconPack.CatNeko, restored.MergedConfig.Appearance.IconPack);
        Assert.Equal(DesktopWidgetPreset.VinylMediaHub, restored.MergedConfig.Appearance.DesktopWidgetStyle);
    }

    [Fact]
    public void All90ThemeAndAccentCombinations_GuaranteeWcagContrastAndConsistentIslandPolarity()
    {
        foreach (AppThemePreset preset in Enum.GetValues<AppThemePreset>())
        {
            foreach (AccentColorChoice accent in Enum.GetValues<AccentColorChoice>())
            {
                ResolvedThemePalette p = ThemePaletteCatalog.ResolvePalette(preset, accent);
                ThemePaletteDefinition t = p.Theme;
                string ctx = $"[{preset} × {accent}]";

                // 1. Dynamic Island & Overlay polarity must ALWAYS match Theme polarity (no dark capsule + light buttons mismatch!)
                double islandLum = ThemePaletteCatalog.ComputeRelativeLuminance(t.IslandSurfaceBottom);
                if (t.IsLightTheme)
                {
                    Assert.True(islandLum > 0.72, $"{ctx} Light theme must use light frosted Island surface (got L={islandLum:F3})");
                }
                else
                {
                    Assert.True(islandLum < 0.10, $"{ctx} Dark theme must use dark glass Island surface (got L={islandLum:F3})");
                }

                // 2. Primary Typography >= 8.0:1 (WCAG AAA) across all surfaces & buttons
                foreach (RgbTriplet bg in new[] { t.BgPrimary, t.BgCardTop, t.BgCardBottom, t.BgInput, p.SubtlePanelBg, p.SecondaryButtonBg, t.IslandSurfaceTop, t.IslandSurfaceBottom })
                {
                    double ratio = ThemePaletteCatalog.ComputeContrastRatio(t.TextPrimary, bg);
                    Assert.True(ratio >= 8.0, $"{ctx} TextPrimary contrast {ratio:F2} < 8.0 on {bg.ToHex()}");
                }

                // 3. Secondary Typography >= 4.5:1 (WCAG AA) across cards, panels & Island
                foreach (RgbTriplet bg in new[] { t.BgPrimary, t.BgCardTop, t.BgCardBottom, p.SubtlePanelBg, t.IslandSurfaceTop, t.IslandSurfaceBottom })
                {
                    double ratio = ThemePaletteCatalog.ComputeContrastRatio(t.TextSecondary, bg);
                    Assert.True(ratio >= 4.5, $"{ctx} TextSecondary contrast {ratio:F2} < 4.5 on {bg.ToHex()}");
                }

                // 4. Secondary text chroma discipline: prevent neon color-clashing ("đối màu") on body text
                int maxChannel = Math.Max(t.TextSecondary.R, Math.Max(t.TextSecondary.G, t.TextSecondary.B));
                int minChannel = Math.Min(t.TextSecondary.R, Math.Min(t.TextSecondary.G, t.TextSecondary.B));
                Assert.True(maxChannel - minChannel <= 48, $"{ctx} TextSecondary {t.TextSecondary.ToHex()} is overly saturated (chroma={maxChannel - minChannel}) and clashes with custom accents");

                // 5. Muted / Placeholder Typography >= 3.5:1
                foreach (RgbTriplet bg in new[] { t.BgInput, t.BgCardTop, p.SubtlePanelBg })
                {
                    double ratio = ThemePaletteCatalog.ComputeContrastRatio(p.TextMuted, bg);
                    Assert.True(ratio >= 3.5, $"{ctx} TextMuted contrast {ratio:F2} < 3.5 on {bg.ToHex()}");
                }

                // 6. Accent Text / Icons / Hotkey Badges >= 4.5:1 (WCAG AA) on both Light & Dark cards
                foreach (RgbTriplet bg in new[] { t.BgPrimary, t.BgCardTop, t.BgCardBottom, p.SubtlePanelBg })
                {
                    double ratio = ThemePaletteCatalog.ComputeContrastRatio(p.AccentText, bg);
                    Assert.True(ratio >= 4.5, $"{ctx} AccentText {p.AccentText.ToHex()} contrast {ratio:F2} < 4.5 on {bg.ToHex()}");
                }

                // 7. Primary Button & Active Nav Tab TextOnAccent >= 4.5:1 across entire fill gradient
                double btnTopRatio = ThemePaletteCatalog.ComputeContrastRatio(p.TextOnAccent, p.AccentFillTop);
                double btnBotRatio = ThemePaletteCatalog.ComputeContrastRatio(p.TextOnAccent, p.AccentFillBottom);
                Assert.True(btnTopRatio >= 4.5, $"{ctx} TextOnAccent contrast {btnTopRatio:F2} < 4.5 on AccentFillTop {p.AccentFillTop.ToHex()}");
                Assert.True(btnBotRatio >= 4.5, $"{ctx} TextOnAccent contrast {btnBotRatio:F2} < 4.5 on AccentFillBottom {p.AccentFillBottom.ToHex()}");

                // 8. Semantic Banners & Recovery Card >= 4.7:1 on Light & Dark modes
                Assert.True(ThemePaletteCatalog.ComputeContrastRatio(p.SuccessText, p.SuccessSoftBg) >= 4.7, $"{ctx} Success banner contrast failed");
                Assert.True(ThemePaletteCatalog.ComputeContrastRatio(p.WarningText, p.WarningSoftBg) >= 4.7, $"{ctx} Warning banner contrast failed");
                Assert.True(ThemePaletteCatalog.ComputeContrastRatio(p.DangerText, p.DangerSoftBg) >= 4.7, $"{ctx} Danger banner contrast failed");
                Assert.True(ThemePaletteCatalog.ComputeContrastRatio(p.InfoText, p.InfoSoftBg) >= 4.7, $"{ctx} Info banner contrast failed");
            }
        }
    }

    [Fact]
    public void WpnToastPayloadParser_ParsesRealFocusModeToastXml_PromotesDuplicateAppTitles_AndRejectsDtdOrSelfLoops()
    {
        // 1. Real-world Electron / Antigravity toast where <text>[0] equals app name
        byte[] agyXml = System.Text.Encoding.UTF8.GetBytes(
            "<toast><visual><binding template=\"ToastGeneric\"><text>Antigravity</text><text>Agent finished: Build &amp; Test OK</text></binding></visual></toast>");

        Assert.True(WpnToastPayloadParser.TryParseToastXml(agyXml, "electron.app.Antigravity", out string app1, out string title1, out string body1));
        Assert.Equal("Antigravity", app1);
        Assert.Equal("Agent finished: Build & Test OK", title1);
        Assert.Equal(string.Empty, body1);
        Assert.Equal("⚡", WpnToastPayloadParser.PickIconForApp(app1));

        // 2. Multi-line chat toast with attribution placement & secondary fallback binding
        byte[] chatXml = System.Text.Encoding.UTF8.GetBytes(
            "<toast><visual>" +
            "<binding template='ToastGeneric'><text placement='attribution'>Tin nhắn trực tiếp</text><text>Minh Anh</text><text>Chiều nay họp lúc 14:00 nhé</text></binding>" +
            "<binding template='ToastText02'><text>Duplicate Should Be Ignored</text></binding>" +
            "</visual></toast>");

        Assert.True(WpnToastPayloadParser.TryParseToastXml(chatXml, "Telegram.TelegramDesktop", out string app2, out string title2, out string body2));
        Assert.Equal("Telegram", app2);
        Assert.Equal("Minh Anh", title2);
        Assert.Equal("Chiều nay họp lúc 14:00 nhé", body2);
        Assert.Equal("💬", WpnToastPayloadParser.PickIconForApp(app2));

        // 3. AUMID formatting across UWP, Win32 paths, and reverse-DNS
        Assert.Equal("Microsoft Edge", WpnToastPayloadParser.FormatToastAppName("Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!App"));
        Assert.Equal("OpenVPN", WpnToastPayloadParser.FormatToastAppName("org.openvpn.client"));
        Assert.Equal("PowerShell", WpnToastPayloadParser.FormatToastAppName(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe"));

        // 4. Reject self-application loop & adversarial XXE / DTD / malformed XML
        Assert.False(WpnToastPayloadParser.TryParseToastXml(agyXml, "InputGuard.Desktop", out _, out _, out _));

        byte[] xxeXml = System.Text.Encoding.UTF8.GetBytes(
            "<!DOCTYPE toast [<!ENTITY xxe 'boom'>]><toast><visual><binding><text>&xxe;</text></binding></visual></toast>");
        Assert.False(WpnToastPayloadParser.TryParseToastXml(xxeXml, "MSEdge", out _, out _, out _));
        Assert.False(WpnToastPayloadParser.TryParseToastXml(System.Text.Encoding.UTF8.GetBytes("<toast><unclosed>"), "MSEdge", out _, out _, out _));
        Assert.False(WpnToastPayloadParser.TryParseToastXml(ReadOnlySpan<byte>.Empty, "MSEdge", out _, out _, out _));

        // 5. Web Push embedded origins, FMess, and Custom Popup Apps (Zalo / Messenger unread badges)
        Assert.Equal("Facebook", WpnToastPayloadParser.FormatToastAppName("Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!MSEDGE#https://www.facebook.com/"));
        Assert.Equal("ChatGPT", WpnToastPayloadParser.FormatToastAppName("MSEdge#https://chatgpt.com/"));
        Assert.Equal("Messenger (FMess)", WpnToastPayloadParser.FormatToastAppName("io.github.toanbku.fmess"));

        Assert.True(WpnToastPayloadParser.TryClassifyCustomPopupProcess("Zalo", out string zaloName));
        Assert.Equal("Zalo", zaloName);
        Assert.True(WpnToastPayloadParser.TryClassifyCustomPopupProcess("FMess.exe", out string fmessName));
        Assert.Equal("Messenger (FMess)", fmessName);
        Assert.False(WpnToastPayloadParser.TryClassifyCustomPopupProcess("explorer", out _));

        Assert.True(WpnToastPayloadParser.TryExtractUnreadCountFromTitle("Zalo (3)", out int unread1) && unread1 == 3);
        Assert.True(WpnToastPayloadParser.TryExtractUnreadCountFromTitle("(12) Messenger", out int unread2) && unread2 == 12);
        Assert.False(WpnToastPayloadParser.TryExtractUnreadCountFromTitle("Zalo", out _));
        Assert.False(WpnToastPayloadParser.TryExtractUnreadCountFromTitle("Báo cáo năm (2026)", out _));
    }

    [Fact]
    public void OcrCandidateSelector_PicksChineseOverEmptyEnglish_VietnameseAccentedOverUnaccented_AndEnglishOnAscii()
    {
        // 1. Pure Chinese region: en-US returns empty string, zh-Hans-CN recognizes Chinese ideographs
        var cjkCandidates = new[]
        {
            new OcrCandidateResult("en-US", "English (United States)", string.Empty),
            new OcrCandidateResult("zh-Hans-CN", "中文(简体)", "你好世界，欢迎使用系统")
        };
        OcrCandidateResult? bestCjk = OcrCandidateSelector.SelectBestResult(cjkCandidates);
        Assert.NotNull(bestCjk);
        Assert.Equal("zh-Hans-CN", bestCjk!.LanguageTag);
        Assert.Equal("你好世界，欢迎使用系统", bestCjk.ExtractedText);

        // 2. Mixed Chinese + English UI label: zh-Hans-CN beats partial ASCII-only en-US
        var mixedCjk = new[]
        {
            new OcrCandidateResult("en-US", "English", "Codex login"),
            new OcrCandidateResult("zh-Hans-CN", "中文(简体)", "其他书签 Codex login")
        };
        Assert.Equal("zh-Hans-CN", OcrCandidateSelector.SelectBestResult(mixedCjk)!.LanguageTag);

        // 3. Vietnamese text with diacritics: offline Vietnamese addon beats unaccented en-US
        var vietCandidates = new[]
        {
            new OcrCandidateResult("en-US", "English", "Bao cao hoat dong cac Khu cong nghiep cuoi thang 11/2026"),
            new OcrCandidateResult("tess:vie", "Tiếng Việt (Offline)", "Báo cáo hoạt động các Khu công nghiệp cuối tháng 11/2026")
        };
        OcrCandidateResult? bestViet = OcrCandidateSelector.SelectBestResult(vietCandidates);
        Assert.NotNull(bestViet);
        Assert.Equal("tess:vie", bestViet!.LanguageTag);
        Assert.Contains("hoạt động", bestViet.ExtractedText);

        // 4. Pure English ASCII text: fast WinRT en-US is preferred over addon when zero Vietnamese diacritics exist
        var engCandidates = new[]
        {
            new OcrCandidateResult("en-US", "English", "System Settings and Privacy Shield"),
            new OcrCandidateResult("tess:vie", "Tiếng Việt (Offline)", "System Settings and Privacy Shield")
        };
        Assert.Equal("en-US", OcrCandidateSelector.SelectBestResult(engCandidates)!.LanguageTag);

        // 5. Blank / whitespace region returns null cleanly
        var blankCandidates = new[]
        {
            new OcrCandidateResult("en-US", "English", "   "),
            new OcrCandidateResult("zh-Hans-CN", "中文", string.Empty)
        };
        Assert.Null(OcrCandidateSelector.SelectBestResult(blankCandidates));

        // 6. CJK inter-character spacing normalization (fixes Windows.Media.Ocr "你 好 世 界" while preserving Latin spaces)
        Assert.Equal("你好世界，欢迎使用系统", OcrCandidateSelector.NormalizeCjkInterCharacterSpacing("你 好 世 界 ， 欢 迎 使 用 系 统"));
        Assert.Equal("其他书签 Codex login", OcrCandidateSelector.NormalizeCjkInterCharacterSpacing("其 他 书 签 Codex login"));

        // 7. Mixed-sentence multi-script detection & scoring (Vietnamese + Chinese + English in ONE sentence)
        var initialMixed = new[]
        {
            new OcrCandidateResult("tess:vie", "Tiếng Việt", "Báo cáo dự án: XX/#F InputGuard hoàn tất"),
            new OcrCandidateResult("zh-Hans-CN", "中文(简体)", "Bao cao du an: 欢迎使用 InputGuard hoan tat")
        };
        Assert.Equal("vie+chi_sim", OcrCandidateSelector.SelectBestCombinedSpecForMixedText(["vie", "chi_sim"], initialMixed));

        // Combined candidate preserving BOTH Chinese ideographs AND Vietnamese diacritics wins over either single-language engine
        var withCombined = new[]
        {
            initialMixed[0],
            initialMixed[1],
            new OcrCandidateResult("tess:vie+chi_sim", "🌐 Đa ngữ", "Báo cáo dự án: 欢迎使用 InputGuard hoàn tất")
        };
        Assert.Equal("tess:vie+chi_sim", OcrCandidateSelector.SelectBestResult(withCombined)!.LanguageTag);

        // Spec parser validation & bundle canonicalization
        Assert.Equal(["vie", "chi_sim"], OcrCandidateSelector.ParseValidAddonSpec("tess:VIE + chi_sim"));
        Assert.Empty(OcrCandidateSelector.ParseValidAddonSpec("vie+unknown_lang"));
        Assert.Empty(OcrCandidateSelector.ParseValidAddonSpec(""));
    }

    [Fact]
    public void OcrWindowLayoutCalculator_MatchesSelectionDimensions_AlignsForSideBySideOrBelowComparison_AndClampsSafely()
    {
        var workArea = new ScreenRect(0, 0, 1920, 1032);

        // 1. Standard wide paragraph selection (720 x 160 at (200, 180)) -> placed directly below, aligned left, exact editor size
        OcrWindowLayoutPlan p1 = OcrWindowLayoutCalculator.ComputeLayout(200, 180, 720, 160, workArea, recognizedLineCount: 6);
        Assert.Equal(720, p1.EditorWidthDip);
        Assert.Equal(160, p1.EditorHeightDip);
        Assert.Equal(720 + OcrWindowLayoutCalculator.HorizontalChromeDip, p1.WindowWidthDip);
        Assert.Equal(160 + OcrWindowLayoutCalculator.VerticalChromeDip, p1.WindowHeightDip);
        Assert.Equal(200 - OcrWindowLayoutCalculator.LeftEditorOffsetDip, p1.WindowLeftDip);
        Assert.Equal(180 + 160 + 8, p1.WindowTopDip);
        Assert.InRange(p1.RecommendedFontSize, 13.0, 15.0);

        // 2. Selection near bottom edge (300, 820, 600 x 140) -> no room below, snaps cleanly ABOVE selection
        OcrWindowLayoutPlan p2 = OcrWindowLayoutCalculator.ComputeLayout(300, 820, 600, 140, workArea, recognizedLineCount: 4);
        Assert.Equal(600, p2.EditorWidthDip);
        Assert.Equal(140, p2.EditorHeightDip);
        Assert.True(p2.WindowTopDip + p2.WindowHeightDip <= 820);
        Assert.True(p2.WindowTopDip >= workArea.Top);

        // 3. Tall narrow sidebar column (120, 100, 240 x 820) -> preserves 240px editor wrap width while placing side-by-side to the right
        OcrWindowLayoutPlan p3 = OcrWindowLayoutCalculator.ComputeLayout(120, 100, 240, 820, workArea, recognizedLineCount: 30);
        Assert.Equal(240, p3.EditorWidthDip);
        Assert.Equal(OcrWindowLayoutCalculator.MinToolbarWidthDip, p3.WindowWidthDip);
        Assert.True(p3.WindowLeftDip >= 120 + 240);
        Assert.True(p3.WindowTopDip + p3.WindowHeightDip <= workArea.Bottom);

        // 4. Tiny selection (50, 50, 90 x 26) -> respects usable minimums and never overflows
        OcrWindowLayoutPlan p4 = OcrWindowLayoutCalculator.ComputeLayout(50, 50, 90, 26, workArea, recognizedLineCount: 1);
        Assert.True(p4.EditorWidthDip >= OcrWindowLayoutCalculator.MinEditorWidthDip);
        Assert.True(p4.EditorHeightDip >= OcrWindowLayoutCalculator.MinEditorHeightDip);
        Assert.True(p4.WindowWidthDip >= OcrWindowLayoutCalculator.MinToolbarWidthDip);
        Assert.Equal(15.0, p4.RecommendedFontSize);
    }

    [Fact]
    public void LockProtection_BlocksWinD_AltTab_CtrlTab_AndMigratesAutoHideLockNoticeSafely()
    {
        // 1. Config migration from v8 defaults AutoHideLockNotice = true, while explicit false on v9 is preserved across backup roundtrip
        var v8Cfg = AppConfig.CreateDefault() with { SchemaVersion = 8, AutoHideLockNotice = false };
        var migratedFromV8 = v8Cfg.MigrateIfNeeded(out bool migratedFlag);
        Assert.True(migratedFlag);
        Assert.Equal(AppConfig.CurrentSchemaVersion, migratedFromV8.SchemaVersion);
        Assert.True(migratedFromV8.AutoHideLockNotice);

        var explicitPersist = AppConfig.CreateDefault() with { ShowLockHud = true, AutoHideLockNotice = false };
        string json = PortableBackupManager.CreateExportJson(explicitPersist, Array.Empty<TextSnippetRecord>(), Array.Empty<ClipboardEntryRecord>(), null);
        var plan = PortableBackupManager.ValidateAndPrepareImport(json, AppConfig.CreateDefault());
        Assert.True(plan.IsValid);
        Assert.False(plan.MergedConfig!.AutoHideLockNotice);

        // 2. Win+D, LWin up/down, Alt+Tab, Ctrl+Tab, and text typing are ALL suppressed in LockedStealth
        var tracker = new UnlockChordTracker(HotkeyChord.Default);
        var policy = new InputFilterPolicy(tracker);
        var ctx = new KeyboardPolicyContext(
            LockPhase.LockedStealth,
            AllowVolumeKeys: true,
            AllowMediaKeys: true,
            IsForegroundAuthorizedForCredentialInput: false,
            Targets: LockTargetRules.CreateFullLock());

        Assert.True(policy.EvaluateKey(VirtualKeys.LWin, isKeyDown: true, 100, in ctx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.D, isKeyDown: true, 120, in ctx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.LWin, isKeyDown: false, 140, in ctx).SuppressKey); // Prevent Start menu on LWin KeyUp
        Assert.True(policy.EvaluateKey(VirtualKeys.LMenu, isKeyDown: true, 200, in ctx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.Tab, isKeyDown: true, 220, in ctx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.LMenu, isKeyDown: false, 240, in ctx).SuppressKey); // Release Alt cleanly
        Assert.True(policy.EvaluateKey(VirtualKeys.LControl, isKeyDown: true, 300, in ctx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.Tab, isKeyDown: true, 320, in ctx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.LControl, isKeyDown: false, 340, in ctx).SuppressKey);

        // 3. Thread safety of UnlockChordTracker & StealthPasswordBuffer under concurrent hook/UI calls
        var buf = new StealthPasswordBuffer();
        Parallel.For(0, 200, i =>
        {
            tracker.ProcessKeyEvent(VirtualKeys.LControl, isKeyDown: true, 1000 + i);
            _ = tracker.GetActiveModifiers(1000 + i);
            buf.ProcessKeyEvent(VirtualKeys.A + (i % 26), isKeyDown: true, false, false, 1000 + i);
            if (i % 15 == 0)
            {
                tracker.Reset();
                buf.Reset();
            }
            _ = buf.BuildCandidates();
        });

        // 4. Regression: Swallowed LWin KeyUp (e.g. Start Menu stealing focus) MUST NOT permanently jam Ctrl+Alt+U unlock!
        var winTracker = new UnlockChordTracker(HotkeyChord.Default, staleModifierTimeoutMs: 8_000);
        winTracker.ProcessKeyEvent(VirtualKeys.LWin, isKeyDown: true, timestampMs: 1_000);
        // Right within <1.2s guard window, LWin blocks accidental combo
        Assert.True(winTracker.IsWinKeyHeld(1_500));
        // After guard expires (>1.2s), even repeated typing of Ctrl/Alt/U MUST NOT keep LWin alive
        Assert.False(winTracker.IsWinKeyHeld(2_500));
        winTracker.ProcessKeyEvent(VirtualKeys.LControl, isKeyDown: true, timestampMs: 2_500);
        winTracker.ProcessKeyEvent(VirtualKeys.LMenu, isKeyDown: true, timestampMs: 2_510);
        Assert.True(winTracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: true, timestampMs: 2_520));
    }

    [Fact]
    public void BotApiConfig_AndAuthenticator_EnforceTokenPolicy_PortCollision_RateLimiting_AndBackupIsolation()
    {
        // 1. Validate port bounds, LAN collision, and token strength
        string token = BotApiConfig.GenerateSecureToken();
        Assert.True(token.Length >= BotApiConfig.MinTokenLength);

        Assert.False(new BotApiConfig { Enabled = true, Port = 80, ApiToken = token }.Validate().IsValid);
        Assert.False(new BotApiConfig { Enabled = true, Port = 49820, ApiToken = token }.Validate(lanRemotePortIfEnabled: 49820).IsValid);
        Assert.False(new BotApiConfig { Enabled = true, Port = 49825, ApiToken = null }.Validate().IsValid);
        Assert.False(new BotApiConfig { Enabled = true, Port = 49825, ApiToken = "short" }.Validate().IsValid);
        Assert.False(new BotApiConfig { Enabled = true, Port = 49825, ApiToken = "token with spaces 1234567890" }.Validate().IsValid);

        var validBotCfg = new BotApiConfig { Enabled = true, Port = 49825, LoopbackOnly = true, ApiToken = token };
        Assert.True(validBotCfg.Validate(lanRemotePortIfEnabled: 49820).IsValid);

        // 2. Token NEVER leaks into portable backups and destination BotApi settings stay intact on import
        var srcCfg = AppConfig.CreateDefault() with { BotApi = validBotCfg };
        string exportedJson = PortableBackupManager.CreateExportJson(
            srcCfg,
            Array.Empty<TextSnippetRecord>(),
            Array.Empty<ClipboardEntryRecord>(),
            null);
        Assert.DoesNotContain(token, exportedJson, StringComparison.Ordinal);

        string destSecret = BotApiConfig.GenerateSecureToken();
        var destCfg = AppConfig.CreateDefault() with
        {
            BotApi = new BotApiConfig { Enabled = true, Port = 49830, LoopbackOnly = false, ApiToken = destSecret }
        };
        var importPlan = PortableBackupManager.ValidateAndPrepareImport(exportedJson, destCfg);
        Assert.True(importPlan.IsValid);
        Assert.Equal(destSecret, importPlan.MergedConfig!.BotApi.ApiToken);
        Assert.Equal(49830, importPlan.MergedConfig.BotApi.Port);

        // 3. Authenticator accepts Bearer and X-Api-Key in constant time, and rate-limits repeated brute force
        DateTimeOffset now = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
        var auth = new BotApiAuthenticator(new InputGuard.Core.Auth.AuthAttemptLimiter(() => now));

        Assert.Equal(BotApiAuthStatus.Disabled, auth.ValidateRequest(false, token, $"Bearer {token}", null).Status);
        Assert.Equal(BotApiAuthStatus.Authorized, auth.ValidateRequest(true, token, $"Bearer {token}", null).Status);
        Assert.Equal(BotApiAuthStatus.Authorized, auth.ValidateRequest(true, token, null, token).Status);
        Assert.Equal(BotApiAuthStatus.Unauthorized, auth.ValidateRequest(true, token, "Bearer wrong-token", null).Status);

        for (int i = 0; i < 4; i++)
        {
            _ = auth.ValidateRequest(true, token, null, "bad");
        }

        var lockedOut = auth.ValidateRequest(true, token, $"Bearer {token}", null);
        Assert.Equal(BotApiAuthStatus.RateLimited, lockedOut.Status);
        Assert.True(lockedOut.RetryAfterSeconds > 0);
    }

    [Fact]
    public void IslandToastLayoutCalculator_AndWpnXmlImagePreview_ExpandLongNotifications_AndExtractMediaHints()
    {
        // 1. Short toast stays compact with no marquee
        var shortPlan = IslandToastLayoutCalculator.ComputePlan(
            titleNaturalWidthDip: 140,
            bodyNaturalWidthDip: 160,
            hasPreviewImage: false,
            workAreaWidthDip: 1920,
            baseDisplayDurationMs: 2600,
            hasQueuedBurst: false);
        Assert.False(shortPlan.NeedsMarqueeScroll);
        Assert.InRange(shortPlan.TargetPanelWidthDip, IslandToastLayoutCalculator.MinPanelWidthDip, 320);

        // 2. Moderately long toast expands capsule wider than old 358 DIP cap so it fits without marquee
        var mediumPlan = IslandToastLayoutCalculator.ComputePlan(
            titleNaturalWidthDip: 420,
            bodyNaturalWidthDip: 460,
            hasPreviewImage: false,
            workAreaWidthDip: 1920,
            baseDisplayDurationMs: 3600,
            hasQueuedBurst: false);
        Assert.False(mediumPlan.NeedsMarqueeScroll);
        Assert.True(mediumPlan.TargetPanelWidthDip > 480);
        Assert.True(mediumPlan.TargetPanelWidthDip <= IslandToastLayoutCalculator.DefaultMaxPanelWidthDip);

        // 3. Very long toast maxes width to 640 DIP AND enables smooth marquee scroll + extends display duration
        var longPlan = IslandToastLayoutCalculator.ComputePlan(
            titleNaturalWidthDip: 260,
            bodyNaturalWidthDip: 1100,
            hasPreviewImage: true,
            workAreaWidthDip: 1920,
            baseDisplayDurationMs: 3600,
            hasQueuedBurst: false);
        Assert.Equal(IslandToastLayoutCalculator.DefaultMaxPanelWidthDip, longPlan.TargetPanelWidthDip);
        Assert.True(longPlan.NeedsMarqueeScroll);
        Assert.True(longPlan.BodyOverflowPx > 400);
        Assert.True(longPlan.DisplayDurationMs > 3600);

        // 4. Parse appLogoOverride + hero preview image + multi-line body safely from Toast XML
        string sampleXml = """
            <toast>
              <visual>
                <binding template="ToastGeneric">
                  <image placement="appLogoOverride" src="file:///C:/Temp/telegram_avatar.png" />
                  <image placement="hero" src="file:///C:/Temp/photo_preview.jpg" />
                  <text>Nhóm Dev</text>
                  <text>Dòng preview 1 dài hơn</text>
                  <text>Dòng preview 2 tiếp theo</text>
                  <text>Dòng preview 3</text>
                  <text>Dòng preview 4</text>
                </binding>
              </visual>
            </toast>
            """;
        byte[] xmlBytes = System.Text.Encoding.UTF8.GetBytes(sampleXml);
        Assert.True(WpnToastPayloadParser.TryParseToastXml(
            xmlBytes,
            "Telegram.TelegramDesktop",
            out string appName,
            out string title,
            out string body,
            out string? appLogo,
            out string? heroImg));

        Assert.Equal("Telegram", appName);
        Assert.Equal("Nhóm Dev", title);
        Assert.Contains("Dòng preview 4", body);
        Assert.Equal("file:///C:/Temp/telegram_avatar.png", appLogo);
        Assert.Equal("file:///C:/Temp/photo_preview.jpg", heroImg);

        // 5. Unigram Preview & WPN badge fallback parsing
        Assert.Equal("Unigram", WpnToastPayloadParser.FormatToastAppName("38833FF26BA1D.UnigramPreview_g9c9v27vpyspw!App"));
        Assert.True(WpnToastPayloadParser.TryClassifyCustomPopupProcess("Telegram", out string unigramApp, @"C:\Program Files\WindowsApps\38833FF26BA1D.UnigramPreview_13.2.2.0_x64__g9c9v27vpyspw\Telegram.exe"));
        Assert.Equal("Unigram", unigramApp);
        Assert.True(WpnToastPayloadParser.TryParseBadgeValue(System.Text.Encoding.UTF8.GetBytes("<badge value=\"26\"/>"), out int badgeVal));
        Assert.Equal(26, badgeVal);

        // 6. Custom corner popup OCR noise sanitization (avatar CJK artifacts & close button noise)
        string noisyZaloOcr = """
            Zalo
            ì x
            了. 1、 Nhóm: Đội tuyển quốc gia CMC - T... 工 "
            全 Nguyễn Anh Dũng: @Lưu Quốc Khải có discord mà
            1 x
            """;
        var cleanLines = WpnToastPayloadParser.CleanCustomPopupOcrLines(noisyZaloOcr, "Zalo");
        Assert.Equal(2, cleanLines.Count);
        Assert.StartsWith("Nhóm: Đội tuyển quốc gia CMC", cleanLines[0]);
        Assert.StartsWith("Nguyễn Anh Dũng: @Lưu Quốc Khải", cleanLines[1]);

        // 7. Split merged title/body cleanly so title sits on top and message body sits underneath
        var (t1, b1) = WpnToastPayloadParser.SplitDisplayTitleAndBody("InputGuard", "InputGuard sẵn sàng", "Ctrl + Alt + U khóa");
        Assert.Equal("InputGuard sẵn sàng", t1);
        Assert.Equal("Ctrl + Alt + U khóa", b1);

        var (t2, b2) = WpnToastPayloadParser.SplitDisplayTitleAndBody("Facebook", "T1 flick nhanh nhat viet namm 在 Văn Minh Quán 说： nếu hiếm quá game nhà tránh lạm phát mà", "");
        Assert.Equal("T1 flick nhanh nhat viet namm 在 Văn Minh Quán", t2);
        Assert.Equal("nếu hiếm quá game nhà tránh lạm phát mà", b2);

        var (t3, b3) = WpnToastPayloadParser.SplitDisplayTitleAndBody("Zalo", "Nguyễn Văn A: Chiều nay họp nhé", null);
        Assert.Equal("Nguyễn Văn A", t3);
        Assert.Equal("Chiều nay họp nhé", b3);

        var (t4, b4) = WpnToastPayloadParser.SplitDisplayTitleAndBody("Chrome", "https://example.com", null);
        Assert.Equal("https://example.com", t4);
        Assert.Equal(string.Empty, b4);
    }

    [Fact]
    public void DynamicIslandControlActions_NormalizeHandlesNullInvalidDuplicatesAndEmpty()
    {
        // Null falls back to full default list
        var fromNull = DynamicIslandControlActions.Normalize(null);
        Assert.Equal(DynamicIslandControlActions.DefaultIds, fromNull);

        // Preserves custom order, deduplicates case-insensitively, drops unknown ids
        var custom = DynamicIslandControlActions.Normalize(["NOTE", "lock", "invalid_xyz", "note", "Palette", "screenoff"]);
        Assert.Equal(["note", "lock", "palette", "screenoff"], custom);

        // Explicit empty list stays empty (user chose to hide all quick tiles)
        var empty = DynamicIslandControlActions.Normalize(Array.Empty<string>());
        Assert.Empty(empty);
    }

    [Fact]
    public void QrCodeMatrixAndDecoder_RoundTripMatrixAndBgra32ImagesIncludingUrlsAndInverted()
    {
        // 1. Matrix round-trip across short ASCII, Vietnamese UTF-8, and Version 11+ (>220 bytes)
        string[] samples =
        [
            "https://github.com/openai/codex",
            "Xin chào Việt Nam! Mã QR hỗ trợ tiếng Việt có dấu 100%.",
            new string('A', 240) + " — Kiểm tra phiên bản QR lớn"
        ];

        foreach (string sample in samples)
        {
            QrCodeMatrix matrix = QrCodeMatrix.Encode(sample);
            bool[,] grid = new bool[matrix.Size, matrix.Size];
            for (int y = 0; y < matrix.Size; y++)
            {
                for (int x = 0; x < matrix.Size; x++)
                {
                    grid[y, x] = matrix[x, y];
                }
            }

            Assert.True(QrCodeDecoder.TryDecodeMatrix(grid, matrix.Size, out string decoded));
            Assert.Equal(sample, decoded);
        }

        // 2. Render to synthetic BGRA32 image (normal black-on-white + quiet zone) and decode URL
        const string urlPayload = "https://inputguard.local/remote?pair=test123";
        var urlMatrix = QrCodeMatrix.Encode(urlPayload);
        byte[] normalBgra = RenderTestQrBgra32(urlMatrix, modulePx: 5, quietModules: 4, inverted: false, out int imgW, out int imgH);
        var normalResults = QrCodeDecoder.DecodeFromBgra32(normalBgra, imgW, imgH, imgW * 4);
        Assert.Single(normalResults);
        Assert.Equal(urlPayload, normalResults[0].Text);
        Assert.True(normalResults[0].IsUrl);
        Assert.Equal(urlPayload, normalResults[0].ParsedUri!.AbsoluteUri);

        // 3. Inverted dark-mode QR (white modules on dark background) + non-URL text
        const string textPayload = "WIFI:T:WPA;S:Office5G;P:MatKhau@123;;";
        var textMatrix = QrCodeMatrix.Encode(textPayload);
        byte[] invertedBgra = RenderTestQrBgra32(textMatrix, modulePx: 4, quietModules: 4, inverted: true, out int invW, out int invH);
        var invertedResults = QrCodeDecoder.DecodeFromBgra32(invertedBgra, invW, invH, invW * 4);
        Assert.Single(invertedResults);
        Assert.Equal(textPayload, invertedResults[0].Text);
        Assert.False(invertedResults[0].IsUrl);
    }

    [Fact]
    public void ClipboardLinkAnalyzer_ExtractsUrlsAndDetectsSuggestedApps()
    {
        var plain = ClipboardLinkAnalyzer.Analyze("Ghi chú bình thường không có liên kết");
        Assert.False(plain.HasLink);
        Assert.Null(plain.FirstUri);
        Assert.Null(plain.SuggestedAppName);

        var withPunctuation = ClipboardLinkAnalyzer.Analyze("Xem tài liệu tại (https://github.com/openai/codex), cảm ơn!");
        Assert.True(withPunctuation.HasLink);
        Assert.Equal("https://github.com/openai/codex", withPunctuation.FirstUrl);
        Assert.Null(withPunctuation.SuggestedAppName);

        var wwwUrl = ClipboardLinkAnalyzer.Analyze("Truy cập www.example.com/docs để xem.");
        Assert.True(wwwUrl.HasLink);
        Assert.Equal("https://www.example.com/docs", wwwUrl.FirstUrl);

        var telegram = ClipboardLinkAnalyzer.Analyze("Chat qua https://t.me/openai_dev ngay nhé");
        Assert.True(telegram.HasLink);
        Assert.Equal("Telegram", telegram.SuggestedAppName);
        Assert.Equal("tg://resolve?domain=openai_dev", telegram.SuggestedAppUri);

        var zalo = ClipboardLinkAnalyzer.Analyze("https://zalo.me/0912345678");
        Assert.True(zalo.HasLink);
        Assert.Equal("Zalo", zalo.SuggestedAppName);
        Assert.Contains("Zalo", zalo.SuggestedProcessNames);

        var spotify = ClipboardLinkAnalyzer.Analyze("https://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC");
        Assert.True(spotify.HasLink);
        Assert.Equal("Spotify", spotify.SuggestedAppName);
        Assert.Equal("spotify:track:4uLU6hMCjMI75M1A2tKUQC", spotify.SuggestedAppUri);
    }

    private static byte[] RenderTestQrBgra32(
        QrCodeMatrix matrix,
        int modulePx,
        int quietModules,
        bool inverted,
        out int width,
        out int height)
    {
        int totalMods = matrix.Size + (quietModules * 2);
        width = totalMods * modulePx;
        height = totalMods * modulePx;
        byte[] bgra = new byte[width * height * 4];

        byte bg = inverted ? (byte)20 : (byte)255;
        byte fg = inverted ? (byte)245 : (byte)10;

        for (int py = 0; py < height; py++)
        {
            int my = (py / modulePx) - quietModules;
            for (int px = 0; px < width; px++)
            {
                int mx = (px / modulePx) - quietModules;
                bool dark = mx >= 0 && my >= 0 && mx < matrix.Size && my < matrix.Size && matrix[mx, my];
                byte v = dark ? fg : bg;
                int off = ((py * width) + px) * 4;
                bgra[off] = v;
                bgra[off + 1] = v;
                bgra[off + 2] = v;
                bgra[off + 3] = 255;
            }
        }

        return bgra;
    }
}
