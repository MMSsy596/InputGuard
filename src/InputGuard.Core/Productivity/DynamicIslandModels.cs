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
    string? PreviewImageSource = null,
    string? ActionUri = null,
    string? LaunchAppId = null);

public enum NotificationMuteMode
{
    Active = 0,
    Silent = 1,
    Snoozed = 2,
    Blocked = 3
}

/// <summary>
/// Thread-safe per-app notification mute/snooze policy supporting Silent (deliver to Notification Center
/// without popping a banner), Snoozed (temporarily suppress), and Blocked (permanently suppress).
/// </summary>
public sealed class NotificationMuteRegistry
{
    private sealed record MuteEntry(NotificationMuteMode Mode, DateTimeOffset? ExpiresAtUtc);

    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();
    private readonly Dictionary<string, MuteEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public NotificationMuteRegistry(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void LoadPermanentBlockedApps(IEnumerable<string>? apps)
    {
        lock (_sync)
        {
            foreach (string key in _entries.Where(kv => kv.Value.Mode == NotificationMuteMode.Blocked).Select(kv => kv.Key).ToList())
            {
                _entries.Remove(key);
            }

            if (apps is not null)
            {
                foreach (string app in apps)
                {
                    string clean = (app ?? string.Empty).Trim();
                    if (clean.Length > 0)
                    {
                        _entries[clean] = new MuteEntry(NotificationMuteMode.Blocked, null);
                    }
                }
            }
        }

        Changed?.Invoke();
    }

    public void SetSilent(string appName, TimeSpan duration)
    {
        string clean = (appName ?? string.Empty).Trim();
        if (clean.Length == 0 || duration <= TimeSpan.Zero) return;
        lock (_sync)
        {
            _entries[clean] = new MuteEntry(NotificationMuteMode.Silent, _clock().Add(duration));
        }

        Changed?.Invoke();
    }

    public void SetSnoozed(string appName, TimeSpan duration)
    {
        string clean = (appName ?? string.Empty).Trim();
        if (clean.Length == 0 || duration <= TimeSpan.Zero) return;
        lock (_sync)
        {
            _entries[clean] = new MuteEntry(NotificationMuteMode.Snoozed, _clock().Add(duration));
        }

        Changed?.Invoke();
    }

    public void SetBlockedPermanently(string appName)
    {
        string clean = (appName ?? string.Empty).Trim();
        if (clean.Length == 0) return;
        lock (_sync)
        {
            _entries[clean] = new MuteEntry(NotificationMuteMode.Blocked, null);
        }

        Changed?.Invoke();
    }

    public bool Unmute(string appName)
    {
        string clean = (appName ?? string.Empty).Trim();
        if (clean.Length == 0) return false;
        bool removed;
        lock (_sync)
        {
            removed = _entries.Remove(clean);
        }

        if (removed)
        {
            Changed?.Invoke();
        }

        return removed;
    }

    public void UnmuteAll()
    {
        lock (_sync)
        {
            _entries.Clear();
        }

        Changed?.Invoke();
    }

    public NotificationMuteMode GetMode(string? appName)
    {
        string clean = (appName ?? string.Empty).Trim();
        if (clean.Length == 0) return NotificationMuteMode.Active;

        DateTimeOffset now = _clock();
        lock (_sync)
        {
            if (!_entries.TryGetValue(clean, out var entry))
            {
                return NotificationMuteMode.Active;
            }

            if (entry.ExpiresAtUtc is not null && now >= entry.ExpiresAtUtc.Value)
            {
                _entries.Remove(clean);
                return NotificationMuteMode.Active;
            }

            return entry.Mode;
        }
    }

    public IReadOnlyList<string> GetPermanentBlockedApps()
    {
        lock (_sync)
        {
            return _entries
                .Where(kv => kv.Value.Mode == NotificationMuteMode.Blocked)
                .Select(kv => kv.Key)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public int GetActiveRulesCount()
    {
        DateTimeOffset now = _clock();
        lock (_sync)
        {
            foreach (string expired in _entries
                .Where(kv => kv.Value.ExpiresAtUtc is not null && now >= kv.Value.ExpiresAtUtc.Value)
                .Select(kv => kv.Key)
                .ToList())
            {
                _entries.Remove(expired);
            }

            return _entries.Count;
        }
    }
}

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

    public event Action? Changed;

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
        string? previewImageSource = null,
        string? actionUri = null,
        string? launchAppId = null)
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

            string? resolvedActionUri = string.IsNullOrWhiteSpace(actionUri) ? null : actionUri.Trim();
            if (resolvedActionUri is null
                && WpnToastPayloadParser.TryExtractSafeActionUrl(null, cleanTitle, cleanBody, out string? inlineUrl))
            {
                resolvedActionUri = inlineUrl;
            }

            var item = new IslandNotificationItem(
                Guid.NewGuid().ToString("N"),
                cleanApp,
                cleanTitle.Length > 180 ? cleanTitle[..180] : cleanTitle,
                cleanBody.Length > 480 ? cleanBody[..480] : cleanBody,
                now,
                string.IsNullOrWhiteSpace(iconSource) ? null : iconSource.Trim(),
                string.IsNullOrWhiteSpace(fallbackIconSource) ? null : fallbackIconSource.Trim(),
                string.IsNullOrWhiteSpace(previewImageSource) ? null : previewImageSource.Trim(),
                resolvedActionUri,
                string.IsNullOrWhiteSpace(launchAppId) ? null : launchAppId.Trim());

            _items.Insert(0, item);
            while (_items.Count > _maxItems)
            {
                _items.RemoveAt(_items.Count - 1);
            }

            accepted = item;
        }

