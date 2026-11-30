using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using InputGuard.App.Interop;
using Microsoft.Win32;

namespace InputGuard.App.UI;

public partial class LockHudWindow : Window
{
    private static readonly LinearGradientBrush IdleRimBrush = CreateRimBrush(
        System.Windows.Media.Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF),
        System.Windows.Media.Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF),
        System.Windows.Media.Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));

    private static readonly LinearGradientBrush PulseRimBrush = CreateRimBrush(
        System.Windows.Media.Color.FromArgb(0xFF, 0xFF, 0xF7, 0xCC),
        System.Windows.Media.Color.FromArgb(0xCC, 0xFB, 0xBF, 0x24),
        System.Windows.Media.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));

    private readonly InputFilterService _inputFilterService;
    private readonly DispatcherTimer _dimTimer;
    private readonly DispatcherTimer _pulseResetTimer;
    private readonly DispatcherTimer _autoHideTimer;

    private bool _isHovered;
    private bool _autoHideWhenDimmed;

    public LockHudWindow(InputFilterService inputFilterService)
    {
        InitializeComponent();

        _inputFilterService = inputFilterService ?? throw new ArgumentNullException(nameof(inputFilterService));

        _dimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
        _dimTimer.Tick += OnDimTimerTick;

        _pulseResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _pulseResetTimer.Tick += OnPulseResetTick;

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _autoHideTimer.Tick += OnAutoHideTimerTick;

        IsVisibleChanged += (_, _) => UpdateRegisteredHandle();
        SizeChanged += (_, _) =>
        {
            RepositionTopRight();
            ApplyOrbGlass();
        };
        DpiChanged += (_, _) =>
        {
            RepositionTopRight();
            ApplyOrbGlass();
        };
        Loaded += (_, _) =>
        {
            RepositionTopRight();
            ApplyOrbGlass();
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        };
        Closed += (_, _) =>
        {
            _dimTimer.Stop();
            _pulseResetTimer.Stop();
            _autoHideTimer.Stop();
            _inputFilterService.SetHudWindowHandle(0);
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        };
    }

    public event Action? UnlockRequested;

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
                (exStyle & ~NativeMethods.WS_EX_TRANSPARENT) | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
        }

        UpdateRegisteredHandle();
        ApplyOrbGlass();
    }

    public void ShowStealth(bool autoHideAfterBriefDelay = false)
    {
        _autoHideWhenDimmed = autoHideAfterBriefDelay;
        _autoHideTimer.Stop();

        bool wasHidden = !IsVisible;
        GlassOrb.BorderBrush = IdleRimBrush;

        if (wasHidden)
        {
            Show();
        }

        RepositionTopRight();
        UpdateRegisteredHandle();
        ApplyOrbGlass();

        if (wasHidden)
        {
            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.42 };
            OrbScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(280)) { EasingFunction = spring });
            OrbScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(280)) { EasingFunction = spring });
            BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 0.92, TimeSpan.FromMilliseconds(200)));
        }
        else
        {
            AnimateOpacity(0.92, 180);
        }

        _dimTimer.Stop();
        if (autoHideAfterBriefDelay)
        {
            _autoHideTimer.Start();
        }
        else if (!_isHovered)
        {
            _dimTimer.Start();
        }
    }

    private void OnAutoHideTimerTick(object? sender, EventArgs e)
    {
        _autoHideTimer.Stop();
        if (!IsVisible)
        {
            return;
        }

        var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            if (_autoHideWhenDimmed)
            {
                Hide();
            }
        };
        BeginAnimation(OpacityProperty, fade);
    }

    public void PulseBlockedHint()
    {
        if (!IsVisible)
        {
            return;
        }

        GlassOrb.BorderBrush = PulseRimBrush;
        AnimateOpacity(1.0, 110);
        AnimateScale(1.08, 130);
        PlaySubtleBlockedShake();

        RaiseTopmostNoActivate();

        _pulseResetTimer.Stop();
        _pulseResetTimer.Start();

        _dimTimer.Stop();
        if (!_isHovered)
        {
            _dimTimer.Start();
        }
    }

    public void RaiseTopmostNoActivate()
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

    private void OnOrbMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isHovered = true;
        _dimTimer.Stop();
        AnimateOpacity(0.98, 160);
        AnimateScale(1.07, 180);
    }

    private void OnOrbMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isHovered = false;
        AnimateScale(1.0, 200);
        _dimTimer.Stop();
        _dimTimer.Start();
    }

    private void OnOrbMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        AnimateScale(0.90, 90);
        Dispatcher.BeginInvoke(() => UnlockRequested?.Invoke());
    }

    private void OnDimTimerTick(object? sender, EventArgs e)
    {
        _dimTimer.Stop();
        if (!_isHovered)
        {
            AnimateOpacity(0.65, 420);
        }
    }

    private void OnPulseResetTick(object? sender, EventArgs e)
    {
        _pulseResetTimer.Stop();
        GlassOrb.BorderBrush = IdleRimBrush;
        AnimateScale(_isHovered ? 1.07 : 1.0, 220);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RepositionTopRight();
            ApplyOrbGlass();
        });
    }

    private void UpdateRegisteredHandle()
    {
        nint hwnd = IsVisible ? new WindowInteropHelper(this).Handle : 0;
        _inputFilterService.SetHudWindowHandle(hwnd);
    }

    private void ApplyOrbGlass()
    {
        if (!IsVisible)
        {
            return;
        }

        LiquidGlassHelper.EnableClearLiquidGlass(this);
        LiquidGlassHelper.ApplyCircularRegion(this);
    }

    private void RepositionTopRight()
    {
        Rect workArea = SystemParameters.WorkArea;
        double width = ActualWidth > 0 ? ActualWidth : 56;
        Left = Math.Max(workArea.Left + 12, workArea.Right - width - 18);
        Top = workArea.Top + 16;
    }

    private void PlaySubtleBlockedShake()
    {
        var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(260) };
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0.0)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(-4, KeyTime.FromPercent(0.25)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(4, KeyTime.FromPercent(0.55)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(-2, KeyTime.FromPercent(0.80)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));
        OrbTranslate.BeginAnimation(TranslateTransform.XProperty, shake);
    }

    private void AnimateScale(double target, int durationMs)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var animX = new DoubleAnimation(target, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease };
        var animY = new DoubleAnimation(target, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease };
        OrbScale.BeginAnimation(ScaleTransform.ScaleXProperty, animX);
        OrbScale.BeginAnimation(ScaleTransform.ScaleYProperty, animY);
    }

    private void AnimateOpacity(double target, int durationMs)
    {
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, anim);
    }

    private static LinearGradientBrush CreateRimBrush(
        System.Windows.Media.Color topLeft,
        System.Windows.Media.Color mid,
        System.Windows.Media.Color bottomRight)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop(topLeft, 0.0));
        brush.GradientStops.Add(new GradientStop(mid, 0.45));
        brush.GradientStops.Add(new GradientStop(bottomRight, 1.0));
        brush.Freeze();
        return brush;
    }
}
