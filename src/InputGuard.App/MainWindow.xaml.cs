using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using InputGuard.App.Interop;
using InputGuard.App.Services;
using InputGuard.App.UI;
using InputGuard.Core.Auth;
using InputGuard.Core.Configuration;
using InputGuard.Core.Input;
using InputGuard.Core.Productivity;
using InputGuard.Core.Runtime;

namespace InputGuard.App;

public partial class MainWindow : Window
{
    private enum HotkeySlot
    {
        Unlock,
        Palette,
        Clipboard,
        Ocr,
        Color,
        PinTop,
        Annotate,
        Privacy,
        SnapLeft,
        SnapRight,
        SnapCenter,
        MicMute
    }

    private enum MainNavTab
    {
        Security = 0,
        Productivity = 1,
        Appearance = 2
    }

    private static readonly SolidColorBrush InactiveNavTabBg = CreateFrozenBrush(0x00, 0x00, 0x00, 0x00);

    private readonly LockCoordinator _coordinator;
    private readonly IWindowsCredentialVerifier _windowsVerifier;
    private readonly IFingerprintSensorService _fingerprintService;
    private readonly RawInputDeviceTracker _rawDeviceTracker;
    private ProductivityHubCoordinator? _productivityHub;

    private readonly Dictionary<HotkeySlot, HotkeyChord> _slotChords = new();
    private readonly Dictionary<AppThemePreset, Border> _themeCardBorders = new();
    private readonly Dictionary<AccentColorChoice, Border> _accentChipBorders = new();
    private readonly Dictionary<IslandIconPack, Border> _iconCardBorders = new();
    private readonly Dictionary<DesktopWidgetPreset, Border> _widgetStyleBorders = new();
    private readonly List<(string DeviceName, System.Windows.Controls.CheckBox Box)> _islandMonitorCheckboxes = new();

    private AppearanceConfig _draftAppearance = AppearanceConfig.CreateDefault();
    private bool _appearanceGalleriesBuilt;
    private HotkeySlot? _recordingSlot;
    private bool _allowExplicitExit;
    private bool _shownMinimizeBalloonOnce;
    private bool _isLoadingUi;
    private bool _hasEnrolledFingerprint;
    private string _currentQrPairingUrl = string.Empty;
    private string? _draftBotApiToken;
    private bool _showBotTokenPlaintext;

    public MainWindow(
        LockCoordinator coordinator,
        IWindowsCredentialVerifier windowsVerifier,
        IFingerprintSensorService fingerprintService,
        RawInputDeviceTracker rawDeviceTracker)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _windowsVerifier = windowsVerifier ?? throw new ArgumentNullException(nameof(windowsVerifier));
        _fingerprintService = fingerprintService ?? throw new ArgumentNullException(nameof(fingerprintService));
        _rawDeviceTracker = rawDeviceTracker ?? throw new ArgumentNullException(nameof(rawDeviceTracker));

