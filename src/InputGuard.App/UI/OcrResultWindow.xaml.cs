using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using InputGuard.App.Interop;
using InputGuard.App.Services;
using InputGuard.Core.Input;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

public partial class OcrResultWindow : Window
{
    private const double CornerRadiusDip = 16.0;

    private readonly ClipboardMonitorService _clipboardService;
    private readonly WinRtOcrService _ocrService;
    private nint _previousTargetHwnd;
    private Bitmap? _lastCapturedBitmap;
    private bool _suppressLangComboChange;
    private bool _isBusy;

    private sealed record LangChoiceItem(string Tag, string Label)
    {
        public override string ToString() => Label;
    }

    public OcrResultWindow(ClipboardMonitorService clipboardService, WinRtOcrService ocrService)
    {
        InitializeComponent();
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _ocrService = ocrService ?? throw new ArgumentNullException(nameof(ocrService));

        Loaded += (_, _) => ApplyGlass();
        SizeChanged += (_, _) => ApplyGlass();
        DpiChanged += (_, _) => ApplyGlass();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                ReleaseCapturedBitmap();
            }
        };
        Closed += (_, _) => ReleaseCapturedBitmap();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyGlass();
    }

    public void PresentResult(
        string recognizedText,
        string subtitle,
        nint targetWindowHwnd,
        OcrCapturedRegion? capturedRegion = null,
        string? preferredLangTag = null)
    {
        _previousTargetHwnd = targetWindowHwnd;
        ReleaseCapturedBitmap();
        if (capturedRegion?.Bitmap is not null)
        {
            _lastCapturedBitmap = (Bitmap)capturedRegion.Bitmap.Clone();
        }

        ResultTextBox.Text = recognizedText;
        SubtitleText.Text = subtitle;
        RefreshLanguageControls(preferredLangTag ?? "auto");

        if (!IsVisible)
        {
            Show();
        }

        ApplyMatchingSelectionLayout(capturedRegion, recognizedText);
        ApplyGlass();
        WindowMotionHelper.PlayEntranceBloom(this, OcrScale, OcrSlide, fromScale: 0.96, fromY: 6, durationMs: 165);
        Activate();
        ResultTextBox.Focus();
        ResultTextBox.SelectAll();
    }

    private void ApplyMatchingSelectionLayout(OcrCapturedRegion? region, string recognizedText)
    {
        int lineCount = Math.Max(1, recognizedText.Split('\n').Length);

        if (region is null)
        {
            TextEditorBorder.Width = double.NaN;
            TextEditorBorder.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
            ResultTextBox.FontSize = 13.5;
            Width = 540;
            Height = 320;
            Rect primaryWa = SystemParameters.WorkArea;
            Left = primaryWa.Left + ((primaryWa.Width - Width) / 2.0);
            Top = primaryWa.Top + ((primaryWa.Height - Height) / 2.0);
            return;
        }

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            // Move handle to the captured monitor first so PerMonitorV2 VisualTreeHelper.GetDpi reads the target monitor's DPI
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                region.ScreenLeftPx,
                region.ScreenTopPx,
                0,
                0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double sx = Math.Max(0.5, dpi.DpiScaleX);
        double sy = Math.Max(0.5, dpi.DpiScaleY);

        var targetScreen = System.Windows.Forms.Screen.FromRectangle(
            new Rectangle(region.ScreenLeftPx, region.ScreenTopPx, region.ScreenWidthPx, region.ScreenHeightPx));
        Rectangle waPx = targetScreen.WorkingArea;

        var workAreaDip = new ScreenRect(
            (int)Math.Round(waPx.Left / sx),
            (int)Math.Round(waPx.Top / sy),
            (int)Math.Round(waPx.Right / sx),
            (int)Math.Round(waPx.Bottom / sy));

        OcrWindowLayoutPlan plan = OcrWindowLayoutCalculator.ComputeLayout(
            selectionLeftDip: region.ScreenLeftPx / sx,
            selectionTopDip: region.ScreenTopPx / sy,
            selectionWidthDip: region.ScreenWidthPx / sx,
            selectionHeightDip: region.ScreenHeightPx / sy,
            workAreaDip: workAreaDip,
            recognizedLineCount: lineCount);

        Width = plan.WindowWidthDip;
        Height = plan.WindowHeightDip;
        ResultTextBox.FontSize = plan.RecommendedFontSize;

        if (plan.WindowWidthDip > plan.EditorWidthDip + OcrWindowLayoutCalculator.HorizontalChromeDip + 1.0)
        {
            TextEditorBorder.Width = plan.EditorWidthDip;
            TextEditorBorder.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        }
        else
        {
            TextEditorBorder.Width = double.NaN;
            TextEditorBorder.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
        }

        UpdateLayout();

        if (hwnd != 0)
        {
            int targetLeftPx = (int)Math.Round(plan.WindowLeftDip * sx);
            int targetTopPx = (int)Math.Round(plan.WindowTopDip * sy);
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                targetLeftPx,
                targetTopPx,
                0,
                0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        else
        {
            Left = plan.WindowLeftDip;
            Top = plan.WindowTopDip;
        }
    }

    private void RefreshLanguageControls(string selectedTag)
    {
        _suppressLangComboChange = true;
        try
        {
            var items = new List<LangChoiceItem>
            {
                new("auto", "✨ Tự động (Đa ngôn ngữ thông minh)")
            };

            foreach (OcrLanguageInfo lang in _ocrService.GetAllAvailableLanguages())
            {
                string label = lang.LanguageTag.Contains('+', StringComparison.Ordinal)
                    ? lang.DisplayName
                    : $"{lang.DisplayName} ({lang.LanguageTag})";
                items.Add(new LangChoiceItem(lang.LanguageTag, label));
            }

            OcrLangCombo.ItemsSource = items;
            LangChoiceItem? match = items.FirstOrDefault(i =>
                string.Equals(i.Tag, selectedTag, StringComparison.OrdinalIgnoreCase)) ?? items[0];
            OcrLangCombo.SelectedItem = match;

            bool hasMulti = _ocrService.Addons.IsLanguagePackInstalled("vie+chi_sim");
            DownloadVietAddonBtn.Visibility = hasMulti ? Visibility.Collapsed : Visibility.Visible;
            if (!hasMulti)
            {
                DownloadVietAddonBtn.Content = _ocrService.Addons.IsLanguagePackInstalled("vie")
                    ? "🌐 Thêm Trung (Đa ngữ)"
                    : "📥 Tải Việt + Trung";
            }
        }
        finally
        {
            _suppressLangComboChange = false;
        }
    }

    private async void OnOcrLangSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLangComboChange || _isBusy || _lastCapturedBitmap is null)
        {
            return;
        }

        if (OcrLangCombo.SelectedItem is not LangChoiceItem chosen)
        {
            return;
        }

        await ReRunOcrWithLanguageAsync(chosen.Tag);
    }

    private async void OnDownloadVietAddonClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        _isBusy = true;
        DownloadVietAddonBtn.IsEnabled = false;
        OcrLangCombo.IsEnabled = false;
        try
        {
            var (ok, msg) = await _ocrService.Addons.DownloadAndInstallPackBundleAsync(
                ["vie", "chi_sim"],
                progress => Dispatcher.BeginInvoke(() => SubtitleText.Text = progress));

            SubtitleText.Text = msg;
            if (!ok)
            {
                return;
            }

            RefreshLanguageControls("tess:vie+chi_sim");
            if (_lastCapturedBitmap is not null)
            {
                _isBusy = false; // Allow ReRunOcrWithLanguageAsync to run cleanly
                await ReRunOcrWithLanguageAsync("tess:vie+chi_sim");
            }
        }
        finally
        {
            _isBusy = false;
            DownloadVietAddonBtn.IsEnabled = true;
            OcrLangCombo.IsEnabled = true;
        }
    }

    private async Task ReRunOcrWithLanguageAsync(string langTag)
    {
        if (_lastCapturedBitmap is null || _isBusy)
        {
            return;
        }

        _isBusy = true;
        OcrLangCombo.IsEnabled = false;
        SubtitleText.Text = "Đang nhận diện lại vùng ảnh...";
        try
        {
            OcrRecognitionOutcome outcome = await _ocrService.RecognizeBitmapAsync(_lastCapturedBitmap, langTag);
            if (!outcome.Success)
            {
                SubtitleText.Text = outcome.DiagnosticMessage;
                return;
            }

            ResultTextBox.Text = outcome.Text;
            int lineCount = Math.Max(1, outcome.Text.Split('\n').Length);
            double curH = TextEditorBorder.ActualHeight > 30 ? TextEditorBorder.ActualHeight : Math.Max(OcrWindowLayoutCalculator.MinEditorHeightDip, Height - OcrWindowLayoutCalculator.VerticalChromeDip);
            ResultTextBox.FontSize = Math.Round(Math.Clamp((curH / lineCount) * 0.60, 11.2, 15.0), 1);

            SubtitleText.Text = $"{outcome.DiagnosticMessage} • Đã chép vào Clipboard ✓";
            await _clipboardService.CopyTextToClipboardAsync(outcome.Text, recordInHistory: true, sourceTag: "OCR");
            ResultTextBox.Focus();
            ResultTextBox.SelectAll();
        }
        finally
        {
            _isBusy = false;
            OcrLangCombo.IsEnabled = true;
        }
    }

    private void ReleaseCapturedBitmap()
    {
        var old = Interlocked.Exchange(ref _lastCapturedBitmap, null);
        old?.Dispose();
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        string txt = ResultTextBox.SelectedText.Length > 0 ? ResultTextBox.SelectedText : ResultTextBox.Text;
        await _clipboardService.CopyTextToClipboardAsync(txt, recordInHistory: true, sourceTag: "OCR");
        SubtitleText.Text = "Đã chép vào Clipboard ✓";
    }

    private async void OnPasteBackClick(object sender, RoutedEventArgs e)
    {
        string txt = ResultTextBox.Text;
        nint target = _previousTargetHwnd;
        Hide();
        await _clipboardService.PasteTextToWindowAsync(txt, target);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        WindowMotionHelper.PlayDismissAndHide(this, OcrScale, OcrSlide, durationMs: 120);
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            WindowMotionHelper.PlayDismissAndHide(this, OcrScale, OcrSlide, durationMs: 120);
        }
    }

    private void ApplyGlass()
    {
        if (!IsVisible)
        {
            return;
        }

        LiquidGlassHelper.EnableClearLiquidGlass(this);
        LiquidGlassHelper.ApplyRoundedRegion(this, CornerRadiusDip);
    }
}
