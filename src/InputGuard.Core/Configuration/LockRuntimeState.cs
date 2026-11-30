namespace InputGuard.Core.Configuration;

public sealed record LockRuntimeState
{
    public int SchemaVersion { get; init; } = 1;

    public bool IsLocked { get; init; }

    public DateTimeOffset? LockedAtUtc { get; init; }

    public string? LockedByUserName { get; init; }

    public string? LockedByDomain { get; init; }

    public string? LockedByUserSid { get; init; }

    public int ConsecutiveFailedAttempts { get; init; }

    public DateTimeOffset? LockoutUntilUtc { get; init; }

    public static LockRuntimeState Unlocked => new() { IsLocked = false };

    public bool IsStructurallyValid()
    {
        if (SchemaVersion != 1)
        {
            return false;
        }

        if (ConsecutiveFailedAttempts < 0)
        {
            return false;
        }

        if (IsLocked && string.IsNullOrWhiteSpace(LockedByUserName))
        {
            return false;
        }

        return true;
    }
}
