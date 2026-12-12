using System.Text.RegularExpressions;

namespace InputGuard.Core.Productivity;

public sealed record ClipboardLinkAnalysis(
    string? FirstUrl,
    Uri? FirstUri,
    string? SuggestedAppName,
    string? SuggestedAppUri,
    string[] SuggestedProcessNames)
{
    public bool HasLink => FirstUri is not null;
}

/// <summary>
/// Extracts navigable HTTP/HTTPS links from copied clipboard text and identifies
/// desktop applications that can open the link directly when available.
/// </summary>
public static partial class ClipboardLinkAnalyzer
{
    [GeneratedRegex(@"(?:https?://|www\.)[^\s<>""'{}|\\^`\[\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    public static ClipboardLinkAnalysis Analyze(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new ClipboardLinkAnalysis(null, null, null, null, Array.Empty<string>());
        }

        Match match = UrlPattern().Match(text);
        if (!match.Success)
        {
            return new ClipboardLinkAnalysis(null, null, null, null, Array.Empty<string>());
        }

        string raw = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '>');
        if (raw.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            raw = "https://" + raw;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return new ClipboardLinkAnalysis(null, null, null, null, Array.Empty<string>());
        }

        var (appName, appUri, procNames) = DetectSuggestedApp(uri);
        return new ClipboardLinkAnalysis(uri.AbsoluteUri, uri, appName, appUri, procNames);
    }

    private static (string? AppName, string? AppUri, string[] ProcessNames) DetectSuggestedApp(Uri uri)
    {
        string host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        if (host is "t.me" or "telegram.me")
        {
            string seg = uri.AbsolutePath.Trim('/');
            string? tgUri = !string.IsNullOrWhiteSpace(seg) && !seg.Contains('/')
                ? $"tg://resolve?domain={Uri.EscapeDataString(seg)}"
                : null;
            return ("Telegram", tgUri, ["Telegram", "Unigram"]);
        }

        if (host is "zalo.me" or "chat.zalo.me")
        {
            return ("Zalo", null, ["Zalo"]);
        }

        if (host is "discord.com" or "discord.gg" or "discordapp.com")
        {
            return ("Discord", null, ["Discord"]);
        }

        if (host == "zoom.us" || host.EndsWith(".zoom.us", StringComparison.Ordinal))
        {
            return ("Zoom", null, ["Zoom"]);
        }

        if (host is "teams.microsoft.com" or "teams.live.com")
        {
            return ("Teams", null, ["ms-teams", "Teams"]);
        }

        if (host == "open.spotify.com")
        {
            return ("Spotify", BuildSpotifyUri(uri), ["Spotify"]);
        }

        return (null, null, Array.Empty<string>());
    }

    private static string? BuildSpotifyUri(Uri uri)
    {
        string[] parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0] is "track" or "album" or "playlist" or "artist" or "episode" or "show")
        {
            return $"spotify:{parts[0]}:{parts[1]}";
        }

        return null;
    }
}
