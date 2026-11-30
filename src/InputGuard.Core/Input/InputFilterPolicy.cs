namespace InputGuard.Core.Input;

public enum LockPhase
{
    Unlocked = 0,
    LockedStealth = 1,
    LockedPromptOpen = 2
}

public enum MouseEventKind
{
    Move = 0,
    LeftDown = 1,
    LeftUp = 2,
    RightDown = 3,
    RightUp = 4,
    MiddleDown = 5,
    MiddleUp = 6,
    XButtonDown = 7,
    XButtonUp = 8,
    Wheel = 9
}

public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public bool IsValid => Right > Left && Bottom > Top;

    public bool Contains(int x, int y) =>
        IsValid && x >= Left && x <= Right && y >= Top && y <= Bottom;
}

public readonly record struct KeyboardPolicyContext(
    LockPhase Phase,
    bool AllowVolumeKeys,
    bool AllowMediaKeys,
    bool IsForegroundAuthorizedForCredentialInput,
    LockTargetRules? Targets = null,
    KeyboardSourceKind DeviceSource = KeyboardSourceKind.Unknown,
    int ScanCode = 0,
    bool IsExtendedKey = false);

public readonly record struct KeyboardDecision(
    bool SuppressKey,
    bool TriggerUnlockPrompt,
    bool DismissUnlockPrompt,
    bool NotifyBlockedAttempt)
{
    public static readonly KeyboardDecision PassThrough = new(false, false, false, false);
    public static readonly KeyboardDecision BlockSilently = new(true, false, false, false);
    public static readonly KeyboardDecision BlockAndNotify = new(true, false, false, true);
}

public readonly record struct MousePolicyContext(
    LockPhase Phase,
    ScreenRect? UnlockWindowBounds,
    ScreenRect? WindowsHelloBounds,
    ScreenRect? HudBounds = null,
    LockTargetRules? Targets = null,
    PointerSourceKind DeviceSource = PointerSourceKind.Unknown);

public readonly record struct MouseDecision(
    bool SuppressEvent,
    bool NotifyBlockedAttempt)
{
    public static readonly MouseDecision PassThrough = new(false, false);
    public static readonly MouseDecision BlockSilently = new(true, false);
    public static readonly MouseDecision BlockAndNotify = new(true, true);
}

/// <summary>
/// Deterministic keyboard & mouse filtering rules across all lock phases and granular device/row targets.
/// Guarantees that unlock chords and credential prompt interaction remain reachable regardless of locked zones.
/// </summary>
public sealed class InputFilterPolicy
{
    private readonly UnlockChordTracker _chordTracker;

    public InputFilterPolicy(UnlockChordTracker chordTracker)
    {
        _chordTracker = chordTracker ?? throw new ArgumentNullException(nameof(chordTracker));
    }

