using InputGuard.Core.Input;

namespace InputGuard.Tests;

public sealed class HotkeyAndFilterPolicyTests
{
    [Fact]
    public void HotkeyChordValidation_EnforcesModifierAndKeySafety()
    {
        Assert.True(HotkeyChord.Default.Validate().IsValid);
        Assert.True(new HotkeyChord(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, VirtualKeys.A).Validate().IsValid);
        Assert.True(new HotkeyChord(HotkeyModifiers.Ctrl, VirtualKeys.F12).Validate().IsValid);

        // Reject single modifier with letter, Shift-only, Alt+F4, or Volume key
        Assert.False(new HotkeyChord(HotkeyModifiers.Ctrl, VirtualKeys.U).Validate().IsValid);
        Assert.False(new HotkeyChord(HotkeyModifiers.Shift, VirtualKeys.A).Validate().IsValid);
        Assert.False(new HotkeyChord(HotkeyModifiers.Alt, VirtualKeys.F1 + 3).Validate().IsValid);
        Assert.False(new HotkeyChord(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.VolumeUp).Validate().IsValid);

        // Companion settings shortcut adds Shift cleanly
        var companion = HotkeyChord.Default.GetCompanionSettingsChord();
        Assert.Equal(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Shift, companion.Modifiers);
        Assert.Equal(VirtualKeys.U, companion.VirtualKey);
        Assert.True(companion.Validate().IsValid);
    }

