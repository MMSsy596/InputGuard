using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using InputGuard.App.Interop;
using InputGuard.App.Services;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

public sealed record PaletteCommandItem(
    string Id,
    string Icon,
    string Title,
    string Subtitle,
    string ShortcutBadge,
    string SearchKeywords,
    Func<Task> ExecuteAsync,
    bool KeepPaletteOpen = false);

public partial class CommandPaletteWindow : Window
{
    private const double CornerRadiusDip = 24.0;

    private readonly Func<nint, IReadOnlyList<PaletteCommandItem>> _commandFactory;
    private readonly Action<TimeSpan, string> _startCustomTimerCallback;
    private readonly ClipboardHistoryManager _clipboardHistory;
    private readonly ClipboardMonitorService _clipboardService;
    private readonly LanRemoteServerService _remoteServer;

    private nint _capturedTargetWindow;
    private List<PaletteCommandItem> _filteredItems = new();
    private int _selectedIndex;
    private QuickEvalResult _currentMath = QuickEvalResult.Invalid;
    private string _currentQrUrl = string.Empty;

    public CommandPaletteWindow(
        Func<nint, IReadOnlyList<PaletteCommandItem>> commandFactory,
        Action<TimeSpan, string> startCustomTimerCallback,
        ClipboardHistoryManager clipboardHistory,
        ClipboardMonitorService clipboardService,
        LanRemoteServerService remoteServer)
    {
        InitializeComponent();
        _commandFactory = commandFactory ?? throw new ArgumentNullException(nameof(commandFactory));
        _startCustomTimerCallback = startCustomTimerCallback ?? throw new ArgumentNullException(nameof(startCustomTimerCallback));
        _clipboardHistory = clipboardHistory ?? throw new ArgumentNullException(nameof(clipboardHistory));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _remoteServer = remoteServer ?? throw new ArgumentNullException(nameof(remoteServer));

        Loaded += (_, _) => ApplyGlass();
        SizeChanged += (_, _) =>
        {
            PositionAtUpperCenter();
            ApplyGlass();
        };
        DpiChanged += (_, _) => ApplyGlass();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyGlass();
    }

    public void PresentPalette(nint previousForegroundHwnd)
    {
        _capturedTargetWindow = WindowUtilityService.NormalizeTargetUserWindow(previousForegroundHwnd);
        InlineQrDrawer.Visibility = Visibility.Collapsed;
        QueryBox.Clear();
        RefreshFilteredResults();

        PositionAtUpperCenter();
        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        ApplyGlass();
        WindowMotionHelper.PlayEntranceBloom(this, PaletteScale, fromScale: 0.945, durationMs: 165);
        Activate();
        QueryBox.Focus();
    }

    public void DismissAnimated() =>
        WindowMotionHelper.PlayDismissAndHide(this, PaletteScale, durationMs: 115);

    public Task ShowInlineRemoteQrAsync()
    {
        if (!_remoteServer.IsRunning)
        {
            _remoteServer.SyncWithConfig();
        }

        RenderInlineQrCard();
        InlineQrDrawer.Visibility = Visibility.Visible;
        UpdateLayout();
        ApplyGlass();
        return Task.CompletedTask;
    }

    private void RenderInlineQrCard()
    {
        string ip = LanRemoteServerService.GetLocalLanIpv4Addresses()[0];
        _currentQrUrl = _remoteServer.BuildPairingUrl(ip);
        InlineQrUrlText.Text = $"Địa chỉ: http://{ip}:{_remoteServer.BoundPort}";
        InlineQrImage.Source = QrCodeRenderer.CreateDrawingImage(_currentQrUrl);
    }

