using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using InputGuard.App.Interop;
using InputGuard.Core.Productivity;

namespace InputGuard.App.UI;

public partial class MediaControlPopupWindow : Window
{
    private const double CornerRadiusDip = 24.0;

    private readonly GlobalMediaSessionService _mediaService;
    private readonly SystemVolumeBrightnessService _volBrightService;
    private readonly DispatcherTimer _timelineTimer;

    private bool _suppressVolumeEvent;
    private bool _suppressSeekEvent;
    private bool _isDraggingSeekSlider;
    private bool _timelineSupported;
    private TimeSpan _timelineStart = TimeSpan.Zero;
    private TimeSpan _timelineEnd = TimeSpan.Zero;

    public event Action? AudioOutputDeviceChanged;

    public MediaControlPopupWindow(
        GlobalMediaSessionService mediaService,
        SystemVolumeBrightnessService volBrightService)
    {
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
        _volBrightService = volBrightService ?? throw new ArgumentNullException(nameof(volBrightService));

        InitializeComponent();

        _timelineTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _timelineTimer.Tick += (_, _) => RefreshTimelineUi();

        Loaded += (_, _) => ApplyGlass();
        SizeChanged += (_, _) =>
        {
            PositionAtUpperCenter();
            ApplyGlass();
        };
        DpiChanged += (_, _) => ApplyGlass();
        ThemeManager.ThemeChanged += OnThemeChanged;
        MediaSeekSlider.LostMouseCapture += (_, _) => _isDraggingSeekSlider = false;

        Closed += (_, _) =>
        {
            _timelineTimer.Stop();
            ThemeManager.ThemeChanged -= OnThemeChanged;
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyGlass();
    }

    public void PresentPopup()
    {
        RefreshAllFromServices();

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

        if (!_timelineTimer.IsEnabled)
        {
            _timelineTimer.Start();
        }
    }

    public void DismissAnimated()
    {
        _timelineTimer.Stop();
        WindowMotionHelper.PlayDismissAndHide(this, PopupScale, durationMs: 115);
    }

    public void StopTimers()
    {
        _timelineTimer.Stop();
    }

    public void RefreshAllFromServices()
    {
        RefreshMediaSnapshot(_mediaService.CurrentSnapshot, _mediaService.CurrentAlbumArt);
        RefreshVolumeAndMic(_volBrightService.CurrentVolume, _volBrightService.CurrentMic);
        RefreshTimelineUi();
        RefreshAudioDevicesList();
    }

    public void RefreshMediaSnapshot(MediaPlaybackSnapshot snap, ImageSource? albumArt)
    {
        MediaPopupAlbumArt.Source = albumArt;

        if (snap.HasActiveSession)
        {
            MediaPopupSourceAppText.Text = $"🎵 {snap.SourceAppName}";
            MediaPopupStatusText.Text = snap.IsPlaying ? "● Đang phát" : "⏸ Tạm dừng";
            MediaPopupTrackTitle.Text = snap.Title;
            MediaPopupArtistText.Text = snap.Artist;
            MediaPopupPlayPauseBtn.Content = snap.IsPlaying ? "⏸" : "▶";
        }
        else
        {
            MediaPopupSourceAppText.Text = "🎵 Phương tiện";
            MediaPopupStatusText.Text = "Chưa có phiên phát";
            MediaPopupTrackTitle.Text = "Chưa có nội dung đang phát";
            MediaPopupArtistText.Text = "Mở nhạc hoặc video để điều khiển tại đây";
            MediaPopupPlayPauseBtn.Content = "▶";
        }
    }

    public void RefreshVolumeAndMic(VolumeStateSnapshot vol, MicStateSnapshot mic)
    {
        _suppressVolumeEvent = true;
        try
        {
            MediaPopupVolumeSlider.Value = vol.VolumePercent;
        }
        finally
        {
            _suppressVolumeEvent = false;
        }

        MediaPopupVolumeText.Text = vol.IsMuted ? "Tắt" : $"{vol.VolumePercent}%";
        MediaPopupMuteBtn.Content = vol.IsMuted || vol.VolumePercent == 0
            ? "🔇"
            : vol.VolumePercent < 45 ? "🔉" : "🔊";

        if (!mic.IsAvailable)
        {
            MediaPopupMicBtn.Content = "🎙️ --";
            MediaPopupMicBtn.IsEnabled = false;
        }
        else
        {
            MediaPopupMicBtn.IsEnabled = true;
            MediaPopupMicBtn.Content = mic.IsMuted ? "🎙️ Tắt" : "🎙️ Bật";
            MediaPopupMicBtn.SetResourceReference(
                FrameworkElement.StyleProperty,
                mic.IsMuted ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        }
    }

    private void RefreshTimelineUi()
    {
        if (_isDraggingSeekSlider)
        {
            return;
        }

        MediaTimelineSnapshot tl = _mediaService.ReadCurrentTimeline();
        _timelineSupported = tl.IsSupported;
        _timelineStart = tl.StartTime;
        _timelineEnd = tl.EndTime;

        if (!tl.IsSupported)
        {
            MediaSeekSlider.IsEnabled = false;
            MediaPopupRewind10Btn.IsEnabled = false;
            MediaPopupForward10Btn.IsEnabled = false;
            _suppressSeekEvent = true;
            try
            {
                MediaSeekSlider.Minimum = 0;
                MediaSeekSlider.Maximum = 100;
                MediaSeekSlider.Value = 0;
            }
            finally
            {
                _suppressSeekEvent = false;
            }

            MediaElapsedText.Text = "00:00";
            MediaDurationText.Text = "--:--";
            return;
        }

        TimeSpan effectivePos = tl.Position;
        if (_mediaService.CurrentSnapshot.IsPlaying)
        {
            TimeSpan elapsed = DateTimeOffset.UtcNow - tl.LastUpdatedUtc;
            if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(4))
            {
                effectivePos += elapsed;
            }
        }

        if (effectivePos < tl.StartTime) effectivePos = tl.StartTime;
        if (effectivePos > tl.EndTime) effectivePos = tl.EndTime;

        double totalSec = Math.Max(1.0, (tl.EndTime - tl.StartTime).TotalSeconds);
        double posSec = Math.Clamp((effectivePos - tl.StartTime).TotalSeconds, 0.0, totalSec);

        MediaSeekSlider.IsEnabled = true;
        MediaPopupRewind10Btn.IsEnabled = true;
        MediaPopupForward10Btn.IsEnabled = true;

        _suppressSeekEvent = true;
        try
        {
            MediaSeekSlider.Minimum = 0;
            MediaSeekSlider.Maximum = totalSec;
            MediaSeekSlider.Value = posSec;
        }
        finally
        {
            _suppressSeekEvent = false;
        }

        MediaElapsedText.Text = FormatDuration(effectivePos - tl.StartTime);
        MediaDurationText.Text = FormatDuration(tl.EndTime - tl.StartTime);
    }

    private void RefreshAudioDevicesList()
    {
        AudioOutputDevicesHost.Children.Clear();
        IReadOnlyList<AudioOutputEndpointInfo> endpoints = _volBrightService.GetPlaybackEndpoints();

        if (endpoints.Count == 0)
        {
            var emptyText = new TextBlock
            {
                Text = "Không tìm thấy thiết bị phát âm thanh đang hoạt động.",
                FontSize = 11.5,
                Margin = new Thickness(4)
            };
            emptyText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            AudioOutputDevicesHost.Children.Add(emptyText);
            return;
        }

        for (int i = 0; i < endpoints.Count; i++)
        {
            AudioOutputEndpointInfo dev = endpoints[i];
            var btn = new System.Windows.Controls.Button
            {
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, i == endpoints.Count - 1 ? 0 : 5),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = dev.FriendlyName
            };
            btn.SetResourceReference(
                FrameworkElement.StyleProperty,
                dev.IsDefault ? "PrimaryButtonStyle" : "SecondaryButtonStyle");

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBlock = new TextBlock
            {
                Text = dev.IsDefault ? $"🔊 {dev.FriendlyName}" : $"🎧 {dev.FriendlyName}",
                FontSize = 11.8,
                FontWeight = dev.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            nameBlock.SetResourceReference(
                TextBlock.ForegroundProperty,
                dev.IsDefault ? "OnAccentTextBrush" : "TextPrimaryBrush");
            Grid.SetColumn(nameBlock, 0);
            row.Children.Add(nameBlock);

            if (dev.IsDefault)
            {
                var activeLabel = new TextBlock
                {
                    Text = "✓ Đang dùng",
                    FontSize = 10.6,
                    FontWeight = FontWeights.Bold,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                activeLabel.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentTextBrush");
                Grid.SetColumn(activeLabel, 1);
                row.Children.Add(activeLabel);
            }

            btn.Content = row;
            string deviceId = dev.DeviceId;
            btn.Click += (_, _) =>
            {
                if (_volBrightService.SetDefaultPlaybackEndpoint(deviceId))
                {
                    RefreshVolumeAndMic(_volBrightService.CurrentVolume, _volBrightService.CurrentMic);
                    RefreshAudioDevicesList();
                    AudioOutputDeviceChanged?.Invoke();
                }
            };

            AudioOutputDevicesHost.Children.Add(btn);
        }
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void OnThemeChanged()
    {
        if (IsLoaded)
        {
            ApplyGlass();
            RefreshAudioDevicesList();
        }
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e) => DismissAnimated();

    private void OnSeekSliderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_timelineSupported)
        {
            _isDraggingSeekSlider = true;
        }
    }

    private async void OnSeekSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSeekSlider || !_timelineSupported)
        {
            _isDraggingSeekSlider = false;
            return;
        }

