using System.Globalization;

namespace InputGuard.Core.Productivity;

public readonly record struct ParsedQuickTimer(
    bool IsValid,
    TimeSpan Duration,
    string Label,
    string FormattedDuration)
{
    public static readonly ParsedQuickTimer Invalid = new(false, TimeSpan.Zero, string.Empty, string.Empty);
}

/// <summary>
/// Parses natural countdown timer queries in Command Palette:
/// e.g. "5m", "5m pha trà", "15p họp nhóm", "90s", "1h30m đọc tài liệu", "timer 10m nghỉ mắt", "hẹn giờ 20p".
/// Strictly bounded to [5 seconds .. 12 hours] and rejects unit conversions or ordinary search words.
/// </summary>
public static class QuickTimerParser
{
    public const int MinSeconds = 5;
    public const int MaxSeconds = 12 * 3600;

    private static readonly string[] ExplicitPrefixes =
    [
        "timer ",
        "hen gio ",
        "hẹn giờ ",
        "dem nguoc ",
        "đếm ngược "
    ];

    public static ParsedQuickTimer TryParse(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery) || rawQuery.Length > 120)
        {
            return ParsedQuickTimer.Invalid;
        }

        string trimmed = rawQuery.Trim();

        // Reject unit conversion queries like "10m to ft" or "100s to ms"
        if (ContainsConversionKeyword(trimmed))
        {
            return ParsedQuickTimer.Invalid;
        }

        bool hasExplicitPrefix = false;
        foreach (string prefix in ExplicitPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[prefix.Length..].TrimStart();
                hasExplicitPrefix = true;
                break;
            }
        }

        if (trimmed.Length == 0 || !char.IsAsciiDigit(trimmed[0]))
        {
            return ParsedQuickTimer.Invalid;
        }

        int pos = 0;
        double totalSeconds = 0;
        int segmentCount = 0;

        while (pos < trimmed.Length)
        {
            int segStart = pos;
            while (pos < trimmed.Length && char.IsWhiteSpace(trimmed[pos]))
            {
                pos++;
            }

            if (pos >= trimmed.Length || !char.IsAsciiDigit(trimmed[pos]))
            {
                pos = segStart;
                break;
            }

            int numStart = pos;
            while (pos < trimmed.Length && (char.IsAsciiDigit(trimmed[pos]) || trimmed[pos] == '.'))
            {
                pos++;
            }

            if (!double.TryParse(trimmed.AsSpan(numStart, pos - numStart), NumberStyles.Float, CultureInfo.InvariantCulture, out double amount)
                || amount <= 0
                || double.IsNaN(amount)
                || double.IsInfinity(amount))
            {
                return ParsedQuickTimer.Invalid;
            }

            // Optional single space before unit ONLY when explicit "timer " prefix was used (e.g. "timer 10 phut")
            int beforeUnitSpace = pos;
            if (hasExplicitPrefix)
            {
                while (pos < trimmed.Length && trimmed[pos] == ' ')
                {
                    pos++;
                }
            }

            int unitStart = pos;
            while (pos < trimmed.Length && char.IsLetter(trimmed[pos]))
            {
                pos++;
            }

            if (pos == unitStart)
            {
                if (segmentCount == 0)
                {
                    // Plain bare number without unit -> only treat as minutes if explicit "timer 10" prefix was typed!
                    if (!hasExplicitPrefix)
                    {
                        return ParsedQuickTimer.Invalid;
                    }

                    totalSeconds += amount * 60.0;
                    segmentCount++;
                    break;
                }

                pos = segStart;
                break;
            }

            string unit = trimmed[unitStart..pos].ToLowerInvariant();
            double? unitSeconds = MapDurationUnitToSeconds(unit);
            if (unitSeconds is null)
            {
                if (segmentCount == 0)
                {
                    return ParsedQuickTimer.Invalid;
                }

                pos = segStart;
                break;
            }

            // Guard against math operators right after duration like "5m * 2"
            int peek = pos;
            while (peek < trimmed.Length && trimmed[peek] == ' ') peek++;
            if (peek < trimmed.Length && trimmed[peek] is '+' or '-' or '*' or '/' or '^')
            {
                return ParsedQuickTimer.Invalid;
            }

            _ = beforeUnitSpace;
            totalSeconds += amount * unitSeconds.Value;
            segmentCount++;
        }

        if (segmentCount == 0)
        {
            return ParsedQuickTimer.Invalid;
        }

        // Remaining text (if any) must be separated by whitespace from the duration token
        if (pos < trimmed.Length && !char.IsWhiteSpace(trimmed[pos]))
        {
            return ParsedQuickTimer.Invalid;
        }

        long roundedSec = (long)Math.Round(totalSeconds);
        if (roundedSec < MinSeconds || roundedSec > MaxSeconds)
        {
            return ParsedQuickTimer.Invalid;
        }

        string note = pos < trimmed.Length ? trimmed[pos..].Trim() : string.Empty;
        if (note.Length > 60)
        {
            note = note[..60].TrimEnd();
        }

        string label = string.IsNullOrWhiteSpace(note) ? "Hẹn giờ đếm ngược" : note;
        TimeSpan duration = TimeSpan.FromSeconds(roundedSec);
        string formatted = duration.TotalHours >= 1.0
            ? $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{(int)duration.TotalMinutes:00}:{duration.Seconds:00}";

        return new ParsedQuickTimer(true, duration, label, formatted);
    }

    private static double? MapDurationUnitToSeconds(string unit) => unit switch
    {
        "s" or "sec" or "secs" or "giay" or "giây" => 1.0,
        "m" or "min" or "mins" or "p" or "phut" or "phút" => 60.0,
        "h" or "hr" or "hrs" or "g" or "gio" or "giờ" => 3600.0,
        _ => null
    };

    private static bool ContainsConversionKeyword(string text) =>
        text.Contains(" to ", StringComparison.OrdinalIgnoreCase)
        || text.Contains(" in ", StringComparison.OrdinalIgnoreCase)
        || text.Contains(" sang ", StringComparison.OrdinalIgnoreCase)
        || text.Contains("->", StringComparison.Ordinal);
}