    public KeyboardDecision EvaluateKey(
        int virtualKey,
        bool isKeyDown,
        long timestampMs,
        in KeyboardPolicyContext context)
    {
        if (context.Phase == LockPhase.Unlocked)
        {
            return KeyboardDecision.PassThrough;
        }

        // RECOVERY GUARANTEE #1: Always process unlock chord across ALL keyboards and ALL zones first!
        bool chordTriggered = _chordTracker.ProcessKeyEvent(virtualKey, isKeyDown, timestampMs);
        if (chordTriggered)
        {
            return new KeyboardDecision(
                SuppressKey: true,
                TriggerUnlockPrompt: true,
                DismissUnlockPrompt: false,
                NotifyBlockedAttempt: false);
        }

        // Allowed hardware/media pass-through keys
        if (context.AllowVolumeKeys && VirtualKeys.IsVolumeKey(virtualKey))
        {
            return KeyboardDecision.PassThrough;
        }

        if (context.AllowMediaKeys && VirtualKeys.IsMediaKey(virtualKey))
        {
            return KeyboardDecision.PassThrough;
        }

        // Prevent stuck OS modifiers when transitioning via WM_HOTKEY
        if (!isKeyDown
            && (VirtualKeys.IsControlModifier(virtualKey)
                || VirtualKeys.IsAltModifier(virtualKey)
                || VirtualKeys.IsShiftModifier(virtualKey)))
        {
            return KeyboardDecision.PassThrough;
        }

        LockTargetRules rules = context.Targets ?? LockTargetRules.CreateFullLock();

        // Stealth locked mode: evaluate granular device & keyboard-zone rules
        if (context.Phase == LockPhase.LockedStealth)
        {
            bool shouldBlock = rules.ShouldBlockKey(
                virtualKey,
                context.ScanCode,
                context.IsExtendedKey,
                context.DeviceSource);

            if (!shouldBlock)
            {
                return KeyboardDecision.PassThrough;
            }

            bool shouldNotify = isKeyDown && !VirtualKeys.IsAnyModifier(virtualKey);
            return shouldNotify ? KeyboardDecision.BlockAndNotify : KeyboardDecision.BlockSilently;
        }

        // Prompt open mode (RECOVERY GUARANTEE #2: UnlockWindow accepts safe credential input from ANY keyboard)
        if (VirtualKeys.IsSystemEscapeKey(virtualKey))
        {
            return KeyboardDecision.BlockSilently;
        }

        if (VirtualKeys.IsControlModifier(virtualKey)
            || VirtualKeys.IsAltModifier(virtualKey)
            || VirtualKeys.IsWinModifier(virtualKey))
        {
            return KeyboardDecision.BlockSilently;
        }

        HotkeyModifiers heldModifiers = _chordTracker.GetActiveModifiers(timestampMs);
        bool hasCtrlOrAlt = heldModifiers.HasFlag(HotkeyModifiers.Ctrl) || heldModifiers.HasFlag(HotkeyModifiers.Alt);
        if (hasCtrlOrAlt || _chordTracker.IsWinKeyHeld(timestampMs))
        {
            return KeyboardDecision.BlockSilently;
        }

        if (virtualKey == VirtualKeys.Escape && !context.IsForegroundAuthorizedForCredentialInput)
        {
            return new KeyboardDecision(
                SuppressKey: true,
                TriggerUnlockPrompt: false,
                DismissUnlockPrompt: isKeyDown,
                NotifyBlockedAttempt: false);
        }

        if (context.IsForegroundAuthorizedForCredentialInput && VirtualKeys.IsSafeCredentialInputKey(virtualKey))
        {
            return KeyboardDecision.PassThrough;
        }

        return KeyboardDecision.BlockSilently;
    }

    public MouseDecision EvaluateMouse(
        MouseEventKind kind,
        int screenX,
        int screenY,
        in MousePolicyContext context)
    {
        if (context.Phase == LockPhase.Unlocked)
        {
            return MouseDecision.PassThrough;
        }

        LockTargetRules rules = context.Targets ?? LockTargetRules.CreateFullLock();

        // RECOVERY GUARANTEE #3: When UnlockWindow is open, ALL pointer movement & clicks inside UnlockWindow
        // (including Virtual Keyboard) are ALWAYS allowed even if Touchpad/Mouse was locked!
        if (context.Phase == LockPhase.LockedPromptOpen)
        {
            if (kind == MouseEventKind.Move)
            {
                return MouseDecision.PassThrough;
            }

            if (context.UnlockWindowBounds is { } unlockRect && unlockRect.Contains(screenX, screenY))
            {
                return MouseDecision.PassThrough;
            }

            if (context.WindowsHelloBounds is { } helloRect && helloRect.Contains(screenX, screenY))
            {
                return MouseDecision.PassThrough;
            }

            if (!rules.ShouldBlockPointerClick(context.DeviceSource))
            {
                return MouseDecision.PassThrough;
            }

            bool down = kind is MouseEventKind.LeftDown or MouseEventKind.RightDown or MouseEventKind.MiddleDown or MouseEventKind.XButtonDown;
            return down ? MouseDecision.BlockAndNotify : MouseDecision.BlockSilently;
        }

        // LockedStealth phase
        if (kind == MouseEventKind.Move)
        {
            return rules.ShouldBlockPointerMove(context.DeviceSource)
                ? MouseDecision.BlockSilently
                : MouseDecision.PassThrough;
        }

        // Left-clicking the Padlock HUD orb is always allowed to summon UnlockWindow
        if (context.HudBounds is { } hudRect
            && hudRect.Contains(screenX, screenY)
            && kind is MouseEventKind.LeftDown or MouseEventKind.LeftUp)
        {
            return MouseDecision.PassThrough;
        }

        if (!rules.ShouldBlockPointerClick(context.DeviceSource))
        {
            return MouseDecision.PassThrough;
        }

        bool isButtonDown = kind is MouseEventKind.LeftDown
            or MouseEventKind.RightDown
            or MouseEventKind.MiddleDown
            or MouseEventKind.XButtonDown;

        return isButtonDown ? MouseDecision.BlockAndNotify : MouseDecision.BlockSilently;
    }
}
