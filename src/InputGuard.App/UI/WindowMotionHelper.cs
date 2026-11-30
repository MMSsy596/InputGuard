using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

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
        window.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Math.Max(110, durationMs - 30)))
        {
            EasingFunction = OutCubic
        });

        if (scale is not null)
        {
            var sAnim = new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = OutSpring };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sAnim);
        }

        if (translate is not null)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0.0, dur)
            {
                EasingFunction = OutCubic
            });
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
            var sAnim = new DoubleAnimation(0.955, dur) { EasingFunction = InCubic };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sAnim);
        }

        if (translate is not null)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5.0, dur)
            {
                EasingFunction = InCubic
            });
        }

        var fade = new DoubleAnimation(0.0, dur) { EasingFunction = InCubic };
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
