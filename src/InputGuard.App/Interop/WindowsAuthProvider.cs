using System.Runtime.InteropServices;
using System.Security.Principal;
using InputGuard.Core.Auth;
using InputGuard.Core.Runtime;

namespace InputGuard.App.Interop;

/// <summary>
/// Authenticates the owner via either Windows Account Password (LogonUserW)
/// or Windows Hello PIN / Biometrics (WinRT UserConsentVerifier COM interop).
/// </summary>
public sealed class WindowsAuthProvider : IWindowsCredentialVerifier, IUserSessionProvider
{
    private const string UserConsentVerifierClassName = "Windows.Security.Credentials.UI.UserConsentVerifier";

    private static readonly Guid IidUserConsentVerifierStatics = new("AF4F3F91-564C-4DDC-B8B5-973447627C65");
    private static readonly Guid IidUserConsentVerifierInterop = new("39E050C3-4E74-441A-8DC0-B81104DF949C");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");
    private static readonly Guid IidAsyncOpVerifyResult = new("FD596FFD-2318-558F-9DBE-D21DF43764A5");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(nint thisPtr, ref Guid iid, out nint ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckAvailabilityAsyncDelegate(nint thisPtr, out nint asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RequestVerificationAsyncDelegate(nint thisPtr, nint messageHString, out nint asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RequestVerificationForWindowAsyncDelegate(
        nint thisPtr,
        nint appWindow,
        nint messageHString,
        ref Guid riid,
        out nint asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAsyncStatusDelegate(nint thisPtr, out int status);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CancelAsyncDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseAsyncDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAsyncResultsInt32Delegate(nint thisPtr, out int result);

    public UserSessionIdentity GetCurrentSession()
    {
        string userName = Environment.UserName;
        string domain = Environment.UserDomainName;
        string? sid = null;

        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            sid = identity.User?.Value;
        }
        catch
        {
            // Ignore SID lookup errors
        }

        bool blankPasswordWarning = HasBlankLocalPassword(userName, domain);
        return new UserSessionIdentity(userName, domain, sid, blankPasswordWarning);
    }

    public async Task<WindowsAuthCapability> GetCapabilityAsync(CancellationToken cancellationToken = default)
    {
        WindowsHelloAvailability availability = await CheckHelloAvailabilityInternalAsync(cancellationToken);
        return new WindowsAuthCapability(availability, Environment.UserName, Environment.UserDomainName);
    }

    public bool VerifyAccountPassword(string password, string? targetUserName, string? targetDomain) =>
        VerifyAccountPasswordDetailed(password, targetUserName, targetDomain) == WindowsPasswordCheckStatus.Succeeded;

    public WindowsPasswordCheckStatus VerifyAccountPasswordDetailed(string password, string? targetUserName, string? targetDomain)
    {
        if (string.IsNullOrEmpty(password))
        {
            return WindowsPasswordCheckStatus.InvalidCredentials;
        }

        string userName = string.IsNullOrWhiteSpace(targetUserName) ? Environment.UserName : targetUserName;
        string domain = string.IsNullOrWhiteSpace(targetDomain) ? Environment.UserDomainName : targetDomain;

        // Avoid multiplying failed logon counters against Windows Account Lockout Policy:
        // attempt primary (domain, LOGON32_LOGON_INTERACTIVE) once; only fall back to local "."
        // if domain differs from the local machine name (e.g., offline domain/UPN scenario).
        WindowsPasswordCheckStatus primary = TrySingleLogon(userName, domain, password, NativeMethods.LOGON32_LOGON_INTERACTIVE, out int err);
        if (primary != WindowsPasswordCheckStatus.InvalidCredentials)
        {
            return primary;
        }

        const int ErrorLogonFailure = 1326;
        const int ErrorAccountLockedOut = 1909;
        bool isLocalMachineDomain = string.Equals(domain, ".", StringComparison.Ordinal)
            || string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

        if (!isLocalMachineDomain && err is not ErrorLogonFailure and not ErrorAccountLockedOut)
        {
            WindowsPasswordCheckStatus fallback = TrySingleLogon(userName, ".", password, NativeMethods.LOGON32_LOGON_INTERACTIVE, out _);
            if (fallback != WindowsPasswordCheckStatus.InvalidCredentials)
            {
                return fallback;
            }
        }

        return WindowsPasswordCheckStatus.InvalidCredentials;
    }

    private static WindowsPasswordCheckStatus TrySingleLogon(
        string userName,
        string? domain,
        string password,
        int logonType,
        out int lastError)
    {
        bool ok = NativeMethods.LogonUserW(
            userName,
            domain,
            password,
            logonType,
            NativeMethods.LOGON32_PROVIDER_DEFAULT,
            out var tokenHandle);

        lastError = Marshal.GetLastWin32Error();
        tokenHandle.Dispose();

        if (ok)
        {
            return WindowsPasswordCheckStatus.Succeeded;
        }

        const int ErrorAccountLockedOut = 1909;
        return lastError switch
        {
            ErrorAccountLockedOut => WindowsPasswordCheckStatus.AccountLockedOut,
            NativeMethods.ERROR_ACCOUNT_RESTRICTION => WindowsPasswordCheckStatus.AccountRestriction,
            _ => WindowsPasswordCheckStatus.InvalidCredentials
        };
    }

    public async Task<WindowsHelloVerifyStatus> VerifyWindowsHelloAsync(
        nint parentWindowHandle,
        string message,
        CancellationToken cancellationToken = default)
    {
        WindowsHelloAvailability availability = await CheckHelloAvailabilityInternalAsync(cancellationToken);
        if (availability != WindowsHelloAvailability.Available)
        {
            return WindowsHelloVerifyStatus.NotAvailable;
        }

        nint classHString = 0;
        nint msgHString = 0;
        nint interopPtr = 0;
        nint staticsPtr = 0;
        nint asyncOp = 0;

        try
        {
            if (CreateHString(UserConsentVerifierClassName, out classHString) != 0)
            {
                return WindowsHelloVerifyStatus.Failed;
            }

            if (CreateHString(message, out msgHString) != 0)
            {
                return WindowsHelloVerifyStatus.Failed;
            }

            bool started = false;
            if (parentWindowHandle != 0)
            {
                Guid interopIid = IidUserConsentVerifierInterop;
                if (NativeMethods.RoGetActivationFactory(classHString, ref interopIid, out interopPtr) == 0 && interopPtr != 0)
                {
                    var requestForWin = GetVTableDelegate<RequestVerificationForWindowAsyncDelegate>(interopPtr, 6);
                    Guid opIid = IidAsyncOpVerifyResult;
                    int hr = requestForWin(interopPtr, parentWindowHandle, msgHString, ref opIid, out asyncOp);
                    started = hr == 0 && asyncOp != 0;
                }
            }

            if (!started)
            {
                Guid staticsIid = IidUserConsentVerifierStatics;
                if (NativeMethods.RoGetActivationFactory(classHString, ref staticsIid, out staticsPtr) != 0 || staticsPtr == 0)
                {
                    return WindowsHelloVerifyStatus.Failed;
                }

                var requestAsync = GetVTableDelegate<RequestVerificationAsyncDelegate>(staticsPtr, 7);
                int hr = requestAsync(staticsPtr, msgHString, out asyncOp);
                if (hr != 0 || asyncOp == 0)
                {
                    return WindowsHelloVerifyStatus.Failed;
                }
            }

            int? rawResult = await AwaitWinRtAsyncInt32ResultAsync(asyncOp, cancellationToken);
            if (rawResult is null)
            {
                return cancellationToken.IsCancellationRequested
                    ? WindowsHelloVerifyStatus.Canceled
                    : WindowsHelloVerifyStatus.Failed;
            }

            // WinRT UserConsentVerificationResult:
            // 0 = Verified, 1 = DeviceNotPresent, 2 = NotConfiguredForUser, 3 = DisabledByPolicy,
            // 4 = DeviceBusy, 5 = RetriesExhausted, 6 = Canceled
            return rawResult.Value switch
            {
                0 => WindowsHelloVerifyStatus.Verified,
                6 => WindowsHelloVerifyStatus.Canceled,
                1 or 2 or 3 => WindowsHelloVerifyStatus.NotAvailable,
                _ => WindowsHelloVerifyStatus.Failed
            };
        }
        catch
        {
            return WindowsHelloVerifyStatus.Failed;
        }
        finally
        {
            ReleaseComPtr(asyncOp);
            ReleaseComPtr(interopPtr);
            ReleaseComPtr(staticsPtr);
            if (msgHString != 0) NativeMethods.WindowsDeleteString(msgHString);
            if (classHString != 0) NativeMethods.WindowsDeleteString(classHString);
        }
    }

    private static async Task<WindowsHelloAvailability> CheckHelloAvailabilityInternalAsync(CancellationToken cancellationToken)
    {
        nint classHString = 0;
        nint staticsPtr = 0;
        nint asyncOp = 0;

        try
        {
            if (CreateHString(UserConsentVerifierClassName, out classHString) != 0)
            {
                return WindowsHelloAvailability.Unknown;
            }

            Guid staticsIid = IidUserConsentVerifierStatics;
            if (NativeMethods.RoGetActivationFactory(classHString, ref staticsIid, out staticsPtr) != 0 || staticsPtr == 0)
            {
                return WindowsHelloAvailability.Unknown;
            }

            var checkAsync = GetVTableDelegate<CheckAvailabilityAsyncDelegate>(staticsPtr, 6);
            if (checkAsync(staticsPtr, out asyncOp) != 0 || asyncOp == 0)
            {
                return WindowsHelloAvailability.Unknown;
            }

            int? raw = await AwaitWinRtAsyncInt32ResultAsync(asyncOp, cancellationToken);
            if (raw is null)
            {
                return WindowsHelloAvailability.Unknown;
            }

            // UserConsentVerifierAvailability:
            // 0 = Available, 1 = DeviceNotPresent, 2 = NotConfiguredForUser, 3 = DisabledByPolicy, 4 = DeviceBusy
            return raw.Value switch
            {
                0 or 4 => WindowsHelloAvailability.Available,
                1 => WindowsHelloAvailability.DeviceNotPresent,
                2 => WindowsHelloAvailability.NotConfigured,
                3 => WindowsHelloAvailability.DisabledByPolicy,
                _ => WindowsHelloAvailability.Unknown
            };
        }
        catch
        {
            return WindowsHelloAvailability.Unknown;
        }
        finally
        {
            ReleaseComPtr(asyncOp);
            ReleaseComPtr(staticsPtr);
            if (classHString != 0) NativeMethods.WindowsDeleteString(classHString);
        }
    }

    private static async Task<int?> AwaitWinRtAsyncInt32ResultAsync(nint asyncOp, CancellationToken cancellationToken)
    {
        nint asyncInfoPtr = 0;
        try
        {
            var qi = GetVTableDelegate<QueryInterfaceDelegate>(asyncOp, 0);
            Guid asyncInfoGuid = IidAsyncInfo;
            if (qi(asyncOp, ref asyncInfoGuid, out asyncInfoPtr) != 0 || asyncInfoPtr == 0)
            {
                return null;
            }

            var getStatus = GetVTableDelegate<GetAsyncStatusDelegate>(asyncInfoPtr, 7);
            var cancel = GetVTableDelegate<CancelAsyncDelegate>(asyncInfoPtr, 9);
            var close = GetVTableDelegate<CloseAsyncDelegate>(asyncInfoPtr, 10);

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancel(asyncInfoPtr);
                    return null;
                }

                if (getStatus(asyncInfoPtr, out int status) != 0)
                {
                    return null;
                }

                // AsyncStatus: 0 = Started, 1 = Completed, 2 = Canceled, 3 = Error
                if (status == 1)
                {
                    var getResults = GetVTableDelegate<GetAsyncResultsInt32Delegate>(asyncOp, 8);
                    int hr = getResults(asyncOp, out int value);
                    close(asyncInfoPtr);
                    return hr == 0 ? value : null;
                }

                if (status is 2 or 3)
                {
                    close(asyncInfoPtr);
                    return status == 2 ? 6 : null; // Map Canceled AsyncStatus to 6
                }

                await Task.Delay(35, CancellationToken.None);
            }
        }
        finally
        {
            ReleaseComPtr(asyncInfoPtr);
        }
    }

    private static bool HasBlankLocalPassword(string userName, string domain)
    {
        bool ok = NativeMethods.LogonUserW(
            userName,
            domain,
            string.Empty,
            NativeMethods.LOGON32_LOGON_INTERACTIVE,
            NativeMethods.LOGON32_PROVIDER_DEFAULT,
            out var token);

        int lastError = Marshal.GetLastWin32Error();
        token.Dispose();

        // ERROR_ACCOUNT_RESTRICTION (1327) is returned by Windows specifically when an account's password IS empty
        // and Windows policy blocks blank-password network/interactive API logons.
        return ok || lastError == NativeMethods.ERROR_ACCOUNT_RESTRICTION;
    }

    private static int CreateHString(string value, out nint hstring) =>
        NativeMethods.WindowsCreateString(value, (uint)value.Length, out hstring);

    private static TDelegate GetVTableDelegate<TDelegate>(nint comPtr, int slotIndex) where TDelegate : Delegate
    {
        nint vtable = Marshal.ReadIntPtr(comPtr);
        nint methodPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(methodPtr);
    }

    private static void ReleaseComPtr(nint ptr)
    {
        if (ptr == 0)
        {
            return;
        }

        try
        {
            var release = GetVTableDelegate<ReleaseDelegate>(ptr, 2);
            release(ptr);
        }
        catch
        {
            // Ignore release errors
        }
    }
}
