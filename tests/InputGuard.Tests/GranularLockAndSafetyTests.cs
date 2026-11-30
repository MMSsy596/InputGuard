using InputGuard.Core.Configuration;
using InputGuard.Core.Input;

namespace InputGuard.Tests;

public sealed class GranularLockAndSafetyTests
{
    [Fact]
    public void InternalVsExternalKeyboard_BlocksOnlySelectedHardwareDevice_WhilePreservingUnlockChord()
    {
        var tracker = new UnlockChordTracker(HotkeyChord.Default);
        var policy = new InputFilterPolicy(tracker);

        // Lock ONLY Internal Laptop Keyboard ("Phím On"), leave External USB Keyboard free
        var internalOnlyRules = new LockTargetRules
        {
            KeyboardDevices = KeyboardDeviceTargets.InternalKeyboard,
            KeyboardZones = KeyboardZoneTargets.AllZones,
            PointerTargets = PointerDeviceTargets.None
        };

        var internalCtx = new KeyboardPolicyContext(
            LockPhase.LockedStealth,
            AllowVolumeKeys: true,
            AllowMediaKeys: true,
            IsForegroundAuthorizedForCredentialInput: false,
            Targets: internalOnlyRules,
            DeviceSource: KeyboardSourceKind.Internal);

        var externalCtx = internalCtx with { DeviceSource = KeyboardSourceKind.External };

        Assert.True(policy.EvaluateKey('A', isKeyDown: true, 100, in internalCtx).SuppressKey);
        Assert.False(policy.EvaluateKey('A', isKeyDown: true, 110, in externalCtx).SuppressKey);

        // SAFETY INVARIANT: Unlock chord Ctrl + Alt + U still triggers EVEN on the locked Internal keyboard!
        policy.EvaluateKey(VirtualKeys.LControl, isKeyDown: true, 200, in internalCtx);
        policy.EvaluateKey(VirtualKeys.LMenu, isKeyDown: true, 210, in internalCtx);
        var chordDecision = policy.EvaluateKey(VirtualKeys.U, isKeyDown: true, 220, in internalCtx);
        Assert.True(chordDecision.TriggerUnlockPrompt);
        Assert.True(chordDecision.SuppressKey);
    }

    [Fact]
    public void TouchpadOnlyMode_BlocksTouchpadMoveAndClick_AllowsExternalMouse_AndAlwaysAllowsRecoveryInPrompt()
    {
        var tracker = new UnlockChordTracker(HotkeyChord.Default);
        var policy = new InputFilterPolicy(tracker);

        var touchpadOnlyRules = new LockTargetRules
        {
            KeyboardDevices = KeyboardDeviceTargets.None,
            KeyboardZones = KeyboardZoneTargets.None,
            PointerTargets = PointerDeviceTargets.TouchpadClicks | PointerDeviceTargets.TouchpadMovement
        };

        var hudRect = new ScreenRect(1840, 16, 1896, 72);
        var tpStealthCtx = new MousePolicyContext(
            LockPhase.LockedStealth,
            UnlockWindowBounds: null,
            WindowsHelloBounds: null,
            HudBounds: hudRect,
            Targets: touchpadOnlyRules,
            DeviceSource: PointerSourceKind.Touchpad);

        var extMouseStealthCtx = tpStealthCtx with { DeviceSource = PointerSourceKind.ExternalMouse };

        // Touchpad move & click blocked outside HUD, while External Mouse move & click pass through freely
        Assert.True(policy.EvaluateMouse(MouseEventKind.Move, 400, 400, in tpStealthCtx).SuppressEvent);
        Assert.True(policy.EvaluateMouse(MouseEventKind.LeftDown, 400, 400, in tpStealthCtx).SuppressEvent);
        Assert.False(policy.EvaluateMouse(MouseEventKind.Move, 400, 400, in extMouseStealthCtx).SuppressEvent);
        Assert.False(policy.EvaluateMouse(MouseEventKind.LeftDown, 400, 400, in extMouseStealthCtx).SuppressEvent);

        // SAFETY INVARIANT: Once UnlockWindow is open, even a locked Touchpad can move cursor & click inside UnlockWindow!
        var unlockRect = new ScreenRect(700, 300, 1100, 650);
        var tpPromptCtx = new MousePolicyContext(
            LockPhase.LockedPromptOpen,
            UnlockWindowBounds: unlockRect,
            WindowsHelloBounds: null,
            HudBounds: hudRect,
            Targets: touchpadOnlyRules,
            DeviceSource: PointerSourceKind.Touchpad);

        Assert.False(policy.EvaluateMouse(MouseEventKind.Move, 500, 500, in tpPromptCtx).SuppressEvent);
        Assert.False(policy.EvaluateMouse(MouseEventKind.LeftDown, 850, 450, in tpPromptCtx).SuppressEvent);
    }

