using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using InputGuard.App.Interop;
using InputGuard.App.Services;
using InputGuard.Core.Persistence;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

public partial class StickyNoteWindow : Window
{
    private const double CornerRadiusDip = 22.0;

    private readonly AtomicJsonStore<StickyNoteState> _store;
    private readonly ClipboardMonitorService _clipboardService;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    private CancellationTokenSource? _debounceCts;
    private long _editRevision;
    private bool _suppressTextChanged;
    private StickyNoteState _currentState = new();

    public StickyNoteWindow(
        AtomicJsonStore<StickyNoteState> store,
        ClipboardMonitorService clipboardService)
    {
        InitializeComponent();
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));

        Loaded += (_, _) => ApplyGlass();
        SizeChanged += (_, _) => ApplyGlass();
        DpiChanged += (_, _) => ApplyGlass();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyGlass();
    }

    public void InitializeFromDisk()
    {
        var load = _store.Load();
        if (load.Status == StoreLoadStatus.Found && load.Value is not null)
        {
            _currentState = load.Value;
        }

        _suppressTextChanged = true;
        try
        {
            NoteTextBox.Text = _currentState.Content;
        }
        finally
        {
            _suppressTextChanged = false;
        }

        ApplySavedPositionOrDefault();
    }

    public bool ShouldRestoreVisibleOnStartup => _currentState.IsVisibleOnDesktop;

    public async Task ShowNoteAsync()
    {
        ApplySavedPositionOrDefault();
        bool wasHidden = !IsVisible;
        if (wasHidden)
        {
            Show();
        }

        ApplyGlass();
        if (wasHidden)
        {
            WindowMotionHelper.PlayEntranceBloom(this, NoteScale, fromScale: 0.93, durationMs: 170);
        }

        Activate();
        NoteTextBox.Focus();
        NoteTextBox.CaretIndex = NoteTextBox.Text.Length;

        await SchedulePersistAsync(immediate: true, isVisibleOverride: true);
    }

    public async Task HideNoteAsync(bool persistVisibility)
    {
        if (IsVisible)
        {
            Hide();
        }

        if (persistVisibility)
        {
            await SchedulePersistAsync(immediate: true, isVisibleOverride: false);
        }
    }

    public void HideTemporarilyForLock()
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    private void ApplySavedPositionOrDefault()
    {
        Rect work = SystemParameters.WorkArea;
        double left = _currentState.LeftDip ?? (work.Right - Width - 28);
        double top = _currentState.TopDip ?? (work.Top + 88);

        Left = Math.Clamp(left, work.Left + 8, Math.Max(work.Left + 8, work.Right - Width - 8));
        Top = Math.Clamp(top, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - Height - 8));
    }

    private void OnHeaderDragStart(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
            _ = SchedulePersistAsync(immediate: false, isVisibleOverride: IsVisible);
        }
    }

    private void OnNoteTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged)
        {
            return;
        }

        SaveStatusText.Text = "Đang lưu...";
        _ = SchedulePersistAsync(immediate: false, isVisibleOverride: IsVisible);
    }

    private async Task SchedulePersistAsync(bool immediate, bool isVisibleOverride)
    {
        long myRev = Interlocked.Increment(ref _editRevision);

        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;

        try
        {
            if (!immediate)
            {
                await Task.Delay(450, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (myRev != Interlocked.Read(ref _editRevision))
        {
            return;
        }

        string textSnapshot = NoteTextBox.Text;
        double leftSnapshot = Left;
        double topSnapshot = Top;

        var nextState = new StickyNoteState
        {
            SchemaVersion = StickyNoteState.CurrentVersion,
            Content = textSnapshot.Length > StickyNoteState.MaxNoteLength
                ? textSnapshot[..StickyNoteState.MaxNoteLength]
                : textSnapshot,
            LeftDip = leftSnapshot,
            TopDip = topSnapshot,
            IsVisibleOnDesktop = isVisibleOverride,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        await _saveGate.WaitAsync();
        try
        {
            if (myRev < Interlocked.Read(ref _editRevision))
            {
                return;
            }

            await _store.SaveAsync(nextState);
            _currentState = nextState;
            SaveStatusText.Text = $"Đã lưu lúc {DateTime.Now:HH:mm:ss}";
        }
        catch
        {
            SaveStatusText.Text = "Lỗi lưu ghi chú";
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async void OnCopyAllClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(NoteTextBox.Text))
        {
            await _clipboardService.CopyTextToClipboardAsync(NoteTextBox.Text, recordInHistory: true, sourceTag: "Note");
            SaveStatusText.Text = "Đã chép vào Clipboard ✓";
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(NoteTextBox.Text))
        {
            return;
        }

        NoteTextBox.Clear();
        NoteTextBox.Focus();
    }

    private async void OnHideClick(object sender, RoutedEventArgs e)
    {
        await HideNoteAsync(persistVisibility: true);
    }

    private async void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            await HideNoteAsync(persistVisibility: true);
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
