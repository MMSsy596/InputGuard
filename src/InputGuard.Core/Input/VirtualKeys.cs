namespace InputGuard.Core.Input;

/// <summary>
/// Win32 Virtual-Key constants and deterministic classification helpers.
/// </summary>
public static class VirtualKeys
{
    public const int Back = 0x08;
    public const int Tab = 0x09;
    public const int Return = 0x0D;
    public const int Shift = 0x10;
    public const int Control = 0x11;
    public const int Menu = 0x12; // Alt
    public const int Capital = 0x14; // CapsLock
    public const int Escape = 0x1B;
    public const int Space = 0x20;
    public const int Prior = 0x21; // PageUp
    public const int Next = 0x22; // PageDown
    public const int End = 0x23;
    public const int Home = 0x24;
    public const int Left = 0x25;
    public const int Up = 0x26;
    public const int Right = 0x27;
    public const int Down = 0x28;
    public const int Snapshot = 0x2C; // PrintScreen
    public const int Insert = 0x2D;
    public const int Delete = 0x2E;

    public const int D0 = 0x30;
    public const int D9 = 0x39;
    public const int A = 0x41;
    public const int B = 0x42;
    public const int C = 0x43;
    public const int D = 0x44;
    public const int M = 0x4D;
    public const int O = 0x4F;
    public const int S = 0x53;
    public const int T = 0x54;
    public const int U = 0x55;
    public const int V = 0x56;
    public const int Z = 0x5A;

    public const int LWin = 0x5B;
    public const int RWin = 0x5C;
    public const int Apps = 0x5D;
    public const int Sleep = 0x5F;

    public const int NumPad0 = 0x60;
    public const int NumPad9 = 0x69;
    public const int Multiply = 0x6A;
    public const int Add = 0x6B;
    public const int Separator = 0x6C;
    public const int Subtract = 0x6D;
    public const int Decimal = 0x6E;
    public const int Divide = 0x6F;

    public const int F1 = 0x70;
    public const int F12 = 0x7B;
    public const int F24 = 0x87;

    public const int NumLock = 0x90;
    public const int LShift = 0xA0;
    public const int RShift = 0xA1;
    public const int LControl = 0xA2;
    public const int RControl = 0xA3;
    public const int LMenu = 0xA4;
    public const int RMenu = 0xA5;

    public const int BrowserBack = 0xA6;
    public const int BrowserHome = 0xAC;

    public const int VolumeMute = 0xAD;
    public const int VolumeDown = 0xAE;
    public const int VolumeUp = 0xAF;

    public const int MediaNextTrack = 0xB0;
    public const int MediaPrevTrack = 0xB1;
    public const int MediaStop = 0xB2;
    public const int MediaPlayPause = 0xB3;

    public const int LaunchMail = 0xB4;
    public const int LaunchApp2 = 0xB7;

    public const int Oem1 = 0xBA;      // ;:
    public const int OemClear = 0xFE;
    public const int Packet = 0xE7;    // Unicode packet (IME)

    public static bool IsControlModifier(int vk) =>
        vk is Control or LControl or RControl;

    public static bool IsAltModifier(int vk) =>
        vk is Menu or LMenu or RMenu;

    public static bool IsShiftModifier(int vk) =>
        vk is Shift or LShift or RShift;

    public static bool IsWinModifier(int vk) =>
        vk is LWin or RWin;

    public static bool IsAnyModifier(int vk) =>
        IsControlModifier(vk) || IsAltModifier(vk) || IsShiftModifier(vk) || IsWinModifier(vk);

    public static bool IsVolumeKey(int vk) =>
        vk is VolumeMute or VolumeDown or VolumeUp;

    public static bool IsMediaKey(int vk) =>
        vk is MediaNextTrack or MediaPrevTrack or MediaStop or MediaPlayPause;

    public static bool IsSystemEscapeKey(int vk) =>
        IsWinModifier(vk)
        || vk is Apps or Sleep or Snapshot
        || (vk >= F1 && vk <= F24)
        || (vk >= BrowserBack && vk <= BrowserHome)
        || (vk >= LaunchMail && vk <= LaunchApp2);

    /// <summary>
    /// Keys safe to deliver to the focused Unlock window or Windows Hello dialog
    /// when neither Ctrl, Alt, nor Win is active.
    /// </summary>
    public static bool IsSafeCredentialInputKey(int vk)
    {
        if (IsShiftModifier(vk))
        {
            return true;
        }

        if (vk >= D0 && vk <= D9)
        {
            return true;
        }

        if (vk >= A && vk <= Z)
        {
            return true;
        }

        if (vk >= NumPad0 && vk <= Divide)
        {
            return true;
        }

        if (vk is Back or Tab or Return or Escape or Space or Delete or Capital or NumLock
            or Left or Right or Up or Down or Home or End or Packet)
        {
            return true;
        }

        // Standard OEM punctuation keys (; = , - . / ` [ \ ] ' etc.)
        if ((vk >= 0xBA && vk <= 0xC0) || (vk >= 0xDB && vk <= 0xDF) || vk == 0xE2)
        {
            return true;
        }

        return false;
    }

    public static bool IsAllowedHotkeyMainKey(int vk) =>
        vk is Space or Left or Right or Up or Down
        || (vk >= D0 && vk <= D9)
        || (vk >= A && vk <= Z)
        || (vk >= F1 && vk <= F12);

    public static string FormatKeyName(int vk)
    {
        return vk switch
        {
            Space => "Space",
            Left => "Left",
            Right => "Right",
            Up => "Up",
            Down => "Down",
            _ when vk >= A && vk <= Z => ((char)vk).ToString(),
            _ when vk >= D0 && vk <= D9 => ((char)vk).ToString(),
            _ when vk >= F1 && vk <= F24 => $"F{vk - F1 + 1}",
            _ => $"VK_0x{vk:X2}"
        };
    }
}
