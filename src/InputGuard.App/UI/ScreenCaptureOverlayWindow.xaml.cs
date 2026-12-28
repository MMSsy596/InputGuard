using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputGuard.App.Interop;

namespace InputGuard.App.UI;

public enum CaptureOverlayMode
{
    OcrRegion = 0,
    ColorPicker = 1,
    ScreenshotAnnotate = 2,
    QrScan = 3,
    RecordingRegion = 4
}

public sealed record PickedColorResult(string Hex, string RgbCss, System.Windows.Media.Color Color);

public sealed record OcrCapturedRegion(
    Bitmap Bitmap,
    int ScreenLeftPx,
    int ScreenTopPx,
    int ScreenWidthPx,
    int ScreenHeightPx);

/// <summary>
/// Full-virtual-screen capture &amp; 9x9 live magnifier color picker overlay.
/// Uses a pre-allocated SolidColorBrush pool and direct BGRA32 byte-array indexing
/// for 0 heap allocations and 0 GDI+ GetPixel P/Invokes during 500Hz mouse movement.
/// </summary>
public partial class ScreenCaptureOverlayWindow : Window
{
    private const int LoupeGridSide = 9; // 9x9 live pixel grid
    private static readonly SolidColorBrush CellGridBorderBrush = CreateFrozenBrush(0x24, 0xFF, 0xFF, 0xFF);

    private readonly SolidColorBrush[] _loupeCellBrushes = new SolidColorBrush[LoupeGridSide * LoupeGridSide];
    private readonly SolidColorBrush _swatchBrush = new(Colors.Black);

    private Bitmap? _frozenBitmap;
    private byte[]? _frozenBgraBytes;
    private int _frozenWidth;
    private int _frozenHeight;
    private int _frozenStride;

    private int _virtualLeftPx;
    private int _virtualTopPx;
    private int _virtualWidthPx;
    private int _virtualHeightPx;
    private int _lastLoupeBx = -1;
    private int _lastLoupeBy = -1;

    private CaptureOverlayMode _mode;
    private bool _isDraggingSelection;
    private System.Windows.Point _dragStartDip;
    private List<Rectangle> _visibleWindowRectsPx = new();
    private Rectangle? _hoveredWindowRectPx;

    public ScreenCaptureOverlayWindow()
    {
        InitializeComponent();

        ColorSwatchBox.Background = _swatchBrush;
        for (int i = 0; i < _loupeCellBrushes.Length; i++)
        {
            var cellBrush = new SolidColorBrush(Colors.Black);
            _loupeCellBrushes[i] = cellBrush;

            var cell = new Border
            {
                Background = cellBrush,
                BorderBrush = CellGridBorderBrush,
                BorderThickness = new Thickness(0.4)
            };
            LoupePixelGrid.Children.Add(cell);
        }

        Closed += (_, _) => DisposeFrozenBitmap();
    }

    public event Action<OcrCapturedRegion>? OcrRegionCaptured;
    public event Action<OcrCapturedRegion>? QrRegionCaptured;
    public event Action<Bitmap>? AnnotateRegionCaptured;
    public event Action<Rectangle?>? RecordingRegionSelected;
    public event Action<PickedColorResult, bool>? ColorPicked;

