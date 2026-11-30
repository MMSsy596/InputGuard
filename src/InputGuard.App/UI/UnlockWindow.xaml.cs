using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using InputGuard.App.Interop;
using InputGuard.Core.Auth;
using InputGuard.Core.Configuration;
using InputGuard.Core.Runtime;

namespace InputGuard.App.UI;

public partial class UnlockWindow : Window
{
    private const int IdleTimeoutSeconds = 30;
    private const double CardCornerRadiusDip = 28.0;
    private const double CompactWidthDip = 408.0;
    private const double ExpandedKeyboardWidthDip = 492.0;

    private static readonly SolidColorBrush ActiveTabBg = CreateFrozenBrush(0x4A, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush ActiveTabBorder = CreateFrozenBrush(0xE0, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush InactiveTabBg = CreateFrozenBrush(0x00, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush InactiveTabBorder = CreateFrozenBrush(0x00, 0xFF, 0xFF, 0xFF);

    private static readonly string[][] LowerRows =
    {
        new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" },
        new[] { "q", "w", "e", "r", "t", "y", "u", "i", "o", "p" },
        new[] { "a", "s", "d", "f", "g", "h", "j", "k", "l", "-" },
        new[] { "⇧", "z", "x", "c", "v", "b", "n", "m", ".", "⌫" }
    };

    private static readonly string[][] ShiftRows =
    {
        new[] { "!", "@", "#", "$", "%", "^", "&", "*", "(", ")" },
        new[] { "Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P" },
        new[] { "A", "S", "D", "F", "G", "H", "J", "K", "L", "_" },
        new[] { "⇧", "Z", "X", "C", "V", "B", "N", "M", "@", "⌫" }
    };

    private static readonly string[][] SymbolRows =
    {
        new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" },
        new[] { "!", "@", "#", "$", "%", "^", "&", "*", "(", ")" },
        new[] { "-", "_", "=", "+", "[", "]", "\\", ";", ":", "'" },
        new[] { "ABC", "\"", ",", ".", "/", "?", "`", "~", "|", "⌫" }
    };

    private readonly LockCoordinator _coordinator;
    private readonly InputFilterService _inputFilterService;
    private readonly IFingerprintSensorService _fingerprintService;
    private readonly IWindowsCredentialVerifier _windowsVerifier;
    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _caretBlinkTimer;
    private readonly StringBuilder _passwordBuffer = new(64);

    private enum DialogPurpose
    {
        UnlockSession = 0,
        VerifyOwnerAction = 1
    }

    private CancellationTokenSource? _fingerprintLoopCts;
    private TaskCompletionSource<bool>? _ownerVerifyTcs;
    private DialogPurpose _purpose = DialogPurpose.UnlockSession;
    private DateTimeOffset _lastInteractionUtc;
    private bool _isBusyVerifying;
    private bool _hasDirectFingerprint;
    private bool _isPeekingPassword;
    private bool _isVirtualKeyboardOpen;
    private bool _vkShiftActive;
    private bool _vkSymbolsActive;
    private bool _vkNumericPinPadActive;
    private UnlockInputMode _activeMode = UnlockInputMode.Keyboard;

    public UnlockWindow(
        LockCoordinator coordinator,
        InputFilterService inputFilterService,
        IFingerprintSensorService fingerprintService,
        IWindowsCredentialVerifier windowsVerifier)
    {
        InitializeComponent();

        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _inputFilterService = inputFilterService ?? throw new ArgumentNullException(nameof(inputFilterService));
        _fingerprintService = fingerprintService ?? throw new ArgumentNullException(nameof(fingerprintService));
        _windowsVerifier = windowsVerifier ?? throw new ArgumentNullException(nameof(windowsVerifier));

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tickTimer.Tick += OnTick;

        _caretBlinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _caretBlinkTimer.Tick += (_, _) =>
        {
            BlinkingCaret.Opacity = BlinkingCaret.Opacity > 0.5 ? 0.08 : 1.0;
        };

        // Wire fallback key routing from WH_KEYBOARD_LL so even if focus was delayed, zero keys are ever lost
        _inputFilterService.RoutedPromptCharTyped += OnRoutedCharFromHook;
        _inputFilterService.RoutedPromptBackspace += OnRoutedBackspaceFromHook;
        _inputFilterService.RoutedPromptSubmit += OnRoutedSubmitFromHook;

        IsVisibleChanged += OnWindowVisibleChanged;
        SizeChanged += (_, _) =>
        {
            CenterOnPrimaryScreen();
            ApplyCardGlass();
        };
        DpiChanged += (_, _) => ApplyCardGlass();
        Loaded += (_, _) => ApplyCardGlass();
        Closed += (_, _) =>
        {
            _inputFilterService.RoutedPromptCharTyped -= OnRoutedCharFromHook;
            _inputFilterService.RoutedPromptBackspace -= OnRoutedBackspaceFromHook;
            _inputFilterService.RoutedPromptSubmit -= OnRoutedSubmitFromHook;
        };

        RebuildVirtualKeyboardGrid();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        UpdateRegisteredHandle();
        ApplyCardGlass();
    }

    public void PresentPrompt()
    {
        _purpose = DialogPurpose.UnlockSession;
        _ownerVerifyTcs?.TrySetResult(false);
        _ownerVerifyTcs = null;

        DialogTitleText.Text = "Mở khóa";
        SubmitButton.Content = "Mở khóa";
        FallbackHelloPinButton.Content = "Mở bằng mã PIN Windows Hello";

        PresentDialogCore(customSubtitle: null);
    }

    public Task<bool> RequestOwnerVerificationAsync(string title, string subtitle)
    {
        if (_purpose == DialogPurpose.VerifyOwnerAction && _ownerVerifyTcs is not null && IsVisible)
        {
            EnsureWindowForegroundFocus();
            return _ownerVerifyTcs.Task;
        }

        _purpose = DialogPurpose.VerifyOwnerAction;
        _ownerVerifyTcs?.TrySetResult(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ownerVerifyTcs = tcs;

        DialogTitleText.Text = title;
        SubmitButton.Content = "Xác nhận";
        FallbackHelloPinButton.Content = "Xác nhận bằng Windows Hello";

        PresentDialogCore(customSubtitle: subtitle);
        return tcs.Task;
    }

    private async void PresentDialogCore(string? customSubtitle)
    {
        StopFingerprintCaptureLoop();

        _lastInteractionUtc = DateTimeOffset.UtcNow;
        ClearPasswordBuffer();
        FeedbackBorder.Visibility = Visibility.Collapsed;

        AppConfig cfg = _coordinator.CurrentConfig;
        bool allowWinAuth = cfg.EnableWindowsAuth || _coordinator.IsConfigCorrupted;
        bool allowAppPass = !_coordinator.IsConfigCorrupted
            && cfg.EnableAppPassword
            && cfg.AppPasswordHash?.IsStructurallyValid() == true;

        _hasDirectFingerprint = allowWinAuth && _fingerprintService.IsSensorEnrolledForCurrentUser();
        UnlockInputMode initialMode = DetectInitialMode(cfg, allowAppPass, allowWinAuth, _hasDirectFingerprint);

        _vkNumericPinPadActive = allowAppPass && cfg.AppPinKind is AppCredentialKind.Pin4Digits or AppCredentialKind.Pin6Digits;
        _vkShiftActive = false;
        _vkSymbolsActive = false;
        RebuildVirtualKeyboardGrid();

        PlaceholderText.Text = (allowAppPass, cfg.AppPinKind) switch
        {
            (true, AppCredentialKind.Pin4Digits) => "Nhập mã PIN 4 số...",
            (true, AppCredentialKind.Pin6Digits) => "Nhập mã PIN 6 số...",
            (true, _) => "Nhập mật khẩu / mã PIN ứng dụng...",
            _ => "Nhập mật khẩu tài khoản Windows..."
        };

        ModeSegmentedBar.Visibility = _hasDirectFingerprint ? Visibility.Visible : Visibility.Collapsed;
        InlineFingerprintQuickButton.Visibility = _hasDirectFingerprint ? Visibility.Visible : Visibility.Collapsed;
        FallbackHelloPinButton.Visibility = Visibility.Collapsed;

        SetVirtualKeyboardExpanded(cfg.ShowVirtualKeyboardByDefault, animate: false);
        if (!string.IsNullOrWhiteSpace(customSubtitle))
        {
            DetectedMethodText.Text = customSubtitle;
        }
        else
        {
            UpdateDetectedSubtitle(allowAppPass, allowWinAuth, _hasDirectFingerprint);
        }

        SwitchModeUi(initialMode, animate: false);
        RefreshCooldownUi();

        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        CenterOnPrimaryScreen();
        UpdateRegisteredHandle();
        ApplyCardGlass();

        EnsureWindowForegroundFocus();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsVisible && !_coordinator.IsWindowsHelloPromptActive)
            {
                EnsureWindowForegroundFocus();
            }
        });

        PlayEntranceBloomAnimation();
        _tickTimer.Start();
        _caretBlinkTimer.Start();

        if (_hasDirectFingerprint)
        {
            StartDirectFingerprintLoop();
        }

        if (allowWinAuth)
        {
            var cap = await _windowsVerifier.GetCapabilityAsync();
            if (IsVisible && cap.IsWindowsHelloReady)
            {
                FallbackHelloPinButton.Visibility = Visibility.Visible;
            }
        }
    }

    public void HidePrompt()
    {
        _tickTimer.Stop();
        _caretBlinkTimer.Stop();
        StopFingerprintCaptureLoop();
        StopSensorPulseAnimation();
        _inputFilterService.SetUnlockWindowHandle(0);
        ClearPasswordBuffer();

        if (_ownerVerifyTcs is not null)
        {
            _ownerVerifyTcs.TrySetResult(false);
            _ownerVerifyTcs = null;
        }

        if (IsVisible)
        {
            Hide();
        }
    }

    private void DismissCurrentDialog()
    {
        if (_purpose == DialogPurpose.VerifyOwnerAction)
        {
            var tcs = _ownerVerifyTcs;
            _ownerVerifyTcs = null;
            HidePrompt();
            tcs?.TrySetResult(false);
        }
        else
        {
            _coordinator.DismissUnlockPrompt();
        }
    }

    private void CompleteOwnerVerificationSuccess()
    {
        var tcs = _ownerVerifyTcs;
        _ownerVerifyTcs = null;
        HidePrompt();
        tcs?.TrySetResult(true);
    }

    public void RaiseTopmostNoActivate()
    {
        if (!IsVisible)
        {
            return;
        }

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    private void EnsureWindowForegroundFocus()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            WindowFocusHelper.ForceForegroundWindow(hwnd);
        }

        Activate();
        Focus();
    }

