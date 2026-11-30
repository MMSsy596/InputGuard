using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using InputGuard.App.Interop;
using Microsoft.Win32;

namespace InputGuard.App.UI;

/// <summary>
/// Hardware-composited, 100% click-through (WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE)
/// warm amber eye-care overlay with zero CPU/GPU animation cost.
/// </summary>
public partial class NightLightWindow : Window
{
    public NightLightWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            CoverAllMonitors();
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        };
        Closed += (_, _) => SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLongPtr(
                hwnd,
                NativeMethods.GWL_EXSTYLE,
                exStyle | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
        }

        CoverAllMonitors();
    }

    public void ApplyFilter(bool enabled, int strengthPercent)
    {
        if (!enabled)
        {
            if (IsVisible) Hide();
            return;
        }

        int clamped = Math.Clamp(strengthPercent, 10, 70);
        // Scale alpha smoothly to 18..98/255 so colors stay readable while cutting blue light
        byte alpha = (byte)Math.Round(14 + (clamped * 1.15));
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 0xFF, 0x82, 0x10));
        brush.Freeze();
        WarmTintLayer.Fill = brush;

        if (!IsVisible)
        {
            Show();
        }

        CoverAllMonitors();
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible) CoverAllMonitors();
        });
    }

    private void CoverAllMonitors()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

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
