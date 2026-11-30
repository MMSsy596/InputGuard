using System.Runtime.InteropServices;
using InputGuard.Core.Input;

namespace InputGuard.App.Interop;

/// <summary>
/// Reliably transfers Win32 foreground and keyboard focus across windows using AttachThreadInput
/// so popup credential windows never get blocked by Windows ForegroundLockTimeout or Windows 11 Start Menu flyouts.
/// </summary>
internal static class WindowFocusHelper
{
    public static void ForceForegroundWindow(nint targetHwnd)
    {
        if (targetHwnd == 0 || !NativeMethods.IsWindowVisible(targetHwnd))
        {
            return;
        }

        nint currentFg = NativeMethods.GetForegroundWindow();
        if (currentFg == targetHwnd)
        {
            NativeMethods.SetFocus(targetHwnd);
            return;
        }

        uint fgThreadId = currentFg != 0
            ? NativeMethods.GetWindowThreadProcessId(currentFg, out _)
            : 0;
        uint appThreadId = NativeMethods.GetCurrentThreadId();

        bool attached = false;
        try
        {
            if (fgThreadId != 0 && appThreadId != 0 && fgThreadId != appThreadId)
            {
                attached = NativeMethods.AttachThreadInput(fgThreadId, appThreadId, fAttach: true);
            }

            NativeMethods.AllowSetForegroundWindow(-1);
            NativeMethods.BringWindowToTop(targetHwnd);
            bool ok = NativeMethods.SetForegroundWindow(targetHwnd);
            if (!ok || NativeMethods.GetForegroundWindow() != targetHwnd)
            {
                if (currentFg != 0)
                {
                    NativeMethods.PostMessageW(currentFg, NativeMethods.WM_CANCELMODE, 0, 0);
                }

                // Fallback for Shell / AppContainer flyouts (Windows 11 Start Menu, Search, Action Center)
                // where AttachThreadInput is denied: SwitchToThisWindow + sentinel Alt tap grants foreground ownership.
                NativeMethods.SwitchToThisWindow(targetHwnd, fAltTab: false);
                NativeMethods.BringWindowToTop(targetHwnd);
                ok = NativeMethods.SetForegroundWindow(targetHwnd);

                if (!ok || NativeMethods.GetForegroundWindow() != targetHwnd)
                {
                    SendSentinelAltTap();
                    NativeMethods.AllowSetForegroundWindow(-1);
                    NativeMethods.BringWindowToTop(targetHwnd);
                    NativeMethods.SetForegroundWindow(targetHwnd);
                }
            }

            NativeMethods.SetFocus(targetHwnd);
        }
        finally
        {
            if (attached)
            {
                NativeMethods.AttachThreadInput(fgThreadId, appThreadId, fAttach: false);
            }
        }
    }

    private static void SendSentinelAltTap()
    {
        var inputs = new NativeMethods.INPUT[]
        {
            new()
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wVk = VirtualKeys.Menu,
                        dwFlags = 0,
                        dwExtraInfo = NativeMethods.InternalSentinelExtraInfo
                    }
                }
            },
            new()
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wVk = VirtualKeys.Menu,
                        dwFlags = NativeMethods.KEYEVENTF_KEYUP,
                        dwExtraInfo = NativeMethods.InternalSentinelExtraInfo
                    }
                }
            }
        };

        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }
}