        _isDraggingSeekSlider = false;
        TimeSpan target = _timelineStart + TimeSpan.FromSeconds(MediaSeekSlider.Value);
        if (target > _timelineEnd) target = _timelineEnd;
        await _mediaService.SeekToPositionAsync(target);
        RefreshTimelineUi();
    }

    private void OnSeekSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSeekEvent || !_isDraggingSeekSlider || !_timelineSupported)
        {
            return;
        }

        MediaElapsedText.Text = FormatDuration(TimeSpan.FromSeconds(e.NewValue));
    }

    private async void OnPrevClick(object sender, RoutedEventArgs e)
    {
        await _mediaService.SkipPreviousAsync();
        RefreshTimelineUi();
    }

    private async void OnRewind10Click(object sender, RoutedEventArgs e)
    {
        await _mediaService.SeekByOffsetAsync(TimeSpan.FromSeconds(-10));
        RefreshTimelineUi();
    }

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        await _mediaService.TogglePlayPauseAsync();
        RefreshTimelineUi();
    }

    private async void OnForward10Click(object sender, RoutedEventArgs e)
    {
        await _mediaService.SeekByOffsetAsync(TimeSpan.FromSeconds(+10));
        RefreshTimelineUi();
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        await _mediaService.SkipNextAsync();
        RefreshTimelineUi();
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        _volBrightService.ToggleMute(triggerHud: false);
        RefreshVolumeAndMic(_volBrightService.CurrentVolume, _volBrightService.CurrentMic);
    }

    private void OnVolumeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || !IsInitialized || MediaPopupVolumeText is null)
        {
            return;
        }

        int pct = (int)Math.Round(e.NewValue);
        _volBrightService.SetVolumePercent(pct, raiseHudIfExternal: false);
        MediaPopupVolumeText.Text = $"{pct}%";
        MediaPopupMuteBtn.Content = pct == 0 ? "🔇" : pct < 45 ? "🔉" : "🔊";
    }

    private void OnMicMuteClick(object sender, RoutedEventArgs e)
    {
        _volBrightService.ToggleMicMute();
        RefreshVolumeAndMic(_volBrightService.CurrentVolume, _volBrightService.CurrentMic);
    }

    private void OnRefreshAudioDevicesClick(object sender, RoutedEventArgs e)
    {
        RefreshAudioDevicesList();
    }

    private async void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DismissAnimated();
        }
        else if (e.Key == Key.Space && e.OriginalSource is not System.Windows.Controls.Primitives.ButtonBase)
        {
            e.Handled = true;
            await _mediaService.TogglePlayPauseAsync();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible)
        {
            _timelineTimer.Stop();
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
