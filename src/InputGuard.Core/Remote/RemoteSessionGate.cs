using System.Security.Cryptography;
using System.Text;
using InputGuard.Core.Auth;

namespace InputGuard.Core.Remote;

public enum RemoteKeyCommand
{
    Enter = 0,
    Backspace = 1,
    Escape = 2,
    Tab = 3,
    Space = 4,
    Up = 5,
    Down = 6,
    Left = 7,
    Right = 8,
    VolumeUp = 9,
    VolumeDown = 10,
    VolumeMute = 11,
    MediaPlayPause = 12,
    MediaNext = 13,
    MediaPrev = 14,
    AltTab = 15,
    ShowDesktop = 16
}

public sealed record RemoteAuthRequest(string? PinOrPassword, string? PairingSecret);

public sealed record RemoteCommandRequest(
    string Action,
    int Dx = 0,
    int Dy = 0,
    string? Button = null,
    int WheelDelta = 0,
    string? Text = null,
    string? Key = null,
    string? Password = null);

public sealed record RemoteStatusDto(
    bool IsLocked,
    bool IsKeepAwakeActive,
    string MachineName,
    int ActiveSessions);

/// <summary>
/// Manages cryptographic pairing secrets, rate-limited authentication, Bearer tokens,
/// and input validation for the LAN Phone Web Remote.
/// </summary>
public sealed class RemoteSessionGate
{
    private const int MaxActiveSessions = 8;
    private static readonly TimeSpan SessionSlidingTtl = TimeSpan.FromHours(8);
    private static readonly TimeSpan PairingSecretTtl = TimeSpan.FromMinutes(30);

    private readonly AuthAttemptLimiter _limiter;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();

