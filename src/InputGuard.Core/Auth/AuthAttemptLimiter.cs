namespace InputGuard.Core.Auth;

/// <summary>
/// Progressive brute-force rate limiter for unlock attempts.
/// </summary>
public sealed class AuthAttemptLimiter
{
    public const int FreeAttemptsBeforeCooldown = 4;
    private readonly Func<DateTimeOffset> _utcNow;

    public AuthAttemptLimiter(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public int ConsecutiveFailures { get; private set; }
    public DateTimeOffset? LockoutUntilUtc { get; private set; }

    public void RestoreState(int consecutiveFailures, DateTimeOffset? lockoutUntilUtc)
    {
        ConsecutiveFailures = Math.Max(0, consecutiveFailures);
        LockoutUntilUtc = lockoutUntilUtc;
    }

    public TimeSpan GetRemainingLockout()
    {
        if (LockoutUntilUtc is not { } until)
        {
            return TimeSpan.Zero;
        }

        TimeSpan remaining = until - _utcNow();
        if (remaining <= TimeSpan.Zero)
        {
            LockoutUntilUtc = null;
            return TimeSpan.Zero;
        }

        return remaining;
    }

    public bool IsLockedOut(out TimeSpan remaining)
    {
        remaining = GetRemainingLockout();
        return remaining > TimeSpan.Zero;
    }

    public TimeSpan RecordFailure()
    {
        ConsecutiveFailures++;
        if (ConsecutiveFailures <= FreeAttemptsBeforeCooldown)
        {
            LockoutUntilUtc = null;
            return TimeSpan.Zero;
        }

        int penaltyTier = ConsecutiveFailures - FreeAttemptsBeforeCooldown;
        int seconds = penaltyTier switch
        {
            1 => 5,
            2 => 10,
            3 => 20,
            _ => 30
        };

        TimeSpan cooldown = TimeSpan.FromSeconds(seconds);
        LockoutUntilUtc = _utcNow().Add(cooldown);
        return cooldown;
    }

    public void Reset()
    {
        ConsecutiveFailures = 0;
        LockoutUntilUtc = null;
    }
}
