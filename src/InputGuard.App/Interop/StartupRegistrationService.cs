using InputGuard.Core.Runtime;
using Microsoft.Win32;

namespace InputGuard.App.Interop;

/// <summary>
/// Manages standard per-user Windows startup registration so an active lock
/// automatically resumes when the user signs in after a hard reboot or power loss.
/// </summary>
public sealed class StartupRegistrationService : IStartupRegistrationService
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "InputGuard";

    public bool IsRegistered()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
        string? existing = key?.GetValue(ValueName) as string;
        return !string.IsNullOrWhiteSpace(existing);
    }

    public void RegisterStartup()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new InvalidOperationException("Không xác định được đường dẫn thực thi của ứng dụng.");
        }

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true)
            ?? throw new InvalidOperationException("Không thể mở khóa Registry khởi động cùng Windows.");

        string command = $"\"{exePath}\" --autostart";
        key.SetValue(ValueName, command, RegistryValueKind.String);
    }

    public void UnregisterStartup()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
        if (key?.GetValue(ValueName) is not null)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
