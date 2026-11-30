using System.Windows.Interop;
using InputGuard.Core.Runtime;

namespace InputGuard.App.Interop;

/// <summary>
/// Uses documented Win32 ShutdownBlockReasonCreate + WM_QUERYENDSESSION
/// to block soft restart/sign-out/shutdown while the device input lock is active.
/// </summary>
public sealed class SessionShutdownGuard : IShutdownBlocker, IDisposable
{
    private HwndSource? _hwndSource;
    private bool _isBlocking;
    private string _currentReason = string.Empty;

    public bool IsBlocking => _isBlocking;

    public event Action? BlockedShutdownAttempted;

    public void EnsureInitialized()
    {
        if (_hwndSource is not null)
        {
            return;
        }

        // Request early notification order among user applications (0x3FF)
        NativeMethods.SetProcessShutdownParameters(0x3FF, 0);

        var parameters = new HwndSourceParameters("InputGuardShutdownSink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    public void EnableBlock(string reason)
    {
        EnsureInitialized();
        if (_hwndSource is null || _hwndSource.Handle == 0)
        {
            return;
        }

        _currentReason = reason;
        if (_isBlocking)
        {
            NativeMethods.ShutdownBlockReasonDestroy(_hwndSource.Handle);
        }

        NativeMethods.ShutdownBlockReasonCreate(_hwndSource.Handle, _currentReason);
        _isBlocking = true;
    }

    public void DisableBlock()
    {
        if (!_isBlocking)
        {
            return;
        }

        if (_hwndSource is not null && _hwndSource.Handle != 0)
        {
            NativeMethods.ShutdownBlockReasonDestroy(_hwndSource.Handle);
        }

        _isBlocking = false;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if ((msg == NativeMethods.WM_QUERYENDSESSION || msg == NativeMethods.WM_ENDSESSION) && _isBlocking)
        {
            handled = true;
            BlockedShutdownAttempted?.Invoke();
            return 0; // FALSE -> block soft session termination
        }

        return 0;
    }

    public void Dispose()
    {
        DisableBlock();
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }
}
