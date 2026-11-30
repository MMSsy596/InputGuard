namespace InputGuard.Core.Input;

/// <summary>
/// Tracks modifier and target key transitions directly inside WH_KEYBOARD_LL.
/// Needed because blocking key events prevents Windows from updating GetKeyState/GetAsyncKeyState,
/// and Secure Desktop switches (Ctrl+Alt+Del) can swallow KeyUp events.
/// </summary>
public sealed class UnlockChordTracker
{
    public const long DefaultStaleModifierTimeoutMs = 8_000;
    public const long MaxWinKeyGuardMs = 1_200;

    private readonly long _staleModifierTimeoutMs;
    private readonly object _sync = new();
    private readonly Dictionary<int, long> _heldModifiers = new();
    private bool _winKeyDown;
    private long _winKeyPressedAtMs;
    private HotkeyChord _targetChord;
    private bool _latchedUntilTargetKeyUp;

    public UnlockChordTracker(HotkeyChord targetChord, long staleModifierTimeoutMs = DefaultStaleModifierTimeoutMs)
    {
        var validation = targetChord.Validate();
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage, nameof(targetChord));
        }

        if (staleModifierTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(staleModifierTimeoutMs));
        }

        _targetChord = targetChord;
        _staleModifierTimeoutMs = staleModifierTimeoutMs;
    }

    public HotkeyChord TargetChord => _targetChord;

    public void UpdateTargetChord(HotkeyChord newChord)
    {
        var validation = newChord.Validate();
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage, nameof(newChord));
        }

        lock (_sync)
        {
            _targetChord = newChord;
            _heldModifiers.Clear();
            _winKeyDown = false;
            _winKeyPressedAtMs = 0;
            _latchedUntilTargetKeyUp = false;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _heldModifiers.Clear();
            _winKeyDown = false;
            _winKeyPressedAtMs = 0;
            _latchedUntilTargetKeyUp = false;
        }
    }

    public HotkeyModifiers GetActiveModifiers(long timestampMs)
    {
        lock (_sync)
        {
            PruneStaleModifiers(timestampMs);
            return ReadActiveModifiersUnsafe();
        }
    }

    public bool IsWinKeyHeld(long timestampMs)
    {
        lock (_sync)
        {
            PruneExpiredWinKeyUnsafe(timestampMs);
            return _winKeyDown;
        }
    }

    /// <summary>
    /// Processes a low-level keyboard event and returns true exactly once per press of the target unlock chord.
    /// </summary>
    public bool ProcessKeyEvent(int virtualKey, bool isKeyDown, long timestampMs)
    {
        lock (_sync)
        {
            PruneStaleModifiers(timestampMs);
            PruneExpiredWinKeyUnsafe(timestampMs);

            // Track Win key separately with a strict non-refreshable timeout so a swallowed LWin KeyUp
            // (e.g. Start Menu stealing focus) can NEVER permanently jam Ctrl+Alt+U unlock.
            if (VirtualKeys.IsWinModifier(virtualKey))
            {
                if (isKeyDown)
                {
                    _winKeyDown = true;
                    _winKeyPressedAtMs = timestampMs;
                }
                else
                {
                    _winKeyDown = false;
                    _winKeyPressedAtMs = 0;
                }

                _latchedUntilTargetKeyUp = false;
                return false;
            }

            if (VirtualKeys.IsAnyModifier(virtualKey))
            {
                if (isKeyDown)
                {
                    _heldModifiers[NormalizeModifierKey(virtualKey)] = timestampMs;
                }
                else
                {
                    RemoveModifierKey(virtualKey);
                    _latchedUntilTargetKeyUp = false;
                }

                return false;
            }

            if (!isKeyDown)
            {
                if (virtualKey == _targetChord.VirtualKey)
                {
                    _latchedUntilTargetKeyUp = false;
                }

                return false;
            }

            // Ignore unrelated modifier releases/glitches, and prune non-target modifiers quickly
            // so a swallowed Shift KeyUp (e.g. Win+Shift+S / TaskMgr / Start Menu) can never block Ctrl+Alt+U.
            PruneStaleNonTargetModifiersUnsafe(timestampMs);

            if (_winKeyDown)
            {
                return false;
            }

            HotkeyModifiers activeModifiers = ReadActiveModifiersUnsafe();
            if (activeModifiers == _targetChord.Modifiers && virtualKey == _targetChord.VirtualKey)
            {
                if (_latchedUntilTargetKeyUp)
                {
                    return false;
                }

                _latchedUntilTargetKeyUp = true;
                return true;
            }

            return false;
        }
    }

    private void PruneExpiredWinKeyUnsafe(long nowMs)
    {
        if (!_winKeyDown)
        {
            return;
        }

        long elapsed = nowMs - _winKeyPressedAtMs;
        if (elapsed > MaxWinKeyGuardMs || elapsed < 0)
        {
            _winKeyDown = false;
            _winKeyPressedAtMs = 0;
        }
    }

    private HotkeyModifiers ReadActiveModifiersUnsafe()
    {
        HotkeyModifiers active = HotkeyModifiers.None;
        foreach (int vk in _heldModifiers.Keys)
        {
            if (VirtualKeys.IsControlModifier(vk))
            {
                active |= HotkeyModifiers.Ctrl;
            }
            else if (VirtualKeys.IsAltModifier(vk))
            {
                active |= HotkeyModifiers.Alt;
            }
            else if (VirtualKeys.IsShiftModifier(vk))
            {
                active |= HotkeyModifiers.Shift;
            }
        }

        return active;
    }

    private static int NormalizeModifierKey(int vk) => vk;

    private void RemoveModifierKey(int vk)
    {
        _heldModifiers.Remove(vk);
        if (vk == VirtualKeys.Control)
        {
            _heldModifiers.Remove(VirtualKeys.LControl);
            _heldModifiers.Remove(VirtualKeys.RControl);
        }
        else if (vk == VirtualKeys.Menu)
        {
            _heldModifiers.Remove(VirtualKeys.LMenu);
            _heldModifiers.Remove(VirtualKeys.RMenu);
        }
        else if (vk == VirtualKeys.Shift)
        {
            _heldModifiers.Remove(VirtualKeys.LShift);
            _heldModifiers.Remove(VirtualKeys.RShift);
        }
    }

    private void PruneStaleModifiers(long nowMs)
    {
        if (_heldModifiers.Count == 0)
        {
            return;
        }

        List<int>? expired = null;
        foreach (var kvp in _heldModifiers)
        {
            // Also guard against Environment.TickCount64 non-monotonic anomalies if negative diff
            long elapsed = nowMs - kvp.Value;
            if (elapsed > _staleModifierTimeoutMs || elapsed < 0)
            {
                expired ??= new List<int>();
                expired.Add(kvp.Key);
            }
        }

        if (expired is not null)
        {
            foreach (int key in expired)
            {
                _heldModifiers.Remove(key);
            }

            _latchedUntilTargetKeyUp = false;
        }
    }

    private void PruneStaleNonTargetModifiersUnsafe(long nowMs)
    {
        if (_heldModifiers.Count == 0)
        {
            return;
        }

        List<int>? expired = null;
        foreach (var kvp in _heldModifiers)
        {
            if (IsModifierPartOfTarget(kvp.Key))
            {
                continue;
            }

            long elapsed = nowMs - kvp.Value;
            if (elapsed > MaxWinKeyGuardMs || elapsed < 0)
            {
                expired ??= new List<int>();
                expired.Add(kvp.Key);
            }
        }

        if (expired is not null)
        {
            foreach (int key in expired)
            {
                _heldModifiers.Remove(key);
            }

            _latchedUntilTargetKeyUp = false;
        }
    }

    private bool IsModifierPartOfTarget(int vk)
    {
        if (VirtualKeys.IsControlModifier(vk))
        {
            return _targetChord.Modifiers.HasFlag(HotkeyModifiers.Ctrl);
        }

        if (VirtualKeys.IsAltModifier(vk))
        {
            return _targetChord.Modifiers.HasFlag(HotkeyModifiers.Alt);
        }

        if (VirtualKeys.IsShiftModifier(vk))
        {
            return _targetChord.Modifiers.HasFlag(HotkeyModifiers.Shift);
        }

        return false;
    }
}
