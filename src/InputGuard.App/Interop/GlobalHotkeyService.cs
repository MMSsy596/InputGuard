using System.Windows.Interop;
using InputGuard.Core.Configuration;
using InputGuard.Core.Input;

namespace InputGuard.App.Interop;

/// <summary>
/// Registers lightweight system-wide shortcuts (WM_HOTKEY) ONLY while Unlocked:
/// - Lock / Companion Settings shortcuts
/// - Productivity Hub shortcuts (Command Palette, Clipboard & Snippets, Screen OCR, Color Picker, Pin Always-on-Top)
/// All hotkeys are unregistered atomically when Locked so zero shortcuts can bypass the lock screen.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int LockHotkeyId = 0x4947;
    private const int SettingsHotkeyId = 0x4948;
    private const int CommandPaletteHotkeyId = 0x4950;
    private const int ClipboardHubHotkeyId = 0x4951;
    private const int ScreenOcrHotkeyId = 0x4952;
    private const int ColorPickerHotkeyId = 0x4953;
    private const int PinTopmostHotkeyId = 0x4954;
    private const int ScreenshotAnnotateHotkeyId = 0x4955;
    private const int PrivacyCurtainHotkeyId = 0x4956;
    private const int SnapLeftHotkeyId = 0x4957;
    private const int SnapRightHotkeyId = 0x4958;
    private const int SnapCenterHotkeyId = 0x4959;
    private const int VolumeUpHotkeyId = 0x4960;
    private const int VolumeDownHotkeyId = 0x4961;
    private const int VolumeMuteHotkeyId = 0x4962;
    private const int MicMuteHotkeyId = 0x4963;

    private HwndSource? _hwndSource;
    private readonly HashSet<int> _registeredIds = new();
    private bool _isTemporarilySuspended;

    public event Action? HotkeyPressed;
    public event Action? SettingsHotkeyPressed;
    public event Action? CommandPaletteHotkeyPressed;
    public event Action? ClipboardHubHotkeyPressed;
    public event Action? ScreenOcrHotkeyPressed;
    public event Action? ColorPickerHotkeyPressed;
    public event Action? PinTopmostHotkeyPressed;
    public event Action? ScreenshotAnnotateHotkeyPressed;
    public event Action? PrivacyCurtainHotkeyPressed;
    public event Action? SnapLeftHotkeyPressed;
    public event Action? SnapRightHotkeyPressed;
    public event Action? SnapCenterHotkeyPressed;
    public event Action? MicMuteHotkeyPressed;
    public event Action? VolumeUpOverridePressed;
    public event Action? VolumeDownOverridePressed;
    public event Action? VolumeMuteOverridePressed;

    public bool IsSuspended
    {
        get => _isTemporarilySuspended;
        set => _isTemporarilySuspended = value;
    }

    public void EnsureInitialized()
    {
        if (_hwndSource is not null)
        {
            return;
        }

        var parameters = new HwndSourceParameters("InputGuardGlobalHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    public bool Register(HotkeyChord unlockChord, ProductivityConfig? productivity = null)
    {
        ArgumentNullException.ThrowIfNull(unlockChord);
        EnsureInitialized();

        if (_hwndSource is null || _hwndSource.Handle == 0)
        {
            return false;
        }

        Unregister();

        bool lockOk = TryRegisterSingleChord(LockHotkeyId, unlockChord);
        TryRegisterSingleChord(SettingsHotkeyId, unlockChord.GetCompanionSettingsChord());

        if (productivity is { EnableProductivityShortcuts: true })
        {
            (int Id, HotkeyChord Chord)[] bindings =
            {
                (CommandPaletteHotkeyId, productivity.CommandPaletteHotkey),
                (ClipboardHubHotkeyId, productivity.ClipboardHubHotkey),
                (ScreenOcrHotkeyId, productivity.ScreenOcrHotkey),
                (ColorPickerHotkeyId, productivity.ColorPickerHotkey),
                (PinTopmostHotkeyId, productivity.PinWindowTopmostHotkey),
                (ScreenshotAnnotateHotkeyId, productivity.ScreenshotAnnotateHotkey),
                (PrivacyCurtainHotkeyId, productivity.PrivacyCurtainHotkey),
                (SnapLeftHotkeyId, productivity.SnapLeftHotkey),
                (SnapRightHotkeyId, productivity.SnapRightHotkey),
                (SnapCenterHotkeyId, productivity.SnapCenterHotkey),
                (MicMuteHotkeyId, productivity.MicMuteHotkey)
            };

            foreach (var (id, chord) in bindings)
            {
                if (chord is not null)
                {
                    TryRegisterSingleChord(id, chord);
                }
            }
        }

        if (productivity?.Island is { EnableDynamicIsland: true, OverrideVolumeAndBrightnessOsd: true })
        {
            // Register VK_VOLUME_* without MOD_NOREPEAT on Up/Down so holding/rolling adjusts smoothly
            // while replacing Windows' default top-left rectangular volume OSD with 0% idle CPU.
            TryRegisterRawKey(VolumeUpHotkeyId, 0, (uint)VirtualKeys.VolumeUp);
            TryRegisterRawKey(VolumeDownHotkeyId, 0, (uint)VirtualKeys.VolumeDown);
            TryRegisterRawKey(VolumeMuteHotkeyId, NativeMethods.MOD_NOREPEAT, (uint)VirtualKeys.VolumeMute);
        }

        return lockOk;
    }

    private bool TryRegisterRawKey(int id, uint modifiers, uint vk)
    {
        if (_hwndSource is null || _hwndSource.Handle == 0)
        {
            return false;
        }

        if (NativeMethods.RegisterHotKey(_hwndSource.Handle, id, modifiers, vk))
        {
            _registeredIds.Add(id);
            return true;
        }

        return false;
    }

    private bool TryRegisterSingleChord(int id, HotkeyChord chord)
    {
        if (_hwndSource is null || _hwndSource.Handle == 0)
        {
            return false;
        }

        uint modifiers = NativeMethods.MOD_NOREPEAT;
        if (chord.Modifiers.HasFlag(HotkeyModifiers.Ctrl)) modifiers |= NativeMethods.MOD_CONTROL;
        if (chord.Modifiers.HasFlag(HotkeyModifiers.Alt)) modifiers |= NativeMethods.MOD_ALT;
        if (chord.Modifiers.HasFlag(HotkeyModifiers.Shift)) modifiers |= NativeMethods.MOD_SHIFT;

        if (NativeMethods.RegisterHotKey(_hwndSource.Handle, id, modifiers, (uint)chord.VirtualKey))
        {
            _registeredIds.Add(id);
            return true;
        }

        return false;
    }

    public void Unregister()
    {
        if (_hwndSource is not null && _hwndSource.Handle != 0)
        {
            foreach (int id in _registeredIds)
            {
                NativeMethods.UnregisterHotKey(_hwndSource.Handle, id);
            }
        }

        _registeredIds.Clear();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_HOTKEY)
        {
            return 0;
        }

        int id = (int)wParam;
        Action? target = id switch
        {
            LockHotkeyId => HotkeyPressed,
            SettingsHotkeyId => SettingsHotkeyPressed,
            CommandPaletteHotkeyId => CommandPaletteHotkeyPressed,
            ClipboardHubHotkeyId => ClipboardHubHotkeyPressed,
            ScreenOcrHotkeyId => ScreenOcrHotkeyPressed,
            ColorPickerHotkeyId => ColorPickerHotkeyPressed,
            PinTopmostHotkeyId => PinTopmostHotkeyPressed,
            ScreenshotAnnotateHotkeyId => ScreenshotAnnotateHotkeyPressed,
            PrivacyCurtainHotkeyId => PrivacyCurtainHotkeyPressed,
            SnapLeftHotkeyId => SnapLeftHotkeyPressed,
            SnapRightHotkeyId => SnapRightHotkeyPressed,
            SnapCenterHotkeyId => SnapCenterHotkeyPressed,
            MicMuteHotkeyId => MicMuteHotkeyPressed,
            VolumeUpHotkeyId => VolumeUpOverridePressed,
            VolumeDownHotkeyId => VolumeDownOverridePressed,
            VolumeMuteHotkeyId => VolumeMuteOverridePressed,
            _ => null
        };

        if (target is not null)
        {
            handled = true;
            if (!_isTemporarilySuspended)
            {
                target.Invoke();
            }
        }

        return 0;
    }

    public void Dispose()
    {
        Unregister();
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }
}