    [Fact]
    public void UnlockChordTracker_TriggersOncePerPress_AndPrunesStaleModifiers()
    {
        var tracker = new UnlockChordTracker(HotkeyChord.Default, staleModifierTimeoutMs: 5_000);

        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.LControl, isKeyDown: true, timestampMs: 100));
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.LMenu, isKeyDown: true, timestampMs: 120));

        // First press triggers
        Assert.True(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: true, timestampMs: 150));
        // Auto-repeat while held does NOT trigger again
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: true, timestampMs: 200));

        // Release U and press again while modifiers still held -> triggers again
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: false, timestampMs: 250));
        Assert.True(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: true, timestampMs: 300));

        // Simulate swallowed KeyUp (e.g. Secure Desktop switch) followed by 6 seconds idle
        // Pressing U alone after timeout must NOT trigger unlock
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: false, timestampMs: 350));
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: true, timestampMs: 7_000));
    }

    [Fact]
    public void InputFilterPolicy_StealthPhase_AllowsMouseMoveAndVolume_BlocksClicksAndKeys()
    {
        var tracker = new UnlockChordTracker(HotkeyChord.Default);
        var policy = new InputFilterPolicy(tracker);

        var stealthKeyCtx = new KeyboardPolicyContext(
            LockPhase.LockedStealth,
            AllowVolumeKeys: true,
            AllowMediaKeys: false,
            IsForegroundAuthorizedForCredentialInput: false);

        // Volume keys pass through
        Assert.False(policy.EvaluateKey(VirtualKeys.VolumeUp, true, 100, in stealthKeyCtx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.VolumeDown, true, 110, in stealthKeyCtx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.VolumeMute, true, 120, in stealthKeyCtx).SuppressKey);

        // Media blocked when AllowMediaKeys == false
        Assert.True(policy.EvaluateKey(VirtualKeys.MediaPlayPause, true, 130, in stealthKeyCtx).SuppressKey);

        // Normal & system keys blocked
        Assert.True(policy.EvaluateKey(VirtualKeys.A, true, 140, in stealthKeyCtx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.LWin, true, 150, in stealthKeyCtx).SuppressKey);

        // Modifier KeyDown MUST be blocked, while Modifier KeyUp MUST pass through to prevent stuck Ctrl/Alt after WM_HOTKEY lock
        Assert.True(policy.EvaluateKey(VirtualKeys.LControl, isKeyDown: true, 160, in stealthKeyCtx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.LMenu, isKeyDown: true, 165, in stealthKeyCtx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.LControl, isKeyDown: false, 170, in stealthKeyCtx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.LMenu, isKeyDown: false, 175, in stealthKeyCtx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.LShift, isKeyDown: false, 180, in stealthKeyCtx).SuppressKey);

        // Mouse move passes through, clicks & wheel outside HUD blocked, left-click on HUD orb passes through
        var hudBounds = new ScreenRect(1840, 16, 1896, 72);
        var mouseCtx = new MousePolicyContext(LockPhase.LockedStealth, null, null, hudBounds);
        Assert.False(policy.EvaluateMouse(MouseEventKind.Move, 500, 500, in mouseCtx).SuppressEvent);
        Assert.True(policy.EvaluateMouse(MouseEventKind.LeftDown, 500, 500, in mouseCtx).SuppressEvent);
        Assert.True(policy.EvaluateMouse(MouseEventKind.RightDown, 500, 500, in mouseCtx).SuppressEvent);
        Assert.True(policy.EvaluateMouse(MouseEventKind.Wheel, 500, 500, in mouseCtx).SuppressEvent);

        Assert.False(policy.EvaluateMouse(MouseEventKind.LeftDown, 1868, 44, in mouseCtx).SuppressEvent);
        Assert.False(policy.EvaluateMouse(MouseEventKind.LeftUp, 1868, 44, in mouseCtx).SuppressEvent);
        Assert.True(policy.EvaluateMouse(MouseEventKind.RightDown, 1868, 44, in mouseCtx).SuppressEvent);
        Assert.True(policy.EvaluateMouse(MouseEventKind.Wheel, 1868, 44, in mouseCtx).SuppressEvent);
    }

    [Fact]
    public void InputFilterPolicy_PromptOpenPhase_AllowsTypingOnlyInAuthorizedForeground_AndBlocksSystemEscapes()
    {
        var tracker = new UnlockChordTracker(HotkeyChord.Default);
        var policy = new InputFilterPolicy(tracker);

        var authorizedCtx = new KeyboardPolicyContext(
            LockPhase.LockedPromptOpen,
            AllowVolumeKeys: true,
            AllowMediaKeys: true,
            IsForegroundAuthorizedForCredentialInput: true);

        var unauthorizedCtx = authorizedCtx with { IsForegroundAuthorizedForCredentialInput = false };

        // Safe typing allowed when UnlockWindow / CredentialUIBroker is foreground
        Assert.False(policy.EvaluateKey(VirtualKeys.A, true, 100, in authorizedCtx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.D0, true, 110, in authorizedCtx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.Return, true, 120, in authorizedCtx).SuppressKey);
        Assert.False(policy.EvaluateKey(VirtualKeys.Back, true, 130, in authorizedCtx).SuppressKey);

        // Blocked if another window somehow became foreground
        Assert.True(policy.EvaluateKey(VirtualKeys.A, true, 140, in unauthorizedCtx).SuppressKey);

        // System escape keys (Win, F4, Alt+Tab, Ctrl+Esc) are ALWAYS blocked even when prompt is focused
        Assert.True(policy.EvaluateKey(VirtualKeys.LWin, true, 200, in authorizedCtx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.F1 + 3, true, 210, in authorizedCtx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.LMenu, true, 220, in authorizedCtx).SuppressKey);
        Assert.True(policy.EvaluateKey(VirtualKeys.Tab, true, 230, in authorizedCtx).SuppressKey);
        policy.EvaluateKey(VirtualKeys.LMenu, false, 240, in authorizedCtx);

        // Mouse clicks bounded strictly to UnlockWindow / WindowsHello rect
        var unlockBounds = new ScreenRect(100, 100, 500, 400);
        var promptMouseCtx = new MousePolicyContext(LockPhase.LockedPromptOpen, unlockBounds, null);

        Assert.False(policy.EvaluateMouse(MouseEventKind.LeftDown, 250, 250, in promptMouseCtx).SuppressEvent);
        Assert.True(policy.EvaluateMouse(MouseEventKind.LeftDown, 50, 50, in promptMouseCtx).SuppressEvent);
    }

    [Fact]
    public void UnlockChordTracker_SwallowedWinOrShiftKeyUp_NeverPermanentlyBlocksCtrlAltU()
    {
        var tracker = new UnlockChordTracker(HotkeyChord.Default, staleModifierTimeoutMs: 5_000);

        // Press Win+Shift without releasing (simulating Start Menu / Shell swallowing KeyUp)
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.LWin, isKeyDown: true, timestampMs: 100));
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.LShift, isKeyDown: true, timestampMs: 110));

        // Pressing Ctrl+Alt+U immediately while Shift+Win are physically down should NOT trigger Settings chord
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.LControl, isKeyDown: true, timestampMs: 200));
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.LMenu, isKeyDown: true, timestampMs: 210));
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: true, timestampMs: 220));
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: false, timestampMs: 250));

        // User keeps typing unrelated keys for 1.5s; swallowed Win+Shift MUST NOT be refreshed alive forever
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.A, isKeyDown: true, timestampMs: 1_000));
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.B, isKeyDown: true, timestampMs: 1_500));

        // After MaxWinKeyGuardMs (1200ms) has passed since LWin/LShift KeyDown, fresh Ctrl+Alt+U MUST unlock!
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.LControl, isKeyDown: true, timestampMs: 2_000));
        Assert.False(tracker.ProcessKeyEvent(VirtualKeys.LMenu, isKeyDown: true, timestampMs: 2_020));
        Assert.True(tracker.ProcessKeyEvent(VirtualKeys.U, isKeyDown: true, timestampMs: 2_050));
    }
}