    private void OnRoutedCharFromHook(char ch)
    {
        if (!IsVisible || _isBusyVerifying)
        {
            return;
        }

        EnsureWindowForegroundFocus();
        if (_activeMode == UnlockInputMode.Fingerprint)
        {
            SwitchModeUi(UnlockInputMode.Keyboard, animate: true);
        }

        AppendPasswordChar(ch);
    }

    private void OnRoutedBackspaceFromHook()
    {
        if (!IsVisible || _isBusyVerifying)
        {
            return;
        }

        EnsureWindowForegroundFocus();
        if (_activeMode == UnlockInputMode.Fingerprint)
        {
            SwitchModeUi(UnlockInputMode.Keyboard, animate: true);
        }

        RemoveLastPasswordChar();
    }

    private void OnRoutedSubmitFromHook()
    {
        if (!IsVisible || _isBusyVerifying)
        {
            return;
        }

        EnsureWindowForegroundFocus();
        _ = SubmitCurrentPasswordAsync();
    }

    private void OnPasswordFieldClick(object sender, MouseButtonEventArgs e)
    {
        _lastInteractionUtc = DateTimeOffset.UtcNow;
        EnsureWindowForegroundFocus();
    }

    private void OnWindowPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_isBusyVerifying || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        _lastInteractionUtc = DateTimeOffset.UtcNow;
        if (_activeMode == UnlockInputMode.Fingerprint)
        {
            SwitchModeUi(UnlockInputMode.Keyboard, animate: true);
        }

