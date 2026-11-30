using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using InputGuard.App.Interop;

namespace InputGuard.App.UI;

public partial class PrivacyCurtainWindow : Window
{
    public PrivacyCurtainWindow()
    {
        InitializeComponent();
    }

    public event Action? CurtainDismissed;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        LiquidGlassHelper.EnableHeavyFrostedAcrylic(this);
    }

    public void ShowCurtain(string hotkeyDisplay)
    {
        CurtainHintText.Text = $"Nội dung đang được che mờ bảo vệ. Nhấn {hotkeyDisplay} hoặc Esc để quay lại làm việc ngay.";

        if (!IsVisible)
        {
            Show();
        }

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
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
                NativeMethods.SWP_SHOWWINDOW);
            WindowFocusHelper.ForceForegroundWindow(hwnd);
        }

        LiquidGlassHelper.EnableHeavyFrostedAcrylic(this);
        WindowMotionHelper.PlayEntranceBloom(this, CurtainCardScale, fromScale: 0.92, durationMs: 165);
        Activate();
        Focus();
    }

    public void HideCurtain(bool immediate = false)
    {
        if (!IsVisible)
        {
            return;
        }

        if (immediate)
        {
            WindowMotionHelper.HideImmediatelyCancellingMotion(this);
            CurtainDismissed?.Invoke();
            return;
        }

        WindowMotionHelper.PlayDismissAndHide(
            this,
            CurtainCardScale,
            durationMs: 120,
            onHidden: () => CurtainDismissed?.Invoke());
    }

    private void OnDismissClick(object sender, RoutedEventArgs e) => HideCurtain();

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideCurtain();
        }
    }
}
