namespace InputGuard.Core.Runtime;

public sealed record OperationResult(bool Success, string Message)
{
    public static OperationResult Ok(string message) => new(true, message);
    public static OperationResult Fail(string message) => new(false, message);
}

public sealed record UserSessionIdentity(
    string UserName,
    string Domain,
    string? UserSid,
    bool HasBlankWindowsPasswordWarning);

public interface IUserSessionProvider
{
    UserSessionIdentity GetCurrentSession();
}

public interface IInputFilterService
{
    bool IsActive { get; }
    void Activate();
    void Deactivate();
}

public interface IShutdownBlocker
{
    bool IsBlocking { get; }
    void EnableBlock(string reason);
    void DisableBlock();
}

public interface IStartupRegistrationService
{
    bool IsRegistered();
    void RegisterStartup();
    void UnregisterStartup();
}
