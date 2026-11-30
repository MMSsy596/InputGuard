namespace InputGuard.Core.Input;

public enum KeyboardSourceKind
{
    Unknown = 0,
    Internal = 1, // Phím On (bàn phím gắn sẵn trên máy/laptop)
    External = 2  // Phím Rời (bàn phím USB / Bluetooth cắm ngoài)
}

public enum PointerSourceKind
{
    Unknown = 0,
    ExternalMouse = 1,
    Touchpad = 2
}

[Flags]
public enum KeyboardDeviceTargets
{
    None = 0,
    InternalKeyboard = 1 << 0,
    ExternalKeyboard = 1 << 1,
    AllKeyboards = InternalKeyboard | ExternalKeyboard
}

[Flags]
public enum KeyboardZoneTargets
{
    None = 0,
    FunctionRow = 1 << 0,          // Esc, F1-F24, PrtSc, ScrollLock, Pause
    NumberRow = 1 << 1,            // `, 1-0, -, =, Backspace
    TopAlphaRow = 1 << 2,          // Tab, Q-P, [, ], \
    HomeAlphaRow = 1 << 3,         // CapsLock, A-L, ;, ', Main Enter
    BottomAlphaRow = 1 << 4,       // Shift, Z-M, ,, ., /
    ModifierSpaceRow = 1 << 5,     // Ctrl, Win, Alt, Space, Apps
    NavigationAndFunc = 1 << 6,    // Ins, Del, Home, End, PgUp, PgDn, Arrows, Sleep, Launch/Browser
    NumPad = 1 << 7,               // NumLock, Numpad 0-9, + - * / ., Numpad Enter (NumLock ON or OFF)
    AllZones = FunctionRow | NumberRow | TopAlphaRow | HomeAlphaRow | BottomAlphaRow | ModifierSpaceRow | NavigationAndFunc | NumPad
}

[Flags]
public enum PointerDeviceTargets
{
    None = 0,
    ExternalMouseClicks = 1 << 0,
    TouchpadClicks = 1 << 1,
    TouchpadMovement = 1 << 2,
    AllPointerClicks = ExternalMouseClicks | TouchpadClicks
}

/// <summary>
/// Composable, deterministic rules specifying which input devices and keyboard rows/zones are locked.
/// </summary>
public sealed record LockTargetRules
{
    public KeyboardDeviceTargets KeyboardDevices { get; init; } = KeyboardDeviceTargets.AllKeyboards;

    public KeyboardZoneTargets KeyboardZones { get; init; } = KeyboardZoneTargets.AllZones;

    public PointerDeviceTargets PointerTargets { get; init; } = PointerDeviceTargets.AllPointerClicks;

    public static LockTargetRules CreateFullLock() => new();

    public bool HasAnyEffectiveTarget()
    {
        bool anyKeyboard = KeyboardDevices != KeyboardDeviceTargets.None && KeyboardZones != KeyboardZoneTargets.None;
        bool anyPointer = PointerTargets != PointerDeviceTargets.None;
        return anyKeyboard || anyPointer;
    }

    public bool AreAllPointerClicksLocked =>
        PointerTargets.HasFlag(PointerDeviceTargets.ExternalMouseClicks)
        && PointerTargets.HasFlag(PointerDeviceTargets.TouchpadClicks);

    public bool RequiresPerKeyboardDeviceCorrelation =>
        KeyboardDevices is KeyboardDeviceTargets.InternalKeyboard or KeyboardDeviceTargets.ExternalKeyboard
        && KeyboardZones != KeyboardZoneTargets.None;

    public bool ShouldBlockKey(
        int virtualKey,
        int scanCode,
        bool isExtendedKey,
        KeyboardSourceKind sourceKind)
    {
        if (KeyboardDevices == KeyboardDeviceTargets.None || KeyboardZones == KeyboardZoneTargets.None)
        {
            return false;
        }

        // 1. Check device match (Internal vs External)
        bool deviceMatched = KeyboardDevices switch
        {
            KeyboardDeviceTargets.AllKeyboards => true,
            KeyboardDeviceTargets.InternalKeyboard => sourceKind is KeyboardSourceKind.Internal or KeyboardSourceKind.Unknown,
            KeyboardDeviceTargets.ExternalKeyboard => sourceKind == KeyboardSourceKind.External,
            _ => false
        };

        if (!deviceMatched)
        {
            return false;
        }

        // 2. Check row / zone match
        if (KeyboardZones == KeyboardZoneTargets.AllZones)
        {
            return true;
        }

        KeyboardZoneTargets keyZone = ClassifyKeyZone(virtualKey, scanCode, isExtendedKey);
        return (KeyboardZones & keyZone) != 0;
    }

