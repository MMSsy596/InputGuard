using InputGuard.Core.Configuration;

namespace InputGuard.Core.Auth;

public enum UnlockMethod
{
    None = 0,
    AppPassword = 1,
    WindowsPassword = 2,
    WindowsHello = 3,
    DirectFingerprint = 4
}

public enum UnlockStatus
{
    Succeeded = 0,
    EmptyInput = 1,
    InvalidCredentials = 2,
    LockedOut = 3,
    Canceled = 4,
    MethodUnavailable = 5
}

public enum WindowsHelloAvailability
{
    Unknown = 0,
    Available = 1,
    NotConfigured = 2,
    DeviceNotPresent = 3,
    DisabledByPolicy = 4
}

public enum WindowsHelloVerifyStatus
{
    Verified = 0,
    Canceled = 1,
    NotAvailable = 2,
    Failed = 3
}

public enum DirectFingerprintResult
{
    Matched = 0,
    NoMatch = 1,
    BadCapture = 2,
    TransientRetry = 3,
    Canceled = 4,
    Unavailable = 5
}

public enum WindowsPasswordCheckStatus
{
    Succeeded = 0,
    InvalidCredentials = 1,
    AccountLockedOut = 2,
    AccountRestriction = 3
}

public interface IFingerprintSensorService
{
    bool IsSensorEnrolledForCurrentUser();

    Task<DirectFingerprintResult> CaptureAndVerifyAsync(
        string? expectedUserSid,
        CancellationToken cancellationToken = default);

    Task<DirectFingerprintResult> CaptureAndVerifyAsync(
        string? expectedUserSid,
        bool requireForegroundFocus,
        CancellationToken cancellationToken = default) =>
        CaptureAndVerifyAsync(expectedUserSid, cancellationToken);
}

public sealed record WindowsAuthCapability(
    WindowsHelloAvailability HelloAvailability,
    string CurrentUserName,
    string CurrentDomain)
{
    public bool IsWindowsHelloReady => HelloAvailability == WindowsHelloAvailability.Available;
}

public interface IWindowsCredentialVerifier
{
    Task<WindowsAuthCapability> GetCapabilityAsync(CancellationToken cancellationToken = default);

    bool VerifyAccountPassword(string password, string? targetUserName, string? targetDomain);

    WindowsPasswordCheckStatus VerifyAccountPasswordDetailed(string password, string? targetUserName, string? targetDomain) =>
        VerifyAccountPassword(password, targetUserName, targetDomain)
            ? WindowsPasswordCheckStatus.Succeeded
            : WindowsPasswordCheckStatus.InvalidCredentials;

    Task<WindowsHelloVerifyStatus> VerifyWindowsHelloAsync(
        nint parentWindowHandle,
        string message,
        CancellationToken cancellationToken = default);
}

public sealed record UnlockOutcome(
    UnlockStatus Status,
    UnlockMethod Method,
    string Message,
    TimeSpan CooldownRemaining = default);

public sealed class UnlockAuthenticator
{
    private readonly IWindowsCredentialVerifier _windowsVerifier;
    private readonly AuthAttemptLimiter _limiter;

    public UnlockAuthenticator(IWindowsCredentialVerifier windowsVerifier, AuthAttemptLimiter limiter)
    {
        _windowsVerifier = windowsVerifier ?? throw new ArgumentNullException(nameof(windowsVerifier));
        _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
    }

    public AuthAttemptLimiter Limiter => _limiter;

    public UnlockOutcome VerifyPasswordInput(
        string? passwordInput,
        AppConfig config,
        bool isCorruptedConfigFallback,
        string? lockedByUserName,
        string? lockedByDomain)
    {
        if (_limiter.IsLockedOut(out TimeSpan remaining))
        {
            return new UnlockOutcome(
                UnlockStatus.LockedOut,
                UnlockMethod.None,
                $"Nhập sai quá nhiều lần. Thử lại sau {Math.Ceiling(remaining.TotalSeconds):0} giây.",
                remaining);
        }

        if (string.IsNullOrWhiteSpace(passwordInput))
        {
            return new UnlockOutcome(
                UnlockStatus.EmptyInput,
                UnlockMethod.None,
                "Vui lòng nhập mật khẩu hoặc chạm vân tay.");
        }

        // 1. Check custom App Password if enabled and structurally valid
        if (!isCorruptedConfigFallback
            && config.EnableAppPassword
            && config.AppPasswordHash is not null
            && PasswordHasher.VerifyPassword(passwordInput, config.AppPasswordHash))
        {
            _limiter.Reset();
            return new UnlockOutcome(
                UnlockStatus.Succeeded,
                UnlockMethod.AppPassword,
                "Đã xác thực bằng mật khẩu ứng dụng.");
        }

        // 2. Check Windows Account Password if enabled (or during corrupted-config owner recovery)
        WindowsPasswordCheckStatus winStatus = WindowsPasswordCheckStatus.InvalidCredentials;
        if (config.EnableWindowsAuth || isCorruptedConfigFallback)
        {
            winStatus = _windowsVerifier.VerifyAccountPasswordDetailed(passwordInput, lockedByUserName, lockedByDomain);
            if (winStatus == WindowsPasswordCheckStatus.Succeeded)
            {
                _limiter.Reset();
                return new UnlockOutcome(
                    UnlockStatus.Succeeded,
                    UnlockMethod.WindowsPassword,
                    "Đã xác thực bằng mật khẩu tài khoản Windows.");
            }
        }

        TimeSpan penalty = _limiter.RecordFailure();
        if (penalty > TimeSpan.Zero)
        {
            return new UnlockOutcome(
                UnlockStatus.LockedOut,
                UnlockMethod.None,
                $"Mật khẩu không đúng. Chờ {Math.Ceiling(penalty.TotalSeconds):0} giây.",
                penalty);
        }

        string failureMessage = winStatus switch
        {
            WindowsPasswordCheckStatus.AccountLockedOut =>
                "Tài khoản Windows đang tạm khóa xác thực mật khẩu (lỗi 1909). Hãy chạm vân tay hoặc nhấn 'Mở bằng mã PIN Windows Hello'.",
            WindowsPasswordCheckStatus.AccountRestriction =>
                "Tài khoản Windows chưa hỗ trợ nhập mật khẩu trực tiếp. Hãy chạm vân tay hoặc nhấn 'Mở bằng mã PIN Windows Hello'.",
            _ => "Mật khẩu không chính xác."
        };

        return new UnlockOutcome(
            UnlockStatus.InvalidCredentials,
            UnlockMethod.None,
            failureMessage);
    }

