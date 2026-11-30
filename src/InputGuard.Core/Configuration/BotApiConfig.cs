using System.Security.Cryptography;

namespace InputGuard.Core.Configuration;

/// <summary>
/// Configuration for the dedicated Bot Control HTTP API (used by Telegram bots / local automation scripts).
/// Intentionally excluded from PortableBackupDocument so API tokens are never exported in portable backups.
/// </summary>
public sealed record BotApiConfig
{
    public const int DefaultPort = 49825;
    public const int MinTokenLength = 24;

    public bool Enabled { get; init; } = false;

    public int Port { get; init; } = DefaultPort;

    public bool LoopbackOnly { get; init; } = true;

    public string? ApiToken { get; init; }

    public static BotApiConfig CreateDefault() => new();

    public static string GenerateSecureToken()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(24);
        return "igbot_" + Convert.ToHexStringLower(bytes);
    }

    public BotApiConfig Normalize() => this with
    {
        Port = Port is >= 1024 and <= 65535 ? Port : DefaultPort,
        ApiToken = string.IsNullOrWhiteSpace(ApiToken) ? null : ApiToken.Trim()
    };

    public ConfigValidationResult Validate(int? lanRemotePortIfEnabled = null)
    {
        if (Port is < 1024 or > 65535)
        {
            return ConfigValidationResult.Invalid("Cổng Bot API phải nằm trong khoảng 1024 đến 65535.");
        }

        if (Enabled && lanRemotePortIfEnabled is int lanPort && Port == lanPort)
        {
            return ConfigValidationResult.Invalid(
                $"Cổng Bot API ({Port}) không được trùng với cổng Phone Web Remote ({lanPort}).");
        }

        if (Enabled)
        {
            if (string.IsNullOrWhiteSpace(ApiToken))
            {
                return ConfigValidationResult.Invalid("Vui lòng tạo Token bảo mật trước khi bật Bot API.");
            }

            if (ApiToken.Length < MinTokenLength)
            {
                return ConfigValidationResult.Invalid(
                    $"Token Bot API phải dài tối thiểu {MinTokenLength} ký tự.");
            }

            if (ApiToken.Any(char.IsWhiteSpace))
            {
                return ConfigValidationResult.Invalid("Token Bot API không được chứa khoảng trắng.");
            }
        }

        return ConfigValidationResult.Valid;
    }
}
