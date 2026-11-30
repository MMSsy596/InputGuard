using System.IO;
using System.Text;
using System.Xml;

namespace InputGuard.Core.Productivity;

public sealed record MediaPlaybackSnapshot(
    bool HasActiveSession,
    bool IsPlaying,
    string Title,
    string Artist,
    string SourceAppName,
    bool CanPlayPause,
    bool CanSkipNext,
    bool CanSkipPrevious)
{
    public static readonly MediaPlaybackSnapshot Empty = new(
        false,
        false,
        string.Empty,
        string.Empty,
        string.Empty,
        false,
        false,
        false);

    public static string FormatSourceAppName(string? rawAppId)
    {
        if (string.IsNullOrWhiteSpace(rawAppId))
        {
            return "Trình phát nhạc";
        }

        string s = rawAppId.Trim();
        if (s.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (s.Contains("msedge", StringComparison.OrdinalIgnoreCase)) return "Microsoft Edge";
        if (s.Contains("chrome", StringComparison.OrdinalIgnoreCase)) return "Google Chrome";
        if (s.Contains("firefox", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (s.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase) || s.Contains("iTunes", StringComparison.OrdinalIgnoreCase)) return "Apple Music";
        if (s.Contains("ZuneMusic", StringComparison.OrdinalIgnoreCase) || s.Contains("MediaPlayer", StringComparison.OrdinalIgnoreCase)) return "Windows Media";
        if (s.Contains("vlc", StringComparison.OrdinalIgnoreCase)) return "VLC";
        if (s.Contains("foobar", StringComparison.OrdinalIgnoreCase)) return "foobar2000";

        int slash = Math.Max(s.LastIndexOf('\\'), s.LastIndexOf('/'));
        if (slash >= 0 && slash + 1 < s.Length)
        {
            s = s[(slash + 1)..];
        }

        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            s = s[..^4];
        }

        int bang = s.IndexOf('!');
        if (bang > 0)
        {
            s = s[..bang];
        }

        return s.Length > 28 ? s[..28] : s;
    }
}

public sealed record IslandNotificationItem(
    string Id,
    string AppName,
    string Title,
    string Body,
    DateTimeOffset ReceivedAtUtc,
    string? IconSource = null,
    string? FallbackIconSource = null,
    string? PreviewImageSource = null);

public sealed record IslandToastLayoutPlan(
    double TargetPanelWidthDip,
    double TextViewportWidthDip,
    double TitleOverflowPx,
    double BodyOverflowPx,
    int InitialPauseMs,
    int ScrollDurationMs,
    int EndHoldMs,
    int DisplayDurationMs)
{
    public bool NeedsMarqueeScroll => TitleOverflowPx > 2.0 || BodyOverflowPx > 2.0;
}

/// <summary>
/// Computes adaptive toast expansion width (up to screen-clamped max width) and marquee scroll duration
/// so long notifications first expand the Dynamic Island cleanly and then scroll smoothly to the end.
/// </summary>
public static class IslandToastLayoutCalculator
{
    public const double MinPanelWidthDip = 224.0;
    public const double DefaultMaxPanelWidthDip = 640.0;
    public const double IconColumnDip = 44.0;
    public const double PreviewColumnDip = 56.0;
    public const double MarqueeSpeedPxPerSec = 78.0;
    public const int InitialPauseDurationMs = 750;
    public const int EndHoldDurationMs = 950;

    public static IslandToastLayoutPlan ComputePlan(
        double titleNaturalWidthDip,
        double bodyNaturalWidthDip,
        bool hasPreviewImage,
        double workAreaWidthDip,
        int baseDisplayDurationMs,
        bool hasQueuedBurst)
    {
        double safeWorkWidth = double.IsFinite(workAreaWidthDip) && workAreaWidthDip >= 360.0
            ? workAreaWidthDip
            : 1280.0;
        double maxPanelW = Math.Clamp(safeWorkWidth - 88.0, MinPanelWidthDip, DefaultMaxPanelWidthDip);

        double cleanTitleW = double.IsFinite(titleNaturalWidthDip) ? Math.Max(0.0, titleNaturalWidthDip) : 0.0;
        double cleanBodyW = double.IsFinite(bodyNaturalWidthDip) ? Math.Max(0.0, bodyNaturalWidthDip) : 0.0;

        double reservedChromeW = IconColumnDip + (hasPreviewImage ? PreviewColumnDip : 0.0) + 10.0;
        double neededTextW = Math.Max(cleanTitleW, cleanBodyW);
        double desiredPanelW = Math.Clamp(Math.Ceiling(neededTextW + reservedChromeW), MinPanelWidthDip, maxPanelW);
        double viewportTextW = Math.Max(120.0, desiredPanelW - reservedChromeW);

        double titleOverflow = Math.Max(0.0, cleanTitleW - viewportTextW);
        double bodyOverflow = Math.Max(0.0, cleanBodyW - viewportTextW);
        double maxOverflow = Math.Max(titleOverflow, bodyOverflow);

        int scrollMs = 0;
        int initialPause = 0;
        int endHold = 0;
        if (maxOverflow > 2.0)
        {
            initialPause = InitialPauseDurationMs;
            endHold = EndHoldDurationMs;
            double extraTravelPx = maxOverflow + 14.0;
            int rawScrollMs = (int)Math.Ceiling((extraTravelPx / MarqueeSpeedPxPerSec) * 1000.0);
            scrollMs = Math.Clamp(rawScrollMs, 1100, hasQueuedBurst ? 6500 : 10500);
        }

        int totalReadingMs = scrollMs > 0 ? (initialPause + scrollMs + endHold + 250) : 0;
        int clampedBase = hasQueuedBurst
            ? Math.Clamp(baseDisplayDurationMs, 1400, 2200)
            : Math.Clamp(baseDisplayDurationMs, 1200, 6000);
        int maxAllowed = hasQueuedBurst ? 9000 : 14000;
        int displayMs = Math.Clamp(Math.Max(clampedBase, totalReadingMs), clampedBase, maxAllowed);

        return new IslandToastLayoutPlan(
            TargetPanelWidthDip: desiredPanelW,
            TextViewportWidthDip: viewportTextW,
            TitleOverflowPx: titleOverflow,
            BodyOverflowPx: bodyOverflow,
            InitialPauseMs: initialPause,
            ScrollDurationMs: scrollMs,
            EndHoldMs: endHold,
            DisplayDurationMs: displayMs);
    }
}

/// <summary>
/// Bounded, thread-safe notification history &amp; short-window deduplicator for Dynamic Island.
/// </summary>
public sealed class NotificationFeedBuffer
{
    private readonly int _maxItems;
    private readonly TimeSpan _dedupeWindow;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();
    private readonly List<IslandNotificationItem> _items = new();

    private string _lastSignature = string.Empty;
    private DateTimeOffset _lastAcceptedUtc;

    public NotificationFeedBuffer(
        int maxItems = 15,
        TimeSpan? dedupeWindow = null,
        Func<DateTimeOffset>? clock = null)
    {
        _maxItems = Math.Clamp(maxItems, 3, 50);
        _dedupeWindow = dedupeWindow ?? TimeSpan.FromSeconds(4);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool TryAccept(
        string? appName,
        string? title,
        string? body,
        out IslandNotificationItem? accepted,
        string? iconSource = null,
        string? fallbackIconSource = null,
        string? previewImageSource = null)
    {
        accepted = null;
        string cleanTitle = (title ?? string.Empty).Trim();
        string cleanBody = (body ?? string.Empty).Trim();
        string cleanApp = string.IsNullOrWhiteSpace(appName) ? "Thông báo" : appName.Trim();

        if (string.IsNullOrWhiteSpace(cleanTitle) && string.IsNullOrWhiteSpace(cleanBody))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(cleanTitle))
        {
            cleanTitle = cleanApp;
        }

        string sig = $"{cleanApp}|{cleanTitle}|{cleanBody}";
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            if (string.Equals(sig, _lastSignature, StringComparison.Ordinal)
                && (now - _lastAcceptedUtc) < _dedupeWindow)
            {
                return false;
            }

            _lastSignature = sig;
            _lastAcceptedUtc = now;

            var item = new IslandNotificationItem(
                Guid.NewGuid().ToString("N"),
                cleanApp,
                cleanTitle.Length > 180 ? cleanTitle[..180] : cleanTitle,
                cleanBody.Length > 480 ? cleanBody[..480] : cleanBody,
                now,
                string.IsNullOrWhiteSpace(iconSource) ? null : iconSource.Trim(),
                string.IsNullOrWhiteSpace(fallbackIconSource) ? null : fallbackIconSource.Trim(),
                string.IsNullOrWhiteSpace(previewImageSource) ? null : previewImageSource.Trim());

            _items.Insert(0, item);
            while (_items.Count > _maxItems)
            {
                _items.RemoveAt(_items.Count - 1);
            }

            accepted = item;
            return true;
        }
    }

    public IReadOnlyList<IslandNotificationItem> GetRecent()
    {
        lock (_sync)
        {
            return _items.ToList();
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _items.Clear();
            _lastSignature = string.Empty;
        }
    }
}