    public bool BeginCapture(CaptureOverlayMode mode)
    {
        DisposeFrozenBitmap();

        _mode = mode;
        _isDraggingSelection = false;
        _lastLoupeBx = -1;
        _lastLoupeBy = -1;
        _hoveredWindowRectPx = null;
        _visibleWindowRectsPx = mode == CaptureOverlayMode.QrScan
            ? NativeMethods.GetVisibleWindowRectsPx()
            : new List<Rectangle>();
        SelectionBox.Visibility = Visibility.Collapsed;
        SelectionSizeBadge.Visibility = Visibility.Collapsed;

        _virtualLeftPx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        _virtualTopPx = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        _virtualWidthPx = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
        _virtualHeightPx = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

        try
        {
            var bmp = new Bitmap(_virtualWidthPx, _virtualHeightPx, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            _frozenBitmap = bmp;
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(_virtualLeftPx, _virtualTopPx, 0, 0, new System.Drawing.Size(_virtualWidthPx, _virtualHeightPx), CopyPixelOperation.SourceCopy);
            }

            _frozenWidth = bmp.Width;
            _frozenHeight = bmp.Height;
            FrozenScreenImage.Source = CreateFrozenSource(bmp, mode == CaptureOverlayMode.ColorPicker);
        }
        catch
        {
            DisposeFrozenBitmap();
            return false;
        }

        if (mode == CaptureOverlayMode.OcrRegion)
        {
            DimVeil.Visibility = Visibility.Visible;
            LoupeCard.Visibility = Visibility.Collapsed;
            TopHintText.Text = "🔍 Kéo chuột chọn vùng chữ cần đọc OCR • Nhấn Esc hoặc Chuột phải để hủy";
        }
        else if (mode == CaptureOverlayMode.RecordingRegion)
        {
            DimVeil.Visibility = Visibility.Visible;
            LoupeCard.Visibility = Visibility.Collapsed;
            TopHintText.Text = "Kéo chọn vùng quay trong một màn hình • Esc để hủy";
        }
        else if (mode == CaptureOverlayMode.ScreenshotAnnotate)
        {
            DimVeil.Visibility = Visibility.Visible;
            LoupeCard.Visibility = Visibility.Collapsed;
            TopHintText.Text = "📸 Kéo chuột chọn vùng chụp màn hình Đánh dấu & Che mờ thông tin • Esc để hủy";
        }
        else if (mode == CaptureOverlayMode.QrScan)
        {
            DimVeil.Visibility = Visibility.Visible;
            LoupeCard.Visibility = Visibility.Collapsed;
            TopHintText.Text = "📷 Kéo chọn vùng chứa mã QR hoặc Click để chọn cả cửa sổ / tab • Esc để hủy";
        }
        else
        {
            DimVeil.Visibility = Visibility.Collapsed;
            LoupeCard.Visibility = Visibility.Visible;
            TopHintText.Text = "🎨 Click Trái chép mã #HEX • Giữ Shift + Click Trái chép rgb(...) • Esc để hủy";
        }

        Opacity = 1.0;
        if (!IsVisible)
        {
            Show();
        }

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                _virtualLeftPx,
                _virtualTopPx,
                _virtualWidthPx,
                _virtualHeightPx,
                NativeMethods.SWP_SHOWWINDOW);
            WindowFocusHelper.ForceForegroundWindow(hwnd);
        }

        Activate();
        Focus();

        if (mode == CaptureOverlayMode.ColorPicker && NativeMethods.GetCursorPos(out var curPt))
        {
            UpdateLoupeAtPhysicalScreenPoint(curPt.X, curPt.Y);
        }

        return true;
    }

    public void CancelAndHide() => CompleteSelection(null);

    private void CompleteSelection(Rectangle? region)
    {
        bool selectingRegion = IsVisible && _mode == CaptureOverlayMode.RecordingRegion;
        _isDraggingSelection = false;
        ReleaseMouseCapture();
        if (IsVisible)
        {
            Hide();
        }

        FrozenScreenImage.Source = null;
        DisposeFrozenBitmap();
        if (selectingRegion) RecordingRegionSelected?.Invoke(region);
    }

    private void OnCanvasMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (_frozenBitmap is null)
        {
            CancelAndHide();
            return;
        }

        if (_mode == CaptureOverlayMode.ColorPicker)
        {
            System.Windows.Point dip = e.GetPosition(this);
            var (bx, by) = DipToBitmapCoords(dip);
            var picked = SampleBitmapColor(bx, by);
            bool useRgbCss = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            CancelAndHide();
            ColorPicked?.Invoke(picked, useRgbCss);
            return;
        }

        _isDraggingSelection = true;
        _dragStartDip = e.GetPosition(this);
        CaptureMouse();

        Canvas.SetLeft(SelectionBox, _dragStartDip.X);
        Canvas.SetTop(SelectionBox, _dragStartDip.Y);
        SelectionBox.Width = 1;
        SelectionBox.Height = 1;
        SelectionBox.Visibility = Visibility.Visible;
    }

    private void OnCanvasMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_frozenBitmap is null)
        {
            return;
        }

        System.Windows.Point currentDip = e.GetPosition(this);

        if (_mode == CaptureOverlayMode.ColorPicker)
        {
            var (bx, by) = DipToBitmapCoords(currentDip);
            UpdateLoupeCore(currentDip, bx, by);
            return;
        }

        if (!_isDraggingSelection)
        {
            if (_mode == CaptureOverlayMode.QrScan)
            {
                UpdateHoveredWindowHighlight(currentDip);
            }
            return;
        }

        double x = Math.Min(_dragStartDip.X, currentDip.X);
        double y = Math.Min(_dragStartDip.Y, currentDip.Y);
        double w = Math.Max(1, Math.Abs(currentDip.X - _dragStartDip.X));
        double h = Math.Max(1, Math.Abs(currentDip.Y - _dragStartDip.Y));

        Canvas.SetLeft(SelectionBox, x);
        Canvas.SetTop(SelectionBox, y);
        SelectionBox.Width = w;
        SelectionBox.Height = h;

        var (px1, py1) = DipToBitmapCoords(new System.Windows.Point(x, y));
        var (px2, py2) = DipToBitmapCoords(new System.Windows.Point(x + w, y + h));
        SelectionSizeText.Text = $"{Math.Max(1, px2 - px1)} × {Math.Max(1, py2 - py1)} px";
        Canvas.SetLeft(SelectionSizeBadge, x);
        Canvas.SetTop(SelectionSizeBadge, Math.Max(4, y - 26));
        SelectionSizeBadge.Visibility = Visibility.Visible;
    }

    private void UpdateHoveredWindowHighlight(System.Windows.Point cursorDip)
    {
        if (_frozenBitmap is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var (bx, by) = DipToBitmapCoords(cursorDip);
        int screenX = _virtualLeftPx + bx;
        int screenY = _virtualTopPx + by;

        Rectangle? hit = null;
        for (int i = 0; i < _visibleWindowRectsPx.Count; i++)
        {
            if (_visibleWindowRectsPx[i].Contains(screenX, screenY))
            {
                hit = _visibleWindowRectsPx[i];
                break;
            }
        }

        _hoveredWindowRectPx = hit;
        if (hit is not { } rect)
        {
            SelectionBox.Visibility = Visibility.Collapsed;
            SelectionSizeBadge.Visibility = Visibility.Collapsed;
            return;
        }

        double scaleX = ActualWidth / _frozenWidth;
        double scaleY = ActualHeight / _frozenHeight;

        int clampL = Math.Clamp(rect.Left - _virtualLeftPx, 0, _frozenWidth - 1);
        int clampT = Math.Clamp(rect.Top - _virtualTopPx, 0, _frozenHeight - 1);
        int clampR = Math.Clamp(rect.Right - _virtualLeftPx, clampL + 1, _frozenWidth);
        int clampB = Math.Clamp(rect.Bottom - _virtualTopPx, clampT + 1, _frozenHeight);

        double dipX = clampL * scaleX;
        double dipY = clampT * scaleY;
        double dipW = Math.Max(1, (clampR - clampL) * scaleX);
        double dipH = Math.Max(1, (clampB - clampT) * scaleY);

        Canvas.SetLeft(SelectionBox, dipX);
        Canvas.SetTop(SelectionBox, dipY);
        SelectionBox.Width = dipW;
        SelectionBox.Height = dipH;
        SelectionBox.Visibility = Visibility.Visible;

        SelectionSizeText.Text = $"Click để quét cửa sổ/tab ({clampR - clampL} × {clampB - clampT})";
        Canvas.SetLeft(SelectionSizeBadge, dipX + 8);
        Canvas.SetTop(SelectionSizeBadge, Math.Max(4, dipY + 8));
        SelectionSizeBadge.Visibility = Visibility.Visible;
    }

    private void OnCanvasMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (_mode is not (CaptureOverlayMode.OcrRegion or CaptureOverlayMode.ScreenshotAnnotate or CaptureOverlayMode.QrScan or CaptureOverlayMode.RecordingRegion)
            || !_isDraggingSelection
            || _frozenBitmap is null)
        {
            return;
        }

        _isDraggingSelection = false;
        ReleaseMouseCapture();

        System.Windows.Point endDip = e.GetPosition(this);
        double x = Math.Min(_dragStartDip.X, endDip.X);
        double y = Math.Min(_dragStartDip.Y, endDip.Y);
        double w = Math.Abs(endDip.X - _dragStartDip.X);
        double h = Math.Abs(endDip.Y - _dragStartDip.Y);

        var (px1, py1) = DipToBitmapCoords(new System.Windows.Point(x, y));
        var (px2, py2) = DipToBitmapCoords(new System.Windows.Point(x + w, y + h));

        int cropW = px2 - px1;
        int cropH = py2 - py1;
        Rectangle cropRect;

        if (cropW < 8 || cropH < 8)
        {
            if (_mode == CaptureOverlayMode.QrScan && _hoveredWindowRectPx is { } winRect)
            {
                int wx1 = Math.Clamp(winRect.Left - _virtualLeftPx, 0, _frozenBitmap.Width - 1);
                int wy1 = Math.Clamp(winRect.Top - _virtualTopPx, 0, _frozenBitmap.Height - 1);
                int wx2 = Math.Clamp(winRect.Right - _virtualLeftPx, wx1 + 1, _frozenBitmap.Width);
                int wy2 = Math.Clamp(winRect.Bottom - _virtualTopPx, wy1 + 1, _frozenBitmap.Height);
                cropRect = new Rectangle(wx1, wy1, wx2 - wx1, wy2 - wy1);
            }
            else
            {
                SelectionBox.Visibility = Visibility.Collapsed;
                SelectionSizeBadge.Visibility = Visibility.Collapsed;
                return;
            }
        }
        else
        {
            cropRect = new Rectangle(
                Math.Clamp(px1, 0, _frozenBitmap.Width - 1),
                Math.Clamp(py1, 0, _frozenBitmap.Height - 1),
                Math.Min(cropW, _frozenBitmap.Width - px1),
                Math.Min(cropH, _frozenBitmap.Height - py1));
        }

        CaptureOverlayMode completedMode = _mode;
        if (completedMode == CaptureOverlayMode.RecordingRegion)
        {
            cropRect.Offset(_virtualLeftPx, _virtualTopPx);
            CompleteSelection(cropRect);
            return;
        }
        Bitmap cropped = _frozenBitmap.Clone(cropRect, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        int screenLeftPx = _virtualLeftPx + cropRect.X;
        int screenTopPx = _virtualTopPx + cropRect.Y;
        int screenWidthPx = cropRect.Width;
        int screenHeightPx = cropRect.Height;
        CancelAndHide();

        if (completedMode == CaptureOverlayMode.ScreenshotAnnotate)
        {
            AnnotateRegionCaptured?.Invoke(cropped);
        }
        else if (completedMode == CaptureOverlayMode.QrScan)
        {
            QrRegionCaptured?.Invoke(new OcrCapturedRegion(cropped, screenLeftPx, screenTopPx, screenWidthPx, screenHeightPx));
        }
        else
        {
            OcrRegionCaptured?.Invoke(new OcrCapturedRegion(cropped, screenLeftPx, screenTopPx, screenWidthPx, screenHeightPx));
        }
    }

    private void OnCanvasMouseRightDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CancelAndHide();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelAndHide();
        }
    }

    private void UpdateLoupeAtPhysicalScreenPoint(int screenX, int screenY)
    {
        if (_frozenWidth <= 0 || _frozenHeight <= 0)
        {
            return;
        }

        int bx = Math.Clamp(screenX - _virtualLeftPx, 0, _frozenWidth - 1);
        int by = Math.Clamp(screenY - _virtualTopPx, 0, _frozenHeight - 1);
        double dipX = ActualWidth > 0 ? bx * (ActualWidth / _frozenWidth) : bx;
        double dipY = ActualHeight > 0 ? by * (ActualHeight / _frozenHeight) : by;
        UpdateLoupeCore(new System.Windows.Point(dipX, dipY), bx, by);
    }

    private void UpdateLoupeCore(System.Windows.Point cursorDip, int centerBx, int centerBy)
    {
        byte[]? buf = _frozenBgraBytes;
        if (buf is null || _frozenWidth <= 0 || _frozenHeight <= 0)
        {
            return;
        }

        PositionLoupeCard(cursorDip);

        if (centerBx == _lastLoupeBx && centerBy == _lastLoupeBy)
        {
            return;
        }

        _lastLoupeBx = centerBx;
        _lastLoupeBy = centerBy;

        int half = LoupeGridSide / 2;
        int idx = 0;
        int maxX = _frozenWidth - 1;
        int maxY = _frozenHeight - 1;
        int stride = _frozenStride;

        for (int dy = -half; dy <= half; dy++)
        {
            int sy = Math.Clamp(centerBy + dy, 0, maxY);
            int rowOffset = sy * stride;

            for (int dx = -half; dx <= half; dx++)
            {
                int sx = Math.Clamp(centerBx + dx, 0, maxX);
                int pxOffset = rowOffset + (sx * 4);
                var col = System.Windows.Media.Color.FromRgb(buf[pxOffset + 2], buf[pxOffset + 1], buf[pxOffset]);

                var cellBrush = _loupeCellBrushes[idx++];
                if (cellBrush.Color != col)
                {
                    cellBrush.Color = col;
                }
            }
        }

        var center = SampleBitmapColor(centerBx, centerBy);
        if (_swatchBrush.Color != center.Color)
        {
            _swatchBrush.Color = center.Color;
        }

        HexValueText.Text = center.Hex;
        RgbValueText.Text = center.RgbCss;
    }

    private void PositionLoupeCard(System.Windows.Point cursorDip)
    {
        const double cardW = 198;
        const double cardH = 186;
        double posX = cursorDip.X + 22;
        double posY = cursorDip.Y + 22;
        if (ActualWidth > 0 && posX + cardW > ActualWidth - 12) posX = cursorDip.X - cardW - 22;
        if (ActualHeight > 0 && posY + cardH > ActualHeight - 12) posY = cursorDip.Y - cardH - 22;

        Canvas.SetLeft(LoupeCard, Math.Max(8, posX));
        Canvas.SetTop(LoupeCard, Math.Max(8, posY));
    }

    private PickedColorResult SampleBitmapColor(int bx, int by)
    {
        byte[]? buf = _frozenBgraBytes;
        if (buf is null || _frozenWidth <= 0 || _frozenHeight <= 0)
        {
            return new PickedColorResult("#000000", "rgb(0, 0, 0)", Colors.Black);
        }

        int cx = Math.Clamp(bx, 0, _frozenWidth - 1);
        int cy = Math.Clamp(by, 0, _frozenHeight - 1);
        int offset = (cy * _frozenStride) + (cx * 4);

        byte b = buf[offset];
        byte g = buf[offset + 1];
        byte r = buf[offset + 2];
        string hex = $"#{r:X2}{g:X2}{b:X2}";
        string rgb = $"rgb({r}, {g}, {b})";
        return new PickedColorResult(hex, rgb, System.Windows.Media.Color.FromRgb(r, g, b));
    }

    private (int Bx, int By) DipToBitmapCoords(System.Windows.Point dip)
    {
        if (_frozenWidth <= 0 || _frozenHeight <= 0 || ActualWidth <= 0 || ActualHeight <= 0)
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            return ((int)Math.Round(dip.X * dpi.DpiScaleX), (int)Math.Round(dip.Y * dpi.DpiScaleY));
        }

        double scaleX = _frozenWidth / ActualWidth;
        double scaleY = _frozenHeight / ActualHeight;
        int bx = Math.Clamp((int)Math.Round(dip.X * scaleX), 0, _frozenWidth - 1);
        int by = Math.Clamp((int)Math.Round(dip.Y * scaleY), 0, _frozenHeight - 1);
        return (bx, by);
    }

    private BitmapSource CreateFrozenSource(Bitmap bmp, bool needLoupe)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int totalBytes = checked(data.Stride * bmp.Height);
            // Chỉ kính lúp cần đọc màu từng điểm sau khi mở khóa bitmap.
            if (needLoupe)
            {
                _frozenStride = data.Stride;
                _frozenBgraBytes = new byte[totalBytes];
                Marshal.Copy(data.Scan0, _frozenBgraBytes, 0, totalBytes);
            }

            BitmapSource src = BitmapSource.Create(
                bmp.Width, bmp.Height, 96, 96, PixelFormats.Bgra32, null,
                data.Scan0, totalBytes, data.Stride);
            src.Freeze();
            return src;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private void DisposeFrozenBitmap()
    {
        _frozenBgraBytes = null;
        _frozenWidth = 0;
        _frozenHeight = 0;
        _frozenStride = 0;

        if (_frozenBitmap is not null)
        {
            _frozenBitmap.Dispose();
            _frozenBitmap = null;
        }
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
