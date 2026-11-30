using System.Runtime.InteropServices;
using InputGuard.App.Interop;
using InputGuard.Core.Input;
using InputGuard.Core.Productivity;
using InputGuard.Core.Remote;

namespace InputGuard.App.Services;

/// <summary>
/// Provides daily window &amp; power utilities (Always-on-Top pin, Window Opacity, Keep-Awake Caffeine,
/// Instant Monitor Sleep) and safe input synthesis for Auto-Paste and Phone Web Remote.
/// </summary>
public sealed class WindowUtilityService : IDisposable
{
    private readonly HashSet<nint> _opacityModifiedWindows = new();
    private bool _isKeepAwakeActive;

    public bool IsKeepAwakeActive => _isKeepAwakeActive;

    public void SetKeepAwake(bool enable)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => ApplyKeepAwakeOnDispatcherThread(enable));
        }
        else
        {
            ApplyKeepAwakeOnDispatcherThread(enable);
        }
    }

    private void ApplyKeepAwakeOnDispatcherThread(bool enable)
    {
        uint flags = enable
            ? NativeMethods.ES_CONTINUOUS | NativeMethods.ES_SYSTEM_REQUIRED | NativeMethods.ES_DISPLAY_REQUIRED
            : NativeMethods.ES_CONTINUOUS;

        NativeMethods.SetThreadExecutionState(flags);
        _isKeepAwakeActive = enable;
    }

    public (bool Success, bool IsNowTopmost, string WindowTitle) ToggleTopmost(nint candidateHwnd)
    {
        nint root = NormalizeTargetUserWindow(candidateHwnd);
        if (root == 0)
        {
            return (false, false, string.Empty);
        }

        nint exStyle = NativeMethods.GetWindowLongPtr(root, NativeMethods.GWL_EXSTYLE);
        bool currentlyTopmost = (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;
        bool targetTopmost = !currentlyTopmost;

        bool ok = NativeMethods.SetWindowPos(
            root,
            targetTopmost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        string title = GetWindowTitle(root);
        return (ok, targetTopmost, title);
    }

    public (bool Success, string WindowTitle) SetWindowOpacityPercent(nint candidateHwnd, int opacityPercent)
    {
        nint root = NormalizeTargetUserWindow(candidateHwnd);
        if (root == 0)
        {
            return (false, string.Empty);
        }

        int clamped = Math.Clamp(opacityPercent, 25, 100);
        string title = GetWindowTitle(root);

        if (clamped >= 100)
        {
            NativeMethods.SetLayeredWindowAttributes(root, 0, 255, NativeMethods.LWA_ALPHA);
            _opacityModifiedWindows.Remove(root);
            return (true, title);
        }

        nint exStyle = NativeMethods.GetWindowLongPtr(root, NativeMethods.GWL_EXSTYLE);
        if ((exStyle & NativeMethods.WS_EX_LAYERED) == 0)
        {
            NativeMethods.SetWindowLongPtr(root, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_LAYERED);
        }

        byte alpha = (byte)Math.Round(clamped * 255.0 / 100.0);
        bool ok = NativeMethods.SetLayeredWindowAttributes(root, 0, alpha, NativeMethods.LWA_ALPHA);
        if (ok)
        {
            _opacityModifiedWindows.Add(root);
        }

        return (ok, title);
    }

    public void RestoreAllModifiedWindowOpacities()
    {
        foreach (nint hwnd in _opacityModifiedWindows.ToList())
        {
            if (hwnd != 0 && NativeMethods.IsWindowVisible(hwnd))
            {
                NativeMethods.SetLayeredWindowAttributes(hwnd, 0, 255, NativeMethods.LWA_ALPHA);
            }
        }

        _opacityModifiedWindows.Clear();
    }

    public (bool Success, string WindowTitle) SnapWindow(nint candidateHwnd, WindowSnapPreset preset)
    {
        nint root = NormalizeTargetUserWindow(candidateHwnd);
        if (root == 0)
        {
            return (false, string.Empty);
        }

        nint hMon = NativeMethods.MonitorFromWindow(root, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (hMon == 0)
        {
            return (false, string.Empty);
        }

        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hMon, ref mi))
        {
            return (false, string.Empty);
        }

        if (NativeMethods.IsZoomed(root))
        {
            NativeMethods.ShowWindow(root, NativeMethods.SW_RESTORE);
        }

        FrameShadowPadding shadowPad = FrameShadowPadding.Zero;
        if (NativeMethods.GetWindowRect(root, out var outerRect)
            && NativeMethods.DwmGetWindowAttribute(
                root,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var visRect,
                Marshal.SizeOf<NativeMethods.RECT>()) == 0)
        {
            shadowPad = new FrameShadowPadding(
                Math.Max(0, visRect.Left - outerRect.Left),
                Math.Max(0, visRect.Top - outerRect.Top),
                Math.Max(0, outerRect.Right - visRect.Right),
                Math.Max(0, outerRect.Bottom - visRect.Bottom));
        }

        var work = new ScreenRect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
        ScreenRect target = WindowLayoutCalculator.ComputeSnappedBounds(work, preset, shadowPad);

        bool ok = NativeMethods.SetWindowPos(
            root,
            0,
            target.Left,
            target.Top,
            target.Width,
            target.Height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_SHOWWINDOW);

        return (ok, GetWindowTitle(root));
    }

    public static double GetUserIdleSeconds()
    {
        var info = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.LASTINPUTINFO>() };
        if (!NativeMethods.GetLastInputInfo(ref info))
        {
            return 0;
        }

        uint elapsedMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return elapsedMs / 1000.0;
    }

    public static async Task TurnOffMonitorsDelayedAsync()
    {
        // Brief settle delay so releasing the hotkey/mouse button doesn't immediately wake the display
        await Task.Delay(380);
        NativeMethods.PostMessageW(
            NativeMethods.HWND_BROADCAST,
            NativeMethods.WM_SYSCOMMAND,
            NativeMethods.SC_MONITORPOWER,
            2);
    }

    public static nint NormalizeTargetUserWindow(nint hwnd)
    {
        if (hwnd == 0)
        {
            return 0;
        }

        nint root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        nint target = root != 0 ? root : hwnd;

        if (target == NativeMethods.GetShellWindow() || target == NativeMethods.GetDesktopWindow())
        {
            return 0;
        }

        NativeMethods.GetWindowThreadProcessId(target, out uint pid);
        if (pid == (uint)Environment.ProcessId)
        {
            return 0;
        }

        return target;
    }

    public static string GetWindowTitle(nint hwnd)
    {
        if (hwnd == 0)
        {
            return string.Empty;
        }

        char[] buf = new char[256];
        int len = NativeMethods.GetWindowTextW(hwnd, buf, buf.Length);
        return len > 0 ? new string(buf, 0, len).Trim() : "Cửa sổ đang mở";
    }

    public static void SendCtrlV()
    {
        SendChord(VirtualKeys.LControl, (ushort)VirtualKeys.V);
    }

    public static void SendBackspaces(int count)
    {
        int clamped = Math.Clamp(count, 0, 64);
        if (clamped == 0)
        {
            return;
        }

        var inputs = new List<NativeMethods.INPUT>(clamped * 2);
        for (int i = 0; i < clamped; i++)
        {
            AddVkTap(inputs, (ushort)VirtualKeys.Back);
        }

        NativeMethods.INPUT[] arr = inputs.ToArray();
        NativeMethods.SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public static void MoveMouseRelative(int dx, int dy)
    {
        var (clampedX, clampedY) = RemoteSessionGate.ClampMouseDelta(dx, dy);
        if (clampedX == 0 && clampedY == 0)
        {
            return;
        }

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = clampedX,
                    dy = clampedY,
                    dwFlags = NativeMethods.MOUSEEVENTF_MOVE
                }
            }
        };

        NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public static void SendMouseClick(string? button)
    {
        string kind = (button ?? "left").Trim().ToLowerInvariant();
        (uint downFlag, uint upFlag) = kind switch
        {
            "right" => (NativeMethods.MOUSEEVENTF_RIGHTDOWN, NativeMethods.MOUSEEVENTF_RIGHTUP),
            "middle" => (NativeMethods.MOUSEEVENTF_MIDDLEDOWN, NativeMethods.MOUSEEVENTF_MIDDLEUP),
            _ => (NativeMethods.MOUSEEVENTF_LEFTDOWN, NativeMethods.MOUSEEVENTF_LEFTUP)
        };

        NativeMethods.INPUT[] clicks =
        {
            new()
            {
                type = NativeMethods.INPUT_MOUSE,
                U = new NativeMethods.InputUnion { mi = new NativeMethods.MOUSEINPUT { dwFlags = downFlag } }
            },
            new()
            {
                type = NativeMethods.INPUT_MOUSE,
                U = new NativeMethods.InputUnion { mi = new NativeMethods.MOUSEINPUT { dwFlags = upFlag } }
            }
        };

        NativeMethods.SendInput((uint)clicks.Length, clicks, Marshal.SizeOf<NativeMethods.INPUT>());
        if (kind == "double")
        {
            NativeMethods.SendInput((uint)clicks.Length, clicks, Marshal.SizeOf<NativeMethods.INPUT>());
        }
    }

    public static void SendMouseWheel(int delta)
    {
        int clamped = RemoteSessionGate.ClampWheelDelta(delta);
        if (clamped == 0)
        {
            return;
        }

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    mouseData = unchecked((uint)clamped),
                    dwFlags = NativeMethods.MOUSEEVENTF_WHEEL
                }
            }
        };

        NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public static void SendUnicodeString(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        string bounded = text.Length > 1024 ? text[..1024] : text;
        var inputs = new List<NativeMethods.INPUT>(bounded.Length * 2);

        foreach (char ch in bounded)
        {
            if (ch == '\r')
            {
                continue;
            }

            if (ch == '\n')
            {
                AddVkTap(inputs, (ushort)VirtualKeys.Return);
                continue;
            }

            inputs.Add(new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = ch,
                        dwFlags = NativeMethods.KEYEVENTF_UNICODE
                    }
                }
            });

            inputs.Add(new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = ch,
                        dwFlags = NativeMethods.KEYEVENTF_UNICODE | NativeMethods.KEYEVENTF_KEYUP
                    }
                }
            });
        }

        if (inputs.Count > 0)
        {
            NativeMethods.INPUT[] arr = inputs.ToArray();
            NativeMethods.SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeMethods.INPUT>());
        }
    }

    public static void SendRemoteKeyCommand(RemoteKeyCommand cmd, bool isInputLocked)
    {
        // While locked, ONLY volume & media keys are allowed through remote key tap
        if (isInputLocked)
        {
            ushort? mediaVk = cmd switch
            {
                RemoteKeyCommand.VolumeUp => (ushort)VirtualKeys.VolumeUp,
                RemoteKeyCommand.VolumeDown => (ushort)VirtualKeys.VolumeDown,
                RemoteKeyCommand.VolumeMute => (ushort)VirtualKeys.VolumeMute,
                RemoteKeyCommand.MediaPlayPause => (ushort)VirtualKeys.MediaPlayPause,
                RemoteKeyCommand.MediaNext => (ushort)VirtualKeys.MediaNextTrack,
                RemoteKeyCommand.MediaPrev => (ushort)VirtualKeys.MediaPrevTrack,
                _ => null
            };

            if (mediaVk is ushort mvk)
            {
                SendSingleVk(mvk);
            }

            return;
        }

        switch (cmd)
        {
            case RemoteKeyCommand.Enter: SendSingleVk((ushort)VirtualKeys.Return); break;
            case RemoteKeyCommand.Backspace: SendSingleVk((ushort)VirtualKeys.Back); break;
            case RemoteKeyCommand.Escape: SendSingleVk((ushort)VirtualKeys.Escape); break;
            case RemoteKeyCommand.Tab: SendSingleVk((ushort)VirtualKeys.Tab); break;
            case RemoteKeyCommand.Space: SendSingleVk((ushort)VirtualKeys.Space); break;
            case RemoteKeyCommand.Up: SendSingleVk((ushort)VirtualKeys.Up); break;
            case RemoteKeyCommand.Down: SendSingleVk((ushort)VirtualKeys.Down); break;
            case RemoteKeyCommand.Left: SendSingleVk((ushort)VirtualKeys.Left); break;
            case RemoteKeyCommand.Right: SendSingleVk((ushort)VirtualKeys.Right); break;
            case RemoteKeyCommand.VolumeUp: SendSingleVk((ushort)VirtualKeys.VolumeUp); break;
            case RemoteKeyCommand.VolumeDown: SendSingleVk((ushort)VirtualKeys.VolumeDown); break;
            case RemoteKeyCommand.VolumeMute: SendSingleVk((ushort)VirtualKeys.VolumeMute); break;
            case RemoteKeyCommand.MediaPlayPause: SendSingleVk((ushort)VirtualKeys.MediaPlayPause); break;
            case RemoteKeyCommand.MediaNext: SendSingleVk((ushort)VirtualKeys.MediaNextTrack); break;
            case RemoteKeyCommand.MediaPrev: SendSingleVk((ushort)VirtualKeys.MediaPrevTrack); break;
            case RemoteKeyCommand.AltTab: SendChord(VirtualKeys.LMenu, (ushort)VirtualKeys.Tab); break;
            case RemoteKeyCommand.ShowDesktop: SendChord(VirtualKeys.LWin, (ushort)VirtualKeys.D); break;
        }
    }

    private static void SendSingleVk(ushort vk)
    {
        var list = new List<NativeMethods.INPUT>(2);
        AddVkTap(list, vk);
        NativeMethods.INPUT[] arr = list.ToArray();
        NativeMethods.SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static void SendChord(int modifierVk, ushort mainVk)
    {
        NativeMethods.INPUT[] seq =
        {
            new()
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion { ki = new NativeMethods.KEYBDINPUT { wVk = (ushort)modifierVk } }
            },
            new()
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion { ki = new NativeMethods.KEYBDINPUT { wVk = mainVk } }
            },
            new()
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion { ki = new NativeMethods.KEYBDINPUT { wVk = mainVk, dwFlags = NativeMethods.KEYEVENTF_KEYUP } }
            },
            new()
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion { ki = new NativeMethods.KEYBDINPUT { wVk = (ushort)modifierVk, dwFlags = NativeMethods.KEYEVENTF_KEYUP } }
            }
        };

        NativeMethods.SendInput((uint)seq.Length, seq, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static void AddVkTap(List<NativeMethods.INPUT> list, ushort vk)
    {
        list.Add(new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion { ki = new NativeMethods.KEYBDINPUT { wVk = vk } }
        });
        list.Add(new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion { ki = new NativeMethods.KEYBDINPUT { wVk = vk, dwFlags = NativeMethods.KEYEVENTF_KEYUP } }
        });
    }

    public void Dispose()
    {
        if (_isKeepAwakeActive)
        {
            try { SetKeepAwake(false); } catch { /* ignore */ }
        }

        try { RestoreAllModifiedWindowOpacities(); } catch { /* ignore */ }
    }
}
