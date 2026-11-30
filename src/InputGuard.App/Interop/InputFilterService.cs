using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using InputGuard.Core.Input;
using InputGuard.Core.Runtime;
using Microsoft.Win32;

namespace InputGuard.App.Interop;

/// <summary>
/// Manages Win32 low-level keyboard and mouse filtering on a dedicated, high-priority
/// Win32-only message pump thread ("InputGuardHookPump") isolated from WPF UI/DWM stalls,
/// preventing Windows' 300ms LowLevelHooksTimeout from ever silently detaching lock hooks.
/// Includes automatic self-healing re-hook across Windows sleep/resume and session unlock.
/// </summary>
public sealed class InputFilterService : IInputFilterService, IDisposable
{
    private const long BlockedPulseThrottleMs = 400;
    private const uint LLKHF_EXTENDED = 0x01;
    private const uint LLKHF_INJECTED = 0x10;
    private const int EmergencyDualHoldMs = 3000;

    private const uint PM_NOREMOVE = 0x0000;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_APP_REHOOK = 0x8001;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public NativeMethods.POINT pt;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

    private sealed class HookActivationState
    {
        public readonly ManualResetEventSlim Ready = new(false);
        public Exception? StartupError;
    }

    private readonly NativeMethods.LowLevelProc _keyboardProc;
    private readonly NativeMethods.LowLevelProc _mouseProc;
    private readonly StealthPasswordBuffer _stealthBuffer = new();
    private readonly RawInputDeviceTracker _rawDeviceTracker;
    private readonly ConcurrentDictionary<uint, bool> _brokerPidCache = new();
    private readonly object _lifecycleLock = new();

    private Thread? _hookThread;
    private uint _hookThreadId;
    private nint _keyboardHook;
    private nint _mouseHook;
    private volatile LockCoordinator? _coordinator;
    private nint _unlockWindowHandle;
    private nint _hudWindowHandle;
    private long _lastBlockedPulseTickMs;

    private volatile bool _leftMousePhysicallyDown;
    private volatile bool _rightMousePhysicallyDown;
    private volatile bool _capsLockSeededOnActivate;
    private CancellationTokenSource? _emergencyHoldCts;
    private bool _disposed;

    public InputFilterService(RawInputDeviceTracker rawDeviceTracker)
    {
        _rawDeviceTracker = rawDeviceTracker ?? throw new ArgumentNullException(nameof(rawDeviceTracker));
        _keyboardProc = KeyboardCallback;
        _mouseProc = MouseCallback;

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public bool IsActive =>
        Volatile.Read(ref _keyboardHook) != 0 && Volatile.Read(ref _mouseHook) != 0;

    public event Action? UnlockPromptRequested;
    public event Action? UnlockPromptDismissRequested;
    public event Action? BlockedInputAttempted;

    public event Action<IReadOnlyList<string>, bool>? BlindPasswordTyped;

    public event Action<char>? RoutedPromptCharTyped;
    public event Action? RoutedPromptBackspace;
    public event Action? RoutedPromptSubmit;

    public void AttachCoordinator(LockCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    public void SetUnlockWindowHandle(nint hwnd)
    {
        Volatile.Write(ref _unlockWindowHandle, hwnd);
        _stealthBuffer.Reset();
        CancelEmergencyHoldTimer();
    }

    public void SetHudWindowHandle(nint hwnd)
    {
        Volatile.Write(ref _hudWindowHandle, hwnd);
    }

    public void ResetStealthBuffer()
    {
        _stealthBuffer.Reset();
    }

    public void Activate()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || IsActive)
            {
                return;
            }

            _rawDeviceTracker.EnsureStarted();
            _stealthBuffer.Reset();
            _leftMousePhysicallyDown = false;
            _rightMousePhysicallyDown = false;
            CancelEmergencyHoldTimer();

            // Sample CapsLock on the caller/UI thread and release any stuck Ctrl/Alt/Shift modifiers BEFORE hooking
            _capsLockSeededOnActivate = (NativeMethods.GetKeyState(VirtualKeys.Capital) & 0x0001) != 0;
            ReleaseLatchedOsModifiers();

            var startup = new HookActivationState();
            var thread = new Thread(HookThreadMain)
            {
                Name = "InputGuardHookPump",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            _hookThread = thread;
            thread.Start(startup);

            if (!startup.Ready.Wait(2500))
            {
                StopHookThreadLocked();
                throw new Win32Exception("Hết thời gian chờ khởi tạo luồng lọc bàn phím/chuột.");
            }

            startup.Ready.Dispose();

            if (startup.StartupError is not null)
            {
                StopHookThreadLocked();
                throw startup.StartupError;
            }
        }
    }

