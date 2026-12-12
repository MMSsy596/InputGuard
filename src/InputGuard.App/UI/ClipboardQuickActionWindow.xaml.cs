using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using InputGuard.App.Interop;
using InputGuard.App.Services;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

public partial class ClipboardQuickActionWindow : Window
{
    private const double CornerRadiusDip = 20.0;

    private readonly ClipboardMonitorService _clipboardService;
    private readonly DispatcherTimer _autoDismissTimer;
    private NativeMethods.DisplayMonitorBounds _targetMonitor;

    private string _currentText = string.Empty;
    private ClipboardLinkAnalysis _currentAnalysis = new(null, null, null, null, Array.Empty<string>());
    private bool _isEditing;

    public event Action<ClipboardQuickActionWindow>? EditingStarted;
    public event Action? DismissAllRequested;
    public event Action<string>? SavedToastRequested;

    public string TargetMonitorDeviceName => _targetMonitor.DeviceName;

    internal ClipboardQuickActionWindow(
        ClipboardMonitorService clipboardService,
        NativeMethods.DisplayMonitorBounds targetMonitor)
    {
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _targetMonitor = targetMonitor;

        InitializeComponent();

        _autoDismissTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(5500)
        };
        _autoDismissTimer.Tick += (_, _) =>
        {
            _autoDismissTimer.Stop();
            if (!_isEditing && !IsMouseOver)
            {
                DismissAnimated();
            }
        };