        SetDefaultSlotChords();
        _isLoadingUi = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _isLoadingUi = false;
        }

        BuildAppearanceGalleriesOnce();
        SwitchMainTab(MainNavTab.Security);

        SourceInitialized += (_, _) => LiquidGlassHelper.SyncWindowCaptionTheme(this, ThemeManager.CurrentTheme);
        ThemeManager.ThemeChanged += OnGlobalThemeChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Closed += (_, _) =>
        {
            ThemeManager.ThemeChanged -= OnGlobalThemeChanged;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        };

        Loaded += OnLoaded;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                LiquidGlassHelper.SyncWindowCaptionTheme(this, ThemeManager.CurrentTheme);
                PlayDashboardEntranceAnimation();
                RefreshConnectedDevicesBadge();
                RefreshRemoteQrSection();
                RefreshBotApiSection();
            }
            else
            {
                // Revert any unsaved live theme preview back to persisted config when closing dashboard
                _productivityHub?.SyncWithAppState(isInitialLaunch: false);
            }
        };
    }

    private void OnGlobalThemeChanged()
    {
        LiquidGlassHelper.SyncWindowCaptionTheme(this, ThemeManager.CurrentTheme);
        RefreshNavTabBrushes();
    }

    public event Action? ExplicitExitRequested;
    public event Action? MinimizedToTrayNotificationRequested;
    public event Action<bool>? HotkeyRecordingStateChanged;

    public void AttachProductivityHub(ProductivityHubCoordinator hub)
    {
        _productivityHub = hub ?? throw new ArgumentNullException(nameof(hub));
        _productivityHub.RemoteServer.StatusChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible)
            {
                RefreshRemoteQrSection();
            }
        });
        _productivityHub.BotApiServer.StatusChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible)
            {
                RefreshBotApiSection();
            }
        });
    }

    public void PrepareForExplicitExit()
    {
        _allowExplicitExit = true;
    }

    private void SetDefaultSlotChords()
    {
        var defProd = ProductivityConfig.CreateDefault();
        _slotChords[HotkeySlot.Unlock] = HotkeyChord.Default;
        _slotChords[HotkeySlot.Palette] = defProd.CommandPaletteHotkey;
        _slotChords[HotkeySlot.Clipboard] = defProd.ClipboardHubHotkey;
        _slotChords[HotkeySlot.Ocr] = defProd.ScreenOcrHotkey;
        _slotChords[HotkeySlot.Color] = defProd.ColorPickerHotkey;
        _slotChords[HotkeySlot.PinTop] = defProd.PinWindowTopmostHotkey;
        _slotChords[HotkeySlot.Annotate] = defProd.ScreenshotAnnotateHotkey;
        _slotChords[HotkeySlot.Privacy] = defProd.PrivacyCurtainHotkey;
        _slotChords[HotkeySlot.SnapLeft] = defProd.SnapLeftHotkey;
        _slotChords[HotkeySlot.SnapRight] = defProd.SnapRightHotkey;
        _slotChords[HotkeySlot.SnapCenter] = defProd.SnapCenterHotkey;
        _slotChords[HotkeySlot.MicMute] = defProd.MicMuteHotkey;
    }

    private void SwitchMainTab(MainNavTab tab)
    {
        SecurityTabPanel.Visibility = tab == MainNavTab.Security ? Visibility.Visible : Visibility.Collapsed;
        ProductivityTabPanel.Visibility = tab == MainNavTab.Productivity ? Visibility.Visible : Visibility.Collapsed;
        AppearanceTabPanel.Visibility = tab == MainNavTab.Appearance ? Visibility.Visible : Visibility.Collapsed;

        RefreshNavTabBrushes();

        if (tab == MainNavTab.Productivity)
        {
            RefreshRemoteQrSection();
        }

        if (IsVisible)
        {
            UIElement activePanel = tab switch
            {
                MainNavTab.Productivity => ProductivityTabPanel,
                MainNavTab.Appearance => AppearanceTabPanel,
                _ => SecurityTabPanel
            };
            activePanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(165))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    private void RefreshNavTabBrushes()
    {
        MainNavTab activeTab = AppearanceTabPanel.Visibility == Visibility.Visible ? MainNavTab.Appearance
            : ProductivityTabPanel.Visibility == Visibility.Visible ? MainNavTab.Productivity
            : MainNavTab.Security;

        ApplyNavButtonState(NavSecurityTabButton, activeTab == MainNavTab.Security);
        ApplyNavButtonState(NavProductivityTabButton, activeTab == MainNavTab.Productivity);
        ApplyNavButtonState(NavAppearanceTabButton, activeTab == MainNavTab.Appearance);
    }

    private static void ApplyNavButtonState(System.Windows.Controls.Button btn, bool isActive)
    {
        if (isActive)
        {
            btn.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "PrimaryButtonGradientBrush");
            btn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "OnAccentTextBrush");
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.Background = InactiveNavTabBg;
            btn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "TextPrimaryBrush");
            btn.FontWeight = FontWeights.Medium;
        }
    }

    private void OnSelectSecurityTabClick(object sender, RoutedEventArgs e) => SwitchMainTab(MainNavTab.Security);

    private void OnSelectProductivityTabClick(object sender, RoutedEventArgs e) => SwitchMainTab(MainNavTab.Productivity);

    private void OnSelectAppearanceTabClick(object sender, RoutedEventArgs e) => SwitchMainTab(MainNavTab.Appearance);

    public void LoadFromCoordinator()
    {
        _isLoadingUi = true;
        try
        {
            AppConfig cfg = _coordinator.CurrentConfig;
            ProductivityConfig prod = cfg.Productivity;

            _slotChords[HotkeySlot.Unlock] = cfg.UnlockHotkey;
            _slotChords[HotkeySlot.Palette] = prod.CommandPaletteHotkey;
            _slotChords[HotkeySlot.Clipboard] = prod.ClipboardHubHotkey;
            _slotChords[HotkeySlot.Ocr] = prod.ScreenOcrHotkey;
            _slotChords[HotkeySlot.Color] = prod.ColorPickerHotkey;
            _slotChords[HotkeySlot.PinTop] = prod.PinWindowTopmostHotkey;
            _slotChords[HotkeySlot.Annotate] = prod.ScreenshotAnnotateHotkey;
            _slotChords[HotkeySlot.Privacy] = prod.PrivacyCurtainHotkey;
            _slotChords[HotkeySlot.SnapLeft] = prod.SnapLeftHotkey;
            _slotChords[HotkeySlot.SnapRight] = prod.SnapRightHotkey;
            _slotChords[HotkeySlot.SnapCenter] = prod.SnapCenterHotkey;
            _slotChords[HotkeySlot.MicMute] = prod.MicMuteHotkey;

            EnableWindowsAuthCheck.IsChecked = cfg.EnableWindowsAuth;
            EnableAppPasswordCheck.IsChecked = cfg.EnableAppPassword;

            Pin4DigitsRadio.IsChecked = cfg.AppPinKind == AppCredentialKind.Pin4Digits;
            Pin6DigitsRadio.IsChecked = cfg.AppPinKind == AppCredentialKind.Pin6Digits;
            PinComplexRadio.IsChecked = cfg.AppPinKind == AppCredentialKind.AlphanumericSymbols;

            ApplyRulesToCheckboxes(cfg.LockTargets);

            ShowLockHudCheck.IsChecked = cfg.ShowLockHud;
            AutoHideLockNoticeCheck.IsChecked = cfg.AutoHideLockNotice;
            AutoHideLockNoticeCheck.IsEnabled = cfg.ShowLockHud;
            EnableBlindQuickUnlockCheck.IsChecked = cfg.EnableBlindQuickUnlock;
            ShowVirtualKeyboardCheck.IsChecked = cfg.ShowVirtualKeyboardByDefault;
            HideFromSystemTrayCheck.IsChecked = cfg.HideFromSystemTray;
            RequireAuthOnExitCheck.IsChecked = cfg.RequireAuthOnExitAndSettings;

            AllowVolumeKeysCheck.IsChecked = cfg.AllowVolumeKeys;
            AllowMediaKeysCheck.IsChecked = cfg.AllowMediaKeys;
            SuppressMouseHoverCheck.IsChecked = cfg.SuppressMouseHover;
            BlockSoftShutdownCheck.IsChecked = cfg.BlockSoftShutdown;
            PersistAcrossRebootCheck.IsChecked = cfg.PersistAcrossReboot;
            StartInTrayCheck.IsChecked = cfg.StartInTrayWithWindows;

            ModeAutoRadio.IsChecked = cfg.PreferredUnlockMode == UnlockInputMode.Auto;
            ModeKeyboardRadio.IsChecked = cfg.PreferredUnlockMode == UnlockInputMode.Keyboard;
            ModeFingerprintRadio.IsChecked = cfg.PreferredUnlockMode == UnlockInputMode.Fingerprint;

            // Productivity & Dynamic Island controls
            DynamicIslandConfig island = prod.Island;
            EnableDynamicIslandCheck.IsChecked = island.EnableDynamicIsland;
            RebuildIslandMonitorCheckboxes(island);
            IslandCompactPillRadio.IsChecked = island.IdleMode == DynamicIslandIdleMode.CompactPill;
            IslandAutoHideRadio.IsChecked = island.IdleMode == DynamicIslandIdleMode.AutoHideWhenIdle;
            IslandShowMediaCheck.IsChecked = island.ShowMediaPlayer;
            IslandOverrideOsdCheck.IsChecked = island.OverrideVolumeAndBrightnessOsd;
            IslandInterceptNotifCheck.IsChecked = island.InterceptSystemNotifications;
            IslandAutoHideFullscreenCheck.IsChecked = island.AutoHideInFullscreen;

            EnableProductivityShortcutsCheck.IsChecked = prod.EnableProductivityShortcuts;
            EnableClipboardHistoryCheck.IsChecked = prod.EnableClipboardHistory;
            EnableSnippetAutoExpandCheck.IsChecked = prod.EnableSnippetAutoExpand;
            KeepSystemAwakeCheck.IsChecked = prod.KeepSystemAwake;
            ShowBatteryNetAlertsCheck.IsChecked = prod.ShowBatteryAndNetworkAlerts;
            MuteDuringPrivacyCheck.IsChecked = prod.MuteAudioDuringPrivacyCurtain;
            EnableNightWarmFilterCheck.IsChecked = prod.EnableNightWarmFilter;
            AutoScheduleNightFilterCheck.IsChecked = prod.AutoScheduleNightFilter;
            AutoLockIdleMinutesBox.Text = prod.AutoLockIdleMinutes.ToString(CultureInfo.InvariantCulture);
            NightWarmStrengthBox.Text = prod.NightWarmStrengthPercent.ToString(CultureInfo.InvariantCulture);
            EnableLanRemoteCheck.IsChecked = prod.EnableLanRemote;
            LanRemotePortBox.Text = prod.LanRemotePort.ToString(CultureInfo.InvariantCulture);

            BotApiConfig botApi = cfg.BotApi ?? BotApiConfig.CreateDefault();
            EnableBotApiCheck.IsChecked = botApi.Enabled;
            BotApiLoopbackOnlyCheck.IsChecked = botApi.LoopbackOnly;
            BotApiPortBox.Text = botApi.Port.ToString(CultureInfo.InvariantCulture);
            _draftBotApiToken = botApi.ApiToken;
            _showBotTokenPlaintext = false;
            MaxClipboardItemsBox.Text = prod.MaxClipboardItems.ToString(CultureInfo.InvariantCulture);
            PomodoroMinutesBox.Text = prod.PomodoroFocusMinutes.ToString(CultureInfo.InvariantCulture);
            TimerSnoozeMinutesBox.Text = prod.TimerAlarmSnoozeMinutes.ToString(CultureInfo.InvariantCulture);

            // Appearance, Themes, Icon Packs & Widgets
            AppearanceConfig app = cfg.Appearance.Normalize();
            _draftAppearance = app;
            IslandModeBrandRadio.IsChecked = app.IslandWidgetMode == IslandIdleWidgetMode.BrandLabel;
            IslandModeClockRadio.IsChecked = app.IslandWidgetMode == IslandIdleWidgetMode.DigitalClock;
            IslandModeClockBatRadio.IsChecked = app.IslandWidgetMode == IslandIdleWidgetMode.ClockAndBattery;
            IslandModeCpuRamRadio.IsChecked = app.IslandWidgetMode == IslandIdleWidgetMode.SystemCpuRam;
            IslandModeMottoRadio.IsChecked = app.IslandWidgetMode == IslandIdleWidgetMode.CustomMotto;
            CustomMottoBox.Text = app.CustomIslandMotto;
            EnablePopupTransparencyCheck.IsChecked = app.EnablePopupTransparency;
            PopupOpacitySlider.Value = app.PopupOpacityPercent;
            PopupOpacityLabel.Text = $"{app.PopupOpacityPercent}%";
            PopupOpacitySliderRow.IsEnabled = app.EnablePopupTransparency;
            PopupOpacitySliderRow.Opacity = app.EnablePopupTransparency ? 1.0 : 0.45;
            EnableDesktopWidgetCheck.IsChecked = app.EnableDesktopWidget;
            WidgetClickThroughCheck.IsChecked = app.DesktopWidgetClickThrough;
            WidgetOpacitySlider.Value = app.DesktopWidgetOpacityPercent;
            WidgetOpacityLabel.Text = $"{app.DesktopWidgetOpacityPercent}%";
            UpdateAppearanceSelectionHighlights();

            PopulateLanIpComboBox();

            NewAppPasswordBox.Clear();
            ConfirmAppPasswordBox.Clear();

            UpdateAllHotkeyLabels();
            UpdatePinKindHints();
            UpdateAppPasswordUiState(cfg.AppPasswordHash is not null && cfg.AppPasswordHash.IsStructurallyValid());
            UpdateZonesPanelEnabledState();
            UpdateRecoverySummaryText();
            RefreshRemoteQrSection();
            RefreshBotApiSection();
            RefreshInstalledOcrPacksBadge();

            HotkeyChord unlockKey = _slotChords[HotkeySlot.Unlock];
            HeaderSummaryText.Text =
                $"Khóa nhanh: {unlockKey.ToDisplayString()} • Thanh lệnh: {prod.CommandPaletteHotkey.ToDisplayString()} • Mở Cài đặt: {unlockKey.GetCompanionSettingsChord().ToDisplayString()}";

            if (!string.IsNullOrWhiteSpace(_coordinator.StartupDiagnosticWarning))
            {
                ShowBanner(_coordinator.StartupDiagnosticWarning, BannerKind.Warning);
            }
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    private void PopulateLanIpComboBox()
    {
        var ips = LanRemoteServerService.GetLocalLanIpv4Addresses();
        string? prev = LanIpComboBox.SelectedItem as string;
        LanIpComboBox.ItemsSource = ips;
        LanIpComboBox.SelectedItem = prev is not null && ips.Contains(prev) ? prev : ips[0];
    }

    private sealed record OcrLangOption(string Tag, string Label)
    {
        public override string ToString() => Label;
    }

    private void RefreshInstalledOcrPacksBadge()
    {
        if (_productivityHub is null)
        {
            return;
        }

        var allLangs = _productivityHub.OcrService.GetAllAvailableLanguages();
        bool hasViAddon = _productivityHub.OcrService.Addons.IsLanguagePackInstalled("vie");
        bool hasMultiAddon = _productivityHub.OcrService.Addons.IsLanguagePackInstalled("vie+chi_sim");

        var comboOptions = new List<OcrLangOption>
        {
            new("auto", "✨ Tự động thông minh (Đơn ngữ + Tự ghép Đa ngữ khi cùng câu)")
        };

        foreach (var l in allLangs)
        {
            string label = l.LanguageTag.Contains('+', StringComparison.Ordinal)
                ? l.DisplayName
                : $"{l.DisplayName} ({l.LanguageTag})";
            comboOptions.Add(new OcrLangOption(l.LanguageTag, label));
        }

        string currentPref = _coordinator.CurrentConfig.Productivity.PreferredOcrLanguageTag;
        PreferredOcrLangCombo.ItemsSource = comboOptions;
        PreferredOcrLangCombo.SelectedItem = comboOptions.FirstOrDefault(o =>
            string.Equals(o.Tag, currentPref, StringComparison.OrdinalIgnoreCase)) ?? comboOptions[0];

        DownloadVietOcrButton.Content = hasViAddon
            ? "✓ Đã cài Tiếng Việt (Tải lại)"
            : "📥 Tải gói Tiếng Việt Offline (~6 MB)";
        DownloadVietOcrButton.IsEnabled = true;

        DownloadMultiLangOcrButton.Content = hasMultiAddon
            ? "✓ Đã kích hoạt Đa ngữ 1 câu (Việt + Trung)"
            : "🌐 Tải gói Đa ngữ cùng 1 câu (Việt + Trung ~8 MB)";
        DownloadMultiLangOcrButton.IsEnabled = true;

        if (allLangs.Count == 0)
        {
            InstalledOcrPacksText.Text = "⚠ Máy chưa có gói OCR nào. Bấm nút tải gói Tiếng Việt hoặc Đa ngữ bên dưới để kích hoạt ngay.";
            return;
        }

        string joined = string.Join(", ", allLangs.Select(l => l.DisplayName));
        string hint = hasMultiAddon
            ? "\n✨ Đã sẵn sàng nhận diện cả câu pha trộn Tiếng Việt + Tiếng Trung + Tiếng Anh trong cùng 1 dòng!"
            : hasViAddon
                ? "\n💡 Mẹo: Bấm '🌐 Tải gói Đa ngữ' nếu bạn hay đọc các câu có cả Tiếng Việt + Tiếng Trung nằm chung trong 1 dòng."
                : "\n💡 Lưu ý: Windows Settings không có gói OCR Tiếng Việt — hãy bấm nút tải gói Tiếng Việt / Đa ngữ ngay bên dưới!";
        InstalledOcrPacksText.Text = $"✓ Các gói OCR sẵn sàng: {joined}{hint}";
    }

    private void OnDownloadVietnameseOcrClick(object sender, RoutedEventArgs e) =>
        _ = RunOcrPackDownloadAsync(
            loadingText: "⏳ Đang tải Tiếng Việt...",
            downloadFn: progress => _productivityHub!.DownloadVietnameseOcrPackAsync(progress));

    private void OnDownloadMultiLangOcrClick(object sender, RoutedEventArgs e) =>
        _ = RunOcrPackDownloadAsync(
            loadingText: "⏳ Đang tải Đa ngữ...",
            downloadFn: progress => _productivityHub!.DownloadMultiLangOcrBundleAsync(progress));

    private async Task RunOcrPackDownloadAsync(
        string loadingText,
        Func<Action<string>, Task<(bool Success, string Message)>> downloadFn)
    {
        if (_productivityHub is null) return;

        DownloadVietOcrButton.IsEnabled = false;
        DownloadMultiLangOcrButton.IsEnabled = false;
        DownloadMultiLangOcrButton.Content = loadingText;
        try
        {
            var (ok, msg) = await downloadFn(progress => Dispatcher.BeginInvoke(() => InstalledOcrPacksText.Text = $"⏳ {progress}"));
            RefreshInstalledOcrPacksBadge();
            ShowBanner(msg, ok ? BannerKind.Success : BannerKind.Error);
        }
        catch (Exception ex)
        {
            RefreshInstalledOcrPacksBadge();
            ShowBanner($"Lỗi khi tải gói OCR: {ex.Message}", BannerKind.Error);
        }
    }

    private void RefreshRemoteQrSection()
    {
        if (_productivityHub is null || LanRemoteDetailsPanel is null)
        {
            return;
        }

        bool enabledUi = EnableLanRemoteCheck.IsChecked == true;
        LanRemoteDetailsPanel.Opacity = enabledUi ? 1.0 : 0.55;

        var server = _productivityHub.RemoteServer;
        string selectedIp = (LanIpComboBox.SelectedItem as string) ?? LanRemoteServerService.GetLocalLanIpv4Addresses()[0];

        if (server.IsRunning)
        {
            _currentQrPairingUrl = server.BuildPairingUrl(selectedIp);
            RemoteServerLiveBadge.Text = $"● Đang hoạt động tại cổng {server.BoundPort} • {server.SessionGate.ActiveSessionCount} thiết bị đang kết nối";
            RemoteServerLiveBadge.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));
        }
        else
        {
            int previewPort = int.TryParse(LanRemotePortBox.Text, out int p) && p is >= 1024 and <= 65535
                ? p
                : ProductivityConfig.DefaultLanRemotePort;
            string secret = server.SessionGate.GetOrRefreshPairingSecret();
            _currentQrPairingUrl = $"http://{selectedIp}:{previewPort}/?pair={secret}";
            RemoteServerLiveBadge.Text = enabledUi
                ? "Nhấn 'Lưu cài đặt' bên dưới để khởi chạy máy chủ Phone Web Remote"
                : "Đang tắt (Bật công tắc phía trên và nhấn 'Lưu cài đặt' để sử dụng)";
            RemoteServerLiveBadge.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8));
        }

        RemoteUrlDisplay.Text = $"Địa chỉ truy cập: http://{selectedIp}:{(server.IsRunning ? server.BoundPort : ProductivityConfig.DefaultLanRemotePort)}/";
        DashboardQrImage.Source = QrCodeRenderer.CreateDrawingImage(_currentQrPairingUrl);
    }

    private void OnLanRemoteToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        RefreshRemoteQrSection();
    }

    private void OnLanIpSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        RefreshRemoteQrSection();
    }

    private async void OnCopyRemoteUrlClick(object sender, RoutedEventArgs e)
    {
        if (_productivityHub is null || string.IsNullOrEmpty(_currentQrPairingUrl)) return;
        try
        {
            System.Windows.Clipboard.SetDataObject(_currentQrPairingUrl, copy: true);
            ShowBanner("Đã sao chép đường dẫn ghép nối Phone Web Remote vào Clipboard.", BannerKind.Success);
        }
        catch
        {
            ShowBanner("Không thể truy cập Clipboard lúc này.", BannerKind.Warning);
        }
        await Task.CompletedTask;
    }

    private void OnRotateQrSecretClick(object sender, RoutedEventArgs e)
    {
        _productivityHub?.RemoteServer.SessionGate.RotatePairingSecret();
        RefreshRemoteQrSection();
        ShowBanner("Đã tạo mã QR ghép nối mới.", BannerKind.Info);
    }

    private void OnRevokeRemoteSessionsClick(object sender, RoutedEventArgs e)
    {
        _productivityHub?.RemoteServer.SessionGate.RevokeAllSessions();
        RefreshRemoteQrSection();
        ShowBanner("Đã ngắt toàn bộ phiên kết nối điện thoại trước đó và làm mới mã QR.", BannerKind.Success);
    }

    private void RefreshBotApiSection()
    {
        if (BotApiDetailsPanel is null)
        {
            return;
        }

        bool enabledUi = EnableBotApiCheck.IsChecked == true;
        bool loopbackOnlyUi = BotApiLoopbackOnlyCheck.IsChecked != false;
        BotApiDetailsPanel.Opacity = enabledUi ? 1.0 : 0.55;

        if (string.IsNullOrWhiteSpace(_draftBotApiToken))
        {
            BotApiTokenBox.Text = "(Chưa có — nhấn 'Tạo Token mới' hoặc bật API)";
        }
        else if (_showBotTokenPlaintext)
        {
            BotApiTokenBox.Text = _draftBotApiToken;
        }
        else
        {
            BotApiTokenBox.Text = $"{_draftBotApiToken[..Math.Min(10, _draftBotApiToken.Length)]}••••••••••••••••••••{_draftBotApiToken[^Math.Min(4, _draftBotApiToken.Length)..]}";
        }

        ToggleBotTokenButton.Content = _showBotTokenPlaintext ? "Ẩn Token" : "Hiện Token";

        int previewPort = int.TryParse(BotApiPortBox.Text, out int parsedPort) && parsedPort is >= 1024 and <= 65535
            ? parsedPort
            : BotApiConfig.DefaultPort;

        var botServer = _productivityHub?.BotApiServer;
        if (botServer is { IsRunning: true })
        {
            string scope = botServer.BoundLoopbackOnly ? "127.0.0.1 (Chỉ nội bộ máy)" : "0.0.0.0 (Máy + LAN nội bộ)";
            BotApiStatusBadge.Text = $"● Bot API đang chạy tại {scope} : cổng {botServer.BoundPort}";
            BotApiStatusBadge.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));
        }
        else
        {
            BotApiStatusBadge.Text = enabledUi
                ? "Nhấn 'Lưu cài đặt' bên dưới để khởi chạy Bot Control API"
                : "Đang tắt (Bật công tắc phía trên và nhấn 'Lưu cài đặt' để kích hoạt)";
            BotApiStatusBadge.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8));
        }

        string hostHint = loopbackOnlyUi
            ? "127.0.0.1"
            : ((LanIpComboBox.SelectedItem as string) ?? LanRemoteServerService.GetLocalLanIpv4Addresses()[0]);
        int displayPort = botServer is { IsRunning: true } ? botServer.BoundPort : previewPort;
        BotApiEndpointDisplay.Text =
            $"Endpoints: GET http://{hostHint}:{displayPort}/api/bot/status  |  POST /api/bot/lock  |  POST /api/bot/unlock";
    }

    private void OnBotApiToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi)
        {
            return;
        }

        if (EnableBotApiCheck.IsChecked == true && string.IsNullOrWhiteSpace(_draftBotApiToken))
        {
            _draftBotApiToken = BotApiConfig.GenerateSecureToken();
        }

        RefreshBotApiSection();
    }

    private void OnToggleShowBotTokenClick(object sender, RoutedEventArgs e)
    {
        _showBotTokenPlaintext = !_showBotTokenPlaintext;
        RefreshBotApiSection();
    }

    private void OnRegenerateBotTokenClick(object sender, RoutedEventArgs e)
    {
        _draftBotApiToken = BotApiConfig.GenerateSecureToken();
        _showBotTokenPlaintext = true;
        RefreshBotApiSection();
        ShowBanner("Đã tạo Token Bot API mới. Nhấn 'Lưu cài đặt' để áp dụng ngay.", BannerKind.Info);
    }

    private void OnCopyBotTokenClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_draftBotApiToken))
        {
            ShowBanner("Chưa có Token Bot API để sao chép.", BannerKind.Warning);
            return;
        }

        try
        {
            System.Windows.Clipboard.SetDataObject(_draftBotApiToken, copy: true);
            ShowBanner("Đã chép Token Bot API vào Clipboard.", BannerKind.Success);
        }
        catch
        {
            ShowBanner("Không thể truy cập Clipboard lúc này.", BannerKind.Warning);
        }
    }

    private void OnCopyBotExampleClick(object sender, RoutedEventArgs e)
    {
        int port = _productivityHub?.BotApiServer is { IsRunning: true } srv
            ? srv.BoundPort
            : (int.TryParse(BotApiPortBox.Text, out int p) && p is >= 1024 and <= 65535 ? p : BotApiConfig.DefaultPort);

        string token = string.IsNullOrWhiteSpace(_draftBotApiToken) ? "<YOUR_BOT_TOKEN>" : _draftBotApiToken;
        string host = BotApiLoopbackOnlyCheck.IsChecked != false
            ? "127.0.0.1"
            : ((LanIpComboBox.SelectedItem as string) ?? LanRemoteServerService.GetLocalLanIpv4Addresses()[0]);

        string snippet =
            $"# Trạng thái:\r\ncurl.exe -H \"Authorization: Bearer {token}\" http://{host}:{port}/api/bot/status\r\n\r\n" +
            $"# Khóa ngay:\r\ncurl.exe -X POST -H \"Authorization: Bearer {token}\" http://{host}:{port}/api/bot/lock\r\n\r\n" +
            $"# Mở khóa ngay:\r\ncurl.exe -X POST -H \"Authorization: Bearer {token}\" http://{host}:{port}/api/bot/unlock";

        try
        {
            System.Windows.Clipboard.SetDataObject(snippet, copy: true);
            ShowBanner("Đã chép câu lệnh gọi Bot API (status / lock / unlock) vào Clipboard.", BannerKind.Success);
        }
        catch
        {
            ShowBanner("Không thể truy cập Clipboard lúc này.", BannerKind.Warning);
        }
    }

    private void OnExpandDynamicIslandNowClick(object sender, RoutedEventArgs e) => _productivityHub?.ExpandIslandOnActiveMonitor();

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isLoadingUi && IsInitialized)
            {
                RebuildIslandMonitorCheckboxes(BuildDynamicIslandConfigFromUi());
            }
        });
    }

    private void RebuildIslandMonitorCheckboxes(DynamicIslandConfig islandCfg)
    {
        if (IslandMonitorsWrapPanel is null)
        {
            return;
        }

        IslandMonitorsWrapPanel.Children.Clear();
        _islandMonitorCheckboxes.Clear();

        var monitors = NativeMethods.GetAllDisplayMonitors();
        for (int i = 0; i < monitors.Count; i++)
        {
            var mon = monitors[i];
            string label = mon.IsPrimary
                ? $"Màn {i + 1} (Chính • {mon.MonitorWidthPx}×{mon.MonitorHeightPx})"
                : $"Màn {i + 1} ({mon.MonitorWidthPx}×{mon.MonitorHeightPx})";

            var cb = new System.Windows.Controls.CheckBox
            {
                Content = label,
                IsChecked = islandCfg.IsMonitorEnabled(mon.DeviceName) || (!islandCfg.EnableDynamicIsland && !islandCfg.DisabledMonitorDeviceNames.Contains(mon.DeviceName, StringComparer.OrdinalIgnoreCase)),
                Margin = new Thickness(0, 0, 18, 4),
                ToolTip = $"{mon.DeviceName} ({mon.MonitorWidthPx}×{mon.MonitorHeightPx})"
            };

            _islandMonitorCheckboxes.Add((mon.DeviceName, cb));
            IslandMonitorsWrapPanel.Children.Add(cb);
        }
    }

    private DynamicIslandConfig BuildDynamicIslandConfigFromUi()
    {
        DynamicIslandConfig savedIsland = _coordinator.CurrentConfig.Productivity.Island;
        var connectedNames = new HashSet<string>(
            _islandMonitorCheckboxes.Select(x => x.DeviceName),
            StringComparer.OrdinalIgnoreCase);

        var disabledList = new List<string>();
        foreach (string prev in savedIsland.DisabledMonitorDeviceNames)
        {
            string clean = (prev ?? string.Empty).Trim();
            if (clean.Length > 0 && !connectedNames.Contains(clean))
            {
                disabledList.Add(clean);
            }
        }

        foreach (var (deviceName, box) in _islandMonitorCheckboxes)
        {
            if (box.IsChecked != true)
            {
                disabledList.Add(deviceName);
            }
        }

        return new DynamicIslandConfig
        {
            EnableDynamicIsland = EnableDynamicIslandCheck.IsChecked == true,
            IdleMode = IslandAutoHideRadio.IsChecked == true
                ? DynamicIslandIdleMode.AutoHideWhenIdle
                : DynamicIslandIdleMode.CompactPill,
            ShowMediaPlayer = IslandShowMediaCheck.IsChecked == true,
            OverrideVolumeAndBrightnessOsd = IslandOverrideOsdCheck.IsChecked == true,
            InterceptSystemNotifications = IslandInterceptNotifCheck.IsChecked == true,
            SuppressDuplicateSystemToastBanner = savedIsland.SuppressDuplicateSystemToastBanner,
            AutoHideInFullscreen = IslandAutoHideFullscreenCheck.IsChecked == true,
            MutedNotificationApps = savedIsland.MutedNotificationApps,
            DisabledMonitorDeviceNames = disabledList
        };
    }

    private void OnOpenFocusAssistClick(object sender, RoutedEventArgs e) => ProductivityHubCoordinator.OpenWindowsFocusAssistSettings();

    private void OnTestFocusNotificationClick(object sender, RoutedEventArgs e)
    {
        _productivityHub?.SendFocusModeNotificationProbe();
        bool focusOn = UserNotificationListenerService.IsWindowsFocusAssistActive();
        ShowBanner(
            focusOn
                ? "Chế độ Tập trung / Không làm phiền của Windows đang BẬT — đã bắn thông báo hệ thống thử nghiệm lên Dynamic Island!"
                : "Đã bắn thông báo hệ thống Windows thử nghiệm — hãy nhìn lên thanh Dynamic Island ở cạnh trên màn hình!",
            BannerKind.Success);
    }

    private async void OnSimulateMultiAppNotificationsClick(object sender, RoutedEventArgs e)
    {
        if (_productivityHub is null) return;

        SimulateMultiAppNotifBtn.IsEnabled = false;
        try
        {
            ShowBanner("Đang bắn loạt 4 thông báo Đa Ứng Dụng (Edge, Messenger/FMess, Zalo, Chrome) lên Dynamic Island — bấm vào Đảo để xem ngăn Lịch sử Thông báo!", BannerKind.Info);
            await _productivityHub.SimulateMultiAppNotificationsAsync();
            ShowBanner("Đã phát loạt thông báo Đa Ứng Dụng! Các thông báo xếp hàng hiển thị tuần tự trên Dynamic Island và lưu trong ngăn 'Thông báo gần đây'.", BannerKind.Success);
        }
        finally
        {
            SimulateMultiAppNotifBtn.IsEnabled = true;
        }
    }

    private void OnRecorderMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button button && button.ContextMenu is { } menu)
        {
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void OnRecorderSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: string source })
        {
            _productivityHub?.OpenRecorder(source);
        }
    }

    private void OnLaunchScreenshotAnnotateClick(object sender, RoutedEventArgs e)
    {
        Hide();
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(180);
            _productivityHub?.BeginScreenshotAnnotateCapture();
        });
    }

    private void OnTogglePrivacyCurtainNowClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _productivityHub?.TogglePrivacyCurtain();
    }

    private void OnToggleNightFilterNowClick(object sender, RoutedEventArgs e) => _productivityHub?.ToggleNightWarmFilter();

    private void OnLaunchCommandPaletteClick(object sender, RoutedEventArgs e) => _productivityHub?.OpenCommandPalette();

    private void OnLaunchClipboardHubClick(object sender, RoutedEventArgs e) => _productivityHub?.OpenClipboardHub(false);

    private void OnLaunchOcrClick(object sender, RoutedEventArgs e)
    {
        Hide();
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(180);
            _productivityHub?.BeginScreenOcrCapture();
        });
    }

    private void OnLaunchQrScanClick(object sender, RoutedEventArgs e)
    {
        Hide();
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(180);
            _productivityHub?.BeginQrScreenScan();
        });
    }

    private void OnLaunchQrGeneratorClick(object sender, RoutedEventArgs e) => _productivityHub?.OpenQrGenerator();

    private void OnLaunchColorPickerClick(object sender, RoutedEventArgs e)
    {
        Hide();
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(180);
            _productivityHub?.BeginColorPickerCapture();
        });
    }

    private async void OnLaunchStickyNoteClick(object sender, RoutedEventArgs e)
    {
        if (_productivityHub is not null)
        {
            await _productivityHub.ToggleStickyNoteAsync();
        }
    }

    private void OnToggleKeepAwakeNowClick(object sender, RoutedEventArgs e) => _productivityHub?.ToggleKeepAwake();

    private void OnToggleMicMuteNowClick(object sender, RoutedEventArgs e) => _productivityHub?.ToggleMicrophoneMute();

    private void OnCycleAudioOutNowClick(object sender, RoutedEventArgs e) => _productivityHub?.CycleAudioOutputDevice();

    private async void OnExportBackupClick(object sender, RoutedEventArgs e)
    {
        if (_productivityHub is null) return;
        var (ok, msg, cancelled) = await _productivityHub.ExportBackupDialogAsync(this);
        if (!cancelled)
        {
            ShowBanner(msg, ok ? BannerKind.Success : BannerKind.Error);
        }
    }

    private async void OnImportBackupClick(object sender, RoutedEventArgs e)
    {
        if (_productivityHub is null) return;
        var (ok, msg, cancelled) = await _productivityHub.ImportBackupDialogAsync(this);
        if (cancelled)
        {
            return;
        }

        if (ok)
        {
            LoadFromCoordinator();
        }

        ShowBanner(msg, ok ? BannerKind.Success : BannerKind.Error);
    }

    private void OnTogglePomodoroNowClick(object sender, RoutedEventArgs e) => _productivityHub?.TogglePomodoroTimer();

    // ==================== THEME, ACCENT, ICON & WIDGET STUDIO ====================

    private void BuildAppearanceGalleriesOnce()
    {
        if (_appearanceGalleriesBuilt) return;
        _appearanceGalleriesBuilt = true;

        // 1. Build 8 Theme Cards
        ThemeGalleryGrid.Children.Clear();
        foreach (ThemePaletteDefinition theme in ThemePaletteCatalog.AllThemes)
        {
            AppThemePreset capturedPreset = theme.Preset;
            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1.6),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 8, 8),
                Background = ThemeManager.FrozenGradient(theme.BgCardTop, theme.BgCardBottom),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Dual color orb preview
            var swatchHost = new Grid { Width = 34, Height = 34, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            swatchHost.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Fill = ThemeManager.FrozenSolid(theme.BgPrimary),
                Stroke = ThemeManager.FrozenSolid(theme.DefaultAccent),
                StrokeThickness = 2
            });
            swatchHost.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = ThemeManager.FrozenSolid(theme.DefaultAccent),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            var txtStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            txtStack.Children.Add(new TextBlock
            {
                Text = theme.DisplayName,
                Foreground = ThemeManager.FrozenSolid(theme.TextPrimary),
                FontSize = 13.2,
                FontWeight = FontWeights.Bold
            });
            txtStack.Children.Add(new TextBlock
            {
                Text = theme.Subtitle,
                Foreground = ThemeManager.FrozenSolid(theme.TextSecondary),
                FontSize = 11.2,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            Grid.SetColumn(swatchHost, 0);
            Grid.SetColumn(txtStack, 1);
            row.Children.Add(swatchHost);
            row.Children.Add(txtStack);
            card.Child = row;

            card.MouseLeftButtonUp += (_, _) =>
            {
                _draftAppearance = _draftAppearance with { Theme = capturedPreset };
                ApplyLiveAppearancePreview();
            };

            _themeCardBorders[capturedPreset] = card;
            ThemeGalleryGrid.Children.Add(card);
        }

        // 2. Build 9 Accent Color Swatches
        AccentSwatchesWrap.Children.Clear();
        (AccentColorChoice Choice, string Label, RgbTriplet SwatchColor)[] accents =
        [
            (AccentColorChoice.ThemeDefault, "Theo chủ đề", new(0x38, 0xBD, 0xF8)),
            (AccentColorChoice.SkyCyan, "Cyan Băng", new(0x38, 0xBD, 0xF8)),
            (AccentColorChoice.RoyalBlue, "Lam Sapphire", new(0x3B, 0x82, 0xF6)),
            (AccentColorChoice.ElectricViolet, "Tím Neon", new(0xC0, 0x84, 0xFC)),
            (AccentColorChoice.RosePink, "Hồng San Hô", new(0xFB, 0x71, 0x85)),
            (AccentColorChoice.EmeraldMint, "Ngọc Lục Bảo", new(0x34, 0xD3, 0x99)),
            (AccentColorChoice.AmberGold, "Vàng Hổ Phách", new(0xFB, 0xBF, 0x24)),
            (AccentColorChoice.CoralOrange, "Cam Hoàng Hôn", new(0xFB, 0x92, 0x3C)),
            (AccentColorChoice.IceSilver, "Bạc Bắc Cực", new(0xCB, 0xD5, 0xE1))
        ];

        foreach (var (choice, label, rgb) in accents)
        {
            AccentColorChoice captured = choice;
            var chip = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 7, 7),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            chip.SetResourceReference(Border.BackgroundProperty, "SecondaryButtonBgBrush");

            var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            sp.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = ThemeManager.FrozenSolid(rgb),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });
            var lbl = new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            sp.Children.Add(lbl);
            chip.Child = sp;

            chip.MouseLeftButtonUp += (_, _) =>
            {
                _draftAppearance = _draftAppearance with { AccentOverride = captured };
                ApplyLiveAppearancePreview();
            };

            _accentChipBorders[captured] = chip;
            AccentSwatchesWrap.Children.Add(chip);
        }

        // 3. Build 6 Vector Icon Pack Cards
        IconPackGrid.Children.Clear();
        foreach (IslandIconPack pack in Enum.GetValues<IslandIconPack>())
        {
            IslandIconPack capturedPack = pack;
            var (displayName, pathData) = ThemePaletteCatalog.GetIconPackMetadata(pack);

            var card = new Border
            {
                CornerRadius = new CornerRadius(11),
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(10, 9, 10, 9),
                Margin = new Thickness(0, 0, 7, 7),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            card.SetResourceReference(Border.BackgroundProperty, "SecondaryButtonBgBrush");

            var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
            var vb = new Viewbox { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            var canvas = new Canvas { Width = 16, Height = 16 };
            var path = new System.Windows.Shapes.Path { Data = Geometry.Parse(pathData) };
            path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentGlowBrush");
            canvas.Children.Add(path);
            vb.Child = canvas;

            var lbl = new TextBlock { Text = displayName, FontSize = 12.2, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            sp.Children.Add(vb);
            sp.Children.Add(lbl);
            card.Child = sp;

            card.MouseLeftButtonUp += (_, _) =>
            {
                _draftAppearance = _draftAppearance with { IconPack = capturedPack };
                ApplyLiveAppearancePreview();
            };

            _iconCardBorders[capturedPack] = card;
            IconPackGrid.Children.Add(card);
        }

        // 4. Build 4 Desktop Widget Layout Cards
        WidgetStyleCardsGrid.Children.Clear();
        (DesktopWidgetPreset Style, string Icon, string Title, string Desc)[] widgetStyles =
        [
            (DesktopWidgetPreset.StandByClock, "🕰️", "StandBy Flip Clock", "Đồng hồ cỡ lớn, Thứ/Ngày Tiếng Việt & % Pin"),
            (DesktopWidgetPreset.SystemPulse, "📊", "System Pulse CPU & RAM", "Đồng hồ kết hợp thanh đo CPU %, RAM GB & Pin trực quan"),
            (DesktopWidgetPreset.VinylMediaHub, "🎵", "Đĩa Than Nhạc Vinyl", "Đĩa nhạc xoay mượt theo bài hát & nút điều khiển nhanh"),
            (DesktopWidgetPreset.BentoAllInOne, "⚡", "Thẻ Bento Đa Năng", "Gom trọn Đồng hồ, CPU/RAM, Đĩa nhạc & 4 công cụ nhanh")
        ];

        foreach (var (style, icon, title, desc) in widgetStyles)
        {
            DesktopWidgetPreset capturedStyle = style;
            var card = new Border
            {
                CornerRadius = new CornerRadius(11),
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 7, 7),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            card.SetResourceReference(Border.BackgroundProperty, "SecondaryButtonBgBrush");

            var st = new StackPanel();
            var t1 = new TextBlock { Text = $"{icon}  {title}", FontSize = 12.8, FontWeight = FontWeights.Bold };
            t1.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var t2 = new TextBlock { Text = desc, FontSize = 11.2, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            t2.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            st.Children.Add(t1);
            st.Children.Add(t2);
            card.Child = st;

            card.MouseLeftButtonUp += (_, _) =>
            {
                _draftAppearance = _draftAppearance with { DesktopWidgetStyle = capturedStyle, EnableDesktopWidget = true };
                _isLoadingUi = true;
                try { EnableDesktopWidgetCheck.IsChecked = true; } finally { _isLoadingUi = false; }
                ApplyLiveAppearancePreview();
            };

            _widgetStyleBorders[capturedStyle] = card;
            WidgetStyleCardsGrid.Children.Add(card);
        }
    }

    private AppearanceConfig BuildAppearanceFromDraftAndForm()
    {
        IslandIdleWidgetMode islandMode = IslandModeClockRadio.IsChecked == true ? IslandIdleWidgetMode.DigitalClock
            : IslandModeClockBatRadio.IsChecked == true ? IslandIdleWidgetMode.ClockAndBattery
            : IslandModeCpuRamRadio.IsChecked == true ? IslandIdleWidgetMode.SystemCpuRam
            : IslandModeMottoRadio.IsChecked == true ? IslandIdleWidgetMode.CustomMotto
            : IslandIdleWidgetMode.BrandLabel;

        var saved = _coordinator.CurrentConfig.Appearance;
        return (_draftAppearance with
        {
            IslandWidgetMode = islandMode,
            CustomIslandMotto = CustomMottoBox.Text,
            EnablePopupTransparency = EnablePopupTransparencyCheck.IsChecked == true,
            PopupOpacityPercent = (int)Math.Round(PopupOpacitySlider.Value),
            EnableDesktopWidget = EnableDesktopWidgetCheck.IsChecked == true,
            DesktopWidgetClickThrough = WidgetClickThroughCheck.IsChecked == true,
            DesktopWidgetOpacityPercent = (int)Math.Round(WidgetOpacitySlider.Value),
            DesktopWidgetLeftDip = _draftAppearance.DesktopWidgetLeftDip ?? saved.DesktopWidgetLeftDip,
            DesktopWidgetTopDip = _draftAppearance.DesktopWidgetTopDip ?? saved.DesktopWidgetTopDip
        }).Normalize();
    }

    private void ApplyLiveAppearancePreview()
    {
        if (_isLoadingUi) return;

        _draftAppearance = BuildAppearanceFromDraftAndForm();
        ThemeManager.ApplyAppearance(_draftAppearance);
        UpdateAppearanceSelectionHighlights();

        _productivityHub?.RefreshWidgetAndIslandTelemetry();
        _productivityHub?.TransitionAllIslandsToRestingState(animatePop: false);
    }

    private void UpdateAppearanceSelectionHighlights()
    {
        SolidColorBrush selectedBorder = ThemeManager.FrozenSolid(ThemeManager.CurrentAccentText);
        SolidColorBrush subtleBorder = ThemeManager.FrozenSolid(ThemeManager.CurrentTheme.BorderSubtle);

        foreach (var (preset, card) in _themeCardBorders)
        {
            bool sel = preset == _draftAppearance.Theme;
            card.BorderBrush = sel ? selectedBorder : subtleBorder;
            card.BorderThickness = new Thickness(sel ? 2.2 : 1.3);
        }

        foreach (var (choice, chip) in _accentChipBorders)
        {
            bool sel = choice == _draftAppearance.AccentOverride;
            chip.BorderBrush = sel ? selectedBorder : subtleBorder;
            chip.SetResourceReference(Border.BackgroundProperty, sel ? "AccentSoftBgBrush" : "SecondaryButtonBgBrush");
        }

        foreach (var (pack, card) in _iconCardBorders)
        {
            bool sel = pack == _draftAppearance.IconPack;
            card.BorderBrush = sel ? selectedBorder : subtleBorder;
            card.SetResourceReference(Border.BackgroundProperty, sel ? "AccentSoftBgBrush" : "SecondaryButtonBgBrush");
        }

        foreach (var (style, card) in _widgetStyleBorders)
        {
            bool sel = style == _draftAppearance.DesktopWidgetStyle;
            card.BorderBrush = sel ? selectedBorder : subtleBorder;
            card.SetResourceReference(Border.BackgroundProperty, sel ? "AccentSoftBgBrush" : "SecondaryButtonBgBrush");
        }
    }

    private void OnIslandWidgetModeRadioChanged(object sender, RoutedEventArgs e) => ApplyLiveAppearancePreview();

    private void OnCustomMottoTextChanged(object sender, TextChangedEventArgs e) => ApplyLiveAppearancePreview();

    private void OnAppearanceLivePreviewChanged(object sender, RoutedEventArgs e) => ApplyLiveAppearancePreview();

    private void OnPopupTransparencyChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || !IsInitialized || PopupOpacitySliderRow is null) return;
        bool enabled = EnablePopupTransparencyCheck.IsChecked == true;
        PopupOpacitySliderRow.IsEnabled = enabled;
        PopupOpacitySliderRow.Opacity = enabled ? 1.0 : 0.45;
        ApplyLiveAppearancePreview();
    }

    private void OnPopupOpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi || !IsInitialized || PopupOpacityLabel is null) return;
        PopupOpacityLabel.Text = $"{(int)Math.Round(e.NewValue)}%";
        ApplyLiveAppearancePreview();
    }

    private void OnWidgetOpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi || !IsInitialized || WidgetOpacityLabel is null) return;
        WidgetOpacityLabel.Text = $"{(int)Math.Round(e.NewValue)}%";
        ApplyLiveAppearancePreview();
    }

    private void OnResetWidgetPositionClick(object sender, RoutedEventArgs e)
    {
        _draftAppearance = _draftAppearance with { DesktopWidgetLeftDip = null, DesktopWidgetTopDip = null };
        ShowBanner("Đã đặt lại vị trí Widget về góc phải trên màn hình (nhấn 'Lưu cài đặt' để áp dụng).", BannerKind.Info);
    }

    private void ApplyRulesToCheckboxes(LockTargetRules rules)
    {
        LockInternalKbCheck.IsChecked = rules.KeyboardDevices.HasFlag(KeyboardDeviceTargets.InternalKeyboard);
        LockExternalKbCheck.IsChecked = rules.KeyboardDevices.HasFlag(KeyboardDeviceTargets.ExternalKeyboard);
        LockExternalMouseCheck.IsChecked = rules.PointerTargets.HasFlag(PointerDeviceTargets.ExternalMouseClicks);
        LockTouchpadClicksCheck.IsChecked = rules.PointerTargets.HasFlag(PointerDeviceTargets.TouchpadClicks);
        LockTouchpadMoveCheck.IsChecked = rules.PointerTargets.HasFlag(PointerDeviceTargets.TouchpadMovement);

        ZoneFunctionRowCheck.IsChecked = rules.KeyboardZones.HasFlag(KeyboardZoneTargets.FunctionRow);
        ZoneNumberRowCheck.IsChecked = rules.KeyboardZones.HasFlag(KeyboardZoneTargets.NumberRow);
        ZoneTopAlphaCheck.IsChecked = rules.KeyboardZones.HasFlag(KeyboardZoneTargets.TopAlphaRow);
        ZoneHomeAlphaCheck.IsChecked = rules.KeyboardZones.HasFlag(KeyboardZoneTargets.HomeAlphaRow);
        ZoneBottomAlphaCheck.IsChecked = rules.KeyboardZones.HasFlag(KeyboardZoneTargets.BottomAlphaRow);
        ZoneModifierRowCheck.IsChecked = rules.KeyboardZones.HasFlag(KeyboardZoneTargets.ModifierSpaceRow);
        ZoneNavFuncCheck.IsChecked = rules.KeyboardZones.HasFlag(KeyboardZoneTargets.NavigationAndFunc);
        ZoneNumPadCheck.IsChecked = rules.KeyboardZones.HasFlag(KeyboardZoneTargets.NumPad);
    }

    private LockTargetRules BuildRulesFromCheckboxes()
    {
        KeyboardDeviceTargets kbDevs = KeyboardDeviceTargets.None;
        if (LockInternalKbCheck.IsChecked == true) kbDevs |= KeyboardDeviceTargets.InternalKeyboard;
        if (LockExternalKbCheck.IsChecked == true) kbDevs |= KeyboardDeviceTargets.ExternalKeyboard;

        KeyboardZoneTargets zones = KeyboardZoneTargets.None;
        if (ZoneFunctionRowCheck.IsChecked == true) zones |= KeyboardZoneTargets.FunctionRow;
        if (ZoneNumberRowCheck.IsChecked == true) zones |= KeyboardZoneTargets.NumberRow;
        if (ZoneTopAlphaCheck.IsChecked == true) zones |= KeyboardZoneTargets.TopAlphaRow;
        if (ZoneHomeAlphaCheck.IsChecked == true) zones |= KeyboardZoneTargets.HomeAlphaRow;
        if (ZoneBottomAlphaCheck.IsChecked == true) zones |= KeyboardZoneTargets.BottomAlphaRow;
        if (ZoneModifierRowCheck.IsChecked == true) zones |= KeyboardZoneTargets.ModifierSpaceRow;
        if (ZoneNavFuncCheck.IsChecked == true) zones |= KeyboardZoneTargets.NavigationAndFunc;
        if (ZoneNumPadCheck.IsChecked == true) zones |= KeyboardZoneTargets.NumPad;

        PointerDeviceTargets pointers = PointerDeviceTargets.None;
        if (LockExternalMouseCheck.IsChecked == true) pointers |= PointerDeviceTargets.ExternalMouseClicks;
        if (LockTouchpadClicksCheck.IsChecked == true) pointers |= PointerDeviceTargets.TouchpadClicks;
        if (LockTouchpadMoveCheck.IsChecked == true) pointers |= PointerDeviceTargets.TouchpadMovement | PointerDeviceTargets.TouchpadClicks;

        return new LockTargetRules
        {
            KeyboardDevices = kbDevs,
            KeyboardZones = zones,
            PointerTargets = pointers
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadFromCoordinator();
        PlayDashboardEntranceAnimation();
        RefreshConnectedDevicesBadge();
        await RefreshHardwareAuthStatusAsync();
    }

    private void RefreshConnectedDevicesBadge()
    {
        try
        {
            var summary = _rawDeviceTracker.GetConnectedHardwareSummary();
            ConnectedDevicesText.Text =
                $"Phần cứng nhận diện: {summary.InternalKeyboardCount} Phím On (gắn trong), {summary.ExternalKeyboardCount} Phím Rời, {summary.TouchpadCount} Touchpad, {summary.ExternalMouseCount} Chuột rời.";
        }
        catch
        {
            ConnectedDevicesText.Text = "Sẵn sàng lọc theo thiết bị và hàng bàn phím.";
        }
    }

    private void PlayDashboardEntranceAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        DashboardRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        DashboardSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        StopRecordingSlot();

        if (!_allowExplicitExit)
        {
            e.Cancel = true;
            Hide();
            if (!_shownMinimizeBalloonOnce)
            {
                _shownMinimizeBalloonOnce = true;
                MinimizedToTrayNotificationRequested?.Invoke();
            }
            return;
        }

        base.OnClosing(e);
    }

    private async Task RefreshHardwareAuthStatusAsync()
    {
        try
        {
            _hasEnrolledFingerprint = _fingerprintService.IsSensorEnrolledForCurrentUser();
            var cap = await _windowsVerifier.GetCapabilityAsync();

            if (_hasEnrolledFingerprint)
            {
                BiometricStatusText.Text =
                    $"✓ Đã phát hiện cảm biến Vân tay cho {cap.CurrentUserName} — chạm thẳng vân tay để mở ngay không hiện popup Windows Hello.";
                ModeFingerprintRadio.IsEnabled = true;
            }
            else
            {
                ModeFingerprintRadio.IsEnabled = false;
                if (ModeFingerprintRadio.IsChecked == true)
                {
                    ModeAutoRadio.IsChecked = true;
                }

                BiometricStatusText.Text = cap.HelloAvailability == WindowsHelloAvailability.Available
                    ? $"Tài khoản {cap.CurrentUserName} hỗ trợ mật khẩu Windows và mã PIN Windows Hello."
                    : $"Tài khoản hiện tại: {cap.CurrentDomain}\\{cap.CurrentUserName} (chế độ mật khẩu bàn phím / bàn phím ảo).";
            }

            UpdateRecoverySummaryText();
        }
        catch
        {
            BiometricStatusText.Text = "Sẵn sàng xác thực bằng mã PIN / mật khẩu.";
        }
    }

    private void OnPresetStrictFullClick(object sender, RoutedEventArgs e)
    {
        ApplyPreset(new LockTargetRules
        {
            KeyboardDevices = KeyboardDeviceTargets.AllKeyboards,
            KeyboardZones = KeyboardZoneTargets.AllZones,
            PointerTargets = PointerDeviceTargets.AllPointerClicks | PointerDeviceTargets.TouchpadMovement
        });

        _isLoadingUi = true;
        try
        {
            AllowVolumeKeysCheck.IsChecked = false;
            AllowMediaKeysCheck.IsChecked = false;
            SuppressMouseHoverCheck.IsChecked = true;
            EnableBlindQuickUnlockCheck.IsChecked = true;
        }
        finally
        {
            _isLoadingUi = false;
        }

        UpdateRecoverySummaryText();
        HotkeyChord unlockChord = _slotChords[HotkeySlot.Unlock];
        ShowBanner($"Đã chọn Khóa cứng 100%: Chặn toàn bộ bàn phím (kể cả Âm lượng/Media), chuột & Touchpad — chỉ nhận {unlockChord.ToDisplayString()} và gõ mật khẩu ngầm (nhấn 'Lưu cài đặt' hoặc 'Khóa ngay').", BannerKind.Info);
    }

    private void OnPresetFullClick(object sender, RoutedEventArgs e) => ApplyPreset(LockTargetRules.CreateFullLock());

    private void OnPresetKeyboardOnlyClick(object sender, RoutedEventArgs e) => ApplyPreset(new LockTargetRules
    {
        KeyboardDevices = KeyboardDeviceTargets.AllKeyboards,
        KeyboardZones = KeyboardZoneTargets.AllZones,
        PointerTargets = PointerDeviceTargets.None
    });

    private void OnPresetPointerOnlyClick(object sender, RoutedEventArgs e) => ApplyPreset(new LockTargetRules
    {
        KeyboardDevices = KeyboardDeviceTargets.None,
        KeyboardZones = KeyboardZoneTargets.AllZones,
        PointerTargets = PointerDeviceTargets.AllPointerClicks
    });

    private void OnPresetInternalKbOnlyClick(object sender, RoutedEventArgs e) => ApplyPreset(new LockTargetRules
    {
        KeyboardDevices = KeyboardDeviceTargets.InternalKeyboard,
        KeyboardZones = KeyboardZoneTargets.AllZones,
        PointerTargets = PointerDeviceTargets.None
    });

    private void OnPresetExternalKbOnlyClick(object sender, RoutedEventArgs e) => ApplyPreset(new LockTargetRules
    {
        KeyboardDevices = KeyboardDeviceTargets.ExternalKeyboard,
        KeyboardZones = KeyboardZoneTargets.AllZones,
        PointerTargets = PointerDeviceTargets.None
    });

    private void OnPresetTouchpadOnlyClick(object sender, RoutedEventArgs e) => ApplyPreset(new LockTargetRules
    {
        KeyboardDevices = KeyboardDeviceTargets.None,
        KeyboardZones = KeyboardZoneTargets.AllZones,
        PointerTargets = PointerDeviceTargets.TouchpadClicks | PointerDeviceTargets.TouchpadMovement
    });

    private void OnPresetNumpadOnlyClick(object sender, RoutedEventArgs e) => ApplyPreset(new LockTargetRules
    {
        KeyboardDevices = KeyboardDeviceTargets.AllKeyboards,
        KeyboardZones = KeyboardZoneTargets.NumPad,
        PointerTargets = PointerDeviceTargets.None
    });

    private void ApplyPreset(LockTargetRules preset)
    {
        _isLoadingUi = true;
        try
        {
            ApplyRulesToCheckboxes(preset);
        }
        finally
        {
            _isLoadingUi = false;
        }

        UpdateZonesPanelEnabledState();
        UpdateRecoverySummaryText();
    }

    private void OnSelectAllZonesClick(object sender, RoutedEventArgs e) => SetAllZoneChecks(true);

    private void OnClearAllZonesClick(object sender, RoutedEventArgs e) => SetAllZoneChecks(false);

    private void SetAllZoneChecks(bool state)
    {
        _isLoadingUi = true;
        try
        {
            ZoneFunctionRowCheck.IsChecked = state;
            ZoneNumberRowCheck.IsChecked = state;
            ZoneTopAlphaCheck.IsChecked = state;
            ZoneHomeAlphaCheck.IsChecked = state;
            ZoneBottomAlphaCheck.IsChecked = state;
            ZoneModifierRowCheck.IsChecked = state;
            ZoneNavFuncCheck.IsChecked = state;
            ZoneNumPadCheck.IsChecked = state;
        }
        finally
        {
            _isLoadingUi = false;
        }

        UpdateRecoverySummaryText();
    }

    private void OnTouchpadMoveCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (LockTouchpadMoveCheck.IsChecked == true)
        {
            LockTouchpadClicksCheck.IsChecked = true;
        }

        UpdateRecoverySummaryText();
    }

    private void OnScopeCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        UpdateZonesPanelEnabledState();
        UpdateRecoverySummaryText();
    }

    private void UpdateZonesPanelEnabledState()
    {
        bool anyKeyboardSelected = LockInternalKbCheck.IsChecked == true || LockExternalKbCheck.IsChecked == true;
        KeyboardZonesSection.IsEnabled = anyKeyboardSelected;
        KeyboardZonesSection.Opacity = anyKeyboardSelected ? 1.0 : 0.45;
        if (AutoHideLockNoticeCheck is not null)
        {
            AutoHideLockNoticeCheck.IsEnabled = ShowLockHudCheck.IsChecked == true;
        }
    }

    private void UpdateRecoverySummaryText()
    {
        if (RecoveryGuaranteeSummaryText is null) return;

        HotkeyChord unlockChord = _slotChords[HotkeySlot.Unlock];
        var lines = new List<string>
        {
            $"• Phím tắt {unlockChord.ToDisplayString()} luôn gọi được bảng Mở khóa từ MỌI bàn phím (kể cả bàn phím hoặc hàng phím đang chọn khóa).",
            "• Khẩn cấp bằng chuột/Touchpad: Giữ đồng thời Chuột Trái + Chuột Phải trong 3 giây sẽ gọi hộp thoại Mở khóa kèm Bàn phím ảo (ngay cả khi đã ẩn biểu tượng ổ khóa)."
        };

        if (ShowLockHudCheck.IsChecked == true)
        {
            lines.Add("• Bấm trực tiếp vào biểu tượng ổ khóa Liquid Glass ở góc phải trên để mở hộp thoại xác thực & Bàn phím ảo.");
        }

        if (EnableBlindQuickUnlockCheck.IsChecked == true)
        {
            string fpNote = _hasEnrolledFingerprint && EnableWindowsAuthCheck.IsChecked == true
                ? " hoặc chạm thẳng cảm biến Vân tay"
                : string.Empty;
            lines.Add($"• Mở nhanh không cần mở hộp thoại: Gõ liền mạch dãy mã PIN/mật khẩu{fpNote} là máy mở lại ngay.");
        }

        RecoveryGuaranteeSummaryText.Text = string.Join("\n", lines);
    }

    private void OnAppPasswordToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        bool hasSaved = _coordinator.CurrentConfig.AppPasswordHash is not null
            && _coordinator.CurrentConfig.AppPasswordHash.IsStructurallyValid();
        UpdateAppPasswordUiState(hasSaved);
        UpdateRecoverySummaryText();
    }

    private void OnPinKindChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        UpdatePinKindHints();
        bool hasSaved = _coordinator.CurrentConfig.AppPasswordHash is not null
            && _coordinator.CurrentConfig.AppPasswordHash.IsStructurallyValid();
        UpdateAppPasswordUiState(hasSaved);
    }

    private AppCredentialKind GetSelectedPinKind() =>
        Pin4DigitsRadio.IsChecked == true
            ? AppCredentialKind.Pin4Digits
            : Pin6DigitsRadio.IsChecked == true
                ? AppCredentialKind.Pin6Digits
                : AppCredentialKind.AlphanumericSymbols;

    private void UpdatePinKindHints()
    {
        if (NewPinLabel is null || NewAppPasswordBox is null || ConfirmAppPasswordBox is null) return;

        switch (GetSelectedPinKind())
        {
            case AppCredentialKind.Pin4Digits:
                NewPinLabel.Text = "Mã PIN 4 chữ số (ví dụ: 2468)";
                NewAppPasswordBox.MaxLength = 4;
                ConfirmAppPasswordBox.MaxLength = 4;
                break;

            case AppCredentialKind.Pin6Digits:
                NewPinLabel.Text = "Mã PIN 6 chữ số (ví dụ: 123456)";
                NewAppPasswordBox.MaxLength = 6;
                ConfirmAppPasswordBox.MaxLength = 6;
                break;

            default:
                NewPinLabel.Text = "PIN kết hợp chữ, số, ký tự đặc biệt (≥ 4 ký tự)";
                NewAppPasswordBox.MaxLength = 256;
                ConfirmAppPasswordBox.MaxLength = 256;
                break;
        }
    }

    private void UpdateAppPasswordUiState(bool hasExistingHash)
    {
        if (AppPasswordPanel is null || ExistingAppPassBadge is null) return;

        bool enabled = EnableAppPasswordCheck.IsChecked == true;
        AppPasswordPanel.IsEnabled = enabled;
        AppPasswordPanel.Opacity = enabled ? 1.0 : 0.5;

        AppCredentialKind selectedKind = GetSelectedPinKind();
        bool kindChanged = hasExistingHash && selectedKind != _coordinator.CurrentConfig.AppPinKind;

        ExistingAppPassBadge.Text = !hasExistingHash
            ? "Chưa có mã PIN riêng — vui lòng nhập mã mới vào 2 ô bên dưới."
            : kindChanged
                ? "Bạn vừa đổi định dạng PIN — vui lòng nhập mã PIN mới khớp với định dạng vừa chọn."
                : "Đã lưu mã PIN riêng (để trống 2 ô dưới nếu muốn giữ nguyên mã hiện tại).";
    }

    private void OnRecordSlotHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string rawTag)
        {
            return;
        }

        if (!Enum.TryParse(rawTag, ignoreCase: true, out HotkeySlot slot))
        {
            return;
        }

        if (_recordingSlot == slot)
        {
            StopRecordingSlot();
            return;
        }

        StopRecordingSlot();
        _recordingSlot = slot;
        HotkeyRecordingStateChanged?.Invoke(true);
        UpdateAllHotkeyLabels();
    }

    private void OnResetDefaultHotkeyClick(object sender, RoutedEventArgs e)
    {
        StopRecordingSlot();
        _slotChords[HotkeySlot.Unlock] = HotkeyChord.Default;
        UpdateAllHotkeyLabels();
        UpdateRecoverySummaryText();
    }

    private void OnResetProductivityHotkeysClick(object sender, RoutedEventArgs e)
    {
        StopRecordingSlot();
        var def = ProductivityConfig.CreateDefault();
        _slotChords[HotkeySlot.Palette] = def.CommandPaletteHotkey;
        _slotChords[HotkeySlot.Clipboard] = def.ClipboardHubHotkey;
        _slotChords[HotkeySlot.Ocr] = def.ScreenOcrHotkey;
        _slotChords[HotkeySlot.Color] = def.ColorPickerHotkey;
        _slotChords[HotkeySlot.PinTop] = def.PinWindowTopmostHotkey;
        _slotChords[HotkeySlot.Annotate] = def.ScreenshotAnnotateHotkey;
        _slotChords[HotkeySlot.Privacy] = def.PrivacyCurtainHotkey;
        _slotChords[HotkeySlot.SnapLeft] = def.SnapLeftHotkey;
        _slotChords[HotkeySlot.SnapRight] = def.SnapRightHotkey;
        _slotChords[HotkeySlot.SnapCenter] = def.SnapCenterHotkey;
        _slotChords[HotkeySlot.MicMute] = def.MicMuteHotkey;
        UpdateAllHotkeyLabels();
        ShowBanner("Đã đặt lại bộ phím tắt tiện ích về mặc định (nhấn 'Lưu cài đặt' để áp dụng).", BannerKind.Info);
    }

    private void StopRecordingSlot()
    {
        if (_recordingSlot is not null)
        {
            _recordingSlot = null;
            HotkeyRecordingStateChanged?.Invoke(false);
            UpdateAllHotkeyLabels();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_recordingSlot is not { } activeSlot)
        {
            return;
        }

        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            StopRecordingSlot();
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        HotkeyModifiers mods = HotkeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= HotkeyModifiers.Ctrl;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= HotkeyModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= HotkeyModifiers.Shift;

        int vk = KeyInterop.VirtualKeyFromKey(key);
        var candidate = new HotkeyChord(mods, vk);
        var check = candidate.Validate();

        StopRecordingSlot();

        if (!check.IsValid)
        {
            ShowBanner(check.ErrorMessage ?? "Tổ hợp phím không hợp lệ.", BannerKind.Error);
            return;
        }

        _slotChords[activeSlot] = candidate;
        UpdateAllHotkeyLabels();
        UpdateRecoverySummaryText();
        ShowBanner($"Đã chọn phím tắt mới: {candidate.ToDisplayString()} (nhấn 'Lưu cài đặt' để áp dụng).", BannerKind.Info);
    }

    private void UpdateAllHotkeyLabels()
    {
        (HotkeySlot Slot, TextBlock Label, System.Windows.Controls.Button Btn, string IdleBtnText)[] map =
        {
            (HotkeySlot.Unlock, HotkeyDisplayLabel, RecordHotkeyButton, "Đổi tổ hợp phím"),
            (HotkeySlot.Palette, PaletteHotkeyLabel, RecordPaletteHotkeyButton, "Đổi phím"),
            (HotkeySlot.Clipboard, ClipboardHotkeyLabel, RecordClipboardHotkeyButton, "Đổi phím"),
            (HotkeySlot.Ocr, OcrHotkeyLabel, RecordOcrHotkeyButton, "Đổi phím"),
            (HotkeySlot.Color, ColorHotkeyLabel, RecordColorHotkeyButton, "Đổi phím"),
            (HotkeySlot.PinTop, PinTopHotkeyLabel, RecordPinTopHotkeyButton, "Đổi phím"),
            (HotkeySlot.Annotate, AnnotateHotkeyLabel, RecordAnnotateHotkeyButton, "Đổi phím"),
            (HotkeySlot.Privacy, PrivacyHotkeyLabel, RecordPrivacyHotkeyButton, "Đổi phím"),
            (HotkeySlot.SnapLeft, SnapLeftHotkeyLabel, RecordSnapLeftHotkeyButton, "Đổi phím"),
            (HotkeySlot.SnapRight, SnapRightHotkeyLabel, RecordSnapRightHotkeyButton, "Đổi phím"),
            (HotkeySlot.SnapCenter, SnapCenterHotkeyLabel, RecordSnapCenterHotkeyButton, "Đổi phím"),
            (HotkeySlot.MicMute, MicMuteHotkeyLabel, RecordMicMuteHotkeyButton, "Đổi phím")
        };

        foreach (var (slot, label, btn, idleText) in map)
        {
            bool recordingThis = _recordingSlot == slot;
            label.Text = recordingThis ? "Hãy bấm tổ hợp phím..." : _slotChords[slot].ToDisplayString();
            btn.Content = recordingThis ? "Hủy (Esc)" : idleText;
        }

        HotkeyChord unlockChord = _slotChords[HotkeySlot.Unlock];
        SettingsHotkeyHintLabel.Text =
            $"Phím tắt mở lại Cài đặt khi ẩn khỏi System Tray: {unlockChord.GetCompanionSettingsChord().ToDisplayString()} (hoặc chạy lại InputGuard.exe)";
    }

    private async void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        await SaveFormSettingsAsync(showSuccessBanner: true);
    }

    private async void OnLockNowClick(object sender, RoutedEventArgs e)
    {
        LockNowButton.IsEnabled = false;
        SaveSettingsButton.IsEnabled = false;
        try
        {
            bool savedOk = await SaveFormSettingsAsync(showSuccessBanner: false);
            if (!savedOk)
            {
                return;
            }

            OperationResult lockResult = await _coordinator.EngageLockAsync();
            if (!lockResult.Success)
            {
                LockDiagnosticsLogger.Log("MainWindow", $"OnLockNowClick failed: {lockResult.Message}");
                ShowBanner(lockResult.Message, BannerKind.Error);
            }
        }
        finally
        {
            LockNowButton.IsEnabled = true;
            SaveSettingsButton.IsEnabled = true;
        }
    }

    private async Task<bool> SaveFormSettingsAsync(bool showSuccessBanner)
    {
        SaveSettingsButton.IsEnabled = false;
        try
        {
            bool enableAppPass = EnableAppPasswordCheck.IsChecked == true;
            AppCredentialKind selectedPinKind = GetSelectedPinKind();
            PasswordHashRecord? passwordHash = _coordinator.CurrentConfig.AppPasswordHash;
            bool kindChanged = passwordHash is not null && selectedPinKind != _coordinator.CurrentConfig.AppPinKind;

            string newPass = NewAppPasswordBox.Password;
            string confirmPass = ConfirmAppPasswordBox.Password;

            if (enableAppPass && (!string.IsNullOrEmpty(newPass) || !string.IsNullOrEmpty(confirmPass)))
            {
                if (!string.Equals(newPass, confirmPass, StringComparison.Ordinal))
                {
                    ShowBanner("Mã PIN / mật khẩu nhập lại không khớp. Vui lòng kiểm tra lại.", BannerKind.Error);
                    return false;
                }

                var (valid, err) = PasswordHasher.ValidateNewPassword(newPass, selectedPinKind);
                if (!valid)
                {
                    ShowBanner(err ?? "Mã PIN / mật khẩu không hợp lệ.", BannerKind.Error);
                    return false;
                }

                passwordHash = PasswordHasher.HashPassword(newPass, selectedPinKind);
            }
            else if (enableAppPass && kindChanged)
            {
                ShowBanner("Bạn vừa chuyển đổi định dạng mã PIN — vui lòng nhập mã PIN mới đúng định dạng đã chọn.", BannerKind.Error);
                return false;
            }
            else if (enableAppPass && (passwordHash is null || !passwordHash.IsStructurallyValid()))
            {
                ShowBanner("Bạn đã bật mã PIN riêng nhưng chưa nhập mã PIN mới.", BannerKind.Error);
                return false;
            }

            if (!int.TryParse(LanRemotePortBox.Text.Trim(), out int remotePort) || remotePort is < 1024 or > 65535)
            {
                ShowBanner("Cổng Phone Web Remote phải là số từ 1024 đến 65535.", BannerKind.Error);
                return false;
            }

            if (!int.TryParse(BotApiPortBox.Text.Trim(), out int botApiPort) || botApiPort is < 1024 or > 65535)
            {
                ShowBanner("Cổng Bot Control API phải là số từ 1024 đến 65535.", BannerKind.Error);
                return false;
            }

            bool botApiEnabled = EnableBotApiCheck.IsChecked == true;
            if (botApiEnabled && string.IsNullOrWhiteSpace(_draftBotApiToken))
            {
                _draftBotApiToken = BotApiConfig.GenerateSecureToken();
            }

            var botApiCfg = new BotApiConfig
            {
                Enabled = botApiEnabled,
                Port = botApiPort,
                LoopbackOnly = BotApiLoopbackOnlyCheck.IsChecked != false,
                ApiToken = string.IsNullOrWhiteSpace(_draftBotApiToken) ? null : _draftBotApiToken.Trim()
            };

            if (!int.TryParse(MaxClipboardItemsBox.Text.Trim(), out int maxClip) || maxClip is < 10 or > 200)
            {
                ShowBanner("Số mục lịch sử Clipboard tối đa phải từ 10 đến 200.", BannerKind.Error);
                return false;
            }

            if (!int.TryParse(PomodoroMinutesBox.Text.Trim(), out int pomoMins) || pomoMins is < 1 or > 180)
            {
                ShowBanner("Thời lượng tập trung Pomodoro phải từ 1 đến 180 phút.", BannerKind.Error);
                return false;
            }

            if (!int.TryParse(TimerSnoozeMinutesBox.Text.Trim(), out int snoozeMins) || snoozeMins is < 1 or > 60)
            {
                ShowBanner("Thời gian nhắc lại báo thức hẹn giờ phải từ 1 đến 60 phút.", BannerKind.Error);
                return false;
            }

            if (!int.TryParse(AutoLockIdleMinutesBox.Text.Trim(), out int autoLockIdleMins) || autoLockIdleMins is < 0 or > 120)
            {
                ShowBanner("Thời gian tự động khóa khi rời máy phải từ 0 (tắt) đến 120 phút.", BannerKind.Error);
                return false;
            }

            if (!int.TryParse(NightWarmStrengthBox.Text.Trim(), out int nightStrength) || nightStrength is < 10 or > 70)
            {
                ShowBanner("Cường độ lọc ánh sáng xanh ban đêm phải từ 10% đến 70%.", BannerKind.Error);
                return false;
            }

            LockTargetRules targetRules = BuildRulesFromCheckboxes();
            if (!targetRules.HasAnyEffectiveTarget())
            {
                ShowBanner("Vui lòng chọn ít nhất một thiết bị hoặc hàng bàn phím cần vô hiệu hóa.", BannerKind.Error);
                return false;
            }

            UnlockInputMode preferredMode = ModeFingerprintRadio.IsChecked == true
                ? UnlockInputMode.Fingerprint
                : ModeKeyboardRadio.IsChecked == true
                    ? UnlockInputMode.Keyboard
                    : UnlockInputMode.Auto;

            DynamicIslandConfig islandCfg = BuildDynamicIslandConfigFromUi();

            var productivityCfg = new ProductivityConfig
            {
                EnableProductivityShortcuts = EnableProductivityShortcutsCheck.IsChecked == true,
                CommandPaletteHotkey = _slotChords[HotkeySlot.Palette],
                ClipboardHubHotkey = _slotChords[HotkeySlot.Clipboard],
                ScreenOcrHotkey = _slotChords[HotkeySlot.Ocr],
                ColorPickerHotkey = _slotChords[HotkeySlot.Color],
                PinWindowTopmostHotkey = _slotChords[HotkeySlot.PinTop],
                ScreenshotAnnotateHotkey = _slotChords[HotkeySlot.Annotate],
                PrivacyCurtainHotkey = _slotChords[HotkeySlot.Privacy],
                SnapLeftHotkey = _slotChords[HotkeySlot.SnapLeft],
                SnapRightHotkey = _slotChords[HotkeySlot.SnapRight],
                SnapCenterHotkey = _slotChords[HotkeySlot.SnapCenter],
                MicMuteHotkey = _slotChords[HotkeySlot.MicMute],
                EnableClipboardHistory = EnableClipboardHistoryCheck.IsChecked == true,
                EnableSnippetAutoExpand = EnableSnippetAutoExpandCheck.IsChecked == true,
                MaxClipboardItems = maxClip,
                KeepSystemAwake = KeepSystemAwakeCheck.IsChecked == true,
                PreferredOcrLanguageTag = (PreferredOcrLangCombo.SelectedItem as OcrLangOption)?.Tag ?? "auto",
                PomodoroFocusMinutes = pomoMins,
                TimerAlarmSnoozeMinutes = snoozeMins,
                AutoLockIdleMinutes = autoLockIdleMins,
                EnableNightWarmFilter = EnableNightWarmFilterCheck.IsChecked == true,
                NightWarmStrengthPercent = nightStrength,
                AutoScheduleNightFilter = AutoScheduleNightFilterCheck.IsChecked == true,
                MuteAudioDuringPrivacyCurtain = MuteDuringPrivacyCheck.IsChecked == true,
                ShowBatteryAndNetworkAlerts = ShowBatteryNetAlertsCheck.IsChecked == true,
                EnableLanRemote = EnableLanRemoteCheck.IsChecked == true,
                LanRemotePort = remotePort,
                Island = islandCfg
            };

            var candidateConfig = new AppConfig
            {
                SchemaVersion = AppConfig.CurrentSchemaVersion,
                UnlockHotkey = _slotChords[HotkeySlot.Unlock],
                EnableWindowsAuth = EnableWindowsAuthCheck.IsChecked == true,
                EnableAppPassword = enableAppPass,
                AppPinKind = enableAppPass ? selectedPinKind : _coordinator.CurrentConfig.AppPinKind,
                AppPasswordHash = passwordHash,
                PreferredUnlockMode = preferredMode,
                LastUsedUnlockMethod = _coordinator.CurrentConfig.LastUsedUnlockMethod,
                LockTargets = targetRules,
                ShowLockHud = ShowLockHudCheck.IsChecked == true,
                AutoHideLockNotice = AutoHideLockNoticeCheck.IsChecked == true,
                EnableBlindQuickUnlock = EnableBlindQuickUnlockCheck.IsChecked == true,
                ShowVirtualKeyboardByDefault = ShowVirtualKeyboardCheck.IsChecked == true,
                HideFromSystemTray = HideFromSystemTrayCheck.IsChecked == true,
                RequireAuthOnExitAndSettings = RequireAuthOnExitCheck.IsChecked == true,
                AllowVolumeKeys = AllowVolumeKeysCheck.IsChecked == true,
                AllowMediaKeys = AllowMediaKeysCheck.IsChecked == true,
                SuppressMouseHover = SuppressMouseHoverCheck.IsChecked == true,
                BlockSoftShutdown = BlockSoftShutdownCheck.IsChecked == true,
                PersistAcrossReboot = PersistAcrossRebootCheck.IsChecked == true,
                StartInTrayWithWindows = StartInTrayCheck.IsChecked == true,
                Productivity = productivityCfg,
                Appearance = BuildAppearanceFromDraftAndForm(),
                BotApi = botApiCfg
            };

            OperationResult saveResult = await _coordinator.SaveConfigAsync(candidateConfig);
            if (!saveResult.Success)
            {
                ShowBanner(saveResult.Message, BannerKind.Error);
                return false;
            }

            NewAppPasswordBox.Clear();
            ConfirmAppPasswordBox.Clear();
            LoadFromCoordinator();

            if (showSuccessBanner)
            {
                ShowBanner(saveResult.Message, BannerKind.Success);
            }

            return true;
        }
        finally
        {
            SaveSettingsButton.IsEnabled = true;
        }
    }

    private void OnHideToTrayClick(object sender, RoutedEventArgs e) => Hide();

    private void OnExitApplicationClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator.IsLocked) return;
        ExplicitExitRequested?.Invoke();
    }

    private enum BannerKind
    {
        Info,
        Success,
        Warning,
        Error
    }

    private void ShowBanner(string message, BannerKind kind)
    {
        BannerText.Text = message;
        BannerBorder.Visibility = Visibility.Visible;
        BannerBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)));

        (string bgKey, string borderKey, string fgKey) = kind switch
        {
            BannerKind.Success => ("SuccessSoftBgBrush", "SuccessSoftBorderBrush", "SuccessTextBrush"),
            BannerKind.Warning => ("WarningSoftBgBrush", "WarningSoftBorderBrush", "WarningTextBrush"),
            BannerKind.Error => ("DangerSoftBgBrush", "DangerSoftBorderBrush", "DangerTextBrush"),
            _ => ("InfoSoftBgBrush", "InfoSoftBorderBrush", "InfoTextBrush")
        };

        BannerBorder.SetResourceReference(Border.BackgroundProperty, bgKey);
        BannerBorder.SetResourceReference(Border.BorderBrushProperty, borderKey);
        BannerText.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
