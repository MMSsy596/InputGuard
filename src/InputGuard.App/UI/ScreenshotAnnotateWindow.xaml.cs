using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputGuard.App.Interop;

namespace InputGuard.App.UI;

public partial class ScreenshotAnnotateWindow : Window
{
    private enum AnnotateTool
    {
        Arrow,
        Rectangle,
        Highlighter,
        PixelateRedact
    }

    private const int MaxUndoSteps = 12;
    private const long UndoBudgetBytes = 64L * 1024 * 1024;
    private readonly LinkedList<(Rectangle Bounds, Bitmap Pixels)> _undoHistory = new();
    private long _undoBytes;
    private Bitmap? _workingBitmap;
    private AnnotateTool _activeTool = AnnotateTool.Arrow;
    private System.Drawing.Color _activeColor = System.Drawing.Color.FromArgb(255, 239, 68, 68);

    private bool _isDrawing;
    private System.Windows.Point _startPt;

    public ScreenshotAnnotateWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => ApplyGlass();
        SizeChanged += (_, _) => ApplyGlass();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) ClearBitmaps();
        };
        UpdateToolHighlight();
    }

    public event Action<string>? CompletedToast;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyGlass();
    }

    public void LoadCapturedBitmap(Bitmap captured)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ClearBitmaps();

        _workingBitmap = captured;
        SurfaceGrid.Width = captured.Width;
        SurfaceGrid.Height = captured.Height;
        LivePreviewCanvas.Width = captured.Width;
        LivePreviewCanvas.Height = captured.Height;

        RefreshImageFromWorkingBitmap();

        // Fit window comfortably on the active monitor's work area
        var activeMon = NativeMethods.GetActiveDisplayMonitor();
        double workWidth = activeMon?.WorkWidthDip ?? SystemParameters.WorkArea.Width;
        double workHeight = activeMon?.WorkHeightDip ?? SystemParameters.WorkArea.Height;
        Width = Math.Clamp((captured.Width * 0.85) + 80, 580, workWidth * 0.86);
        Height = Math.Clamp((captured.Height * 0.85) + 140, 400, workHeight * 0.86);
        WindowMotionHelper.PositionOnActiveMonitor(this, verticalRatio: 0.5);

        if (!IsVisible)
        {
            Show();
        }

        WindowMotionHelper.PositionOnActiveMonitor(this, verticalRatio: 0.5);
        ApplyGlass();
        WindowMotionHelper.PlayEntranceBloom(this, AnnotateCardScale, fromScale: 0.94, durationMs: 175);
        Activate();
        Focus();
    }

    private void OnSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_workingBitmap is null) return;
        _isDrawing = true;
        _startPt = ClampToSurface(e.GetPosition(SurfaceGrid));
        SurfaceGrid.CaptureMouse();

        // Dùng lại hình xem trước trong suốt một lần kéo chuột.
        LivePreviewCanvas.Children.Clear();
        var strokeBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(_activeColor.R, _activeColor.G, _activeColor.B));
        if (_activeTool == AnnotateTool.Arrow)
        {
            LivePreviewCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = _startPt.X, Y1 = _startPt.Y,
                X2 = _startPt.X, Y2 = _startPt.Y,
                Stroke = strokeBrush,
                StrokeThickness = 4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
            return;
        }

        LivePreviewCanvas.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Width = 0,
            Height = 0,
            Stroke = _activeTool == AnnotateTool.PixelateRedact ? System.Windows.Media.Brushes.Cyan : strokeBrush,
            StrokeThickness = _activeTool == AnnotateTool.Highlighter ? 0 : 3,
            Fill = _activeTool switch
            {
                AnnotateTool.Highlighter => new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x66, _activeColor.R, _activeColor.G, _activeColor.B)),
                AnnotateTool.PixelateRedact => new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x44, 0x0F, 0x17, 0x2A)),
                _ => System.Windows.Media.Brushes.Transparent
            }
        });
    }

    private void OnSurfaceMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDrawing || _workingBitmap is null || LivePreviewCanvas.Children.Count == 0) return;

        var cur = ClampToSurface(e.GetPosition(SurfaceGrid));
        if (LivePreviewCanvas.Children[0] is System.Windows.Shapes.Line line)
        {
            line.X2 = cur.X;
            line.Y2 = cur.Y;
        }
        else if (LivePreviewCanvas.Children[0] is System.Windows.Shapes.Rectangle rect)
        {
            Canvas.SetLeft(rect, Math.Min(_startPt.X, cur.X));
            Canvas.SetTop(rect, Math.Min(_startPt.Y, cur.Y));
            rect.Width = Math.Max(2, Math.Abs(cur.X - _startPt.X));
            rect.Height = Math.Max(2, Math.Abs(cur.Y - _startPt.Y));
        }
    }

    private void OnSurfaceMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDrawing || _workingBitmap is null) return;
        _isDrawing = false;
        SurfaceGrid.ReleaseMouseCapture();
        LivePreviewCanvas.Children.Clear();

        System.Windows.Point endPt = ClampToSurface(e.GetPosition(SurfaceGrid));
        if (Math.Abs(endPt.X - _startPt.X) < 3 && Math.Abs(endPt.Y - _startPt.Y) < 3)
        {
            return;
        }

        Rectangle dirty = PushUndoSnapshot(_workingBitmap, _startPt, endPt);
        CommitShapeToBitmap(_startPt, endPt);
        RefreshImageFromWorkingBitmap(dirty);
    }

    private void CommitShapeToBitmap(System.Windows.Point p1, System.Windows.Point p2)
    {
        if (_workingBitmap is null) return;

        int x = (int)Math.Round(Math.Min(p1.X, p2.X));
        int y = (int)Math.Round(Math.Min(p1.Y, p2.Y));
        int w = Math.Max(2, (int)Math.Round(Math.Abs(p2.X - p1.X)));
        int h = Math.Max(2, (int)Math.Round(Math.Abs(p2.Y - p1.Y)));

        if (_activeTool == AnnotateTool.PixelateRedact)
        {
            ApplyIrreversiblePixelate(_workingBitmap, new Rectangle(x, y, w, h), blockSize: 13);
            return;
        }

        using Graphics g = Graphics.FromImage(_workingBitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        switch (_activeTool)
        {
            case AnnotateTool.Arrow:
            {
                using var arrowCap = new AdjustableArrowCap(5.5f, 6.2f, isFilled: true);
                using var pen = new System.Drawing.Pen(_activeColor, 4.2f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Custom,
                    CustomEndCap = arrowCap
                };
                g.DrawLine(pen, (float)p1.X, (float)p1.Y, (float)p2.X, (float)p2.Y);
                break;
            }

            case AnnotateTool.Rectangle:
            {
                using var pen = new System.Drawing.Pen(_activeColor, 3.6f);
                g.DrawRectangle(pen, x, y, w, h);
                break;
            }

            case AnnotateTool.Highlighter:
            {
                using var brush = new SolidBrush(System.Drawing.Color.FromArgb(95, _activeColor.R, _activeColor.G, _activeColor.B));
                g.FillRectangle(brush, x, y, w, h);
                break;
            }
        }
    }

    private static void ApplyIrreversiblePixelate(Bitmap bmp, Rectangle region, int blockSize)
    {
        Rectangle clipped = Rectangle.Intersect(region, new Rectangle(0, 0, bmp.Width, bmp.Height));
        if (clipped.Width <= 0 || clipped.Height <= 0) return;

        // Đọc một dòng mẫu cho mỗi dải khối, tránh tạo hàng nghìn cọ GDI cho vùng lớn.
        int[] row = new int[clipped.Width];
        BitmapData data = bmp.LockBits(clipped, ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < clipped.Height; y += blockSize)
            {
                int height = Math.Min(blockSize, clipped.Height - y);
                int sampleY = y + height / 2;
                Marshal.Copy(data.Scan0 + sampleY * data.Stride, row, 0, row.Length);
                for (int x = 0; x < row.Length; x += blockSize)
                {
                    int width = Math.Min(blockSize, row.Length - x);
                    Array.Fill(row, row[x + width / 2], x, width);
                }

                for (int dy = 0; dy < height; dy++)
                {
                    Marshal.Copy(row, 0, data.Scan0 + (y + dy) * data.Stride, row.Length);
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private Rectangle PushUndoSnapshot(Bitmap bitmap, System.Windows.Point start, System.Windows.Point end)
    {
        // Tính cả phần đầu mũi tên, độ dày nét và các điểm ảnh khử răng cưa sát biên.
        int padding = _activeTool == AnnotateTool.Arrow ? 36 : 4;
        Rectangle bounds = Rectangle.FromLTRB(
            Math.Max(0, (int)Math.Min(start.X, end.X) - padding),
            Math.Max(0, (int)Math.Min(start.Y, end.Y) - padding),
            Math.Min(bitmap.Width, (int)Math.Ceiling(Math.Max(start.X, end.X)) + padding),
            Math.Min(bitmap.Height, (int)Math.Ceiling(Math.Max(start.Y, end.Y)) + padding));

        long bytes = PixelBytes(bounds);
        // Luôn cho phép hoàn tác bước mới nhất, kể cả khi một vùng vượt ngân sách.
        while (_undoHistory.First is { } oldest &&
               (_undoHistory.Count >= MaxUndoSteps || _undoBytes + bytes > UndoBudgetBytes))
        {
            _undoBytes -= PixelBytes(oldest.Value.Bounds);
            oldest.Value.Pixels.Dispose();
            _undoHistory.RemoveFirst();
        }

        _undoHistory.AddLast((bounds, bitmap.Clone(bounds, bitmap.PixelFormat)));
        _undoBytes += bytes;
        return bounds;
    }

    private static long PixelBytes(Rectangle bounds) => 4L * bounds.Width * bounds.Height;

    private void PerformUndo()
    {
        if (_workingBitmap is null || _undoHistory.Last is not { } last) return;
        var (bounds, pixels) = last.Value;
        using (Graphics graphics = Graphics.FromImage(_workingBitmap))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.DrawImageUnscaled(pixels, bounds.Location);
        }

        _undoHistory.RemoveLast();
        _undoBytes -= PixelBytes(bounds);
        pixels.Dispose();
        RefreshImageFromWorkingBitmap(bounds);
    }

    private void RefreshImageFromWorkingBitmap(Rectangle? changed = null)
    {
        if (_workingBitmap is null) return;
        Rectangle rect = changed ?? new Rectangle(0, 0, _workingBitmap.Width, _workingBitmap.Height);
        if (PreviewImage.Source is not WriteableBitmap preview)
        {
            preview = new WriteableBitmap(_workingBitmap.Width, _workingBitmap.Height, 96, 96, PixelFormats.Bgra32, null);
            PreviewImage.Source = preview;
        }

        // Tái sử dụng ảnh xem trước và chỉ chuyển phần vừa vẽ hoặc hoàn tác sang WPF.
        BitmapData data = _workingBitmap.LockBits(rect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int length = checked((rect.Height - 1) * data.Stride + rect.Width * 4);
            preview.WritePixels(new Int32Rect(0, 0, rect.Width, rect.Height),
                data.Scan0, length, data.Stride, rect.X, rect.Y);
        }
        finally
        {
            _workingBitmap.UnlockBits(data);
        }
    }

    private void CopyToClipboardAndClose()
    {
        if (PreviewImage.Source is BitmapSource bmpSrc)
        {
            try
            {
                System.Windows.Clipboard.SetImage(bmpSrc);
                Hide();
                CompletedToast?.Invoke("Đã chép ảnh đánh dấu vào Clipboard!");
            }
            catch
            {
                HintStatusText.Text = "Clipboard đang bận, hãy bấm thử lại.";
            }
        }
    }

    private void SavePngFile()
    {
        if (_workingBitmap is null) return;
        string picturesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "InputGuard");
        Directory.CreateDirectory(picturesDir);

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            InitialDirectory = picturesDir,
            FileName = $"Capture_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            Filter = "PNG Image (*.png)|*.png",
            DefaultExt = ".png"
        };

        if (dlg.ShowDialog(this) == true)
        {
            _workingBitmap.Save(dlg.FileName, ImageFormat.Png);
            Hide();
            CompletedToast?.Invoke($"Đã lưu ảnh: {Path.GetFileName(dlg.FileName)}");
        }
    }

    private System.Windows.Point ClampToSurface(System.Windows.Point pt) => new(
        Math.Clamp(pt.X, 0, Math.Max(1, SurfaceGrid.Width - 1)),
        Math.Clamp(pt.Y, 0, Math.Max(1, SurfaceGrid.Height - 1)));

    private void UpdateToolHighlight()
    {
        ApplyToolBtnState(ToolArrowBtn, _activeTool == AnnotateTool.Arrow);
        ApplyToolBtnState(ToolRectBtn, _activeTool == AnnotateTool.Rectangle);
        ApplyToolBtnState(ToolMarkerBtn, _activeTool == AnnotateTool.Highlighter);
        ApplyToolBtnState(ToolRedactBtn, _activeTool == AnnotateTool.PixelateRedact);
    }

    private static void ApplyToolBtnState(System.Windows.Controls.Button btn, bool active)
    {
        btn.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, active ? "PrimaryButtonGradientBrush" : "SecondaryButtonBgBrush");
        btn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, active ? "OnAccentTextBrush" : "TextPrimaryBrush");
        btn.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, active ? "PrimaryButtonBorderBrush" : "SecondaryButtonBorderBrush");
    }

    private void OnSelectArrowClick(object sender, RoutedEventArgs e) { _activeTool = AnnotateTool.Arrow; UpdateToolHighlight(); }
    private void OnSelectRectClick(object sender, RoutedEventArgs e) { _activeTool = AnnotateTool.Rectangle; UpdateToolHighlight(); }
    private void OnSelectMarkerClick(object sender, RoutedEventArgs e) { _activeTool = AnnotateTool.Highlighter; UpdateToolHighlight(); }
    private void OnSelectRedactClick(object sender, RoutedEventArgs e) { _activeTool = AnnotateTool.PixelateRedact; UpdateToolHighlight(); }

    private void OnColorSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex && hex.Length == 7)
        {
            byte r = Convert.ToByte(hex[1..3], 16);
            byte g = Convert.ToByte(hex[3..5], 16);
            byte b = Convert.ToByte(hex[5..7], 16);
            _activeColor = System.Drawing.Color.FromArgb(255, r, g, b);
        }
    }

    private void OnUndoClick(object sender, RoutedEventArgs e) => PerformUndo();
    private void OnCopyAndCloseClick(object sender, RoutedEventArgs e) => CopyToClipboardAndClose();
    private void OnSavePngClick(object sender, RoutedEventArgs e) => SavePngFile();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Hide();

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
            return;
        }

        if (e.Key == Key.Return || (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control))
        {
            e.Handled = true;
            CopyToClipboardAndClose();
            return;
        }

        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            PerformUndo();
            return;
        }

        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SavePngFile();
        }
    }

    private void ClearBitmaps()
    {
        PreviewImage.Source = null;
        foreach (var entry in _undoHistory)
        {
            entry.Pixels.Dispose();
        }
        _undoHistory.Clear();
        _undoBytes = 0;
        _isDrawing = false;
        SurfaceGrid.ReleaseMouseCapture();
        LivePreviewCanvas.Children.Clear();

        if (_workingBitmap is not null)
        {
            _workingBitmap.Dispose();
            _workingBitmap = null;
        }
    }

    private void ApplyGlass()
    {
        if (!IsVisible) return;
        LiquidGlassHelper.EnableClearLiquidGlass(this);
        LiquidGlassHelper.ApplyRoundedRegion(this, 22.0);
    }
}