    public void Deactivate()
    {
        lock (_lifecycleLock)
        {
            _stealthBuffer.Reset();
            _leftMousePhysicallyDown = false;
            _rightMousePhysicallyDown = false;
            CancelEmergencyHoldTimer();

            StopHookThreadLocked();
            ReleaseLatchedOsModifiers();
        }
    }

    private void StopHookThreadLocked()
    {
        uint tid = Volatile.Read(ref _hookThreadId);
        if (tid != 0)
        {
            PostThreadMessageW(tid, WM_QUIT, 0, 0);
        }

        Thread? t = _hookThread;
        _hookThread = null;
        if (t is not null && t != Thread.CurrentThread && t.IsAlive)
        {
            t.Join(600);
        }

        Volatile.Write(ref _hookThreadId, 0);
        Volatile.Write(ref _keyboardHook, 0);
        Volatile.Write(ref _mouseHook, 0);
    }

    private void HookThreadMain(object? stateObj)
    {
        var startup = (HookActivationState)stateObj!;
        nint modHandle = NativeMethods.GetModuleHandleW(null);

        try
        {
            // Materialize the Win32 message queue before sharing thread ID
            PeekMessageW(out _, 0, 0, 0, PM_NOREMOVE);
            Volatile.Write(ref _hookThreadId, NativeMethods.GetCurrentThreadId());

            nint kb = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, modHandle, 0);
            if (kb == 0)
            {
                int err = Marshal.GetLastWin32Error();
                startup.StartupError = new Win32Exception(err, $"Không thể đăng ký bộ lọc bàn phím (Mã lỗi Win32: {err}).");
                startup.Ready.Set();
                return;
            }

            nint ms = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseProc, modHandle, 0);
            if (ms == 0)
            {
                int err = Marshal.GetLastWin32Error();
                NativeMethods.UnhookWindowsHookEx(kb);
                startup.StartupError = new Win32Exception(err, $"Không thể đăng ký bộ lọc chuột (Mã lỗi Win32: {err}).");
                startup.Ready.Set();
                return;
            }

            Volatile.Write(ref _keyboardHook, kb);
            Volatile.Write(ref _mouseHook, ms);
            startup.Ready.Set();

            while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                if (msg.message == WM_QUIT)
                {
                    break;
                }

                if (msg.message == WM_APP_REHOOK)
                {
                    RefreshHooksOnHookThread(modHandle);
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        finally
        {
            nint oldKb = Interlocked.Exchange(ref _keyboardHook, 0);
            if (oldKb != 0)
            {
                NativeMethods.UnhookWindowsHookEx(oldKb);
            }

            nint oldMs = Interlocked.Exchange(ref _mouseHook, 0);
            if (oldMs != 0)
            {
                NativeMethods.UnhookWindowsHookEx(oldMs);
            }

            Volatile.Write(ref _hookThreadId, 0);
        }
    }

    private void RefreshHooksOnHookThread(nint modHandle)
    {
        var coordinator = _coordinator;
        if (_disposed || coordinator is null || coordinator.Phase == LockPhase.Unlocked)
        {
            return;
        }

        // Install replacement hooks BEFORE unhooking the previous handles so there is 0.00ms unguarded gap;
        // only retire old hooks if the new hooks succeeded.
        nint newKb = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, modHandle, 0);
        if (newKb != 0)
        {
            nint oldKb = Interlocked.Exchange(ref _keyboardHook, newKb);
            if (oldKb != 0)
            {
                NativeMethods.UnhookWindowsHookEx(oldKb);
            }
        }

