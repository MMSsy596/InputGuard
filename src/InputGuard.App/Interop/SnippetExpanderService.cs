using System.Runtime.InteropServices;
using InputGuard.App.Services;
using InputGuard.Core.Input;
using InputGuard.Core.Productivity;
using InputGuard.Core.Runtime;

namespace InputGuard.App.Interop;

/// <summary>
/// Ultra-lightweight Zero-UI Global Text Expander:
/// - Installs WH_KEYBOARD_LL ONLY when Unlocked AND EnableSnippetAutoExpand is true AND at least 1 snippet has a Trigger.
/// - Zero hooks installed when snippet trigger list is empty or while Locked.
/// - Ignores synthetic/injected keystrokes (LLKHF_INJECTED) to prevent feedback loops.
/// </summary>
public sealed class SnippetExpanderService : IDisposable
{
    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    private const uint LLKHF_INJECTED = 0x10;

    private readonly LockCoordinator _coordinator;
    private readonly ClipboardHistoryManager _historyManager;
    private readonly ClipboardMonitorService _clipboardService;
    private readonly Action<string, string> _onExpandedToast;
    private readonly NativeMethods.LowLevelProc _keyboardProc;
    private readonly SnippetTriggerMatcher _matcher = new();

    private volatile IReadOnlyList<TextSnippetRecord> _activeTriggerSnippets = Array.Empty<TextSnippetRecord>();
    private nint _keyboardHook;
    private nint _lastForegroundHwnd;
    private int _isExpansionInFlight;

    public SnippetExpanderService(
        LockCoordinator coordinator,
        ClipboardHistoryManager historyManager,
        ClipboardMonitorService clipboardService,
        Action<string, string> onExpandedToast)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _onExpandedToast = onExpandedToast ?? throw new ArgumentNullException(nameof(onExpandedToast));
        _keyboardProc = KeyboardHookCallback;

        _historyManager.Changed += RefreshCachedTriggersAndHookState;
    }

    public void RefreshCachedTriggersAndHookState()
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp is not null && !disp.CheckAccess())
        {
            disp.BeginInvoke(RefreshCachedTriggersAndHookState);
            return;
        }

        if (_coordinator.IsLocked || !_coordinator.CurrentConfig.Productivity.EnableSnippetAutoExpand)
        {
            _activeTriggerSnippets = Array.Empty<TextSnippetRecord>();
            EnsureUnhooked();
            return;
        }

        var candidates = _historyManager
            .QuerySnippets()
            .Where(s => !string.IsNullOrWhiteSpace(s.Trigger) && s.Trigger.Trim().Length >= 2 && !string.IsNullOrEmpty(s.Content))
            .ToArray();

        _activeTriggerSnippets = candidates;

        if (candidates.Length == 0)
        {
            EnsureUnhooked();
        }
        else
        {
            EnsureHooked();
        }
    }

    private void EnsureHooked()
    {
        if (_keyboardHook != 0)
        {
            return;
        }

        _matcher.Reset();
        nint hMod = NativeMethods.GetModuleHandleW(null);
        _keyboardHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
    }

    private void EnsureUnhooked()
    {
        _matcher.Reset();
        if (_keyboardHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode < 0 || _coordinator.IsLocked)
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        int msg = (int)wParam;
        if (msg is not (NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN))
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        var kb = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);

        // Ignore synthetic/injected keystrokes so expansion never loops on itself
        if ((kb.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0
            || Volatile.Read(ref _isExpansionInFlight) != 0)
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        int vk = (int)kb.vkCode;
        if (VirtualKeys.IsAnyModifier(vk))
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        // Clear rolling buffer if user switched windows (covers mouse click into another app with 0 mouse hook!)
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg != _lastForegroundHwnd)
        {
            _lastForegroundHwnd = fg;
            _matcher.Reset();
        }

        // Do not expand inside InputGuard's own Settings / Snippet editor windows
        if (fg != 0)
        {
            NativeMethods.GetWindowThreadProcessId(fg, out uint fgPid);
            if (fgPid == (uint)Environment.ProcessId)
            {
                _matcher.Reset();
                return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
            }
        }

        bool ctrlOrAlt = (NativeMethods.GetKeyState(VirtualKeys.Control) & 0x8000) != 0
            || (NativeMethods.GetKeyState(VirtualKeys.Menu) & 0x8000) != 0
            || (NativeMethods.GetKeyState(VirtualKeys.LWin) & 0x8000) != 0
            || (NativeMethods.GetKeyState(VirtualKeys.RWin) & 0x8000) != 0;

        if (ctrlOrAlt)
        {
            _matcher.Reset();
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        if (vk == VirtualKeys.Back)
        {
            _matcher.HandleBackspace();
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        if (vk is VirtualKeys.Return or VirtualKeys.Escape or VirtualKeys.Delete
            or VirtualKeys.Left or VirtualKeys.Right or VirtualKeys.Up or VirtualKeys.Down
            or VirtualKeys.Home or VirtualKeys.End or VirtualKeys.Prior or VirtualKeys.Next)
        {
            _matcher.Reset();
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        // Space or Tab completes a word -> check for snippet trigger match!
        if (vk is VirtualKeys.Space or VirtualKeys.Tab)
        {
            SnippetMatchResult match = _matcher.EvaluateOnWordDelimiter(_activeTriggerSnippets);
            if (match.IsMatch && Interlocked.CompareExchange(ref _isExpansionInFlight, 1, 0) == 0)
            {
                var disp = System.Windows.Application.Current?.Dispatcher;
                if (disp is not null)
                {
                    disp.BeginInvoke(async () =>
                    {
                        try
                        {
                            await _clipboardService.ExpandSnippetAtCaretAsync(match.BackspaceCount, match.Content);
                            _onExpandedToast($"Đã bung gõ tắt {match.Trigger}", match.Title);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _isExpansionInFlight, 0);
                        }
                    });

                    // Swallow the trailing Space/Tab delimiter so Tab never jumps focus to the next form field!
                    return (nint)1;
                }

                Interlocked.Exchange(ref _isExpansionInFlight, 0);
            }

            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        bool shiftHeld = (NativeMethods.GetKeyState(VirtualKeys.Shift) & 0x8000) != 0;
        bool capsOn = (NativeMethods.GetKeyState(VirtualKeys.Capital) & 0x0001) != 0;
        if (StealthPasswordBuffer.TryMapVirtualKeyToChar(vk, shiftHeld, capsOn) is char typedChar)
        {
            _matcher.AppendChar(typedChar);
        }

        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        _historyManager.Changed -= RefreshCachedTriggersAndHookState;
        EnsureUnhooked();
    }
}
