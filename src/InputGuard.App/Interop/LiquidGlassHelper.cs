using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using InputGuard.Core.Productivity;

namespace InputGuard.App.Interop;

/// <summary>
/// Enables crystal-clear transparent Liquid Glass backdrop blur clipped cleanly to circular or rounded-rect bounds,
/// and synchronizes Windows 10/11 DWM title bar &amp; frame colors with the active theme.
/// </summary>
internal static class LiquidGlassHelper
{
    public static void SyncWindowCaptionTheme(Window window, ThemePaletteDefinition theme)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0)
        {
            return;
        }

        try
        {
            int useDark = theme.IsLightTheme ? 0 : 1;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

            int captionColorRef = ToColorRef(theme.BgPrimary);
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_CAPTION_COLOR, ref captionColorRef, sizeof(int));

            int textColorRef = ToColorRef(theme.TextPrimary);
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_TEXT_COLOR, ref textColorRef, sizeof(int));

            int borderColorRef = ToColorRef(theme.BorderSubtle);
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
        }
        catch
        {
            // Ignore gracefully on older Windows builds that do not support DWMWA_CAPTION_COLOR
        }
    }

    private static int ToColorRef(RgbTriplet c) => c.R | (c.G << 8) | (c.B << 16);
    public static void EnableClearLiquidGlass(Window window)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0)
        {
            return;
        }

        // ACCENT_ENABLE_BLURBEHIND (3) with zero dark tint produces crystal-clear transparent glass
        // on Windows 10/11 without Acrylic's dark/gray luminosity layer.
        if (!TryApplyAccentPolicy(hwnd, NativeMethods.ACCENT_ENABLE_BLURBEHIND, gradientColor: 0x00000000, accentFlags: 0))
        {
            TryApplyAccentPolicy(hwnd, NativeMethods.ACCENT_ENABLE_ACRYLICBLURBEHIND, gradientColor: 0x06FFFFFF, accentFlags: 2);
        }
    }

    public static void EnableHeavyFrostedAcrylic(Window window)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0)
        {
            return;
        }

        // Dense frosted dark glass (AABBGGRR = 0xD620140C) so underlying private content cannot be read
        if (!TryApplyAccentPolicy(hwnd, NativeMethods.ACCENT_ENABLE_ACRYLICBLURBEHIND, gradientColor: 0xDC22150B, accentFlags: 2))
        {
            TryApplyAccentPolicy(hwnd, NativeMethods.ACCENT_ENABLE_BLURBEHIND, gradientColor: 0x00000000, accentFlags: 0);
        }
    }

    public static void ApplyCircularRegion(Window window)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0 || window.ActualWidth <= 0 || window.ActualHeight <= 0)
        {
            return;
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        int widthPx = Math.Max(1, (int)Math.Round(window.ActualWidth * dpi.DpiScaleX));
        int heightPx = Math.Max(1, (int)Math.Round(window.ActualHeight * dpi.DpiScaleY));

        nint hRgn = NativeMethods.CreateEllipticRgn(0, 0, widthPx + 1, heightPx + 1);
        ApplyRegionOwnership(hwnd, hRgn);
    }

    public static void ApplyRoundedRegion(Window window, double cornerRadiusDip)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0 || window.ActualWidth <= 0 || window.ActualHeight <= 0)
        {
            return;
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        int widthPx = Math.Max(1, (int)Math.Round(window.ActualWidth * dpi.DpiScaleX));
        int heightPx = Math.Max(1, (int)Math.Round(window.ActualHeight * dpi.DpiScaleY));
        int cornerDiameterX = Math.Max(2, (int)Math.Round(cornerRadiusDip * 2.0 * dpi.DpiScaleX));
        int cornerDiameterY = Math.Max(2, (int)Math.Round(cornerRadiusDip * 2.0 * dpi.DpiScaleY));

        nint hRgn = NativeMethods.CreateRoundRectRgn(0, 0, widthPx + 1, heightPx + 1, cornerDiameterX, cornerDiameterY);
        ApplyRegionOwnership(hwnd, hRgn);
    }

    private static void ApplyRegionOwnership(nint hwnd, nint hRgn)
    {
        if (hRgn == 0)
        {
            return;
        }

        if (NativeMethods.SetWindowRgn(hwnd, hRgn, bRedraw: true) == 0)
        {
            NativeMethods.DeleteObject(hRgn);
        }
    }

    private static bool TryApplyAccentPolicy(nint hwnd, int accentState, uint gradientColor, int accentFlags)
    {
        var accent = new NativeMethods.AccentPolicy
        {
            AccentState = accentState,
            AccentFlags = accentFlags,
            GradientColor = gradientColor,
            AnimationId = 0
        };

        int size = Marshal.SizeOf<NativeMethods.AccentPolicy>();
        nint accentPtr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, accentPtr, fDeleteOld: false);
            var data = new NativeMethods.WindowCompositionAttributeData
            {
                Attribute = NativeMethods.WCA_ACCENT_POLICY,
                Data = accentPtr,
                SizeOfData = size
            };

            return NativeMethods.SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(accentPtr);
        }
    }
}
