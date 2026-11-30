using System.Text;
using InputGuard.Core.Auth;

namespace InputGuard.Core.Input;

public enum StealthBufferSignal
{
    None = 0,
    CharacterAppended = 1,
    ExplicitSubmit = 2,
    Cleared = 3
}

/// <summary>
/// Tracks blind continuous password keystrokes while in LockedStealth without any UI popup.
/// Uses IME-immune QWERTY VK mapping (matching WPF PasswordBox behavior even when Vietnamese Telex is active).
/// </summary>
public sealed class StealthPasswordBuffer
{
    public const long DefaultIdleResetMs = 5_000;
    public const int MaxBufferLength = 64;
    public const int MaxSuffixCandidates = 32;

    private static readonly char[] ShiftedDigits = { ')', '!', '@', '#', '$', '%', '^', '&', '*', '(' };

    private readonly object _sync = new();
    private readonly StringBuilder _buffer = new(MaxBufferLength);
    private readonly long _idleResetMs;
    private long _lastKeyTimestampMs;
    private bool _leftShiftDown;
    private bool _rightShiftDown;

    public StealthPasswordBuffer(long idleResetMs = DefaultIdleResetMs)
    {
        if (idleResetMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(idleResetMs));
        }

        _idleResetMs = idleResetMs;
    }

    public int Length
    {
        get
        {
            lock (_sync)
            {
                return _buffer.Length;
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _buffer.Clear();
            _lastKeyTimestampMs = 0;
            _leftShiftDown = false;
            _rightShiftDown = false;
        }
    }

    public StealthBufferSignal ProcessKeyEvent(
        int virtualKey,
        bool isKeyDown,
        bool isCapsLockToggled,
        bool hasCtrlOrAltHeld,
        long timestampMs)
    {
        lock (_sync)
        {
            // Track Shift state directly because low-level hook suppresses keys from OS state table
            if (virtualKey is VirtualKeys.Shift or VirtualKeys.LShift)
            {
                _leftShiftDown = isKeyDown;
                return StealthBufferSignal.None;
            }

            if (virtualKey == VirtualKeys.RShift)
            {
                _rightShiftDown = isKeyDown;
                return StealthBufferSignal.None;
            }

            if (!isKeyDown)
            {
                return StealthBufferSignal.None;
            }

            if (hasCtrlOrAltHeld || VirtualKeys.IsAnyModifier(virtualKey))
            {
                return StealthBufferSignal.None;
            }

            if (_buffer.Length > 0 && _lastKeyTimestampMs > 0 && (timestampMs - _lastKeyTimestampMs) > _idleResetMs)
            {
                _buffer.Clear();
            }

            _lastKeyTimestampMs = timestampMs;

            if (virtualKey == VirtualKeys.Escape)
            {
                _buffer.Clear();
                return StealthBufferSignal.Cleared;
            }

            if (virtualKey == VirtualKeys.Back)
            {
                if (_buffer.Length > 0)
                {
                    _buffer.Length--;
                }
                return StealthBufferSignal.None;
            }

            if (virtualKey == VirtualKeys.Return)
            {
                return _buffer.Length >= PasswordHasher.MinPasswordLength
                    ? StealthBufferSignal.ExplicitSubmit
                    : StealthBufferSignal.None;
            }

            bool shiftHeld = _leftShiftDown || _rightShiftDown;
            char? mapped = TryMapVirtualKeyToChar(virtualKey, shiftHeld, isCapsLockToggled);
            if (mapped is null)
            {
                return StealthBufferSignal.None;
            }

            if (_buffer.Length >= MaxBufferLength)
            {
                _buffer.Remove(0, 1);
            }

            _buffer.Append(mapped.Value);
            return _buffer.Length >= PasswordHasher.MinPasswordLength
                ? StealthBufferSignal.CharacterAppended
                : StealthBufferSignal.None;
        }
    }

    /// <summary>
    /// Returns the full typed burst first, followed by trailing suffixes ending at the latest keystroke
    /// (so pressing accidental keys earlier within the rolling window never prevents matching the password).
    /// </summary>
    public IReadOnlyList<string> BuildCandidates()
    {
        lock (_sync)
        {
            string full = _buffer.ToString();
            if (full.Length < PasswordHasher.MinPasswordLength)
            {
                return Array.Empty<string>();
            }

            var list = new List<string>(MaxSuffixCandidates) { full };
            int maxLen = Math.Min(full.Length - 1, MaxSuffixCandidates + PasswordHasher.MinPasswordLength - 1);
            for (int len = PasswordHasher.MinPasswordLength; len <= maxLen && list.Count < MaxSuffixCandidates; len++)
            {
                list.Add(full[(full.Length - len)..]);
            }

            return list;
        }
    }

    public static char? TryMapVirtualKeyToChar(int vk, bool shiftHeld, bool capsLockOn)
    {
        if (vk >= VirtualKeys.A && vk <= VirtualKeys.Z)
        {
            bool upper = shiftHeld ^ capsLockOn;
            char baseChar = (char)vk;
            return upper ? baseChar : char.ToLowerInvariant(baseChar);
        }

        if (vk >= VirtualKeys.D0 && vk <= VirtualKeys.D9)
        {
            int idx = vk - VirtualKeys.D0;
            return shiftHeld ? ShiftedDigits[idx] : (char)vk;
        }

        if (vk >= VirtualKeys.NumPad0 && vk <= VirtualKeys.NumPad9)
        {
            return (char)('0' + (vk - VirtualKeys.NumPad0));
        }

        return vk switch
        {
            VirtualKeys.Space => ' ',
            VirtualKeys.Multiply => '*',
            VirtualKeys.Add => '+',
            VirtualKeys.Subtract => '-',
            VirtualKeys.Decimal => '.',
            VirtualKeys.Divide => '/',
            0xBA => shiftHeld ? ':' : ';',
            0xBB => shiftHeld ? '+' : '=',
            0xBC => shiftHeld ? '<' : ',',
            0xBD => shiftHeld ? '_' : '-',
            0xBE => shiftHeld ? '>' : '.',
            0xBF => shiftHeld ? '?' : '/',
            0xC0 => shiftHeld ? '~' : '`',
            0xDB => shiftHeld ? '{' : '[',
            0xDC => shiftHeld ? '|' : '\\',
            0xDD => shiftHeld ? '}' : ']',
            0xDE => shiftHeld ? '"' : '\'',
            0xE2 => shiftHeld ? '|' : '\\',
            _ => null
        };
    }
}
