using System.Runtime.InteropServices;
using System.Security.Principal;
using InputGuard.Core.Auth;
using Microsoft.Win32;

namespace InputGuard.App.Interop;

/// <summary>
/// Reads and verifies the current user's enrolled Windows Fingerprint directly via
/// Windows Biometric Framework (winbio.dll) with ZERO Windows Hello popup.
/// Strictly yields the sensor whenever Windows switches to Secure Desktop (Win+L / Ctrl+Alt+Del / UAC)
/// or when InputGuard does not own foreground focus, preventing any conflict with LogonUI.exe.
/// </summary>
public sealed class WinBioFingerprintService : IFingerprintSensorService, IDisposable
{
    private const uint WINBIO_TYPE_FINGERPRINT = 0x00000008;
    private const uint WINBIO_POOL_SYSTEM = 1;
    private const uint WINBIO_FLAG_DEFAULT = 0;
    private const nint WINBIO_DB_DEFAULT = 1;
    private const uint WINBIO_ID_TYPE_SID = 3;
    private const byte WINBIO_SUBTYPE_ANY = 0xFF;
    private const int SECURITY_MAX_SID_SIZE = 68;

    private const int S_OK = 0;
    private const int WINBIO_E_CANCELED = unchecked((int)0x80098002);
    private const int WINBIO_E_NO_CAPTURE_DATA = unchecked((int)0x80098004);
    private const int WINBIO_E_NO_MATCH = unchecked((int)0x80098005);
    private const int WINBIO_E_CAPTURE_ABORTED = unchecked((int)0x80098007);
    private const int WINBIO_E_BAD_CAPTURE = unchecked((int)0x80098008);
    private const int WINBIO_E_SESSION_BUSY = unchecked((int)0x8009801F);
    private const int WINBIO_E_FOCUS_INVALID = unchecked((int)0x8009802B);
    private const int E_ACCESSDENIED = unchecked((int)0x80070005);

