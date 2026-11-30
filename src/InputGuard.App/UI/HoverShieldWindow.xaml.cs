using System.Windows;
using System.Windows.Interop;
using InputGuard.App.Interop;
using Microsoft.Win32;

namespace InputGuard.App.UI;

/// <summary>
/// Optically invisible (alpha = 1/255) topmost shield covering the entire virtual screen.
/// Serves two critical roles while locked:
/// 1) Absorbs all mouse-move/hover hit-tests so underlying apps and Windows Taskbar never show hover previews.
/// 2) Holds foreground window ownership for InputGuard during LockedStealth so direct WinBio fingerprint
///    unlock works with zero UI popup AND transferring keyboard focus to UnlockWindow always succeeds.
/// </summary>
public partial class HoverShieldWindow : Window
{
    public HoverShieldWindow()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            CoverVirtualScreen();
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        };

        Closed += (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            // Keep WS_EX_TOOLWINDOW (hidden from Alt+Tab/Taskbar), omit WS_EX_TRANSPARENT and WS_EX_NOACTIVATE
            nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            nint cleaned = exStyle & ~(NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE);
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, cleaned | NativeMethods.WS_EX_TOOLWINDOW);
        }

        CoverVirtualScreen();
    }

    public void ShowShield(bool fullScreenHoverBlock, bool claimForegroundFocus)
    {
        if (!IsVisible)
        {
            Show();
        }

        if (fullScreenHoverBlock)
        {
            CoverVirtualScreen();
        }
        else
        {
            // 1x1 pixel corner anchor when user disabled hover shield but still needs foreground biometric focus
            ParkMinimalAnchor();
        }

        if (claimForegroundFocus)
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            WindowFocusHelper.ForceForegroundWindow(hwnd);
        }
    }

    public void RaiseAboveTaskbar()
    {
        if (!IsVisible)
        {
            return;
        }

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible && Width > 2)
            {
                CoverVirtualScreen();
            }
        });
    }

    public void CoverVirtualScreen()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

        if (hwnd != 0)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                vx,
                vy,
                vw,
                vh,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }
    }

    private void ParkMinimalAnchor()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                0,
                0,
                1,
                1,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }
    }
}