    public bool ShouldBlockPointerClick(PointerSourceKind sourceKind)
    {
        if (PointerTargets == PointerDeviceTargets.None)
        {
            return false;
        }

        if (AreAllPointerClicksLocked)
        {
            return true;
        }

        return sourceKind switch
        {
            PointerSourceKind.Touchpad =>
                PointerTargets.HasFlag(PointerDeviceTargets.TouchpadClicks)
                || PointerTargets.HasFlag(PointerDeviceTargets.TouchpadMovement),
            PointerSourceKind.ExternalMouse =>
                PointerTargets.HasFlag(PointerDeviceTargets.ExternalMouseClicks),
            _ => PointerTargets.HasFlag(PointerDeviceTargets.ExternalMouseClicks)
        };
    }

    public bool ShouldBlockPointerMove(PointerSourceKind sourceKind) =>
        sourceKind == PointerSourceKind.Touchpad
        && PointerTargets.HasFlag(PointerDeviceTargets.TouchpadMovement);

    public static KeyboardZoneTargets ClassifyKeyZone(int vk, int scanCode, bool isExtendedKey)
    {
        // 1. Numpad detection (works whether NumLock is ON or OFF!)
        // Physical Numpad scan codes on PC Set-1 are 0x47..0x53 (non-extended), 0x37 (*), 0x45 (NumLock), and extended 0x1C (Numpad Enter) / 0x35 (Numpad /)
        if ((vk >= VirtualKeys.NumPad0 && vk <= VirtualKeys.Divide)
            || vk == VirtualKeys.NumLock
            || (vk == VirtualKeys.Return && isExtendedKey)
            || (!isExtendedKey && scanCode is >= 0x47 and <= 0x53))
        {
            return KeyboardZoneTargets.NumPad;
        }

        // 2. Function Row (Esc, F1..F24, PrtSc, ScrollLock 0x91, Pause 0x13)
        if (vk == VirtualKeys.Escape
            || (vk >= VirtualKeys.F1 && vk <= VirtualKeys.F24)
            || vk is VirtualKeys.Snapshot or 0x91 or 0x13)
        {
            return KeyboardZoneTargets.FunctionRow;
        }

        // 3. Number Row (`, 1..9, 0, -, =, Backspace)
        if ((vk >= VirtualKeys.D0 && vk <= VirtualKeys.D9)
            || vk is 0xC0 or 0xBD or 0xBB or VirtualKeys.Back)
        {
            return KeyboardZoneTargets.NumberRow;
        }

        // 4. Top Alpha Row — Hàng cơ sở 1 / QWERTY (Tab, Q W E R T Y U I O P, [ ] \)
        if (vk is VirtualKeys.Tab or 0xDB or 0xDD or 0xDC
            || vk is 'Q' or 'W' or 'E' or 'R' or 'T' or 'Y' or 'U' or 'I' or 'O' or 'P')
        {
            return KeyboardZoneTargets.TopAlphaRow;
        }

        // 5. Home Alpha Row — Hàng cơ sở 2 / ASDF (CapsLock, A S D F G H J K L, ; ' Main Enter)
        if (vk is VirtualKeys.Capital or 0xBA or 0xDE or VirtualKeys.Return
            || vk is 'A' or 'S' or 'D' or 'F' or 'G' or 'H' or 'J' or 'K' or 'L')
        {
            return KeyboardZoneTargets.HomeAlphaRow;
        }

        // 6. Bottom Alpha Row — Hàng cơ sở 3 / ZXCV (Shift, ISO <>, Z X C V B N M, , . /)
        if (VirtualKeys.IsShiftModifier(vk)
            || vk is 0xE2 or 0xBC or 0xBE or 0xBF
            || vk is 'Z' or 'X' or 'C' or 'V' or 'B' or 'N' or 'M')
        {
            return KeyboardZoneTargets.BottomAlphaRow;
        }

        // 7. Bottom Modifier & Space Row (Ctrl, Win, Alt, Space, Context Menu/Apps)
        if (VirtualKeys.IsControlModifier(vk)
            || VirtualKeys.IsAltModifier(vk)
            || VirtualKeys.IsWinModifier(vk)
            || vk is VirtualKeys.Space or VirtualKeys.Apps)
        {
            return KeyboardZoneTargets.ModifierSpaceRow;
        }

        // 8. Navigation & Special Function Keys (Ins, Del, Home, End, PgUp/Dn, Arrows, Sleep, Media/Browser/Launch)
        return KeyboardZoneTargets.NavigationAndFunc;
    }
}
