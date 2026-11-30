using InputGuard.Core.Auth;

namespace InputGuard.Tests;

public sealed class AuthAttemptLimiterTests
{
    [Fact]
    public void RecordFailure_AppliesProgressiveCooldownAfterFourthAttempt_AndExpiresDeterministically()
    {
        DateTimeOffset now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        var limiter = new AuthAttemptLimiter(() => now);

        for (int i = 1; i <= 4; i++)
        {
            Assert.Equal(TimeSpan.Zero, limiter.RecordFailure());
            Assert.False(limiter.IsLockedOut(out _));
        }

        // 5th failure -> 5s
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.RecordFailure());
        Assert.True(limiter.IsLockedOut(out TimeSpan rem1));
        Assert.Equal(5, rem1.TotalSeconds);

        now = now.AddSeconds(5);
        Assert.False(limiter.IsLockedOut(out _));

        // 6th -> 10s, 7th -> 20s, 8th -> 30s, 9th -> capped at 30s
        Assert.Equal(TimeSpan.FromSeconds(10), limiter.RecordFailure());
        now = now.AddSeconds(10);
        Assert.Equal(TimeSpan.FromSeconds(20), limiter.RecordFailure());
        now = now.AddSeconds(20);
        Assert.Equal(TimeSpan.FromSeconds(30), limiter.RecordFailure());
        now = now.AddSeconds(30);
        Assert.Equal(TimeSpan.FromSeconds(30), limiter.RecordFailure());

        limiter.Reset();
        Assert.Equal(0, limiter.ConsecutiveFailures);
        Assert.False(limiter.IsLockedOut(out _));
    }
}
