using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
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

    private readonly Stack<Bitmap> _undoStack = new();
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
        Closed += (_, _) => ClearBitmaps();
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
        _startPt = e.GetPosition(SurfaceGrid);
        SurfaceGrid.CaptureMouse();
    }

    private void OnSurfaceMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDrawing || _workingBitmap is null) return;

        System.Windows.Point cur = ClampToSurface(e.GetPosition(SurfaceGrid));
        LivePreviewCanvas.Children.Clear();

        var mediaCol = System.Windows.Media.Color.FromRgb(_activeColor.R, _activeColor.G, _activeColor.B);
        var strokeBrush = new SolidColorBrush(mediaCol);

        switch (_activeTool)
        {
            case AnnotateTool.Arrow:
            {
                var line = new System.Windows.Shapes.Line
                {
                    X1 = _startPt.X,
                    Y1 = _startPt.Y,
                    X2 = cur.X,
                    Y2 = cur.Y,
                    Stroke = strokeBrush,
                    StrokeThickness = 4,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                LivePreviewCanvas.Children.Add(line);
                break;
            }

            case AnnotateTool.Rectangle:
            case AnnotateTool.Highlighter:
            case AnnotateTool.PixelateRedact:
            {
                double x = Math.Min(_startPt.X, cur.X);
                double y = Math.Min(_startPt.Y, cur.Y);
                double w = Math.Max(2, Math.Abs(cur.X - _startPt.X));
                double h = Math.Max(2, Math.Abs(cur.Y - _startPt.Y));

                var rect = new System.Windows.Shapes.Rectangle
                {
                    Width = w,
                    Height = h,
                    Stroke = _activeTool == AnnotateTool.PixelateRedact ? System.Windows.Media.Brushes.Cyan : strokeBrush,
                    StrokeThickness = _activeTool == AnnotateTool.Highlighter ? 0 : 3,
                    Fill = _activeTool == AnnotateTool.Highlighter
                        ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x66, _activeColor.R, _activeColor.G, _activeColor.B))
                        : _activeTool == AnnotateTool.PixelateRedact
                            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x44, 0x0F, 0x17, 0x2A))
                            : System.Windows.Media.Brushes.Transparent
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                LivePreviewCanvas.Children.Add(rect);
                break;
            }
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

        PushUndoSnapshot();
        CommitShapeToBitmap(_startPt, endPt);
        RefreshImageFromWorkingBitmap();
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
                using var pen = new System.Drawing.Pen(_activeColor, 4.2f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Custom,
                    CustomEndCap = new AdjustableArrowCap(5.5f, 6.2f, isFilled: true)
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

        using Graphics g = Graphics.FromImage(bmp);
        for (int by = clipped.Top; by < clipped.Bottom; by += blockSize)
        {
            for (int bx = clipped.Left; bx < clipped.Right; bx += blockSize)
            {
                int bw = Math.Min(blockSize, clipped.Right - bx);
                int bh = Math.Min(blockSize, clipped.Bottom - by);
                int sampleX = bx + (bw / 2);
                int sampleY = by + (bh / 2);
                System.Drawing.Color avg = bmp.GetPixel(sampleX, sampleY);
                using var blockBrush = new SolidBrush(avg);
                g.FillRectangle(blockBrush, bx, by, bw, bh);
            }
        }
    }

    private void PushUndoSnapshot()
    {
        if (_workingBitmap is null) return;
        while (_undoStack.Count >= 12)
        {
            Bitmap oldest = _undoStack.Last();
            var keep = _undoStack.Take(11).Reverse().ToList();
            _undoStack.Clear();
            foreach (var b in keep) _undoStack.Push(b);
            oldest.Dispose();
        }

        _undoStack.Push((Bitmap)_workingBitmap.Clone());
    }

    private void PerformUndo()
    {
        if (_undoStack.Count == 0) return;
        _workingBitmap?.Dispose();
        _workingBitmap = _undoStack.Pop();
        RefreshImageFromWorkingBitmap();
    }

    private void RefreshImageFromWorkingBitmap()
    {
        if (_workingBitmap is null) return;
        var rect = new Rectangle(0, 0, _workingBitmap.Width, _workingBitmap.Height);
        BitmapData data = _workingBitmap.LockBits(rect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            BitmapSource src = BitmapSource.Create(
                _workingBitmap.Width,
                _workingBitmap.Height,
                96,
                96,
                PixelFormats.Bgra32,
                null,
                data.Scan0,
                data.Stride * _workingBitmap.Height,
                data.Stride);
            src.Freeze();
            PreviewImage.Source = src;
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
                ClearBitmaps();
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
            ClearBitmaps();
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
    private void OnCloseClick(object sender, RoutedEventArgs e) { Hide(); ClearBitmaps(); }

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
            ClearBitmaps();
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
        while (_undoStack.Count > 0)
        {
            _undoStack.Pop().Dispose();
        }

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