    private async void OnCopyQrUrlClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentQrUrl))
        {
            await _clipboardService.CopyTextToClipboardAsync(_currentQrUrl, recordInHistory: false);
            InlineQrUrlText.Text = "Đã chép link ghép nối vào Clipboard ✓";
        }
    }

    private void OnRefreshQrSecretClick(object sender, RoutedEventArgs e)
    {
        _remoteServer.SessionGate.RotatePairingSecret();
        RenderInlineQrCard();
    }

    private void OnQueryTextChanged(object sender, TextChangedEventArgs e)
    {
        QueryPlaceholder.Visibility = QueryBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshFilteredResults();
    }

    private void RefreshFilteredResults()
    {
        string raw = QueryBox.Text.Trim();
        _currentMath = QuickExpressionEvaluator.TryEvaluate(raw);

        if (_currentMath.IsValid)
        {
            MathDecimalText.Text = $"= {_currentMath.FormattedDecimal}";
            MathHexSubText.Text = _currentMath.SubtitleHint
                ?? (_currentMath.FormattedHex is not null
                    ? $"HEX: {_currentMath.FormattedHex}"
                    : "Kết quả tính toán tức thì");
            MathResultBanner.Visibility = Visibility.Visible;
        }
        else
        {
            MathResultBanner.Visibility = Visibility.Collapsed;
        }

        var allCommands = _commandFactory(_capturedTargetWindow);
        var results = new List<PaletteCommandItem>();

        // Instant flexible countdown timer parser (e.g. "5m pha trà", "90s", "1h30m đọc tài liệu")
        ParsedQuickTimer parsedTimer = QuickTimerParser.TryParse(raw);
        if (parsedTimer.IsValid)
        {
            TimeSpan capturedDur = parsedTimer.Duration;
            string capturedLabel = parsedTimer.Label;
            results.Add(new PaletteCommandItem(
                "quick_timer_dynamic",
                "⏱️",
                $"Bắt đầu đếm ngược {parsedTimer.FormattedDuration} — {capturedLabel}",
                "Hiển thị trực tiếp đồng hồ đếm ngược trên Dynamic Island & báo âm thanh khi hết giờ",
                "Enter chạy",
                raw,
                () =>
                {
                    _startCustomTimerCallback(capturedDur, capturedLabel);
                    return Task.CompletedTask;
                }));
        }

        // Surface matching saved Snippets at the top when typing a query
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var snip in _clipboardHistory.QuerySnippets(raw).Take(3))
            {
                string capturedContent = snip.Content;
                results.Add(new PaletteCommandItem(
                    $"snip:{snip.Id}",
                    "⚡",
                    $"Dán mẫu: {snip.Title}",
                    snip.Content.Length > 70 ? snip.Content[..70] + "…" : snip.Content,
                    string.IsNullOrWhiteSpace(snip.Trigger) ? "Snippet" : snip.Trigger,
                    $"{snip.Title} {snip.Trigger}",
                    async () => await _clipboardService.PasteSnippetTemplateToWindowAsync(capturedContent, _capturedTargetWindow)));
            }
        }

        foreach (var cmd in allCommands)
        {
            if (string.IsNullOrWhiteSpace(raw)
                || cmd.Title.Contains(raw, StringComparison.OrdinalIgnoreCase)
                || cmd.Subtitle.Contains(raw, StringComparison.OrdinalIgnoreCase)
                || cmd.SearchKeywords.Contains(raw, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(cmd);
            }
        }

        _filteredItems = results;
        _selectedIndex = _filteredItems.Count > 0 ? 0 : -1;
        RenderCommandRows();
    }

    private void RenderCommandRows()
    {
        CommandsListHost.Children.Clear();

        for (int i = 0; i < _filteredItems.Count; i++)
        {
            int capturedIdx = i;
            var item = _filteredItems[i];
            bool selected = i == _selectedIndex;

            var row = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            ApplyRowHighlightState(row, selected);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconText = new TextBlock
            {
                Text = item.Icon,
                FontSize = 18,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleBlock = new TextBlock
            {
                Text = item.Title,
                FontSize = 13.8,
                FontWeight = FontWeights.SemiBold
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            textStack.Children.Add(titleBlock);

            var subBlock = new TextBlock
            {
                Text = item.Subtitle,
                FontSize = 11.8
            };
            subBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            textStack.Children.Add(subBlock);

            Grid.SetColumn(iconText, 0);
            Grid.SetColumn(textStack, 1);
            grid.Children.Add(iconText);
            grid.Children.Add(textStack);

            if (!string.IsNullOrWhiteSpace(item.ShortcutBadge))
            {
                var badgeText = new TextBlock
                {
                    Text = item.ShortcutBadge,
                    FontSize = 11.2,
                    FontWeight = FontWeights.Medium
                };
                badgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

                var badge = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(8, 3, 8, 3),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                    Child = badgeText
                };
                badge.SetResourceReference(Border.BackgroundProperty, "BgInputBrush");
                badge.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
                Grid.SetColumn(badge, 2);
                grid.Children.Add(badge);
            }

            row.Child = grid;
            row.MouseEnter += (_, _) => UpdateSelectionFast(capturedIdx, bringIntoView: false);
            row.MouseLeftButtonUp += async (_, _) =>
            {
                _selectedIndex = capturedIdx;
                await ExecuteSelectedCommandAsync();
            };

            CommandsListHost.Children.Add(row);
        }
    }

    private void UpdateSelectionFast(int nextIndex, bool bringIntoView)
    {
        if (nextIndex == _selectedIndex || nextIndex < 0 || nextIndex >= CommandsListHost.Children.Count)
        {
            return;
        }

        if (_selectedIndex >= 0 && _selectedIndex < CommandsListHost.Children.Count
            && CommandsListHost.Children[_selectedIndex] is Border oldBorder)
        {
            ApplyRowHighlightState(oldBorder, isSelected: false);
        }

        _selectedIndex = nextIndex;
        if (CommandsListHost.Children[_selectedIndex] is Border newBorder)
        {
            ApplyRowHighlightState(newBorder, isSelected: true);
            if (bringIntoView)
            {
                newBorder.BringIntoView();
            }
        }
    }

    private static void ApplyRowHighlightState(Border row, bool isSelected)
    {
        row.SetResourceReference(Border.BackgroundProperty, isSelected ? "AccentSoftBgBrush" : "SubtlePanelBgBrush");
        row.SetResourceReference(Border.BorderBrushProperty, isSelected ? "AccentSoftBorderBrush" : "SubtlePanelBorderBrush");
    }

    private async void OnMathResultClick(object sender, MouseButtonEventArgs e)
    {
        if (_currentMath.IsValid)
        {
            string val = _currentMath.RawCopyText ?? _currentMath.FormattedDecimal.Replace(",", string.Empty);
            Hide();
            await _clipboardService.CopyTextToClipboardAsync(val, recordInHistory: true, sourceTag: "Calc");
        }
    }

    private async Task ExecuteSelectedCommandAsync()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _filteredItems.Count)
        {
            if (_currentMath.IsValid)
            {
                string val = _currentMath.RawCopyText ?? _currentMath.FormattedDecimal.Replace(",", string.Empty);
                Hide();
                await _clipboardService.CopyTextToClipboardAsync(val, recordInHistory: true, sourceTag: "Calc");
            }
            return;
        }

        var chosen = _filteredItems[_selectedIndex];
        if (!chosen.KeepPaletteOpen)
        {
            Hide();
        }

        await chosen.ExecuteAsync();
    }

    private async void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            WindowMotionHelper.PlayDismissAndHide(this, PaletteScale, durationMs: 115);
            return;
        }

        if (e.Key == Key.Down && _filteredItems.Count > 0)
        {
            e.Handled = true;
            UpdateSelectionFast((_selectedIndex + 1) % _filteredItems.Count, bringIntoView: true);
            return;
        }

        if (e.Key == Key.Up && _filteredItems.Count > 0)
        {
            e.Handled = true;
            UpdateSelectionFast((_selectedIndex - 1 + _filteredItems.Count) % _filteredItems.Count, bringIntoView: true);
            return;
        }

        if (e.Key == Key.Return)
        {
            e.Handled = true;
            if (_currentMath.IsValid && _filteredItems.Count == 0)
            {
                string val = _currentMath.RawCopyText ?? _currentMath.FormattedDecimal.Replace(",", string.Empty);
                WindowMotionHelper.HideImmediatelyCancellingMotion(this);
                await _clipboardService.CopyTextToClipboardAsync(val, recordInHistory: true, sourceTag: "Calc");
                return;
            }

            await ExecuteSelectedCommandAsync();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    private void PositionAtUpperCenter()
    {
        Rect work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - Width) / 2.0;
        Top = work.Top + Math.Max(48, work.Height * 0.16);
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
