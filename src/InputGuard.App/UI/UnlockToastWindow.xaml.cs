using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using InputGuard.App.Interop;

namespace InputGuard.App.UI;

public partial class UnlockToastWindow : Window
{
    private readonly DispatcherTimer _hideTimer;

    public UnlockToastWindow()
    {
        InitializeComponent();

        _hideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(950)
        };
        _hideTimer.Tick += OnHideTimerTick;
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
                exStyle | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
        }

        LiquidGlassHelper.EnableClearLiquidGlass(this);
        LiquidGlassHelper.ApplyRoundedRegion(this, 22.0);
    }

    public void ShowBriefUnlockAnimation(string message = "Đã mở khóa", int durationMs = 950)
    {
        ToastMessageText.Text = message;
        _hideTimer.Interval = TimeSpan.FromMilliseconds(durationMs);

        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        Rect workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : 180;
        Left = workArea.Left + (workArea.Width - w) / 2;
        Top = workArea.Top + 22;

        LiquidGlassHelper.EnableClearLiquidGlass(this);
        LiquidGlassHelper.ApplyRoundedRegion(this, 22.0);

        var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.84, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = spring });
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.84, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = spring });
        PillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)));

        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void OnHideTimerTick(object? sender, EventArgs e)
    {
        _hideTimer.Stop();
        var fadeOut = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (Opacity <= 0.05)
            {
                Hide();
            }
        };

        PillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -8, TimeSpan.FromMilliseconds(240)));
        BeginAnimation(OpacityProperty, fadeOut);
    }
}