        foreach (char ch in e.Text)
        {
            if (!char.IsControl(ch))
            {
                AppendPasswordChar(ch);
            }
        }

        e.Handled = true;
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        _lastInteractionUtc = DateTimeOffset.UtcNow;

        if (e.Key == Key.Escape && !_isBusyVerifying)
        {
            e.Handled = true;
            DismissCurrentDialog();
            return;
        }

        if (_isBusyVerifying)
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Return)
        {
            e.Handled = true;
            _ = SubmitCurrentPasswordAsync();
            return;
        }

        if (e.Key == Key.Back)
        {
            e.Handled = true;
            if (_activeMode == UnlockInputMode.Fingerprint)
            {
                SwitchModeUi(UnlockInputMode.Keyboard, animate: true);
            }
            RemoveLastPasswordChar();
            return;
        }

        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            ClearPasswordBuffer();
            return;
        }

        if (e.Key == Key.Space)
        {
            e.Handled = true;
            if (_activeMode == UnlockInputMode.Fingerprint)
            {
                SwitchModeUi(UnlockInputMode.Keyboard, animate: true);
            }
            AppendPasswordChar(' ');
        }
    }

    private void AppendPasswordChar(char ch)
    {
        if (_passwordBuffer.Length >= PasswordHasher.MaxPasswordLength)
        {
            return;
        }

        _passwordBuffer.Append(ch);
        FeedbackBorder.Visibility = Visibility.Collapsed;
        RefreshMaskedPasswordUi();
        TryAutoSubmitNumericPinIfComplete();
    }

    private void TryAutoSubmitNumericPinIfComplete()
    {
        if (_isBusyVerifying)
        {
            return;
        }

        AppConfig cfg = _coordinator.CurrentConfig;
        if (_coordinator.IsConfigCorrupted || !cfg.EnableAppPassword || cfg.AppPasswordHash is null)
        {
            return;
        }

        int targetDigits = cfg.AppPinKind switch
        {
            AppCredentialKind.Pin4Digits => 4,
            AppCredentialKind.Pin6Digits => 6,
            _ => 0
        };

        if (targetDigits == 0 || _passwordBuffer.Length != targetDigits)
        {
            return;
        }

        string candidate = _passwordBuffer.ToString();
        if (!PasswordHasher.IsAsciiDigitsOnly(candidate))
        {
            return;
        }

        // If Windows Auth is also enabled, only auto-submit when PIN matches (so typing a longer Windows password isn't interrupted)
        if (cfg.EnableWindowsAuth && !PasswordHasher.VerifyPassword(candidate, cfg.AppPasswordHash))
        {
            return;
        }

        _ = SubmitCurrentPasswordAsync();
    }

    private void RemoveLastPasswordChar()
    {
        if (_passwordBuffer.Length > 0)
        {
            _passwordBuffer.Length--;
            RefreshMaskedPasswordUi();
        }
    }

    private void ClearPasswordBuffer()
    {
        for (int i = 0; i < _passwordBuffer.Length; i++)
        {
            _passwordBuffer[i] = '\0';
        }

        _passwordBuffer.Clear();
        _isPeekingPassword = false;
        RefreshMaskedPasswordUi();
    }

    private void RefreshMaskedPasswordUi()
    {
        int len = _passwordBuffer.Length;
        PlaceholderText.Visibility = len == 0 ? Visibility.Visible : Visibility.Collapsed;
        PeekPasswordButton.Visibility = len > 0 ? Visibility.Visible : Visibility.Collapsed;

        MaskedPasswordText.Text = len == 0
            ? string.Empty
            : _isPeekingPassword
                ? _passwordBuffer.ToString()
                : new string('•', len);

        BlinkingCaret.Opacity = 1.0;
    }

    private void OnPeekDown(object sender, MouseButtonEventArgs e)
    {
        _lastInteractionUtc = DateTimeOffset.UtcNow;
        _isPeekingPassword = true;
        RefreshMaskedPasswordUi();
    }

    private void OnPeekUp(object sender, MouseButtonEventArgs e)
    {
        _isPeekingPassword = false;
        RefreshMaskedPasswordUi();
    }

    private void OnPeekLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isPeekingPassword)
        {
            _isPeekingPassword = false;
            RefreshMaskedPasswordUi();
        }
    }

    private void OnToggleVirtualKeyboardClick(object sender, RoutedEventArgs e)
    {
        _lastInteractionUtc = DateTimeOffset.UtcNow;
        SetVirtualKeyboardExpanded(!_isVirtualKeyboardOpen, animate: true);
        EnsureWindowForegroundFocus();
    }

    private void SetVirtualKeyboardExpanded(bool expanded, bool animate)
    {
        _isVirtualKeyboardOpen = expanded;
        Width = expanded && _activeMode == UnlockInputMode.Keyboard && !_vkNumericPinPadActive
            ? ExpandedKeyboardWidthDip
            : CompactWidthDip;

        VirtualKeyboardDrawer.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleVirtualKeyboardButton.Background = expanded ? ActiveTabBg : CreateFrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
        ToggleVirtualKeyboardButton.BorderBrush = expanded ? ActiveTabBorder : CreateFrozenBrush(0x99, 0xFF, 0xFF, 0xFF);

        if (expanded && animate)
        {
            VirtualKeyboardDrawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)));
        }

        UpdateLayout();
        CenterOnPrimaryScreen();
        ApplyCardGlass();
    }

    private void RebuildVirtualKeyboardGrid()
    {
        VirtualKeyboardRowsHost.Children.Clear();

        if (_vkNumericPinPadActive)
        {
            string[][] pinRows =
            {
                new[] { "1", "2", "3" },
                new[] { "4", "5", "6" },
                new[] { "7", "8", "9" },
                new[] { "QWERTY", "0", "⌫" }
            };

            foreach (string[] row in pinRows)
            {
                var grid = new UniformGrid { Columns = 3 };
                foreach (string token in row)
                {
                    var btn = new System.Windows.Controls.Button
                    {
                        Content = token,
                        Height = 40,
                        FontSize = token == "QWERTY" ? 11.5 : 16,
                        Style = (Style)FindResource("VirtualKeyButtonStyle")
                    };
                    string captured = token;
                    btn.Click += (_, _) => OnVirtualKeyClick(captured);
                    grid.Children.Add(btn);
                }

                VirtualKeyboardRowsHost.Children.Add(grid);
            }

            return;
        }

        string[][] activeRows = _vkSymbolsActive
            ? SymbolRows
            : _vkShiftActive
                ? ShiftRows
                : LowerRows;

        foreach (string[] row in activeRows)
        {
            var grid = new UniformGrid { Columns = row.Length };
            foreach (string token in row)
            {
                var btn = new System.Windows.Controls.Button
                {
                    Content = token,
                    Style = (Style)FindResource("VirtualKeyButtonStyle")
                };

                if (token == "⇧" && _vkShiftActive)
                {
                    btn.FontWeight = FontWeights.ExtraBold;
                }

                string captured = token;
                btn.Click += (_, _) => OnVirtualKeyClick(captured);
                grid.Children.Add(btn);
            }

            VirtualKeyboardRowsHost.Children.Add(grid);
        }

        // Bottom row: ?123 | Space | Xóa hết
        var bottomGrid = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3.2, GridUnitType.Star) });
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });

        var symToggleBtn = new System.Windows.Controls.Button
        {
            Content = _vkSymbolsActive ? "ABC" : "?123",
            Style = (Style)FindResource("VirtualKeyButtonStyle")
        };
        symToggleBtn.Click += (_, _) => OnVirtualKeyClick("SYM_TOGGLE");
        Grid.SetColumn(symToggleBtn, 0);

        var spaceBtn = new System.Windows.Controls.Button
        {
            Content = "Dấu cách",
            Style = (Style)FindResource("VirtualKeyButtonStyle")
        };
        spaceBtn.Click += (_, _) => OnVirtualKeyClick("SPACE");
        Grid.SetColumn(spaceBtn, 1);

        var clearBtn = new System.Windows.Controls.Button
        {
            Content = "Xóa hết",
            Style = (Style)FindResource("VirtualKeyButtonStyle")
        };
        clearBtn.Click += (_, _) => OnVirtualKeyClick("CLEAR");
        Grid.SetColumn(clearBtn, 2);

        bottomGrid.Children.Add(symToggleBtn);
        bottomGrid.Children.Add(spaceBtn);
        bottomGrid.Children.Add(clearBtn);
        VirtualKeyboardRowsHost.Children.Add(bottomGrid);
    }

    private void OnVirtualKeyClick(string keyToken)
    {
        _lastInteractionUtc = DateTimeOffset.UtcNow;
        if (_isBusyVerifying)
        {
            return;
        }

        switch (keyToken)
        {
            case "⇧":
                _vkShiftActive = !_vkShiftActive;
                RebuildVirtualKeyboardGrid();
                break;

            case "ABC":
            case "SYM_TOGGLE":
                _vkSymbolsActive = !_vkSymbolsActive;
                _vkShiftActive = false;
                RebuildVirtualKeyboardGrid();
                break;

            case "QWERTY":
                _vkNumericPinPadActive = false;
                RebuildVirtualKeyboardGrid();
                SetVirtualKeyboardExpanded(_isVirtualKeyboardOpen, animate: false);
                break;

            case "⌫":
                RemoveLastPasswordChar();
                break;

            case "CLEAR":
                ClearPasswordBuffer();
                break;

            case "SPACE":
                AppendPasswordChar(' ');
                break;

            default:
                if (keyToken.Length == 1)
                {
                    AppendPasswordChar(keyToken[0]);
                }
                break;
        }

        EnsureWindowForegroundFocus();
    }

    private UnlockInputMode DetectInitialMode(
        AppConfig cfg,
        bool allowAppPass,
        bool allowWinAuth,
        bool hasFingerprint)
    {
        if (!hasFingerprint)
        {
            return UnlockInputMode.Keyboard;
        }

        if (cfg.PreferredUnlockMode == UnlockInputMode.Fingerprint)
        {
            return UnlockInputMode.Fingerprint;
        }

        if (cfg.PreferredUnlockMode == UnlockInputMode.Keyboard)
        {
            return UnlockInputMode.Keyboard;
        }

        if (cfg.LastUsedUnlockMethod == UnlockMethod.DirectFingerprint)
        {
            return UnlockInputMode.Fingerprint;
        }

        if (cfg.LastUsedUnlockMethod is UnlockMethod.AppPassword or UnlockMethod.WindowsPassword)
        {
            return UnlockInputMode.Keyboard;
        }

        if (!allowAppPass && allowWinAuth && _coordinator.CurrentSessionIdentity.HasBlankWindowsPasswordWarning)
        {
            return UnlockInputMode.Fingerprint;
        }

        return UnlockInputMode.Keyboard;
    }

    private void UpdateDetectedSubtitle(bool allowAppPass, bool allowWinAuth, bool hasFingerprint)
    {
        string appPinDesc = _coordinator.CurrentConfig.AppPinKind switch
        {
            AppCredentialKind.Pin4Digits => "PIN 4 số",
            AppCredentialKind.Pin6Digits => "PIN 6 số",
            _ => "PIN kết hợp / Mật khẩu App"
        };

        DetectedMethodText.Text = (allowAppPass, allowWinAuth, hasFingerprint) switch
        {
            (true, false, _) => $"Đã nhận diện: {appPinDesc}",
            (false, true, true) => "Đã nhận diện: Vân tay hoặc Mật khẩu Windows",
            (false, true, false) => "Đã nhận diện: Mật khẩu tài khoản Windows",
            (true, true, true) => $"{appPinDesc} / Windows hoặc chạm Vân tay",
            _ => "Nhập mã PIN hoặc mật khẩu để mở khóa"
        };
    }

    private void SwitchModeUi(UnlockInputMode mode, bool animate)
    {
        _activeMode = mode == UnlockInputMode.Fingerprint && _hasDirectFingerprint
            ? UnlockInputMode.Fingerprint
            : UnlockInputMode.Keyboard;

        bool isFp = _activeMode == UnlockInputMode.Fingerprint;
        Width = !isFp && _isVirtualKeyboardOpen ? ExpandedKeyboardWidthDip : CompactWidthDip;

        KeyboardModePanel.Visibility = isFp ? Visibility.Collapsed : Visibility.Visible;
        FingerprintModePanel.Visibility = isFp ? Visibility.Visible : Visibility.Collapsed;

        KeyboardModeTabButton.Background = isFp ? InactiveTabBg : ActiveTabBg;
        KeyboardModeTabButton.BorderBrush = isFp ? InactiveTabBorder : ActiveTabBorder;

        FingerprintModeTabButton.Background = isFp ? ActiveTabBg : InactiveTabBg;
        FingerprintModeTabButton.BorderBrush = isFp ? ActiveTabBorder : InactiveTabBorder;

        if (isFp)
        {
            FingerprintInstructionText.Text = "Chạm cảm biến vân tay để mở khóa ngay";
            StartSensorPulseAnimation();
            if (animate)
            {
                FingerprintModePanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(180)));
                FingerprintPanelSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
        }
        else
        {
            StopSensorPulseAnimation();
            if (animate)
            {
                KeyboardModePanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(180)));
                KeyboardPanelSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
        }

        UpdateLayout();
        CenterOnPrimaryScreen();
        ApplyCardGlass();
    }

    private void OnSelectKeyboardModeClick(object sender, RoutedEventArgs e)
    {
        _lastInteractionUtc = DateTimeOffset.UtcNow;
        SwitchModeUi(UnlockInputMode.Keyboard, animate: true);
        EnsureWindowForegroundFocus();
    }

    private void OnSelectFingerprintModeClick(object sender, RoutedEventArgs e)
    {
        _lastInteractionUtc = DateTimeOffset.UtcNow;
        FeedbackBorder.Visibility = Visibility.Collapsed;
        SwitchModeUi(UnlockInputMode.Fingerprint, animate: true);
        EnsureWindowForegroundFocus();

        if (_hasDirectFingerprint && (_fingerprintLoopCts is null || _fingerprintLoopCts.IsCancellationRequested))
        {
            StartDirectFingerprintLoop();
        }
    }

    private void StartDirectFingerprintLoop()
    {
        StopFingerprintCaptureLoop();
        var cts = new CancellationTokenSource();
        _fingerprintLoopCts = cts;
        _ = RunDirectFingerprintLoopAsync(cts.Token);
    }

    private void StopFingerprintCaptureLoop()
    {
        if (_fingerprintLoopCts is not null)
        {
            try { _fingerprintLoopCts.Cancel(); } catch { /* ignore */ }
            _fingerprintLoopCts.Dispose();
            _fingerprintLoopCts = null;
        }
    }

    private async Task RunDirectFingerprintLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(75, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!token.IsCancellationRequested && IsVisible
               && (_purpose == DialogPurpose.VerifyOwnerAction || _coordinator.IsLocked))
        {
            if (_coordinator.AttemptLimiter.IsLockedOut(out _))
            {
                try { await Task.Delay(500, token); } catch (OperationCanceledException) { break; }
                continue;
            }

            string? expectedSid = _purpose == DialogPurpose.UnlockSession
                ? _coordinator.CurrentRuntimeState.LockedByUserSid
                : _coordinator.CurrentSessionIdentity.UserSid;

            bool requireForegroundFocus = _purpose == DialogPurpose.VerifyOwnerAction;
            DirectFingerprintResult result = await _fingerprintService.CaptureAndVerifyAsync(
                expectedSid,
                requireForegroundFocus,
                token);

            if (token.IsCancellationRequested || !IsVisible
                || (_purpose == DialogPurpose.UnlockSession && !_coordinator.IsLocked))
            {
                break;
            }

            switch (result)
            {
                case DirectFingerprintResult.Matched:
                {
                    _lastInteractionUtc = DateTimeOffset.UtcNow;
                    UnlockOutcome outcome = _purpose == DialogPurpose.VerifyOwnerAction
                        ? await _coordinator.VerifyOwnerDirectFingerprintAsync(sensorMatched: true, token)
                        : await _coordinator.CompleteDirectFingerprintAttemptAsync(sensorMatched: true, token);

                    if (outcome.Status == UnlockStatus.Succeeded)
                    {
                        if (_purpose == DialogPurpose.VerifyOwnerAction)
                        {
                            CompleteOwnerVerificationSuccess();
                        }
                        return;
                    }

                    ShowErrorWithShake(outcome.Message);
                    RefreshCooldownUi();
                    break;
                }

                case DirectFingerprintResult.NoMatch:
                {
                    _lastInteractionUtc = DateTimeOffset.UtcNow;
                    UnlockOutcome outcome = _purpose == DialogPurpose.VerifyOwnerAction
                        ? await _coordinator.VerifyOwnerDirectFingerprintAsync(sensorMatched: false, token)
                        : await _coordinator.CompleteDirectFingerprintAttemptAsync(sensorMatched: false, token);

                    ShowErrorWithShake(outcome.Message);
                    RefreshCooldownUi();
                    break;
                }

                case DirectFingerprintResult.BadCapture:
                    _lastInteractionUtc = DateTimeOffset.UtcNow;
                    if (_activeMode == UnlockInputMode.Fingerprint)
                    {
                        FingerprintInstructionText.Text = "Chưa đọc rõ vân tay, hãy chạm lại cảm biến...";
                    }
                    else
                    {
                        ShowError("Chưa đọc rõ vân tay, hãy chạm lại cảm biến.");
                    }
                    break;

                case DirectFingerprintResult.TransientRetry:
                    try { await Task.Delay(450, token); } catch (OperationCanceledException) { return; }
                    break;

                default:
                    return;
            }
        }
    }

    private void OnWindowVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateRegisteredHandle();
        if (IsVisible)
        {
            ApplyCardGlass();
        }
        else
        {
            StopFingerprintCaptureLoop();
        }
    }

    private void ApplyCardGlass()
    {
        if (!IsVisible)
        {
            return;
        }

        LiquidGlassHelper.EnableClearLiquidGlass(this);
        LiquidGlassHelper.ApplyRoundedRegion(this, CardCornerRadiusDip);
    }

    private void UpdateRegisteredHandle()
    {
        nint hwnd = IsVisible ? new WindowInteropHelper(this).Handle : 0;
        _inputFilterService.SetUnlockWindowHandle(hwnd);
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        await SubmitCurrentPasswordAsync();
    }

    private async Task SubmitCurrentPasswordAsync()
    {
        if (_isBusyVerifying)
        {
            return;
        }

        _lastInteractionUtc = DateTimeOffset.UtcNow;
        string candidate = _passwordBuffer.ToString();

        SetBusy(true);
        try
        {
            UnlockOutcome outcome = _purpose == DialogPurpose.VerifyOwnerAction
                ? await _coordinator.VerifyOwnerPasswordAsync(candidate)
                : await _coordinator.TryUnlockWithPasswordAsync(candidate);

            if (outcome.Status == UnlockStatus.Succeeded)
            {
                StopFingerprintCaptureLoop();
                ClearPasswordBuffer();
                if (_purpose == DialogPurpose.VerifyOwnerAction)
                {
                    CompleteOwnerVerificationSuccess();
                }
                return;
            }

            ClearPasswordBuffer();
            ShowErrorWithShake(outcome.Message);
            RefreshCooldownUi();
            EnsureWindowForegroundFocus();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnFallbackWindowsHelloClick(object sender, RoutedEventArgs e)
    {
        if (_isBusyVerifying || !IsVisible)
        {
            return;
        }

        // Release direct WinBio session BEFORE launching Windows Hello so CredentialUIBroker has exclusive sensor access
        StopFingerprintCaptureLoop();

        _lastInteractionUtc = DateTimeOffset.UtcNow;
        nint hwnd = new WindowInteropHelper(this).Handle;

        SetBusy(true);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            UnlockOutcome outcome = _purpose == DialogPurpose.VerifyOwnerAction
                ? await _coordinator.VerifyOwnerWindowsHelloAsync(hwnd, cts.Token)
                : await _coordinator.TryUnlockWithWindowsHelloAsync(hwnd, cts.Token);

            if (outcome.Status == UnlockStatus.Succeeded)
            {
                if (_purpose == DialogPurpose.VerifyOwnerAction)
                {
                    CompleteOwnerVerificationSuccess();
                }
                return;
            }

            if (outcome.Status != UnlockStatus.Canceled)
            {
                ShowErrorWithShake(outcome.Message);
            }

            RefreshCooldownUi();
            EnsureWindowForegroundFocus();
            if (_hasDirectFingerprint && IsVisible)
            {
                StartDirectFingerprintLoop();
            }
        }
        finally
        {
            _lastInteractionUtc = DateTimeOffset.UtcNow;
            SetBusy(false);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (!_isBusyVerifying)
        {
            DismissCurrentDialog();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            _tickTimer.Stop();
            return;
        }

        // Immediately release VerifyOwnerAction dialog if Windows switched to Win+L / Ctrl+Alt+Del Secure Desktop
        if (_purpose == DialogPurpose.VerifyOwnerAction && !NativeMethods.IsInteractiveUserDesktopActive())
        {
            DismissCurrentDialog();
            return;
        }

        RefreshCooldownUi();

        if (_isBusyVerifying || _coordinator.IsWindowsHelloPromptActive)
        {
            _lastInteractionUtc = DateTimeOffset.UtcNow;
            return;
        }

        TimeSpan idle = DateTimeOffset.UtcNow - _lastInteractionUtc;
        if (idle.TotalSeconds >= IdleTimeoutSeconds)
        {
            DismissCurrentDialog();
        }
    }

    private void RefreshCooldownUi()
    {
        if (_coordinator.AttemptLimiter.IsLockedOut(out TimeSpan remaining))
        {
            ShowError($"Đang tạm khóa thử lại. Chờ {Math.Ceiling(remaining.TotalSeconds):0} giây.");
            SubmitButton.IsEnabled = false;
            FallbackHelloPinButton.IsEnabled = false;
        }
        else if (!_isBusyVerifying)
        {
            SubmitButton.IsEnabled = true;
            FallbackHelloPinButton.IsEnabled = true;
        }
    }

    private void SetBusy(bool busy)
    {
        _isBusyVerifying = busy;
        SubmitButton.IsEnabled = !busy;
        FallbackHelloPinButton.IsEnabled = !busy;
        VirtualKeyboardDrawer.IsEnabled = !busy;
    }

    private void ShowError(string message)
    {
        FeedbackText.Text = message;
        FeedbackBorder.Visibility = Visibility.Visible;
    }

    private void ShowErrorWithShake(string message)
    {
        ShowError(message);
        PlayErrorShakeAnimation();
    }

    private void PlayEntranceBloomAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.90, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.90, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        CardTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)));
    }

    private void PlayErrorShakeAnimation()
    {
        var shake = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(340)
        };
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0.0)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(-11, KeyTime.FromPercent(0.16)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(10, KeyTime.FromPercent(0.34)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(-7, KeyTime.FromPercent(0.52)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(6, KeyTime.FromPercent(0.70)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(-3, KeyTime.FromPercent(0.86)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));

        CardTranslate.BeginAnimation(TranslateTransform.XProperty, shake);
    }

    private void StartSensorPulseAnimation()
    {
        var anim = new DoubleAnimation(0.94, 1.07, TimeSpan.FromMilliseconds(900))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        SensorPulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        SensorPulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void StopSensorPulseAnimation()
    {
        SensorPulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SensorPulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        SensorPulseScale.ScaleX = 1.0;
        SensorPulseScale.ScaleY = 1.0;
    }

    private void CenterOnPrimaryScreen()
    {
        Rect workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : 290;
        Left = workArea.Left + (workArea.Width - w) / 2;
        Top = workArea.Top + (workArea.Height - h) / 2;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
