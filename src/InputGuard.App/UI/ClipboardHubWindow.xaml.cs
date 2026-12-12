using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using InputGuard.App.Interop;
using InputGuard.App.Services;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

public partial class ClipboardHubWindow : Window
{
    private const double CornerRadiusDip = 24.0;

    private static readonly SolidColorBrush InactiveTabBg = CreateBrush(0x00, 0x00, 0x00, 0x00);

    private readonly ClipboardHistoryManager _historyManager;
    private readonly ClipboardMonitorService _clipboardService;

    private nint _targetPasteHwnd;
    private bool _showingSnippets;
    private string? _editingSnippetId;
    private IReadOnlyList<ClipboardEntryRecord> _visibleEntries = Array.Empty<ClipboardEntryRecord>();
    private IReadOnlyList<TextSnippetRecord> _visibleSnippets = Array.Empty<TextSnippetRecord>();

    public ClipboardHubWindow(
        ClipboardHistoryManager historyManager,
        ClipboardMonitorService clipboardService)
    {
        InitializeComponent();
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));

        _historyManager.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible)
            {
                RebuildLists();
            }
        });

        Loaded += (_, _) => ApplyGlass();
        SizeChanged += (_, _) => ApplyGlass();
        DpiChanged += (_, _) => ApplyGlass();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyGlass();
    }

    public void PresentHub(nint previousForegroundHwnd, bool openSnippetsTab = false)
    {
        _targetPasteHwnd = WindowUtilityService.NormalizeTargetUserWindow(previousForegroundHwnd);
        string targetTitle = _targetPasteHwnd != 0 ? WindowUtilityService.GetWindowTitle(_targetPasteHwnd) : string.Empty;
        TargetWindowHintText.Text = !string.IsNullOrWhiteSpace(targetTitle)
            ? $"Nhấn Dán / Enter để chèn vào: {targetTitle}"
            : "Nhấn Dán / Enter để sao chép nhanh vào Clipboard";

        SearchBox.Clear();
        SwitchTab(openSnippetsTab);

        WindowMotionHelper.PositionOnActiveMonitor(this, verticalRatio: 0.5);
        if (!IsVisible)
        {
            Show();
        }

        WindowMotionHelper.PositionOnActiveMonitor(this, verticalRatio: 0.5);
        ApplyGlass();
        WindowMotionHelper.PlayEntranceBloom(this, HubScale, HubSlide, fromScale: 0.94, fromY: 8, durationMs: 175);
        Activate();
        SearchBox.Focus();
    }

    public void DismissAnimated() =>
        WindowMotionHelper.PlayDismissAndHide(this, HubScale, HubSlide, durationMs: 120);

    private void SwitchTab(bool showSnippets)
    {
        _showingSnippets = showSnippets;
        HistoryScroll.Visibility = showSnippets ? Visibility.Collapsed : Visibility.Visible;
        SnippetsPanel.Visibility = showSnippets ? Visibility.Visible : Visibility.Collapsed;
        ClearHistoryButton.Visibility = showSnippets ? Visibility.Collapsed : Visibility.Visible;

        ApplyTabButtonState(TabHistoryButton, !showSnippets);
        ApplyTabButtonState(TabSnippetsButton, showSnippets);

        RebuildLists();

        if (IsVisible)
        {
            UIElement activeContent = showSnippets ? SnippetsPanel : HistoryScroll;
            activeContent.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(150)));
        }
    }

    private static void ApplyTabButtonState(System.Windows.Controls.Button btn, bool active)
    {
        if (active)
        {
            btn.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "PrimaryButtonGradientBrush");
            btn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "OnAccentTextBrush");
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.Background = InactiveTabBg;
            btn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "TextPrimaryBrush");
            btn.FontWeight = FontWeights.Medium;
        }
    }

    private void RebuildLists()
    {
        string query = SearchBox.Text;

        if (!_showingSnippets)
        {
            HistoryItemsHost.Children.Clear();
            _visibleEntries = _historyManager.QueryEntries(query);
            FooterCountText.Text = $"{_visibleEntries.Count} mục trong lịch sử";

            if (_visibleEntries.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = "Chưa có mục nào khớp tìm kiếm. Mọi văn bản bạn Copy, đọc OCR hoặc Hút màu sẽ lưu tại đây.",
                    FontSize = 12.8,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(6, 18, 6, 0)
                };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                HistoryItemsHost.Children.Add(empty);
                return;
            }

            foreach (var entry in _visibleEntries)
            {
                HistoryItemsHost.Children.Add(CreateHistoryCard(entry));
            }
        }
        else
        {
            SnippetsItemsHost.Children.Clear();
            _visibleSnippets = _historyManager.QuerySnippets(query);
            FooterCountText.Text = $"{_visibleSnippets.Count} mẫu gõ tắt";

            if (_visibleSnippets.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = "Chưa có mẫu gõ tắt nào. Tạo nhanh bên dưới để chèn email, địa chỉ, số tài khoản hoặc câu mẫu trong 1 giây.",
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(6, 12, 6, 8)
                };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                SnippetsItemsHost.Children.Add(empty);
                return;
            }

            foreach (var snippet in _visibleSnippets)
            {
                SnippetsItemsHost.Children.Add(CreateSnippetCard(snippet));
            }
        }
    }

    private UIElement CreateHistoryCard(ClipboardEntryRecord entry)
    {
        string restBorderKey = entry.IsPinned ? "AccentSoftBorderBrush" : "SubtlePanelBorderBrush";
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 7)
        };
        card.SetResourceReference(Border.BackgroundProperty, "SubtlePanelBgBrush");
        card.SetResourceReference(Border.BorderBrushProperty, restBorderKey);

        card.MouseEnter += (_, _) =>
        {
            card.SetResourceReference(Border.BackgroundProperty, "SubtlePanelHoverBgBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "AccentTextBrush");
        };
        card.MouseLeave += (_, _) =>
        {
            card.SetResourceReference(Border.BackgroundProperty, "SubtlePanelBgBrush");
            card.SetResourceReference(Border.BorderBrushProperty, restBorderKey);
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftStack = new StackPanel();
        string preview = entry.Text.Replace("\r\n", " ↵ ").Replace('\n', '↵');
        if (preview.Length > 150) preview = preview[..150] + "…";

        var previewBlock = new TextBlock
        {
            Text = preview,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        previewBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        leftStack.Children.Add(previewBlock);

        string pinPrefix = entry.IsPinned ? "📌 Đã ghim • " : string.Empty;
        var metaBlock = new TextBlock
        {
            Text = $"{pinPrefix}{entry.SourceTag} • {entry.CapturedAtUtc.ToLocalTime():HH:mm:ss}",
            FontSize = 11.2,
            Margin = new Thickness(0, 4, 0, 0)
        };
        metaBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        leftStack.Children.Add(metaBlock);

        var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

        var pasteBtn = new System.Windows.Controls.Button
        {
            Content = "Dán",
            Style = (Style)FindResource("PrimaryButtonStyle"),
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 11.8,
            Margin = new Thickness(0, 0, 5, 0)
        };
        pasteBtn.Click += async (_, _) => await PasteAndCloseAsync(entry.Text);

        var pinBtn = new System.Windows.Controls.Button
        {
            Content = entry.IsPinned ? "Bỏ ghim" : "📌",
            Style = (Style)FindResource("SecondaryButtonStyle"),
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 5, 0)
        };
        pinBtn.Click += async (_, _) => await _historyManager.TogglePinAsync(entry.Id);

        var delBtn = new System.Windows.Controls.Button
        {
            Content = "✕",
            Style = (Style)FindResource("SecondaryButtonStyle"),
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11.5
        };
        delBtn.Click += async (_, _) => await _historyManager.DeleteEntryAsync(entry.Id);

        actions.Children.Add(pasteBtn);
        actions.Children.Add(pinBtn);
        actions.Children.Add(delBtn);

        Grid.SetColumn(leftStack, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(leftStack);
        grid.Children.Add(actions);
        card.Child = grid;
        return card;
    }

    private UIElement CreateSnippetCard(TextSnippetRecord snippet)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 7)
        };
        card.SetResourceReference(Border.BackgroundProperty, "SubtlePanelBgBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "SubtlePanelBorderBrush");

        card.MouseEnter += (_, _) =>
        {
            card.SetResourceReference(Border.BackgroundProperty, "SubtlePanelHoverBgBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "AccentTextBrush");
        };
        card.MouseLeave += (_, _) =>
        {
            card.SetResourceReference(Border.BackgroundProperty, "SubtlePanelBgBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "SubtlePanelBorderBrush");
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftStack = new StackPanel();
        string badge = string.IsNullOrWhiteSpace(snippet.Trigger) ? snippet.Title : $"{snippet.Title}  [{snippet.Trigger}]";
        var badgeBlock = new TextBlock
        {
            Text = badge,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold
        };
        badgeBlock.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
        leftStack.Children.Add(badgeBlock);

        string preview = snippet.Content.Replace("\r\n", " ↵ ").Replace('\n', '↵');
        if (preview.Length > 120) preview = preview[..120] + "…";
        var previewBlock = new TextBlock
        {
            Text = preview,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        previewBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        leftStack.Children.Add(previewBlock);

        var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

        var pasteBtn = new System.Windows.Controls.Button
        {
            Content = "Dán",
            Style = (Style)FindResource("PrimaryButtonStyle"),
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 11.8,
            Margin = new Thickness(0, 0, 5, 0)
        };
        pasteBtn.Click += async (_, _) => await PasteSnippetAndCloseAsync(snippet.Content);

        var editBtn = new System.Windows.Controls.Button
        {
            Content = "Sửa",
            Style = (Style)FindResource("SecondaryButtonStyle"),
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 5, 0)
        };
        editBtn.Click += (_, _) => LoadSnippetIntoEditor(snippet);

        var delBtn = new System.Windows.Controls.Button
        {
            Content = "✕",
            Style = (Style)FindResource("SecondaryButtonStyle"),
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11.5
        };
        delBtn.Click += async (_, _) => await _historyManager.DeleteSnippetAsync(snippet.Id);

        actions.Children.Add(pasteBtn);
        actions.Children.Add(editBtn);
        actions.Children.Add(delBtn);

        Grid.SetColumn(leftStack, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(leftStack);
        grid.Children.Add(actions);
        card.Child = grid;
        return card;
    }

    private void LoadSnippetIntoEditor(TextSnippetRecord s)
    {
        _editingSnippetId = s.Id;
        SnippetEditorHeader.Text = $"Đang sửa mẫu: {s.Title}";
        SnippetTitleBox.Text = s.Title;
        SnippetTriggerBox.Text = s.Trigger;
        SnippetContentBox.Text = s.Content;
        CancelEditSnippetButton.Visibility = Visibility.Visible;
    }

    private void ResetSnippetEditor()
    {
        _editingSnippetId = null;
        SnippetEditorHeader.Text = "Thêm mẫu gõ tắt mới:";
        SnippetTitleBox.Clear();
        SnippetTriggerBox.Clear();
        SnippetContentBox.Clear();
        CancelEditSnippetButton.Visibility = Visibility.Collapsed;
    }

    private async void OnSaveSnippetClick(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = await _historyManager.UpsertSnippetAsync(
            _editingSnippetId,
            SnippetTitleBox.Text,
            SnippetTriggerBox.Text,
            SnippetContentBox.Text);

        SnippetStatusText.Text = msg;
        if (ok)
        {
            ResetSnippetEditor();
        }
    }

    private void OnCancelSnippetEditClick(object sender, RoutedEventArgs e)
    {
        ResetSnippetEditor();
    }

    private async Task PasteAndCloseAsync(string text)
    {
        nint target = _targetPasteHwnd;
        Hide();
        await _clipboardService.PasteTextToWindowAsync(text, target);
    }

    private async Task PasteSnippetAndCloseAsync(string snippetTemplate)
    {
        nint target = _targetPasteHwnd;
        Hide();
        await _clipboardService.PasteSnippetTemplateToWindowAsync(snippetTemplate, target);
    }

    private void OnTabHistoryClick(object sender, RoutedEventArgs e) => SwitchTab(false);

    private void OnTabSnippetsClick(object sender, RoutedEventArgs e) => SwitchTab(true);

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RebuildLists();

    private async void OnClearUnpinnedClick(object sender, RoutedEventArgs e)
    {
        await _historyManager.ClearUnpinnedEntriesAsync();
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) =>
        WindowMotionHelper.PlayDismissAndHide(this, HubScale, HubSlide, durationMs: 120);

    private async void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            WindowMotionHelper.PlayDismissAndHide(this, HubScale, HubSlide, durationMs: 120);
            return;
        }

        if (e.Key == Key.Return
            && !SnippetContentBox.IsKeyboardFocusWithin
            && !SnippetTitleBox.IsKeyboardFocusWithin
            && !SnippetTriggerBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            if (!_showingSnippets && _visibleEntries.Count > 0)
            {
                await PasteAndCloseAsync(_visibleEntries[0].Text);
            }
            else if (_showingSnippets && _visibleSnippets.Count > 0)
            {
                await PasteSnippetAndCloseAsync(_visibleSnippets[0].Content);
            }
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

    private static SolidColorBrush CreateBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