    [Fact]
    public void GranularKeyboardZones_AccuratelyClassifiesEveryRowAndNumpadWithNumLockOnOrOff()
    {
        // Function Row
        Assert.Equal(KeyboardZoneTargets.FunctionRow, LockTargetRules.ClassifyKeyZone(VirtualKeys.Escape, 0x01, false));
        Assert.Equal(KeyboardZoneTargets.FunctionRow, LockTargetRules.ClassifyKeyZone(VirtualKeys.F1 + 4, 0x3F, false));

        // Number Row
        Assert.Equal(KeyboardZoneTargets.NumberRow, LockTargetRules.ClassifyKeyZone(VirtualKeys.D0 + 5, 0x06, false));
        Assert.Equal(KeyboardZoneTargets.NumberRow, LockTargetRules.ClassifyKeyZone(VirtualKeys.Back, 0x0E, false));

        // Row 1 (QWERTY), Row 2 (ASDF + Main Enter), Row 3 (ZXCV + Shift)
        Assert.Equal(KeyboardZoneTargets.TopAlphaRow, LockTargetRules.ClassifyKeyZone('Q', 0x10, false));
        Assert.Equal(KeyboardZoneTargets.HomeAlphaRow, LockTargetRules.ClassifyKeyZone('F', 0x21, false));
        Assert.Equal(KeyboardZoneTargets.HomeAlphaRow, LockTargetRules.ClassifyKeyZone(VirtualKeys.Return, 0x1C, isExtendedKey: false));
        Assert.Equal(KeyboardZoneTargets.BottomAlphaRow, LockTargetRules.ClassifyKeyZone('M', 0x32, false));

        // Bottom Modifier & Space Row
        Assert.Equal(KeyboardZoneTargets.ModifierSpaceRow, LockTargetRules.ClassifyKeyZone(VirtualKeys.Space, 0x39, false));

        // Navigation cluster (extended scan codes) vs Numpad (NumLock ON or NumLock OFF non-extended 0x47..0x53 + Extended Enter)
        Assert.Equal(KeyboardZoneTargets.NavigationAndFunc, LockTargetRules.ClassifyKeyZone(VirtualKeys.Left, 0x4B, isExtendedKey: true));
        Assert.Equal(KeyboardZoneTargets.NumPad, LockTargetRules.ClassifyKeyZone(VirtualKeys.Left, 0x4B, isExtendedKey: false)); // Numpad 4 with NumLock OFF!
        Assert.Equal(KeyboardZoneTargets.NumPad, LockTargetRules.ClassifyKeyZone(VirtualKeys.NumPad0 + 4, 0x4B, isExtendedKey: false)); // Numpad 4 with NumLock ON!
        Assert.Equal(KeyboardZoneTargets.NumPad, LockTargetRules.ClassifyKeyZone(VirtualKeys.Return, 0x1C, isExtendedKey: true)); // Numpad Enter!
    }

    [Fact]
    public void ConfigValidation_RejectsZeroTargetsAndMissingRecoveryCredentials()
    {
        var emptyTargetsCfg = AppConfig.CreateDefault() with
        {
            LockTargets = new LockTargetRules
            {
                KeyboardDevices = KeyboardDeviceTargets.None,
                KeyboardZones = KeyboardZoneTargets.None,
                PointerTargets = PointerDeviceTargets.None
            }
        };
        Assert.False(emptyTargetsCfg.Validate().IsValid);

        var noAuthCfg = AppConfig.CreateDefault() with
        {
            EnableWindowsAuth = false,
            EnableAppPassword = false
        };
        Assert.False(noAuthCfg.Validate().IsValid);
    }
}