/// <summary>
/// Hardened parser for Windows Notification Platform (wpndatabase.db) Toast XML payloads
/// and AUMID / PrimaryId application identifiers. Works identically whether Windows Focus Assist
/// (Do Not Disturb / Quiet Hours) is enabled or disabled.
/// </summary>
public static class WpnToastPayloadParser
{
    public const int MaxXmlPayloadBytes = 65536;

    private static readonly XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        MaxCharactersInDocument = MaxXmlPayloadBytes,
        MaxCharactersFromEntities = 1024
    };

    public static bool IsSelfApplicationId(string? rawPrimaryId) =>
        !string.IsNullOrWhiteSpace(rawPrimaryId)
        && rawPrimaryId.Contains("InputGuard", StringComparison.OrdinalIgnoreCase);

    public static bool TryParseToastXml(
        ReadOnlySpan<byte> utf8XmlBytes,
        string? rawPrimaryId,
        out string appName,
        out string title,
        out string body) =>
        TryParseToastXml(utf8XmlBytes, rawPrimaryId, out appName, out title, out body, out _, out _);

    public static bool TryParseToastXml(
        ReadOnlySpan<byte> utf8XmlBytes,
        string? rawPrimaryId,
        out string appName,
        out string title,
        out string body,
        out string? appLogoUri,
        out string? previewImageUri)
    {
        appName = string.Empty;
        title = string.Empty;
        body = string.Empty;
        appLogoUri = null;
        previewImageUri = null;

        if (utf8XmlBytes.IsEmpty || utf8XmlBytes.Length > MaxXmlPayloadBytes)
        {
            return false;
        }

        if (IsSelfApplicationId(rawPrimaryId))
        {
            return false;
        }

        string xmlText;
        try
        {
            xmlText = Encoding.UTF8.GetString(utf8XmlBytes).Trim();
        }
        catch
        {
            return false;
        }

        if (xmlText.Length == 0 || !xmlText.StartsWith('<'))
        {
            return false;
        }

        var mainLines = new List<string>(6);
        string? attribution = null;
        string? inlineFallbackImage = null;

        try
        {
            using var sr = new StringReader(xmlText);
            using var reader = XmlReader.Create(sr, SafeXmlSettings);

            bool insideFirstBinding = false;
            bool finishedFirstBinding = false;
            bool alreadyAdvanced = false;

            while (alreadyAdvanced || reader.Read())
            {
                alreadyAdvanced = false;
                if (reader.EOF)
                {
                    break;
                }

                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (string.Equals(reader.LocalName, "binding", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!finishedFirstBinding)
                        {
                            insideFirstBinding = true;
                        }
                    }
                    else if ((insideFirstBinding || !finishedFirstBinding)
                             && string.Equals(reader.LocalName, "image", StringComparison.OrdinalIgnoreCase))
                    {
                        string? placement = reader.GetAttribute("placement");
                        string? src = reader.GetAttribute("src")?.Trim();
                        if (!string.IsNullOrWhiteSpace(src))
                        {
                            if (string.Equals(placement, "appLogoOverride", StringComparison.OrdinalIgnoreCase))
                            {
                                appLogoUri ??= src;
                            }
                            else if (string.Equals(placement, "hero", StringComparison.OrdinalIgnoreCase))
                            {
                                previewImageUri ??= src;
                            }
                            else
                            {
                                inlineFallbackImage ??= src;
                            }
                        }
                    }
                    else if ((insideFirstBinding || !finishedFirstBinding)
                             && string.Equals(reader.LocalName, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        string? placement = reader.GetAttribute("placement");
                        string content = reader.ReadElementContentAsString().Trim();
                        alreadyAdvanced = true; // ReadElementContentAsString already moved cursor past </text> to next node!
                        if (content.Length > 0)
                        {
                            if (string.Equals(placement, "attribution", StringComparison.OrdinalIgnoreCase))
                            {
                                attribution ??= content;
                            }
                            else if (mainLines.Count < 6)
                            {
                                mainLines.Add(content);
                            }
                        }
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement
                         && insideFirstBinding
                         && string.Equals(reader.LocalName, "binding", StringComparison.OrdinalIgnoreCase))
                {
                    insideFirstBinding = false;
                    finishedFirstBinding = true;
                }
            }
        }
        catch
        {
            return false;
        }

        previewImageUri ??= inlineFallbackImage;

        if (mainLines.Count == 0)
        {
            return false;
        }

        appName = FormatToastAppName(rawPrimaryId);
        title = CollapseWhitespace(mainLines[0]);

        var bodyParts = new List<string>(5);
        for (int i = 1; i < mainLines.Count; i++)
        {
            string line = CollapseWhitespace(mainLines[i]);
            if (line.Length > 0)
            {
                bodyParts.Add(line);
            }
        }

        if (!string.IsNullOrWhiteSpace(attribution) && bodyParts.Count == 0)
        {
            bodyParts.Add(CollapseWhitespace(attribution));
        }

        body = string.Join(" • ", bodyParts);

        // If title duplicates appName and there is body text, promote first body line to title for cleaner pill display
        if (string.Equals(title, appName, StringComparison.OrdinalIgnoreCase) && bodyParts.Count > 0)
        {
            title = bodyParts[0];
            body = bodyParts.Count > 1 ? string.Join(" • ", bodyParts.Skip(1)) : string.Empty;
        }

        return title.Length > 0;
    }

    public static string FormatToastAppName(string? rawPrimaryId)
    {
        if (string.IsNullOrWhiteSpace(rawPrimaryId))
        {
            return "Hệ thống";
        }

        string s = rawPrimaryId.Trim();

        // 1. Check embedded Web Push URL first (e.g. MicrosoftEdge!... https://www.facebook.com/)
        int httpIdx = s.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
        if (httpIdx < 0) httpIdx = s.IndexOf("http://", StringComparison.OrdinalIgnoreCase);
        if (httpIdx >= 0)
        {
            string urlPart = s[httpIdx..].Trim();
            if (Uri.TryCreate(urlPart, UriKind.Absolute, out Uri? webUri) && !string.IsNullOrWhiteSpace(webUri.Host))
            {
                string host = webUri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                    ? webUri.Host[4..]
                    : webUri.Host;

                if (host.Contains("facebook.com", StringComparison.OrdinalIgnoreCase)) return "Facebook";
                if (host.Contains("messenger.com", StringComparison.OrdinalIgnoreCase)) return "Messenger";
                if (host.Contains("zalo.me", StringComparison.OrdinalIgnoreCase)) return "Zalo Web";
                if (host.Contains("chatgpt.com", StringComparison.OrdinalIgnoreCase) || host.Contains("openai.com", StringComparison.OrdinalIgnoreCase)) return "ChatGPT";
                if (host.Contains("mail.google.com", StringComparison.OrdinalIgnoreCase)) return "Gmail";
                if (host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)) return "YouTube";
                if (host.Contains("telegram.org", StringComparison.OrdinalIgnoreCase)) return "Telegram Web";
                if (host.Contains("whatsapp.com", StringComparison.OrdinalIgnoreCase)) return "WhatsApp Web";
                return host.Length > 26 ? host[..26] : host;
            }
        }

        // 2. Well-known desktop & UWP apps
        if (s.Contains("fmess", StringComparison.OrdinalIgnoreCase)) return "Messenger (FMess)";
        if (s.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)) return "Antigravity";
        if (s.Contains("Codex", StringComparison.OrdinalIgnoreCase)) return "OpenAI Codex";
        if (s.Contains("MicrosoftEdge", StringComparison.OrdinalIgnoreCase) || s.Equals("MSEdge", StringComparison.OrdinalIgnoreCase)) return "Microsoft Edge";
        if (s.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) return "Google Chrome";
        if (s.Contains("Firefox", StringComparison.OrdinalIgnoreCase) || s.Equals("308046B0AF4A39CB", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (s.Contains("Unigram", StringComparison.OrdinalIgnoreCase)) return "Unigram";
        if (s.Contains("Telegram", StringComparison.OrdinalIgnoreCase)) return "Telegram";
        if (s.Contains("Zalo", StringComparison.OrdinalIgnoreCase)) return "Zalo";
        if (s.Contains("Viber", StringComparison.OrdinalIgnoreCase)) return "Viber";
        if (s.Contains("WeChat", StringComparison.OrdinalIgnoreCase) || s.Contains("Weixin", StringComparison.OrdinalIgnoreCase)) return "WeChat";
        if (s.Contains("Discord", StringComparison.OrdinalIgnoreCase)) return "Discord";
        if (s.Contains("Slack", StringComparison.OrdinalIgnoreCase)) return "Slack";
        if (s.Contains("Teams", StringComparison.OrdinalIgnoreCase)) return "Microsoft Teams";
        if (s.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase)) return "WhatsApp";
        if (s.Contains("Messenger", StringComparison.OrdinalIgnoreCase)) return "Messenger";
        if (s.Contains("Skype", StringComparison.OrdinalIgnoreCase)) return "Skype";
        if (s.Contains("Lark", StringComparison.OrdinalIgnoreCase) || s.Contains("Feishu", StringComparison.OrdinalIgnoreCase)) return "Lark";
        if (s.Contains("Outlook", StringComparison.OrdinalIgnoreCase) || s.Contains("HxOutlook", StringComparison.OrdinalIgnoreCase)) return "Outlook";
        if (s.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (s.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase)) return "OpenVPN";
        if (s.Contains("SecurityAndMaintenance", StringComparison.OrdinalIgnoreCase) || s.Contains("Defender", StringComparison.OrdinalIgnoreCase)) return "Bảo mật Windows";
        if (s.StartsWith("Windows.SystemToast", StringComparison.OrdinalIgnoreCase)) return "Windows";
        if (s.Contains("PowerShell", StringComparison.OrdinalIgnoreCase) || s.Contains("pwsh", StringComparison.OrdinalIgnoreCase)) return "PowerShell";

        // Strip electron.app.<Name> or com.squirrel.<Pkg>.<Name>
        if (s.StartsWith("electron.app.", StringComparison.OrdinalIgnoreCase) && s.Length > 13)
        {
            s = s[13..];
        }
        else if (s.StartsWith("com.squirrel.", StringComparison.OrdinalIgnoreCase))
        {
            int lastDot = s.LastIndexOf('.');
            if (lastDot > 0 && lastDot + 1 < s.Length)
            {
                s = s[(lastDot + 1)..];
            }
        }

        // Strip file path ({GUID}\Folder\App.exe -> App)
        int slash = Math.Max(s.LastIndexOf('\\'), s.LastIndexOf('/'));
        if (slash >= 0 && slash + 1 < s.Length)
        {
            s = s[(slash + 1)..];
        }

        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            s = s[..^4];
        }

        // Strip UWP publisher suffix (_8wekyb3d8bbwe!App)
        int bang = s.IndexOf('!');
        if (bang > 0)
        {
            s = s[..bang];
        }

        int underscore = s.LastIndexOf('_');
        if (underscore > 0 && s.Length - underscore >= 10)
        {
            s = s[..underscore];
        }

        // Strip reverse-DNS prefixes (org.foo.Bar or Microsoft.Bar)
        if (s.Contains('.'))
        {
            string[] parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                string candidate = parts[^1];
                if (candidate.Equals("client", StringComparison.OrdinalIgnoreCase)
                    || candidate.Equals("app", StringComparison.OrdinalIgnoreCase)
                    || candidate.Equals("desktop", StringComparison.OrdinalIgnoreCase))
                {
                    candidate = parts[^2];
                }

                s = candidate;
            }
        }

        if (s.Length == 0)
        {
            return "Thông báo";
        }

        if (char.IsLower(s[0]))
        {
            s = char.ToUpperInvariant(s[0]) + s[1..];
        }

        return s.Length > 26 ? s[..26] : s;
    }

    public static string PickIconForApp(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return "🔔";
        if (appName.Contains("Zalo", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Telegram", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Unigram", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Messenger", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Facebook", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Viber", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("WeChat", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Discord", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Slack", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Teams", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Skype", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Lark", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase))
        {
            return "💬";
        }

        if (appName.Contains("Outlook", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Gmail", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Mail", StringComparison.OrdinalIgnoreCase))
        {
            return "📧";
        }

        if (appName.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Codex", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return "⚡";
        }

        if (appName.Contains("Edge", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Chrome", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("Firefox", StringComparison.OrdinalIgnoreCase)
            || appName.Contains('.', StringComparison.Ordinal))
        {
            return "🌐";
        }

        if (appName.Contains("Bảo mật", StringComparison.OrdinalIgnoreCase)
            || appName.Contains("VPN", StringComparison.OrdinalIgnoreCase))
        {
            return "🛡️";
        }

        return "🔔";
    }

    public static bool TryParseBadgeValue(ReadOnlySpan<byte> utf8XmlBytes, out int badgeCount)
    {
        badgeCount = 0;
        if (utf8XmlBytes.IsEmpty || utf8XmlBytes.Length > 2048)
        {
            return false;
        }

        string xmlText;
        try
        {
            xmlText = Encoding.UTF8.GetString(utf8XmlBytes).Trim();
        }
        catch
        {
            return false;
        }

        if (xmlText.Length == 0 || !xmlText.StartsWith('<'))
        {
            return false;
        }

        try
        {
            using var sr = new StringReader(xmlText);
            using var reader = XmlReader.Create(sr, SafeXmlSettings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element
                    && string.Equals(reader.LocalName, "badge", StringComparison.OrdinalIgnoreCase))
                {
                    string? rawVal = reader.GetAttribute("value");
                    if (int.TryParse(rawVal, out int parsed) && parsed >= 0)
                    {
                        badgeCount = parsed;
                        return true;
                    }
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Classifies desktop messaging apps that render custom non-WPN popup windows or unread title badges
    /// (such as Zalo PC, Telegram Desktop, Unigram, Viber, WeChat, FMess, Line, Skype, Lark).
    /// </summary>
    public static bool TryClassifyCustomPopupProcess(
        string? processNameWithoutExt,
        out string friendlyAppName,
        string? fullExecutablePath = null)
    {
        friendlyAppName = string.Empty;
        if (!string.IsNullOrWhiteSpace(fullExecutablePath)
            && fullExecutablePath.Contains("Unigram", StringComparison.OrdinalIgnoreCase))
        {
            friendlyAppName = "Unigram";
            return true;
        }

        if (string.IsNullOrWhiteSpace(processNameWithoutExt))
        {
            return false;
        }

        string p = processNameWithoutExt.Trim();
        if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            p = p[..^4];
        }

        if (p.Equals("Zalo", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Zalo"; return true; }
        if (p.Equals("Unigram", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Unigram"; return true; }
        if (p.Equals("Telegram", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Telegram"; return true; }
        if (p.Equals("FMess", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Messenger (FMess)"; return true; }
        if (p.Equals("Messenger", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Messenger"; return true; }
        if (p.Equals("Viber", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Viber"; return true; }
        if (p.Equals("WeChat", StringComparison.OrdinalIgnoreCase) || p.Equals("Weixin", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "WeChat"; return true; }
        if (p.Equals("WhatsApp", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "WhatsApp"; return true; }
        if (p.Equals("Discord", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Discord"; return true; }
        if (p.Equals("Slack", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Slack"; return true; }
        if (p.Equals("Skype", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Skype"; return true; }
        if (p.Equals("Lark", StringComparison.OrdinalIgnoreCase) || p.Equals("Feishu", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "Lark"; return true; }
        if (p.Equals("LINE", StringComparison.OrdinalIgnoreCase)) { friendlyAppName = "LINE"; return true; }

        return false;
    }

    /// <summary>
    /// Extracts unread message counts from window titles such as "Zalo (3)", "(2) Zalo", "Telegram (5)", or "(1) Messenger".
    /// </summary>
    public static bool TryExtractUnreadCountFromTitle(string? windowTitle, out int unreadCount)
    {
        unreadCount = 0;
        if (string.IsNullOrWhiteSpace(windowTitle))
        {
            return false;
        }

        string t = windowTitle.Trim();
        // Leading "(N) ..." or trailing "... (N)"
        if (t.StartsWith('('))
        {
            int close = t.IndexOf(')');
            if (close > 1 && int.TryParse(t.AsSpan(1, close - 1), out int n1) && n1 is > 0 and <= 999)
            {
                unreadCount = n1;
                return true;
            }
        }

        if (t.EndsWith(')'))
        {
            int open = t.LastIndexOf('(');
            if (open >= 0 && open + 1 < t.Length - 1
                && int.TryParse(t.AsSpan(open + 1, t.Length - open - 2), out int n2)
                && n2 is > 0 and <= 999)
            {
                unreadCount = n2;
                return true;
            }
        }

        return false;
    }

    private static string CollapseWhitespace(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        bool prevWs = false;
        foreach (char c in input)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevWs)
                {
                    sb.Append(' ');
                    prevWs = true;
                }
            }
            else
            {
                sb.Append(c);
                prevWs = false;
            }
        }

        return sb.ToString().Trim();
    }
}
