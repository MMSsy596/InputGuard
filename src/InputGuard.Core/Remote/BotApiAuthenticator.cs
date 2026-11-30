using System.Security.Cryptography;
using System.Text;
using InputGuard.Core.Auth;

namespace InputGuard.Core.Remote;

public enum BotApiAuthStatus
{
    Authorized = 0,
    Unauthorized = 1,
    RateLimited = 2,
    Disabled = 3
}

public readonly record struct BotApiAuthResult(
    BotApiAuthStatus Status,
    string ErrorMessage = "",
    int RetryAfterSeconds = 0);

/// <summary>
/// Constant-time token validator with brute-force lockout protection for Bot Control API requests.
/// Accepts either `Authorization: Bearer &lt;token&gt;` or `X-Api-Key: &lt;token&gt;`.
/// </summary>
public sealed class BotApiAuthenticator
{
    private readonly AuthAttemptLimiter _limiter;
    private readonly object _sync = new();

    public BotApiAuthenticator(AuthAttemptLimiter? limiter = null)
    {
        _limiter = limiter ?? new AuthAttemptLimiter();
    }

    public static string? ExtractPresentedToken(string? authorizationHeader, string? apiKeyHeader)
    {
        if (!string.IsNullOrWhiteSpace(authorizationHeader))
        {
            string trimmed = authorizationHeader.Trim();
            const string bearerPrefix = "Bearer ";
            if (trimmed.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[bearerPrefix.Length..].Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(apiKeyHeader))
        {
            return apiKeyHeader.Trim();
        }

        return null;
    }

    public BotApiAuthResult ValidateRequest(
        bool apiEnabled,
        string? configuredToken,
        string? authorizationHeader,
        string? apiKeyHeader)
    {
        if (!apiEnabled || string.IsNullOrWhiteSpace(configuredToken))
        {
            return new BotApiAuthResult(BotApiAuthStatus.Disabled, "Bot API chưa được bật hoặc chưa cấu hình Token.");
        }

        lock (_sync)
        {
            if (_limiter.IsLockedOut(out TimeSpan remaining))
            {
                int secs = (int)Math.Ceiling(remaining.TotalSeconds);
                return new BotApiAuthResult(
                    BotApiAuthStatus.RateLimited,
                    $"Quá nhiều lần sai Token. Thử lại sau {secs} giây.",
                    secs);
            }

            string? candidate = ExtractPresentedToken(authorizationHeader, apiKeyHeader);
            if (string.IsNullOrWhiteSpace(candidate))
            {
                TimeSpan penalty = _limiter.RecordFailure();
                if (penalty > TimeSpan.Zero)
                {
                    int secs = (int)Math.Ceiling(penalty.TotalSeconds);
                    return new BotApiAuthResult(BotApiAuthStatus.RateLimited, $"Thiếu Token. Tạm khóa {secs} giây.", secs);
                }

                return new BotApiAuthResult(
                    BotApiAuthStatus.Unauthorized,
                    "Thiếu Token xác thực (Authorization: Bearer <token> hoặc X-Api-Key).");
            }

            byte[] expectedBytes = Encoding.UTF8.GetBytes(configuredToken.Trim());
            byte[] candidateBytes = Encoding.UTF8.GetBytes(candidate);
            bool matched = expectedBytes.Length == candidateBytes.Length
                && CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes);

            if (!matched)
            {
                TimeSpan penalty = _limiter.RecordFailure();
                if (penalty > TimeSpan.Zero)
                {
                    int secs = (int)Math.Ceiling(penalty.TotalSeconds);
                    return new BotApiAuthResult(BotApiAuthStatus.RateLimited, $"Token không hợp lệ. Tạm khóa {secs} giây.", secs);
                }

                return new BotApiAuthResult(BotApiAuthStatus.Unauthorized, "Token Bot API không chính xác.");
            }

            _limiter.Reset();
            return new BotApiAuthResult(BotApiAuthStatus.Authorized);
        }
    }
}