        Loaded += (_, _) => ApplyGlass();
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                PositionOnRightEdge();
                ApplyGlass();
            }
        };
        DpiChanged += (_, _) => ApplyGlass();
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            _autoDismissTimer.Stop();
            ThemeManager.ThemeChanged -= OnThemeChanged;
        };
    }

    internal void UpdateTargetMonitor(NativeMethods.DisplayMonitorBounds monitor)
    {
        _targetMonitor = monitor;
        if (IsVisible)
        {
            PositionOnRightEdge();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        SetNoActivateFlag(noActivate: !_isEditing);
        ApplyGlass();
    }

    public void PresentCopiedText(string copiedText)
    {
        _currentText = copiedText ?? string.Empty;
        _isEditing = false;
        SetNoActivateFlag(noActivate: true);

        RootCard.Width = 252;
        ActionStripPanel.Visibility = Visibility.Visible;
        InlineEditorPanel.Visibility = Visibility.Collapsed;

        string previewSingleLine = _currentText.Trim().Replace("\r\n", " ").Replace('\n', ' ');
        CopiedPreviewText.Text = previewSingleLine;
        CharCountText.Text = $"{_currentText.Length} ký tự";

        UpdateLinkButtons(_currentText);

        PositionOnRightEdge();
        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        PositionOnRightEdge();
        ApplyGlass();

        // Slide in smoothly from the right edge at 120 FPS
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slideAnim = new DoubleAnimation(32.0, 0.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = ease };
        var fadeAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        Timeline.SetDesiredFrameRate(slideAnim, 120);
        Timeline.SetDesiredFrameRate(fadeAnim, 120);
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, slideAnim);
        BeginAnimation(OpacityProperty, fadeAnim);

        _autoDismissTimer.Stop();
        _autoDismissTimer.Interval = TimeSpan.FromMilliseconds(5500);
        _autoDismissTimer.Start();
    }

    public void DismissAnimated()
    {
        _autoDismissTimer.Stop();
        _isEditing = false;
        SetNoActivateFlag(noActivate: true);

        if (!IsVisible)
        {
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var slideAnim = new DoubleAnimation(26.0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease };
        var fadeAnim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(125)) { EasingFunction = ease };
        Timeline.SetDesiredFrameRate(slideAnim, 120);
        Timeline.SetDesiredFrameRate(fadeAnim, 120);
        fadeAnim.Completed += (_, _) =>
        {
            Hide();
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;
            SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            SlideTransform.X = 0;
        };

        SlideTransform.BeginAnimation(TranslateTransform.XProperty, slideAnim);
        BeginAnimation(OpacityProperty, fadeAnim);
    }

    public void HideImmediately()
    {
        _autoDismissTimer.Stop();
        _isEditing = false;
        SetNoActivateFlag(noActivate: true);
        BeginAnimation(OpacityProperty, null);
        Opacity = 1.0;
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        SlideTransform.X = 0;
        if (IsVisible)
        {
            Hide();
        }
    }

    private void UpdateLinkButtons(string text)
    {
        _currentAnalysis = ClipboardLinkAnalyzer.Analyze(text);
        bool hasLink = _currentAnalysis.HasLink;

        OpenBrowserBtn.Visibility = hasLink ? Visibility.Visible : Visibility.Collapsed;
        EditOpenLinkBtn.Visibility = hasLink ? Visibility.Visible : Visibility.Collapsed;

        if (hasLink && _currentAnalysis.FirstUri is { } uri)
        {
            OpenBrowserBtn.ToolTip = uri.AbsoluteUri;
            EditOpenLinkBtn.ToolTip = uri.AbsoluteUri;
            EditClipboardBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
        }
        else
        {
            EditClipboardBtn.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        }

        bool canOpenInApp = hasLink
            && !string.IsNullOrWhiteSpace(_currentAnalysis.SuggestedAppName)
            && (!string.IsNullOrWhiteSpace(_currentAnalysis.SuggestedAppUri)
                || IsAnyProcessRunning(_currentAnalysis.SuggestedProcessNames));

        if (canOpenInApp)
        {
            OpenInAppBtn.Content = $"🚀 Mở trong {_currentAnalysis.SuggestedAppName}";
            OpenInAppBtn.ToolTip = $"Mở bằng {_currentAnalysis.SuggestedAppName}";
            OpenInAppBtn.Visibility = Visibility.Visible;
        }
        else
        {
            OpenInAppBtn.Visibility = Visibility.Collapsed;
        }
    }

    private static bool IsAnyProcessRunning(string[] procNames)
    {
        for (int i = 0; i < procNames.Length; i++)
        {
            try
            {
                var procs = Process.GetProcessesByName(procNames[i]);
                bool any = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (any) return true;
            }
            catch
            {
                // Ignore restricted process inspection
            }
        }
        return false;
    }

    private void OnStartEditClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _autoDismissTimer.Stop();
        _isEditing = true;
        EditingStarted?.Invoke(this);

        SetNoActivateFlag(noActivate: false);
        RootCard.Width = 340;
        ActionStripPanel.Visibility = Visibility.Collapsed;
        InlineEditorPanel.Visibility = Visibility.Visible;
        ClipboardEditBox.Text = _currentText;

        UpdateLayout();
        PositionOnRightEdge();
        ApplyGlass();

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            WindowFocusHelper.ForceForegroundWindow(hwnd);
        }
        Activate();
        ClipboardEditBox.Focus();
        ClipboardEditBox.CaretIndex = ClipboardEditBox.Text.Length;
    }

    private async void OnSaveEditClick(object sender, RoutedEventArgs e)
    {
        await SaveEditedClipboardAsync();
    }

    private async Task SaveEditedClipboardAsync()
    {
        string edited = ClipboardEditBox.Text;
        if (string.IsNullOrEmpty(edited))
        {
            DismissAllRequested?.Invoke();
            return;
        }

        await _clipboardService.CopyTextToClipboardAsync(edited, recordInHistory: true, sourceTag: "Edit");
        DismissAllRequested?.Invoke();
        SavedToastRequested?.Invoke("Đã sửa và lưu Clipboard");
    }

    private void OnCancelEditClick(object sender, RoutedEventArgs e)
    {
        DismissAllRequested?.Invoke();
    }

    private void OnDismissClick(object sender, RoutedEventArgs e)
    {
        DismissAllRequested?.Invoke();
    }

    private void OnOpenInBrowserClick(object sender, RoutedEventArgs e)
    {
        if (_currentAnalysis.FirstUri is not { } uri)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch failure
        }

        DismissAllRequested?.Invoke();
    }

    private void OnOpenInSuggestedAppClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_currentAnalysis.SuggestedAppUri))
            {
                Process.Start(new ProcessStartInfo(_currentAnalysis.SuggestedAppUri) { UseShellExecute = true });
            }
            else
            {
                bool focused = false;
                foreach (string procName in _currentAnalysis.SuggestedProcessNames)
                {
                    foreach (Process proc in Process.GetProcessesByName(procName))
                    {
                        using (proc)
                        {
                            if (proc.MainWindowHandle != 0)
                            {
                                NativeMethods.ShowWindow(proc.MainWindowHandle, NativeMethods.SW_RESTORE);
                                WindowFocusHelper.ForceForegroundWindow(proc.MainWindowHandle);
                                focused = true;
                                break;
                            }
                        }
                    }
                    if (focused) break;
                }

                if (_currentAnalysis.FirstUri is { } uri)
                {
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                }
            }
        }
        catch
        {
            // Fallback to default browser if protocol launch fails
            if (_currentAnalysis.FirstUri is { } uri)
            {
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { /* ignore */ }
            }
        }

        DismissAllRequested?.Invoke();
    }

    private void OnEditBoxTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_isEditing) return;
        string txt = ClipboardEditBox.Text;
        CharCountText.Text = $"{txt.Length} ký tự";
        UpdateLinkButtons(txt);
    }

    private void OnWindowMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _autoDismissTimer.Stop();
    }

    private void OnWindowMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isEditing && IsVisible)
        {
            _autoDismissTimer.Interval = TimeSpan.FromMilliseconds(2600);
            _autoDismissTimer.Start();
        }
    }

    private async void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DismissAllRequested?.Invoke();
        }
        else if (_isEditing && e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            await SaveEditedClipboardAsync();
        }
    }

    private void OnThemeChanged()
    {
        if (IsLoaded && IsVisible)
        {
            ApplyGlass();
        }
    }

    private void PositionOnRightEdge()
    {
        double wDip = ActualWidth > 0 ? ActualWidth : (double.IsFinite(RootCard.Width) ? RootCard.Width : 252.0);
        double hDip = ActualHeight > 0 ? ActualHeight : 180.0;

        double scaleX = _targetMonitor.ScaleX;
        double scaleY = _targetMonitor.ScaleY;
        int wPx = Math.Max(1, (int)Math.Round(wDip * scaleX));
        int hPx = Math.Max(1, (int)Math.Round(hDip * scaleY));
        int marginPx = (int)Math.Round(14.0 * scaleX);

        int xPx = _targetMonitor.WorkRect.Left + Math.Max(8, _targetMonitor.WorkWidthPx - wPx - marginPx);
        int yPx = _targetMonitor.WorkRect.Top + Math.Clamp((int)Math.Round((_targetMonitor.WorkHeightPx - hPx) * 0.36), 16, Math.Max(16, _targetMonitor.WorkHeightPx - hPx - 16));

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            // SWP_NOSIZE (0x0001) | SWP_NOACTIVATE (0x0010)
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, xPx, yPx, 0, 0, 0x0001 | 0x0010);
        }
        else
        {
            Left = xPx / scaleX;
            Top = yPx / scaleY;
        }
    }

    private void SetNoActivateFlag(bool noActivate)
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        nint updated = noActivate
            ? (exStyle | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE)
            : ((exStyle | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_NOACTIVATE);

        if (updated != exStyle)
        {
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, updated);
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