    [StructLayout(LayoutKind.Sequential)]
    private struct WINBIO_IDENTITY
    {
        public uint Type;
        public uint SidSize;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = SECURITY_MAX_SID_SIZE)]
        public byte[] SidData;
    }

    [DllImport("winbio.dll")]
    private static extern int WinBioEnumBiometricUnits(uint factor, out nint unitSchemaArray, out nint unitCount);

    [DllImport("winbio.dll")]
    private static extern int WinBioFree(nint address);

    [DllImport("winbio.dll")]
    private static extern int WinBioGetEnrolledFactors(ref WINBIO_IDENTITY accountOwner, out uint factorMask);

    [DllImport("winbio.dll")]
    private static extern int WinBioOpenSession(
        uint factor,
        uint poolType,
        uint flags,
        nint unitArray,
        nint unitCount,
        nint databaseId,
        out uint sessionHandle);

    [DllImport("winbio.dll")]
    private static extern int WinBioVerify(
        uint sessionHandle,
        ref WINBIO_IDENTITY identity,
        byte subFactor,
        out uint unitId,
        [MarshalAs(UnmanagedType.U1)] out bool match,
        out uint rejectDetail);

    [DllImport("winbio.dll")]
    private static extern int WinBioCancel(uint sessionHandle);

    [DllImport("winbio.dll")]
    private static extern int WinBioCloseSession(uint sessionHandle);

    private const int PostUnlockSettleDelayMs = 800;
    private const int ActiveSessionWatchdogIntervalMs = 150;

    private volatile uint _activeSessionHandle;
    private volatile bool _isWindowsSessionLocked;
    private long _lastSessionUnlockTickMs;

    public WinBioFingerprintService()
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock
            or SessionSwitchReason.ConsoleDisconnect
            or SessionSwitchReason.RemoteDisconnect
            or SessionSwitchReason.SessionLogoff)
        {
            _isWindowsSessionLocked = true;
            CancelActiveSensorSessionImmediately();
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
        {
            Interlocked.Exchange(ref _lastSessionUnlockTickMs, Environment.TickCount64);
            _isWindowsSessionLocked = false;
        }
    }

    private bool CanAcquireSensorRightNow(bool requireForegroundFocus)
    {
        if (_isWindowsSessionLocked)
        {
            return false;
        }

        long unlockTick = Interlocked.Read(ref _lastSessionUnlockTickMs);
        if (unlockTick != 0 && Environment.TickCount64 - unlockTick < PostUnlockSettleDelayMs)
        {
            return false;
        }

        if (!NativeMethods.IsInteractiveUserDesktopActive())
        {
            return false;
        }

        return !requireForegroundFocus || NativeMethods.IsCurrentProcessForeground();
    }

    private bool ShouldYieldActiveSensorImmediately(bool requireForegroundFocus)
    {
        return _isWindowsSessionLocked
            || !NativeMethods.IsInteractiveUserDesktopActive()
            || (requireForegroundFocus && !NativeMethods.IsCurrentProcessForeground());
    }

    public void CancelActiveSensorSessionImmediately()
    {
        uint handle = _activeSessionHandle;
        if (handle != 0)
        {
            try { WinBioCancel(handle); } catch { /* ignore */ }
        }
    }

    public bool IsSensorEnrolledForCurrentUser()
    {
        nint schemas = 0;
        try
        {
            int hrUnits = WinBioEnumBiometricUnits(WINBIO_TYPE_FINGERPRINT, out schemas, out nint count);
            if (hrUnits != S_OK || count <= 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (schemas != 0)
            {
                try { WinBioFree(schemas); } catch { /* ignore */ }
            }
        }

        if (!TryBuildUserIdentity(null, out WINBIO_IDENTITY identity))
        {
            return false;
        }

        try
        {
            int hr = WinBioGetEnrolledFactors(ref identity, out uint mask);
            return hr == S_OK && (mask & WINBIO_TYPE_FINGERPRINT) != 0;
        }
        catch
        {
            return false;
        }
    }

    public Task<DirectFingerprintResult> CaptureAndVerifyAsync(
        string? expectedUserSid,
        CancellationToken cancellationToken = default) =>
        CaptureAndVerifyAsync(expectedUserSid, requireForegroundFocus: true, cancellationToken);

    public Task<DirectFingerprintResult> CaptureAndVerifyAsync(
        string? expectedUserSid,
        bool requireForegroundFocus,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(DirectFingerprintResult.Canceled);
        }

        // CRITICAL GUARD: Never open WinBio session if Windows is on Win+L / Ctrl+Alt+Del / UAC Secure Desktop,
        // within post-unlock settle window, or (when unlocked) if InputGuard does not own foreground focus.
        if (!CanAcquireSensorRightNow(requireForegroundFocus))
        {
            return Task.FromResult(DirectFingerprintResult.TransientRetry);
        }

        if (!TryBuildUserIdentity(expectedUserSid, out WINBIO_IDENTITY identity))
        {
            return Task.FromResult(DirectFingerprintResult.Unavailable);
        }

        return Task.Factory.StartNew(
            () => RunBlockingCapture(identity, requireForegroundFocus, cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private DirectFingerprintResult RunBlockingCapture(
        WINBIO_IDENTITY identity,
        bool requireForegroundFocus,
        CancellationToken cancellationToken)
    {
        if (!CanAcquireSensorRightNow(requireForegroundFocus))
        {
            return DirectFingerprintResult.TransientRetry;
        }

        uint session = 0;
        try
        {
            int hrOpen = WinBioOpenSession(
                WINBIO_TYPE_FINGERPRINT,
                WINBIO_POOL_SYSTEM,
                WINBIO_FLAG_DEFAULT,
                0,
                0,
                WINBIO_DB_DEFAULT,
                out session);

            if (hrOpen != S_OK || session == 0)
            {
                return hrOpen == WINBIO_E_SESSION_BUSY
                    ? DirectFingerprintResult.TransientRetry
                    : DirectFingerprintResult.Unavailable;
            }

            _activeSessionHandle = session;

            // Re-verify desktop & focus immediately after opening in case Win+L / UAC happened mid-open
            if (ShouldYieldActiveSensorImmediately(requireForegroundFocus))
            {
                return DirectFingerprintResult.TransientRetry;
            }

            uint capturedHandle = session;
            using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
            {
                try { WinBioCancel(capturedHandle); } catch { /* ignore */ }
            });

            // Active watchdog: immediately abort WinBioVerify within <=150ms if Windows switches to
            // Secure Desktop (Win+L, Ctrl+Alt+Del, UAC) or focus is required and lost.
            using var focusAndDesktopWatchdog = new System.Threading.Timer(
                _ =>
                {
                    if (ShouldYieldActiveSensorImmediately(requireForegroundFocus))
                    {
                        try { WinBioCancel(capturedHandle); } catch { /* ignore */ }
                    }
                },
                state: null,
                dueTime: ActiveSessionWatchdogIntervalMs,
                period: ActiveSessionWatchdogIntervalMs);

            if (cancellationToken.IsCancellationRequested)
            {
                return DirectFingerprintResult.Canceled;
            }

            int hrVerify = WinBioVerify(
                session,
                ref identity,
                WINBIO_SUBTYPE_ANY,
                out _,
                out bool match,
                out _);

            if (cancellationToken.IsCancellationRequested)
            {
                return DirectFingerprintResult.Canceled;
            }

            if (hrVerify == WINBIO_E_CANCELED || ShouldYieldActiveSensorImmediately(requireForegroundFocus))
            {
                return DirectFingerprintResult.TransientRetry;
            }

            if (hrVerify == S_OK)
            {
                return match ? DirectFingerprintResult.Matched : DirectFingerprintResult.NoMatch;
            }

            if (hrVerify == WINBIO_E_NO_MATCH)
            {
                return DirectFingerprintResult.NoMatch;
            }

            if (hrVerify == WINBIO_E_BAD_CAPTURE)
            {
                return DirectFingerprintResult.BadCapture;
            }

            if (hrVerify is WINBIO_E_NO_CAPTURE_DATA or WINBIO_E_CAPTURE_ABORTED or WINBIO_E_FOCUS_INVALID or WINBIO_E_SESSION_BUSY or E_ACCESSDENIED)
            {
                return DirectFingerprintResult.TransientRetry;
            }

            return DirectFingerprintResult.Unavailable;
        }
        catch
        {
            return cancellationToken.IsCancellationRequested
                ? DirectFingerprintResult.Canceled
                : DirectFingerprintResult.Unavailable;
        }
        finally
        {
            _activeSessionHandle = 0;
            if (session != 0)
            {
                try { WinBioCloseSession(session); } catch { /* ignore */ }
            }
        }
    }

    private static bool TryBuildUserIdentity(string? sidString, out WINBIO_IDENTITY identity)
    {
        identity = default;
        try
        {
            SecurityIdentifier? sid = null;
            if (!string.IsNullOrWhiteSpace(sidString))
            {
                sid = new SecurityIdentifier(sidString);
            }
            else
            {
                using WindowsIdentity current = WindowsIdentity.GetCurrent();
                sid = current.User;
            }

            if (sid is null || sid.BinaryLength <= 0 || sid.BinaryLength > SECURITY_MAX_SID_SIZE)
            {
                return false;
            }

            byte[] sidBytes = new byte[SECURITY_MAX_SID_SIZE];
            byte[] raw = new byte[sid.BinaryLength];
            sid.GetBinaryForm(raw, 0);
            Array.Copy(raw, sidBytes, raw.Length);

            identity = new WINBIO_IDENTITY
            {
                Type = WINBIO_ID_TYPE_SID,
                SidSize = (uint)raw.Length,
                SidData = sidBytes
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        CancelActiveSensorSessionImmediately();
    }
}
