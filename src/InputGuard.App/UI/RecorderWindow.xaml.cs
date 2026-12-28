using System.ComponentModel;
using System.Drawing;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using InputGuard.App.Services;
using NAudio.CoreAudioApi;

namespace InputGuard.App.UI;

public partial class RecorderWindow : Window
{
    private readonly Func<ScreenCaptureOverlayWindow> _getOverlay;
    private readonly Func<bool> _isLocked;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly CancellationTokenSource _closing = new();
    private List<RecordingPicture> _windows = [];
    private RecordingPicture? _region;
    private RecorderService? _session;
    private Task _pending = Task.CompletedTask;
    private bool _busy;
    private bool _saving;
    private bool _selecting;
    private string? _path;
    private string Kind => (Mode.SelectedItem as ComboBoxItem)?.Tag as string ?? "window";
    private RecordingPicture? SelectedPicture => Kind switch
    {
        "audio" => null,
        "crop" => _region,
        _ => Picture.SelectedItem as RecordingPicture
    };

    public RecorderWindow(Func<ScreenCaptureOverlayWindow> getOverlay, Func<bool> isLocked)
    {
        _getOverlay = getOverlay;
        _isLocked = isLocked;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        _timer.Tick += OnTick;
        Closed += (_, _) =>
        {
            _timer.Stop();
            _closing.Cancel();
            _closing.Dispose();
        };
    }

    public void Present(string mode)
    {
        if (_selecting) return;
        if (!_busy && _session == null)
        {
            Mode.SelectedItem = Mode.Items.Cast<ComboBoxItem>().First(item => (string)item.Tag == mode);
            RefreshSources();
        }
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshSources();

    private void RefreshSources()
    {
        _windows = RecordingPicture.Windows();
        if (_region?.Available() == false)
        {
            _region = null;
            RegionButton.Content = "Kéo chọn vùng quay";
        }
        UpdatePictureList();
        var outputs = new List<RecordingAudioSource> { new("Không thu tiếng ứng dụng hoặc loa") };
        var inputs = new List<RecordingAudioSource> { new("Tắt micro") };
        try
        {
            outputs.AddRange(RecorderAudio.Devices(DataFlow.Render).Select(d => d with { Name = "Loa · " + d.Name }));
            inputs.AddRange(RecorderAudio.Devices(DataFlow.Capture));
        }
        catch (Exception ex)
        {
            Status.Text = "Không đọc được danh sách thiết bị âm thanh. " + ex.Message;
        }
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            outputs.AddRange(_windows.DistinctBy(w => w.ProcessId)
                .Select(w => new RecordingAudioSource($"Ứng dụng · {w.ProcessId} · {w.Name}", ProcessId: w.ProcessId)));
        }
        Sound.ItemsSource = outputs;
        Microphone.ItemsSource = inputs;
        Sound.SelectedIndex = Microphone.SelectedIndex = 0;
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs e) => UpdatePictureList();

    private void UpdatePictureList()
    {
        VideoPanel.Visibility = Kind == "audio" ? Visibility.Collapsed : Visibility.Visible;
        Picture.Visibility = Kind is "window" or "monitor" ? Visibility.Visible : Visibility.Collapsed;
        RegionButton.Visibility = Kind == "crop" ? Visibility.Visible : Visibility.Collapsed;
        Picture.ItemsSource = Kind == "window" ? _windows : RecordingPicture.Displays().ToList();
        Picture.SelectedIndex = Picture.Items.Count > 0 ? 0 : -1;
        ClearPreview();
        Status.Text = Kind switch
        {
            "audio" => "Chọn ít nhất một nguồn tiếng để lưu tệp M4A.",
            "window" => "Giữ cửa sổ cần quay ở trạng thái mở. Thu nhỏ cửa sổ đó sẽ dừng bản ghi.",
            "crop" => "Chọn một vùng nằm trong cùng một màn hình.",
            _ => "Sau khi bắt đầu, bạn có thể thu nhỏ trình ghi để tránh che nội dung."
        };
    }

    private void OnPictureChanged(object sender, SelectionChangedEventArgs e) => ClearPreview();

    private void ClearPreview()
    {
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewButton.IsEnabled = SelectedPicture != null;
    }

    private async void OnPreview(object sender, RoutedEventArgs e)
    {
        if (SelectedPicture is not { } picture || _busy) return;
        SetBusy(true);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var image = await RecorderService.PreviewAsync(picture, timeout.Token);
            PreviewImage.Source = image;
            PreviewImage.Visibility = Visibility.Visible;
            Status.Text = "Ảnh xem trước tại thời điểm chọn nguồn.";
        }
        catch (OperationCanceledException) { Status.Text = "Hết thời gian chờ hình ảnh."; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { SetBusy(false); }
    }

