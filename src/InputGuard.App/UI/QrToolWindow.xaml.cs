using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using InputGuard.App.Interop;
using InputGuard.App.Services;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

public partial class QrToolWindow : Window
{
    private const double CornerRadiusDip = 24.0;

    private readonly ClipboardMonitorService _clipboardService;
    private bool _suppressDeactivateClose;
    private readonly System.Windows.Threading.DispatcherTimer _previewTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(150)
    };

    public event Action? ScanScreenRequested;

    public QrToolWindow(ClipboardMonitorService clipboardService)
    {
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        InitializeComponent();
        _previewTimer.Tick += (_, _) => UpdateGeneratorPreview();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) _previewTimer.Stop();
        };

        Loaded += (_, _) => ApplyGlass();
        SizeChanged += (_, _) =>
        {
            PositionAtUpperCenter();
            ApplyGlass();
        };
        DpiChanged += (_, _) => ApplyGlass();
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyGlass();
    }

    public void PresentScanResults(IReadOnlyList<QrDecodedResult> results, bool wasScanAttempted)
    {
        SelectTab(isGenerateTab: false);
        PopulateScanResults(results, wasScanAttempted);
        ShowPopupAnimated();
    }

    public void PresentGenerator(string? initialText = null)
    {
        SelectTab(isGenerateTab: true);
        if (initialText is not null)
        {
            QrGeneratorInputBox.Text = initialText;
        }
        UpdateGeneratorPreview();
        ShowPopupAnimated();
        QrGeneratorInputBox.Focus();
        QrGeneratorInputBox.CaretIndex = QrGeneratorInputBox.Text.Length;
    }

    public void DismissAnimated() =>
        WindowMotionHelper.PlayDismissAndHide(this, PopupScale, durationMs: 115);

    private void ShowPopupAnimated()
    {
        PositionAtUpperCenter();
        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        PositionAtUpperCenter();
        ApplyGlass();
        WindowMotionHelper.PlayEntranceBloom(this, PopupScale, fromScale: 0.945, durationMs: 165);
        Activate();
    }

    private void SelectTab(bool isGenerateTab)
    {
        if (!isGenerateTab) _previewTimer.Stop();
        ScanResultsPage.Visibility = isGenerateTab ? Visibility.Collapsed : Visibility.Visible;
        GeneratorPage.Visibility = isGenerateTab ? Visibility.Visible : Visibility.Collapsed;

        TabScanBtn.SetResourceReference(
            FrameworkElement.StyleProperty,
            isGenerateTab ? "SecondaryButtonStyle" : "PrimaryButtonStyle");
        TabGenerateBtn.SetResourceReference(
            FrameworkElement.StyleProperty,
            isGenerateTab ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
    }

    private void PopulateScanResults(IReadOnlyList<QrDecodedResult> results, bool wasScanAttempted)
    {
        ScanResultsHost.Children.Clear();

        if (results.Count == 0)
        {
            ScanResultsScroll.Visibility = Visibility.Collapsed;
            ScanEmptyCard.Visibility = Visibility.Visible;

            if (wasScanAttempted)
            {
                ScanEmptyIconText.Text = "🔎";
                ScanEmptyTitleText.Text = "Không tìm thấy mã QR trong vùng đã chọn";
                ScanEmptySubText.Text = "Hãy thử kéo sát viền mã QR hơn hoặc click vào đúng cửa sổ chứa mã QR.";
            }
            else
            {
                ScanEmptyIconText.Text = "📷";
                ScanEmptyTitleText.Text = "Chưa có mã QR được quét";
                ScanEmptySubText.Text = "Bấm \"Quét màn hình\", sau đó kéo chọn vùng hoặc click vào cửa sổ/tab chứa mã QR.";
            }
            return;
        }

        ScanEmptyCard.Visibility = Visibility.Collapsed;
        ScanResultsScroll.Visibility = Visibility.Visible;

        for (int i = 0; i < results.Count; i++)
        {
            QrDecodedResult item = results[i];
            ScanResultsHost.Children.Add(BuildDecodedResultCard(item, index: i, isLast: i == results.Count - 1));
        }
    }

    private Border BuildDecodedResultCard(QrDecodedResult item, int index, bool isLast)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(15),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, isLast ? 0 : 8)
        };
        card.SetResourceReference(Border.BackgroundProperty, "PopupCardBgBrush");
        card.SetResourceReference(Border.BorderBrushProperty, item.IsUrl ? "AccentSoftBorderBrush" : "SubtlePanelBorderBrush");

        var stack = new StackPanel();

        // Top tag row
        var badge = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 6)
        };
        badge.SetResourceReference(Border.BackgroundProperty, "AccentSoftBgBrush");
        badge.SetResourceReference(Border.BorderBrushProperty, "AccentSoftBorderBrush");
        var badgeText = new TextBlock
        {
            Text = item.IsUrl ? $"🔗 Liên kết Web #{index + 1}" : $"📝 Văn bản QR #{index + 1}",
            FontSize = 10.8,
            FontWeight = FontWeights.SemiBold
        };
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
        badge.Child = badgeText;
        stack.Children.Add(badge);

        // Selectable decoded text box
        var textBox = new System.Windows.Controls.TextBox
        {
            Text = item.Text,
            IsReadOnly = true,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            MaxHeight = 110,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 10)
        };
        textBox.SetResourceReference(System.Windows.Controls.TextBox.ForegroundProperty, "TextPrimaryBrush");
        stack.Children.Add(textBox);

        // Action row: Copy + Open Link (if URL) + Re-generate QR
        var btnRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };

        var copyBtn = new System.Windows.Controls.Button
        {
            Content = "📋 Copy",
            Padding = new Thickness(12, 6, 12, 6),
            FontSize = 11.6,
            Margin = new Thickness(0, 0, 6, 0)
        };
        copyBtn.SetResourceReference(
            FrameworkElement.StyleProperty,
            item.IsUrl ? "SecondaryButtonStyle" : "PrimaryButtonStyle");
        copyBtn.Click += async (_, _) =>
        {
            await _clipboardService.CopyTextToClipboardAsync(item.Text, recordInHistory: true, sourceTag: "QR");
            copyBtn.Content = "✓ Đã copy";
        };
        btnRow.Children.Add(copyBtn);

        if (item.IsUrl && item.ParsedUri is { } targetUri)
        {
            var openBtn = new System.Windows.Controls.Button
            {
                Content = "🌐 Mở link",
                Padding = new Thickness(12, 6, 12, 6),
                FontSize = 11.6,
                Margin = new Thickness(0, 0, 6, 0)
            };
            openBtn.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
            openBtn.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo(targetUri.AbsoluteUri) { UseShellExecute = true });
                    DismissAnimated();
                }
                catch
                {
                    // Ignore shell open error
                }
            };
            btnRow.Children.Add(openBtn);
        }

        var regenBtn = new System.Windows.Controls.Button
        {
            Content = "📲 Tạo lại QR",
            Padding = new Thickness(10, 6, 10, 6),
            FontSize = 11.4
        };
        regenBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
        regenBtn.Click += (_, _) => PresentGenerator(item.Text);
        btnRow.Children.Add(regenBtn);

        stack.Children.Add(btnRow);
        card.Child = stack;
        return card;
    }

    private void UpdateGeneratorPreview(bool defer = false)
    {
        _previewTimer.Stop();
        string raw = QrGeneratorInputBox.Text;
        int byteCount = Encoding.UTF8.GetByteCount(raw);
        QrByteCountText.Text = $"{byteCount} / {QrCodeMatrix.MaxByteCapacity} bytes";
        QrGeneratorStatusText.Visibility = Visibility.Collapsed;

        if (string.IsNullOrEmpty(raw))
        {
            QrPreviewImage.Source = null;
            QrPreviewWhiteCard.Visibility = Visibility.Collapsed;
            QrGeneratorPlaceholderText.Text = "Nhập văn bản hoặc đường dẫn ở trên để tạo mã QR tự động.";
            QrGeneratorPlaceholderText.Visibility = Visibility.Visible;
            CopyQrImageBtn.IsEnabled = false;
            SaveQrPngBtn.IsEnabled = false;
            return;
        }

        if (byteCount > QrCodeMatrix.MaxByteCapacity)
        {
            QrPreviewImage.Source = null;
            QrPreviewWhiteCard.Visibility = Visibility.Collapsed;
            QrGeneratorPlaceholderText.Text = $"Nội dung vượt quá giới hạn {QrCodeMatrix.MaxByteCapacity} byte UTF-8 ({byteCount} bytes). Hãy rút gọn bớt.";
            QrGeneratorPlaceholderText.Visibility = Visibility.Visible;
            CopyQrImageBtn.IsEnabled = false;
            SaveQrPngBtn.IsEnabled = false;
            return;
        }

        if (defer)
        {
            // Ẩn mã cũ ngay để tránh quét nhầm trong lúc người dùng vẫn đang nhập.
            QrPreviewImage.Source = null;
            QrPreviewWhiteCard.Visibility = Visibility.Collapsed;
            QrGeneratorPlaceholderText.Visibility = Visibility.Collapsed;
            CopyQrImageBtn.IsEnabled = false;
            SaveQrPngBtn.IsEnabled = false;
            _previewTimer.Start();
            return;
        }

        QrPreviewImage.Source = QrCodeRenderer.CreateDrawingImage(raw, quietZoneModules: 3);
        QrPreviewWhiteCard.Visibility = Visibility.Visible;
        QrGeneratorPlaceholderText.Visibility = Visibility.Collapsed;
        CopyQrImageBtn.IsEnabled = true;
        SaveQrPngBtn.IsEnabled = true;
    }

    private void OnThemeChanged()
    {
        if (IsLoaded)
        {
            ApplyGlass();
        }
    }

    private void OnTabScanClick(object sender, RoutedEventArgs e) => SelectTab(isGenerateTab: false);

    private void OnTabGenerateClick(object sender, RoutedEventArgs e)
    {
        SelectTab(isGenerateTab: true);
        UpdateGeneratorPreview();
        QrGeneratorInputBox.Focus();
    }

    private void OnTriggerScanClick(object sender, RoutedEventArgs e)
    {
        WindowMotionHelper.HideImmediatelyCancellingMotion(this);
        ScanScreenRequested?.Invoke();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => DismissAnimated();

    private void OnGeneratorInputChanged(object sender, TextChangedEventArgs e) => UpdateGeneratorPreview(defer: true);

    private void OnPasteInputClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                QrGeneratorInputBox.Text = System.Windows.Clipboard.GetText();
                QrGeneratorInputBox.CaretIndex = QrGeneratorInputBox.Text.Length;
            }
        }
        catch
        {
            // Ignore clipboard lock error
        }
    }

    private void OnClearInputClick(object sender, RoutedEventArgs e)
    {
        QrGeneratorInputBox.Clear();
        QrGeneratorInputBox.Focus();
    }

    private void OnCopyQrImageClick(object sender, RoutedEventArgs e)
    {
        string text = QrGeneratorInputBox.Text;
        if (string.IsNullOrEmpty(text)) return;

        try
        {
            var bmp = QrCodeRenderer.RenderToBitmapSource(text, pixelSize: 512, quietZoneModules: 3);
            System.Windows.Clipboard.SetImage(bmp);
            QrGeneratorStatusText.Text = "✓ Đã sao chép ảnh mã QR vào Clipboard";
            QrGeneratorStatusText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            QrGeneratorStatusText.Text = $"Không thể sao chép ảnh: {ex.Message}";
            QrGeneratorStatusText.Visibility = Visibility.Visible;
        }
    }

    private void OnSaveQrPngClick(object sender, RoutedEventArgs e)
    {
        string text = QrGeneratorInputBox.Text;
        if (string.IsNullOrEmpty(text)) return;

        _suppressDeactivateClose = true;
        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Lưu ảnh mã QR",
                FileName = $"QR_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                Filter = "PNG Image (*.png)|*.png",
                DefaultExt = ".png"
            };

            if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            {
                byte[] pngBytes = QrCodeRenderer.RenderToPngBytes(text, pixelSize: 768, quietZoneModules: 3);
                File.WriteAllBytes(dlg.FileName, pngBytes);
                QrGeneratorStatusText.Text = $"✓ Đã lưu {Path.GetFileName(dlg.FileName)}";
                QrGeneratorStatusText.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            QrGeneratorStatusText.Text = $"Không thể lưu ảnh: {ex.Message}";
            QrGeneratorStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            _suppressDeactivateClose = false;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DismissAnimated();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (!_suppressDeactivateClose && IsVisible)
        {
            Hide();
        }
    }

    private void PositionAtUpperCenter()
    {
        WindowMotionHelper.PositionOnActiveMonitor(this, verticalRatio: 0.14, minTopOffsetDip: 44.0);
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