    private readonly Dictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);
    private byte[] _pairingSecretBytes = Array.Empty<byte>();
    private string _pairingSecretHex = string.Empty;
    private DateTimeOffset _pairingSecretExpiresAtUtc;

    public RemoteSessionGate(AuthAttemptLimiter? limiter = null, Func<DateTimeOffset>? clock = null)
    {
        _limiter = limiter ?? new AuthAttemptLimiter();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        RotatePairingSecret();
    }

    public int ActiveSessionCount
    {
        get
        {
            lock (_sync)
            {
                PruneExpiredSessionsUnsafe(_clock());
                return _sessions.Count;
            }
        }
    }

    public string GetOrRefreshPairingSecret()
    {
        lock (_sync)
        {
            DateTimeOffset now = _clock();
            if (string.IsNullOrEmpty(_pairingSecretHex) || now >= _pairingSecretExpiresAtUtc)
            {
                RotatePairingSecretUnsafe(now);
            }

            return _pairingSecretHex;
        }
    }

    public string RotatePairingSecret()
    {
        lock (_sync)
        {
            RotatePairingSecretUnsafe(_clock());
            return _pairingSecretHex;
        }
    }

    public void RevokeAllSessions()
    {
        lock (_sync)
        {
            _sessions.Clear();
            RotatePairingSecretUnsafe(_clock());
        }
    }

    public bool IsRateLimited(out TimeSpan remaining)
    {
        lock (_sync)
        {
            return _limiter.IsLockedOut(out remaining);
        }
    }

    public bool TryVerifyPairingSecretAndIssueSession(string? candidateSecret, out string sessionToken, out string errorMessage)
    {
        sessionToken = string.Empty;
        errorMessage = string.Empty;

        lock (_sync)
        {
            if (_limiter.IsLockedOut(out TimeSpan wait))
            {
                errorMessage = $"Quá nhiều lần thử sai. Vui lòng chờ {Math.Ceiling(wait.TotalSeconds):0} giây.";
                return false;
            }

            DateTimeOffset now = _clock();
            if (string.IsNullOrWhiteSpace(candidateSecret)
                || _pairingSecretBytes.Length == 0
                || now >= _pairingSecretExpiresAtUtc)
            {
                _limiter.RecordFailure();
                errorMessage = "Mã QR ghép nối đã hết hạn hoặc không hợp lệ. Hãy quét lại mã QR mới trên máy tính.";
                return false;
            }

            byte[] candidateBytes = Encoding.ASCII.GetBytes(candidateSecret.Trim().ToLowerInvariant());
            bool matched = candidateBytes.Length == _pairingSecretBytes.Length
                && CryptographicOperations.FixedTimeEquals(candidateBytes, _pairingSecretBytes);

            if (!matched)
            {
                TimeSpan? lockout = _limiter.RecordFailure();
                errorMessage = lockout is { } d
                    ? $"Mã ghép nối sai. Tạm khóa {Math.Ceiling(d.TotalSeconds):0} giây."
                    : "Mã ghép nối không hợp lệ.";
                return false;
            }

            _limiter.Reset();
            sessionToken = IssueSessionUnsafe(now);
            return true;
        }
    }

    public string RecordVerifiedPasswordAndIssueSession()
    {
        lock (_sync)
        {
            _limiter.Reset();
            return IssueSessionUnsafe(_clock());
        }
    }

    public string RecordFailedPasswordAttempt()
    {
        lock (_sync)
        {
            TimeSpan? lockout = _limiter.RecordFailure();
            return lockout is { } d
                ? $"Sai mã PIN/mật khẩu. Tạm khóa {Math.Ceiling(d.TotalSeconds):0} giây."
                : "Mã PIN hoặc mật khẩu không chính xác.";
        }
    }

    public bool ValidateSessionToken(string? bearerToken)
    {
        if (string.IsNullOrWhiteSpace(bearerToken))
        {
            return false;
        }

        string clean = bearerToken.Trim();
        if (clean.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean["Bearer ".Length..].Trim();
        }

        if (clean.Length != 64)
        {
            return false;
        }

        lock (_sync)
        {
            DateTimeOffset now = _clock();
            PruneExpiredSessionsUnsafe(now);

            if (!_sessions.ContainsKey(clean))
            {
                return false;
            }

            // Refresh sliding TTL
            _sessions[clean] = now.Add(SessionSlidingTtl);
            return true;
        }
    }

    public static (int ClampedDx, int ClampedDy) ClampMouseDelta(int dx, int dy) =>
        (Math.Clamp(dx, -1500, 1500), Math.Clamp(dy, -1500, 1500));

    public static int ClampWheelDelta(int delta) =>
        Math.Clamp(delta, -2400, 2400);

    public static bool TryParseSafeKey(string? keyName, out RemoteKeyCommand command)
    {
        command = default;
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return false;
        }

        return Enum.TryParse(keyName.Trim(), ignoreCase: true, out command)
            && Enum.IsDefined(command);
    }

    private void RotatePairingSecretUnsafe(DateTimeOffset now)
    {
        byte[] raw = RandomNumberGenerator.GetBytes(16);
        _pairingSecretHex = Convert.ToHexString(raw).ToLowerInvariant();
        _pairingSecretBytes = Encoding.ASCII.GetBytes(_pairingSecretHex);
        _pairingSecretExpiresAtUtc = now.Add(PairingSecretTtl);
    }

    private string IssueSessionUnsafe(DateTimeOffset now)
    {
        PruneExpiredSessionsUnsafe(now);

        if (_sessions.Count >= MaxActiveSessions)
        {
            string oldestKey = _sessions.OrderBy(kv => kv.Value).First().Key;
            _sessions.Remove(oldestKey);
        }

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _sessions[token] = now.Add(SessionSlidingTtl);
        return token;
    }

    private void PruneExpiredSessionsUnsafe(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var kv in _sessions)
        {
            if (now >= kv.Value)
            {
                expired ??= new List<string>();
                expired.Add(kv.Key);
            }
        }

        if (expired is not null)
        {
            foreach (string k in expired)
            {
                _sessions.Remove(k);
            }
        }
    }
}
