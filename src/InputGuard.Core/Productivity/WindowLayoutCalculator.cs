using InputGuard.Core.Input;

namespace InputGuard.Core.Productivity;

public enum WindowSnapPreset
{
    LeftHalf = 0,
    RightHalf = 1,
    Center78 = 2,
    LeftThird = 3,
    CenterThird = 4,
    RightThird = 5
}

public readonly record struct FrameShadowPadding(int Left, int Top, int Right, int Bottom)
{
    public static readonly FrameShadowPadding Zero = new(0, 0, 0, 0);
}

/// <summary>
/// Pure deterministic monitor-aware window tiling &amp; centering calculator,
/// compensating for DWM invisible shadow borders so snapped windows fit edge-to-edge.
/// </summary>
public static class WindowLayoutCalculator
{
    public static ScreenRect ComputeSnappedBounds(
        ScreenRect workArea,
        WindowSnapPreset preset,
        FrameShadowPadding dwmShadowPadding = default)
    {
        int workW = Math.Max(200, workArea.Width);
        int workH = Math.Max(160, workArea.Height);

        int visualLeft;
        int visualTop = workArea.Top;
        int visualWidth;
        int visualHeight = workH;

        switch (preset)
        {
            case WindowSnapPreset.LeftHalf:
                visualLeft = workArea.Left;
                visualWidth = workW / 2;
                break;

            case WindowSnapPreset.RightHalf:
                visualWidth = workW - (workW / 2);
                visualLeft = workArea.Right - visualWidth;
                break;

            case WindowSnapPreset.LeftThird:
                visualLeft = workArea.Left;
                visualWidth = workW / 3;
                break;

            case WindowSnapPreset.CenterThird:
                visualWidth = workW / 3;
                visualLeft = workArea.Left + (workW / 3);
                break;

            case WindowSnapPreset.RightThird:
                visualWidth = workW - ((workW / 3) * 2);
                visualLeft = workArea.Right - visualWidth;
                break;

            case WindowSnapPreset.Center78:
            default:
                visualWidth = Math.Max(320, (int)Math.Round(workW * 0.78));
                visualHeight = Math.Max(240, (int)Math.Round(workH * 0.84));
                visualLeft = workArea.Left + ((workW - visualWidth) / 2);
                visualTop = workArea.Top + ((workH - visualHeight) / 2);
                break;
        }

        // Expand outer HWND rect by the invisible DWM resize shadow margin so visible frame aligns flush
        return new ScreenRect(
            visualLeft - Math.Max(0, dwmShadowPadding.Left),
            visualTop - Math.Max(0, dwmShadowPadding.Top),
            visualLeft + visualWidth + Math.Max(0, dwmShadowPadding.Right),
            visualTop + visualHeight + Math.Max(0, dwmShadowPadding.Bottom));
    }

    public static bool IsWithinNightSchedule(TimeOnly localTime)
    {
        // Night eye-care schedule: 21:00 -> 06:00
        return localTime >= new TimeOnly(21, 0) || localTime < new TimeOnly(6, 0);
    }
}