    public UnlockOutcome EvaluateDirectFingerprintAttempt(
        bool sensorMatched,
        AppConfig config,
        bool isCorruptedConfigFallback)
    {
        if (_limiter.IsLockedOut(out TimeSpan remaining))
        {
            return new UnlockOutcome(
                UnlockStatus.LockedOut,
                UnlockMethod.None,
                $"Đang tạm khóa thử lại. Chờ {Math.Ceiling(remaining.TotalSeconds):0} giây.",
                remaining);
        }

        if (!config.EnableWindowsAuth && !isCorruptedConfigFallback)
        {
            return new UnlockOutcome(
                UnlockStatus.MethodUnavailable,
                UnlockMethod.None,
                "Xác thực vân tay Windows đang tắt trong cài đặt.");
        }

        if (sensorMatched)
        {
            _limiter.Reset();
            return new UnlockOutcome(
                UnlockStatus.Succeeded,
                UnlockMethod.DirectFingerprint,
                "Đã xác thực vân tay thành công.");
        }

        TimeSpan penalty = _limiter.RecordFailure();
        if (penalty > TimeSpan.Zero)
        {
            return new UnlockOutcome(
                UnlockStatus.LockedOut,
                UnlockMethod.None,
                $"Vân tay không khớp. Tạm khóa {Math.Ceiling(penalty.TotalSeconds):0} giây.",
                penalty);
        }

        return new UnlockOutcome(
            UnlockStatus.InvalidCredentials,
            UnlockMethod.None,
            "Vân tay không khớp. Hãy thử lại.");
    }

    public async Task<UnlockOutcome> VerifyWindowsHelloAsync(
        nint parentWindowHandle,
        AppConfig config,
        bool isCorruptedConfigFallback,
        CancellationToken cancellationToken = default)
    {
        if (_limiter.IsLockedOut(out TimeSpan remaining))
        {
            return new UnlockOutcome(
                UnlockStatus.LockedOut,
                UnlockMethod.None,
                $"Đang tạm khóa thử lại. Chờ {Math.Ceiling(remaining.TotalSeconds):0} giây.",
                remaining);
        }

        if (!config.EnableWindowsAuth && !isCorruptedConfigFallback)
        {
            return new UnlockOutcome(
                UnlockStatus.MethodUnavailable,
                UnlockMethod.None,
                "Xác thực Windows đang tắt trong cài đặt ứng dụng.");
        }

        WindowsHelloVerifyStatus status = await _windowsVerifier.VerifyWindowsHelloAsync(
            parentWindowHandle,
            "Xác nhận danh tính để mở khóa bàn phím và chuột (InputGuard).",
            cancellationToken);

        switch (status)
        {
            case WindowsHelloVerifyStatus.Verified:
                _limiter.Reset();
                return new UnlockOutcome(
                    UnlockStatus.Succeeded,
                    UnlockMethod.WindowsHello,
                    "Đã xác thực qua Windows Hello.");

            case WindowsHelloVerifyStatus.Canceled:
                return new UnlockOutcome(
                    UnlockStatus.Canceled,
                    UnlockMethod.None,
                    "Đã hủy hộp thoại xác thực Windows.");

            case WindowsHelloVerifyStatus.NotAvailable:
                return new UnlockOutcome(
                    UnlockStatus.MethodUnavailable,
                    UnlockMethod.None,
                    "Windows Hello chưa được thiết lập trên máy này.");

            default:
                TimeSpan penalty = _limiter.RecordFailure();
                return new UnlockOutcome(
                    penalty > TimeSpan.Zero ? UnlockStatus.LockedOut : UnlockStatus.InvalidCredentials,
                    UnlockMethod.None,
                    penalty > TimeSpan.Zero
                        ? $"Xác thực thất bại. Thử lại sau {Math.Ceiling(penalty.TotalSeconds):0} giây."
                        : "Không thể xác thực qua Windows Hello.",
                    penalty);
        }
    }
}
