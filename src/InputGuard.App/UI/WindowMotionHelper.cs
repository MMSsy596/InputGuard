using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using InputGuard.App.Interop;

namespace InputGuard.App.UI;

/// <summary>
/// Shared, race-condition-proof window entrance bloom and animated dismiss helper.
/// Uses a per-window monotonically increasing generation counter so re-opening a window
/// mid-dismiss cancels the stale Hide() completion callback cleanly.
/// </summary>
internal static class WindowMotionHelper
{
    private static readonly DependencyProperty MotionGenerationProperty =
        DependencyProperty.RegisterAttached(
            "MotionGeneration",
            typeof(int),
            typeof(WindowMotionHelper),
            new PropertyMetadata(0));

    private static readonly CubicEase OutCubic = CreateFrozenCubic(EasingMode.EaseOut);
    private static readonly CubicEase InCubic = CreateFrozenCubic(EasingMode.EaseIn);
    private static readonly BackEase OutSpring = CreateFrozenBack();

    private static T WithHighRefresh<T>(T timeline) where T : Timeline
    {
        Timeline.SetDesiredFrameRate(timeline, 120);
        return timeline;
    }

    public static void PlayEntranceBloom(
        Window window,
        ScaleTransform? scale = null,
        TranslateTransform? translate = null,
        double fromScale = 0.94,
        double fromY = 8.0,
        int durationMs = 175)
    {
        int nextGen = IncrementGeneration(window);
        _ = nextGen;

        var dur = TimeSpan.FromMilliseconds(durationMs);
        window.BeginAnimation(UIElement.OpacityProperty, WithHighRefresh(new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Math.Max(110, durationMs - 30)))
        {
            EasingFunction = OutCubic
        }));

        if (scale is not null)
        {
            var sAnim = WithHighRefresh(new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = OutSpring });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sAnim);
        }

        if (translate is not null)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, WithHighRefresh(new DoubleAnimation(fromY, 0.0, dur)
            {
                EasingFunction = OutCubic
            }));
        }
    }

    public static void PlayDismissAndHide(
        Window window,
        ScaleTransform? scale = null,
        TranslateTransform? translate = null,
        int durationMs = 125,
        Action? onHidden = null)
    {
        if (!window.IsVisible)
        {
            onHidden?.Invoke();
            return;
        }

        int capturedGen = IncrementGeneration(window);
        var dur = TimeSpan.FromMilliseconds(durationMs);

        if (scale is not null)
        {
            var sAnim = WithHighRefresh(new DoubleAnimation(0.955, dur) { EasingFunction = InCubic });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sAnim);
        }

        if (translate is not null)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, WithHighRefresh(new DoubleAnimation(5.0, dur)
            {
                EasingFunction = InCubic
            }));
        }

        var fade = WithHighRefresh(new DoubleAnimation(0.0, dur) { EasingFunction = InCubic });
        fade.Completed += (_, _) =>
        {
            if ((int)window.GetValue(MotionGenerationProperty) != capturedGen)
            {
                return; // Window was re-opened before dismiss completed -> cancel stale Hide()!
            }

            window.Hide();
            window.BeginAnimation(UIElement.OpacityProperty, null);
            window.Opacity = 1.0;
            onHidden?.Invoke();
        };

        window.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public static void HideImmediatelyCancellingMotion(Window window)
    {
        IncrementGeneration(window);
        window.BeginAnimation(UIElement.OpacityProperty, null);
        window.Opacity = 1.0;
        if (window.IsVisible)
        {
            window.Hide();
        }
    }

    public static NativeMethods.DisplayMonitorBounds? PositionOnActiveMonitor(
        Window window,
        double verticalRatio = 0.5,
        double minTopOffsetDip = 20.0,
        double? fixedTopOffsetDip = null)
    {
        var activeMon = NativeMethods.GetActiveDisplayMonitor();
        double w = window.ActualWidth > 0
            ? window.ActualWidth
            : (double.IsFinite(window.Width) && window.Width > 0 ? window.Width : 540.0);
        double h = window.ActualHeight > 0
            ? window.ActualHeight
            : (double.IsFinite(window.Height) && window.Height > 0 ? window.Height : 320.0);

        if (activeMon is { } mon)
        {
            double workLeftDip = mon.WorkRect.Left / mon.ScaleX;
            double workTopDip = mon.WorkRect.Top / mon.ScaleY;
            double topOffsetDip = fixedTopOffsetDip
                ?? Math.Max(minTopOffsetDip, (mon.WorkHeightDip - h) * verticalRatio);
            topOffsetDip = Math.Clamp(topOffsetDip, 8.0, Math.Max(8.0, mon.WorkHeightDip - h - 8.0));

            window.Left = workLeftDip + ((mon.WorkWidthDip - w) / 2.0);
            window.Top = workTopDip + topOffsetDip;

            nint hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != 0)
            {
                int wPx = (int)Math.Round(w * mon.ScaleX);
                int hPx = (int)Math.Round(h * mon.ScaleY);
                int leftPx = mon.WorkRect.Left + ((mon.WorkWidthPx - wPx) / 2);
                int topOffsetPx = fixedTopOffsetDip is { } ft
                    ? (int)Math.Round(ft * mon.ScaleY)
                    : Math.Max(
                        (int)Math.Round(minTopOffsetDip * mon.ScaleY),
                        (int)Math.Round((mon.WorkHeightPx - hPx) * verticalRatio));
                topOffsetPx = Math.Clamp(topOffsetPx, 8, Math.Max(8, mon.WorkHeightPx - hPx - 8));
                int topPx = mon.WorkRect.Top + topOffsetPx;

                NativeMethods.SetWindowPos(
                    hwnd,
                    0,
                    leftPx,
                    topPx,
                    0,
                    0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }

            return mon;
        }

        Rect workArea = SystemParameters.WorkArea;
        double fallbackTopOffset = fixedTopOffsetDip
            ?? Math.Max(minTopOffsetDip, (workArea.Height - h) * verticalRatio);
        fallbackTopOffset = Math.Clamp(fallbackTopOffset, 8.0, Math.Max(8.0, workArea.Height - h - 8.0));
        window.Left = workArea.Left + ((workArea.Width - w) / 2.0);
        window.Top = workArea.Top + fallbackTopOffset;
        return null;
    }

    private static int IncrementGeneration(Window window)
    {
        int next = unchecked((int)window.GetValue(MotionGenerationProperty) + 1);
        window.SetValue(MotionGenerationProperty, next);
        return next;
    }

    private static CubicEase CreateFrozenCubic(EasingMode mode)
    {
        var ease = new CubicEase { EasingMode = mode };
        ease.Freeze();
        return ease;
    }

    private static BackEase CreateFrozenBack()
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.28 };
        ease.Freeze();
        return ease;
    }
}
