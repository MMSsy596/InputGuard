using System.IO;

namespace InputGuard.App.Services;

/// <summary>
/// Minimal append-only lifecycle log (%LOCALAPPDATA%\InputGuard\lock-diagnostics.log)
/// recording lock/unlock transitions, hook registration status, and failures with zero secrets.
/// </summary>
internal static class LockDiagnosticsLogger
{
    private const long MaxLogBytes = 65_536;
    private static readonly object Sync = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InputGuard",
        "lock-diagnostics.log");

    public static void Log(string category, string message)
    {
        try
        {
            string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{category}] {message}{Environment.NewLine}";
            lock (Sync)
            {
                string? dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                {
                    string[] tail = File.ReadAllLines(LogPath);
                    int skip = Math.Max(0, tail.Length - 80);
                    File.WriteAllLines(LogPath, tail.Skip(skip));
                }

                File.AppendAllText(LogPath, line);
            }
        }
        catch
        {
            // Logging must never disrupt lock or UI execution
        }
    }
}
