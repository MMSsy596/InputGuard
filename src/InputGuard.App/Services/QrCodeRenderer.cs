using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputGuard.Core.Productivity;

namespace InputGuard.App.Services;

public static class QrCodeRenderer
{
    private static readonly SolidColorBrush DarkModuleBrush = CreateFrozenBrush(0xFF, 0x0B, 0x13, 0x26);
    private static readonly SolidColorBrush FinderAccentBrush = CreateFrozenBrush(0xFF, 0x1D, 0x4E, 0xD8);

    public static DrawingImage CreateDrawingImage(string payload, int quietZoneModules = 3)
    {
        QrCodeMatrix matrix = QrCodeMatrix.Encode(payload);
        int size = matrix.Size;
        int totalModules = size + (quietZoneModules * 2);

        var group = new DrawingGroup();

        // Crisp white rounded card background for instant camera contrast
        group.Children.Add(new GeometryDrawing(
            System.Windows.Media.Brushes.White,
            null,
            new RectangleGeometry(new Rect(0, 0, totalModules, totalModules), 2.2, 2.2)));

        // Merge horizontal contiguous dark modules outside the 3 finder patterns -> ~60% fewer geometry vertices!
        var dataGeometry = new StreamGeometry();
        using (StreamGeometryContext ctx = dataGeometry.Open())
        {
            for (int y = 0; y < size; y++)
            {
                int x = 0;
                while (x < size)
                {
                    if (!matrix[x, y] || IsInsideFinderEye(x, y, size))
                    {
                        x++;
                        continue;
                    }

                    int runStart = x;
                    while (x < size && matrix[x, y] && !IsInsideFinderEye(x, y, size))
                    {
                        x++;
                    }

                    double rx = runStart + quietZoneModules;
                    double ry = y + quietZoneModules;
                    double rw = x - runStart;

                    ctx.BeginFigure(new System.Windows.Point(rx, ry + 0.04), isFilled: true, isClosed: true);
                    ctx.LineTo(new System.Windows.Point(rx + rw, ry + 0.04), isStroked: false, isSmoothJoin: false);
                    ctx.LineTo(new System.Windows.Point(rx + rw, ry + 0.96), isStroked: false, isSmoothJoin: false);
                    ctx.LineTo(new System.Windows.Point(rx, ry + 0.96), isStroked: false, isSmoothJoin: false);
                }
            }
        }

        dataGeometry.Freeze();
        group.Children.Add(new GeometryDrawing(DarkModuleBrush, null, dataGeometry));

        // Render modern rounded finder eyes (top-left, top-right, bottom-left)
        AddRoundedFinderEye(group, quietZoneModules, quietZoneModules);
        AddRoundedFinderEye(group, quietZoneModules + size - 7, quietZoneModules);
        AddRoundedFinderEye(group, quietZoneModules, quietZoneModules + size - 7);

        group.Freeze();

        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    public static BitmapSource RenderToBitmapSource(string payload, int pixelSize = 512, int quietZoneModules = 3)
    {
        DrawingImage drawing = CreateDrawingImage(payload, quietZoneModules);
        var visual = new DrawingVisual();
        using (DrawingContext ctx = visual.RenderOpen())
        {
            ctx.DrawImage(drawing, new Rect(0, 0, pixelSize, pixelSize));
        }

        var rtb = new RenderTargetBitmap(pixelSize, pixelSize, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    public static byte[] RenderToPngBytes(string payload, int pixelSize = 512, int quietZoneModules = 3)
    {
        BitmapSource bmp = RenderToBitmapSource(payload, pixelSize, quietZoneModules);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static bool IsInsideFinderEye(int x, int y, int size) =>
        (x < 7 && y < 7)
        || (x >= size - 7 && y < 7)
        || (x < 7 && y >= size - 7);

    private static void AddRoundedFinderEye(DrawingGroup group, double ox, double oy)
    {
        var outerRing = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(ox, oy, 7, 7), 1.75, 1.75),
            new RectangleGeometry(new Rect(ox + 1, oy + 1, 5, 5), 1.05, 1.05));
        outerRing.Freeze();

        var innerCore = new RectangleGeometry(new Rect(ox + 2, oy + 2, 3, 3), 0.85, 0.85);
        innerCore.Freeze();

        group.Children.Add(new GeometryDrawing(DarkModuleBrush, null, outerRing));
        group.Children.Add(new GeometryDrawing(FinderAccentBrush, null, innerCore));
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