        Changed?.Invoke();
        return true;
    }

    public IReadOnlyList<IslandNotificationItem> GetRecent()
    {
        lock (_sync)
        {
            return _items.ToList();
        }
    }

    public bool RemoveById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_sync)
        {
            int idx = _items.FindIndex(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (idx < 0)
            {
                return false;
            }

            _items.RemoveAt(idx);
            if (_items.Count == 0)
            {
                _lastSignature = string.Empty;
            }
        }

        Changed?.Invoke();
        return true;
    }

    public void Clear()
    {
        lock (_sync)
        {
            _items.Clear();
            _lastSignature = string.Empty;
        }

        Changed?.Invoke();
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
        out string? previewImageUri) =>
        TryParseToastXml(utf8XmlBytes, rawPrimaryId, out appName, out title, out body, out appLogoUri, out previewImageUri, out _);

    public static bool TryParseToastXml(
        ReadOnlySpan<byte> utf8XmlBytes,
        string? rawPrimaryId,
        out string appName,
        out string title,
        out string body,
        out string? appLogoUri,
        out string? previewImageUri,
        out string? actionUri)
    {
        appName = string.Empty;
        title = string.Empty;
        body = string.Empty;
        appLogoUri = null;
        previewImageUri = null;
        actionUri = null;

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
        string? launchAttr = null;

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
                    if (string.Equals(reader.LocalName, "toast", StringComparison.OrdinalIgnoreCase))
                    {
                        launchAttr ??= reader.GetAttribute("launch");
                    }
                    else if (string.Equals(reader.LocalName, "binding", StringComparison.OrdinalIgnoreCase))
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

        if (TryExtractSafeActionUrl(launchAttr, title, body, out string? safeUrl))
        {
            actionUri = safeUrl;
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

    /// <summary>
    /// Decides whether a WPN badge update should emit a fallback notification.
    /// Emits only when the unread badge count strictly increases and no full toast
    /// for the same handler was just received, preventing repeated alerts when apps
    /// like Unigram periodically re-write the same unread count.
    /// </summary>
    public static bool ShouldEmitBadgeFallback(int previousCount, int currentCount, bool hasRecentToast)
    {
        if (currentCount <= 0 || hasRecentToast)
        {
            return false;
        }

        int normalizedPrev = Math.Max(0, previousCount);
        return currentCount > normalizedPrev;
    }

    /// <summary>
    /// Extracts the first safe HTTP/HTTPS URL from a toast launch attribute or notification text
    /// so clicking a notification card can open the target link cleanly.
    /// </summary>
    public static bool TryExtractSafeActionUrl(string? launchAttr, string? title, string? body, out string? url)
    {
        url = null;
        foreach (string? candidateSource in new[] { launchAttr, body, title })
        {
            if (string.IsNullOrWhiteSpace(candidateSource))
            {
                continue;
            }

            int idx = candidateSource.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                idx = candidateSource.IndexOf("http://", StringComparison.OrdinalIgnoreCase);
            }

            if (idx < 0)
            {
                continue;
            }

            int end = idx;
            while (end < candidateSource.Length && !char.IsWhiteSpace(candidateSource[end])
                   && candidateSource[end] is not ('"' or '\'' or '<' or '>' or '|' or ';'))
            {
                end++;
            }

            string raw = candidateSource[idx..end].TrimEnd('.', ',', ')', ']', '}', '!', '?');
            if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? parsed)
                && (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(parsed.Host))
            {
                url = parsed.AbsoluteUri;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Removes avatar / close-button OCR noise (e.g. lone CJK icon glyphs, "1 x", "| 3", trailing "x" button marks)
    /// from custom corner notification popups such as Zalo PC while preserving valid Vietnamese and English text.
    /// </summary>
    public static IReadOnlyList<string> CleanCustomPopupOcrLines(string? rawText, string? appName)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return Array.Empty<string>();
        }

        string[] rawLines = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cleaned = new List<string>(5);

        foreach (string rawLine in rawLines)
        {
            string line = CollapseWhitespace(rawLine);
            if (line.Length == 0)
            {
                continue;
            }

            line = StripPopupEdgeNoise(line);
            if (line.Length < 2)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(appName)
                && string.Equals(line, appName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsPopupNoiseLine(line))
            {
                continue;
            }

            if (cleaned.Count > 0 && string.Equals(cleaned[^1], line, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            cleaned.Add(line);
            if (cleaned.Count >= 5)
            {
                break;
            }
        }

        return cleaned;
    }

    private static string StripPopupEdgeNoise(string line)
    {
        string cur = line.Trim();

        // Iteratively strip short leading icon/avatar artifacts like "了. 1、 ", "全 ", "Ã. 从 ", "| 3 ", "F.- "
        for (int pass = 0; pass < 3 && cur.Length > 3; pass++)
        {
            int spaceIdx = cur.IndexOf(' ');
            if (spaceIdx <= 0 || spaceIdx > 6)
            {
                break;
            }

            string prefix = cur[..spaceIdx];
            string rest = cur[(spaceIdx + 1)..].TrimStart();
            if (rest.Length < 2)
            {
                break;
            }

            bool looksLikeIconToken = HasCjkGlyph(prefix)
                || prefix.All(c => !char.IsLetter(c) || c == 'F' && prefix.Contains(".-", StringComparison.Ordinal))
                || (prefix.Length <= 2 && prefix.Contains('.'));

            if (!looksLikeIconToken)
            {
                break;
            }

            cur = rest;
        }

        // Strip trailing close-button OCR artifacts (" x", " ×", " - 工 \"", etc.)
        string[] trailingNoiseTokens = [" x", " X", " ×", " ✕", " ✖", " 工 \"", " 工”", " - 工 \""];
        foreach (string suffix in trailingNoiseTokens)
        {
            if (cur.EndsWith(suffix, StringComparison.Ordinal))
            {
                cur = cur[..^suffix.Length].TrimEnd();
            }
        }

        cur = cur.Trim(' ', '-', '•', '|');
        return cur;
    }

    private static bool IsPopupNoiseLine(string line)
    {
        // Reject close-button fragments like "1 x", "ì x", "| x", "x"
        if (line.Length <= 4)
        {
            string compact = line.Replace(" ", string.Empty);
            if (compact.Length <= 2 && compact.EndsWith("x", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (compact.Length <= 2 && compact.EndsWith("×", StringComparison.Ordinal))
            {
                return true;
            }
        }

        int meaningfulChars = 0;
        foreach (char c in line)
        {
            if (char.IsLetterOrDigit(c) && !IsCjkCodePoint(c))
            {
                meaningfulChars++;
            }
        }

        // Pure punctuation or isolated CJK/avatar misreads without real words
        return meaningfulChars == 0 && !HasCjkGlyph(line);
    }

    private static bool HasCjkGlyph(string s)
    {
        foreach (char c in s)
        {
            if (IsCjkCodePoint(c))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsCjkCodePoint(char c) =>
        c is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF');

    /// <summary>
    /// Ensures a clear separation between notification title (top) and message body (bottom),
    /// splitting merged speaker/subject prefixes like "Name: message" or "Name 说：message" when body is empty.
    /// </summary>
    public static (string DisplayTitle, string DisplayBody) SplitDisplayTitleAndBody(string? appName, string? title, string? body)
    {
        string cleanTitle = (title ?? string.Empty).Trim();
        string cleanBody = (body ?? string.Empty).Trim();
        if (cleanTitle.Length == 0)
        {
            cleanTitle = string.IsNullOrWhiteSpace(appName) ? "Thông báo" : appName.Trim();
        }

        if (cleanBody.Length > 0)
        {
            return (cleanTitle, cleanBody);
        }

        string[] separators = [" 说：", " 说:", "说：", "说:", ": ", "："];
        foreach (string sep in separators)
        {
            int idx = cleanTitle.IndexOf(sep, StringComparison.Ordinal);
            if (idx < 3 || idx > 80)
            {
                continue;
            }

            string left = cleanTitle[..idx].Trim();
            string right = cleanTitle[(idx + sep.Length)..].Trim();
            if (left.Length < 3 || right.Length < 2)
            {
                continue;
            }

            if (left.EndsWith("http", StringComparison.OrdinalIgnoreCase)
                || left.EndsWith("https", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return (left, right);
        }

        return (cleanTitle, string.Empty);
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