        nint newMs = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseProc, modHandle, 0);
        if (newMs != 0)
        {
            nint oldMs = Interlocked.Exchange(ref _mouseHook, newMs);
            if (oldMs != 0)
            {
                NativeMethods.UnhookWindowsHookEx(oldMs);
            }
        }
    }

    private void RequestHookRefresh()
    {
        uint tid = Volatile.Read(ref _hookThreadId);
        if (tid != 0 && IsActive)
        {
            PostThreadMessageW(tid, WM_APP_REHOOK, 0, 0);
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
        {
            RequestHookRefresh();
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            RequestHookRefresh();
        }
    }

    private static void ReleaseLatchedOsModifiers()
    {
        ReadOnlySpan<ushort> modifierVks = stackalloc ushort[]
        {
            (ushort)VirtualKeys.LControl,
            (ushort)VirtualKeys.RControl,
            (ushort)VirtualKeys.Control,
            (ushort)VirtualKeys.LMenu,
            (ushort)VirtualKeys.RMenu,
            (ushort)VirtualKeys.Menu,
            (ushort)VirtualKeys.LShift,
            (ushort)VirtualKeys.RShift,
            (ushort)VirtualKeys.Shift
        };

        var releases = new List<NativeMethods.INPUT>(6);
        foreach (ushort vk in modifierVks)
        {
            bool logicalDown = (NativeMethods.GetKeyState(vk) & 0x8000) != 0;
            bool asyncDown = (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;
            if (logicalDown || asyncDown)
            {
                releases.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_KEYBOARD,
                    U = new NativeMethods.InputUnion
                    {
                        ki = new NativeMethods.KEYBDINPUT
                        {
                            wVk = vk,
                            dwFlags = NativeMethods.KEYEVENTF_KEYUP
                        }
                    }
                });
            }
        }

        if (releases.Count > 0)
        {
            NativeMethods.INPUT[] arr = releases.ToArray();
            NativeMethods.SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeMethods.INPUT>());
        }
    }

    private nint KeyboardCallback(int nCode, nint wParam, nint lParam)
    {
        nint curHook = Volatile.Read(ref _keyboardHook);
        if (nCode < 0)
        {
            return NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }

        var coordinator = _coordinator;
        if (coordinator is null || coordinator.Phase == LockPhase.Unlocked)
        {
            return NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }

        int msg = (int)wParam;
        bool isKeyDown = msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
        bool isKeyUp = msg is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP;
        if (!isKeyDown && !isKeyUp)
        {
            return NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }

        var kb = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
        if ((kb.flags & LLKHF_INJECTED) != 0 && kb.dwExtraInfo == NativeMethods.InternalSentinelExtraInfo)
        {
            return NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }

        try
        {
            int vk = (int)kb.vkCode;
            int scanCode = (int)kb.scanCode;
            bool isExtended = (kb.flags & LLKHF_EXTENDED) != 0;
            long nowMs = Environment.TickCount64;

            var config = coordinator.CurrentConfig;
            LockPhase currentPhase = coordinator.Phase;
            bool fgAuthorized = currentPhase == LockPhase.LockedPromptOpen
                && IsForegroundWindowAuthorized(coordinator.IsWindowsHelloPromptActive);

            KeyboardSourceKind kbSource = KeyboardSourceKind.Unknown;
            if (currentPhase == LockPhase.LockedStealth && config.LockTargets.RequiresPerKeyboardDeviceCorrelation)
            {
                kbSource = _rawDeviceTracker.ResolveKeyboardSource(vk, scanCode, isKeyUp, nowMs);
            }

            var context = new KeyboardPolicyContext(
                currentPhase,
                config.AllowVolumeKeys,
                config.AllowMediaKeys,
                fgAuthorized,
                config.LockTargets,
                kbSource,
                scanCode,
                isExtended);

            KeyboardDecision decision = coordinator.FilterPolicy.EvaluateKey(vk, isKeyDown, nowMs, in context);

            if (decision.TriggerUnlockPrompt)
            {
                _stealthBuffer.Reset();
                DispatchAsync(UnlockPromptRequested);
                return (nint)1;
            }

            if (decision.DismissUnlockPrompt)
            {
                DispatchAsync(UnlockPromptDismissRequested);
                return (nint)1;
            }

            // Update tracked CapsLock only when the OS physically receives the toggle key
            if (!decision.SuppressKey && vk == VirtualKeys.Capital && isKeyDown)
            {
                _capsLockSeededOnActivate = !_capsLockSeededOnActivate;
            }

            if (currentPhase == LockPhase.LockedStealth && config.EnableBlindQuickUnlock)
            {
                HotkeyModifiers heldMods = coordinator.ChordTracker.GetActiveModifiers(nowMs);
                bool hasCtrlOrAlt = heldMods.HasFlag(HotkeyModifiers.Ctrl) || heldMods.HasFlag(HotkeyModifiers.Alt);

                StealthBufferSignal sig = _stealthBuffer.ProcessKeyEvent(vk, isKeyDown, _capsLockSeededOnActivate, hasCtrlOrAlt, nowMs);
                if (sig is StealthBufferSignal.CharacterAppended or StealthBufferSignal.ExplicitSubmit)
                {
                    IReadOnlyList<string> candidates = _stealthBuffer.BuildCandidates();
                    if (candidates.Count > 0)
                    {
                        bool explicitSubmit = sig == StealthBufferSignal.ExplicitSubmit;
                        DispatchBlindCandidates(candidates, explicitSubmit);
                    }
                }
            }
            else if (currentPhase == LockPhase.LockedPromptOpen
                     && decision.SuppressKey
                     && !fgAuthorized
                     && !coordinator.IsWindowsHelloPromptActive
                     && isKeyDown)
            {
                HotkeyModifiers heldMods = coordinator.ChordTracker.GetActiveModifiers(nowMs);
                bool hasCtrlOrAlt = heldMods.HasFlag(HotkeyModifiers.Ctrl) || heldMods.HasFlag(HotkeyModifiers.Alt);
                if (!hasCtrlOrAlt && !coordinator.ChordTracker.IsWinKeyHeld(nowMs))
                {
                    if (vk == VirtualKeys.Return)
                    {
                        DispatchAsync(RoutedPromptSubmit);
                    }
                    else if (vk == VirtualKeys.Back)
                    {
                        DispatchAsync(RoutedPromptBackspace);
                    }
                    else
                    {
                        bool shiftHeld = heldMods.HasFlag(HotkeyModifiers.Shift);
                        if (StealthPasswordBuffer.TryMapVirtualKeyToChar(vk, shiftHeld, _capsLockSeededOnActivate) is char ch)
                        {
                            DispatchCharAsync(ch);
                        }
                    }
                }
            }

            if (decision.NotifyBlockedAttempt)
            {
                NotifyBlockedThrottled(nowMs);
            }

            return decision.SuppressKey
                ? (nint)1
                : NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }
        catch
        {
            // Fail-closed: if locked and an unexpected exception happens during evaluation, never leak keystrokes.
            return coordinator.Phase != LockPhase.Unlocked
                ? (nint)1
                : NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }
    }

    private nint MouseCallback(int nCode, nint wParam, nint lParam)
    {
        nint curHook = Volatile.Read(ref _mouseHook);
        if (nCode < 0)
        {
            return NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }

        var coordinator = _coordinator;
        if (coordinator is null || coordinator.Phase == LockPhase.Unlocked)
        {
            return NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }

        int rawMsg = (int)wParam;
        var targets = coordinator.CurrentConfig.LockTargets;

        // Ultra-fast O(1) mouse move path when Touchpad movement is NOT blocked
        if (rawMsg == NativeMethods.WM_MOUSEMOVE
            && !targets.PointerTargets.HasFlag(PointerDeviceTargets.TouchpadMovement))
        {
            return NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }

        MouseEventKind? kind = MapMouseMessage(rawMsg);
        if (kind is null)
        {
            return NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }

        try
        {
            long nowMs = Environment.TickCount64;
            UpdateEmergencyDualButtonHold(kind.Value, coordinator.Phase);

            var ms = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);

            ScreenRect? unlockBounds = null;
            ScreenRect? helloBounds = null;
            ScreenRect? hudBounds = null;

            if (coordinator.Phase == LockPhase.LockedStealth)
            {
                if (coordinator.CurrentConfig.ShowLockHud)
                {
                    hudBounds = TryGetWindowBounds(Volatile.Read(ref _hudWindowHandle));
                }
            }
            else if (coordinator.Phase == LockPhase.LockedPromptOpen)
            {
                unlockBounds = TryGetWindowBounds(Volatile.Read(ref _unlockWindowHandle));
                if (coordinator.IsWindowsHelloPromptActive)
                {
                    helloBounds = TryGetCredentialBrokerBoundsAtPoint(ms.pt);
                }
            }

            PointerSourceKind pointerSource = _rawDeviceTracker.ResolvePointerSource(nowMs);
            var context = new MousePolicyContext(
                coordinator.Phase,
                unlockBounds,
                helloBounds,
                hudBounds,
                targets,
                pointerSource);

            MouseDecision decision = coordinator.FilterPolicy.EvaluateMouse(kind.Value, ms.pt.X, ms.pt.Y, in context);

            if (decision.NotifyBlockedAttempt)
            {
                NotifyBlockedThrottled(nowMs);
            }

            return decision.SuppressEvent
                ? (nint)1
                : NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }
        catch
        {
            return coordinator.Phase != LockPhase.Unlocked
                ? (nint)1
                : NativeMethods.CallNextHookEx(curHook, nCode, wParam, lParam);
        }
    }

    private void UpdateEmergencyDualButtonHold(MouseEventKind kind, LockPhase phase)
    {
        if (phase != LockPhase.LockedStealth)
        {
            _leftMousePhysicallyDown = false;
            _rightMousePhysicallyDown = false;
            CancelEmergencyHoldTimer();
            return;
        }

        if (kind == MouseEventKind.LeftDown) _leftMousePhysicallyDown = true;
        else if (kind == MouseEventKind.LeftUp) _leftMousePhysicallyDown = false;
        else if (kind == MouseEventKind.RightDown) _rightMousePhysicallyDown = true;
        else if (kind == MouseEventKind.RightUp) _rightMousePhysicallyDown = false;
        else return;

        if (_leftMousePhysicallyDown && _rightMousePhysicallyDown)
        {
            if (_emergencyHoldCts is null || _emergencyHoldCts.IsCancellationRequested)
            {
                var cts = new CancellationTokenSource();
                _emergencyHoldCts = cts;
                CancellationToken token = cts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(EmergencyDualHoldMs, token);
                        if (!token.IsCancellationRequested
                            && _leftMousePhysicallyDown
                            && _rightMousePhysicallyDown
                            && _coordinator?.Phase == LockPhase.LockedStealth)
                        {
                            DispatchAsync(UnlockPromptRequested);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Button released before 3 seconds
                    }
                }, token);
            }
        }
        else
        {
            CancelEmergencyHoldTimer();
        }
    }

    private void CancelEmergencyHoldTimer()
    {
        var old = Interlocked.Exchange(ref _emergencyHoldCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch { /* ignore */ }
            old.Dispose();
        }
    }

    private bool IsForegroundWindowAuthorized(bool allowWindowsHelloBroker)
    {
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg == 0)
        {
            return false;
        }

        nint unlockHwnd = Volatile.Read(ref _unlockWindowHandle);
        if (unlockHwnd != 0 && fg == unlockHwnd)
        {
            return true;
        }

        return allowWindowsHelloBroker && IsCredentialUiBrokerWindow(fg);
    }

    private ScreenRect? TryGetCredentialBrokerBoundsAtPoint(NativeMethods.POINT pt)
    {
        nint hit = NativeMethods.WindowFromPoint(pt);
        if (hit != 0)
        {
            nint root = NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOT);
            nint target = root != 0 ? root : hit;
            if (IsCredentialUiBrokerWindow(target))
            {
                return TryGetWindowBounds(target);
            }
        }

        nint fg = NativeMethods.GetForegroundWindow();
        if (fg != 0 && IsCredentialUiBrokerWindow(fg))
        {
            return TryGetWindowBounds(fg);
        }

        return null;
    }

    private static ScreenRect? TryGetWindowBounds(nint hwnd)
    {
        if (hwnd == 0 || !NativeMethods.IsWindowVisible(hwnd))
        {
            return null;
        }

        if (NativeMethods.GetWindowRect(hwnd, out var r))
        {
            return new ScreenRect(r.Left, r.Top, r.Right, r.Bottom);
        }

        return null;
    }

    private bool IsCredentialUiBrokerWindow(nint hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
        {
            return false;
        }

        if (_brokerPidCache.TryGetValue(pid, out bool cached))
        {
            return cached;
        }

        bool isBroker = false;
        nint hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess != 0)
        {
            try
            {
                char[] buffer = new char[260];
                uint size = (uint)buffer.Length;
                if (NativeMethods.QueryFullProcessImageNameW(hProcess, 0, buffer, ref size) && size > 0)
                {
                    ReadOnlySpan<char> fullPath = buffer.AsSpan(0, (int)size);
                    isBroker = fullPath.EndsWith("CredentialUIBroker.exe", StringComparison.OrdinalIgnoreCase);
                }
            }
            finally
            {
                NativeMethods.CloseHandle(hProcess);
            }
        }

        if (_brokerPidCache.Count > 64)
        {
            _brokerPidCache.Clear();
        }

        _brokerPidCache[pid] = isBroker;
        return isBroker;
    }

    private void NotifyBlockedThrottled(long nowMs)
    {
        long previous = Interlocked.Read(ref _lastBlockedPulseTickMs);
        if (nowMs - previous < BlockedPulseThrottleMs)
        {
            return;
        }

        Interlocked.Exchange(ref _lastBlockedPulseTickMs, nowMs);
        DispatchAsync(BlockedInputAttempted);
    }

    private void DispatchBlindCandidates(IReadOnlyList<string> candidates, bool explicitSubmit)
    {
        var handler = BlindPasswordTyped;
        if (handler is null)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.BeginInvoke(() => handler(candidates, explicitSubmit));
        }
    }

    private void DispatchCharAsync(char ch)
    {
        var handler = RoutedPromptCharTyped;
        if (handler is null)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.BeginInvoke(() => handler(ch));
        }
    }

    private static void DispatchAsync(Action? handler)
    {
        if (handler is null)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.BeginInvoke(handler);
        }
    }

    private static MouseEventKind? MapMouseMessage(int msg) => msg switch
    {
        NativeMethods.WM_MOUSEMOVE => MouseEventKind.Move,
        NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONDBLCLK => MouseEventKind.LeftDown,
        NativeMethods.WM_LBUTTONUP => MouseEventKind.LeftUp,
        NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_RBUTTONDBLCLK => MouseEventKind.RightDown,
        NativeMethods.WM_RBUTTONUP => MouseEventKind.RightUp,
        NativeMethods.WM_MBUTTONDOWN or NativeMethods.WM_MBUTTONDBLCLK => MouseEventKind.MiddleDown,
        NativeMethods.WM_MBUTTONUP => MouseEventKind.MiddleUp,
        NativeMethods.WM_XBUTTONDOWN or NativeMethods.WM_XBUTTONDBLCLK => MouseEventKind.XButtonDown,
        NativeMethods.WM_XBUTTONUP => MouseEventKind.XButtonUp,
        NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_MOUSEHWHEEL => MouseEventKind.Wheel,
        _ => null
    };

    public void Dispose()
    {
        _disposed = true;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Deactivate();
    }
}