    private async void OnSelectRegion(object sender, RoutedEventArgs e)
    {
        if (_selecting) return;
        _selecting = true;
        Hide();
        await Task.Delay(180);
        if (_closing.IsCancellationRequested || _isLocked()) return;
        var overlay = _getOverlay();
        overlay.RecordingRegionSelected += Selected;
        if (!overlay.BeginCapture(CaptureOverlayMode.RecordingRegion)) Selected(null);

        void Selected(Rectangle? selection)
        {
            overlay.RecordingRegionSelected -= Selected;
            _selecting = false;
            if (_closing.IsCancellationRequested || _isLocked()) return;
            if (selection is Rectangle rect)
            {
                var monitor = RecordingPicture.Displays().FirstOrDefault(m => m.Bounds.Contains(rect));
                _region = monitor != null && rect.Width >= 16 && rect.Height >= 16 ? monitor with { Region = rect } : null;
                RegionButton.Content = _region == null ? "Kéo chọn vùng quay" : $"Chọn lại · {rect.Width} × {rect.Height}";
                Status.Text = _region == null ? "Vui lòng chọn vùng từ 16 × 16 px trên một màn hình." : monitor!.Name;
                ClearPreview();
            }
            Show();
            Activate();
        }
    }

    private void SetBusy(bool value)
    {
        _busy = value;
        Settings.IsEnabled = !value && _session == null;
        ActionButton.IsEnabled = !value;
        StopButton.IsEnabled = !value && _session != null;
        ActionButton.Content = _session == null ? "● Bắt đầu ghi" : _session.Running ? "Tạm dừng" : "Tiếp tục";
    }

    private async void OnAction(object sender, RoutedEventArgs e)
    {
        if (_busy || _isLocked()) return;
        SetBusy(true);
        try
        {
            if (_session == null)
            {
                var sound = Sound.SelectedIndex > 0 ? Sound.SelectedItem as RecordingAudioSource : null;
                var mic = Microphone.SelectedIndex > 0 ? Microphone.SelectedItem as RecordingAudioSource : null;
                bool audioOnly = Kind == "audio";
                if (!audioOnly && SelectedPicture == null) throw new InvalidOperationException("Chọn nguồn hình trước khi quay.");
                if (audioOnly && sound == null && mic == null) throw new InvalidOperationException("Chọn tiếng ứng dụng, loa hoặc micro.");
                string expectedExt = audioOnly ? ".m4a" : ".mp4";
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    FileName = $"InputGuard_{DateTime.Now:yyyyMMdd_HHmmss}",
                    Filter = audioOnly ? "Âm thanh M4A|*.m4a" : "Video MP4|*.mp4",
                    DefaultExt = expectedExt,
                    InitialDirectory = Environment.GetFolderPath(audioOnly ? Environment.SpecialFolder.MyMusic : Environment.SpecialFolder.MyVideos)
                };
                if (dialog.ShowDialog(this) != true || _isLocked() || _closing.IsCancellationRequested) return;
                if (!string.Equals(System.IO.Path.GetExtension(dialog.FileName), expectedExt, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Vui lòng lưu tệp với đuôi {expectedExt}.");
                _path = dialog.FileName;
                _session = new RecorderService(SelectedPicture, sound, mic, _path);
                ClearPreview();
                ClockText.Text = "00:00:00";
            }

            var session = _session;
            bool pausing = session.Running;
            Status.Text = pausing ? "Đang tạm dừng…" : "Đang mở nguồn…";
            _pending = pausing ? session.PauseAsync() : session.StartAsync(_closing.Token);
            await _pending;
            if (_closing.IsCancellationRequested) return;
            Status.Text = pausing ? "Đã tạm dừng." : $"● Đang ghi · {_path}";
            Title = pausing ? "InputGuard — Đã tạm dừng" : "● InputGuard — Đang ghi";
            _timer.Start();
        }
        catch (Exception ex)
        {
            if (_session?.Duration == TimeSpan.Zero) _session = null;
            Status.Text = ex is OperationCanceledException ? "Không nhận được dữ liệu từ nguồn ghi." : ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_busy || _session is not { Running: true } session) return;
        ClockText.Text = session.Duration.ToString(@"hh\:mm\:ss");
        if (session.Interrupted) await StopAsync("Nguồn đã ngắt. ");
    }

    private async void OnStop(object sender, RoutedEventArgs e) => await StopAsync("");

    private async Task StopAsync(string reason)
    {
        if (_busy || _session == null) return;
        _timer.Stop();
        _saving = true;
        SetBusy(true);
        Status.Text = "Đang lưu…";
        try
        {
            _pending = _session.SaveAsync();
            await _pending;
            Status.Text = reason + "Đã lưu " + _path;
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            Title = "InputGuard — Quay màn hình và ghi âm";
            _saving = false;
            _session = null;
            SetBusy(false);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closing.IsCancellationRequested && (_busy || _session != null))
        {
            e.Cancel = true;
            if (!_busy) _ = StopAsync("");
            return;
        }
        base.OnClosing(e);
    }

    public void StopAndClose()
    {
        _closing.Cancel();
        _timer.Stop();
        Hide();
        try
        {
            _pending.GetAwaiter().GetResult();
            if (!_saving) _session?.SaveAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) { Debug.WriteLine(ex.Message); }
        Close();
    }
}
