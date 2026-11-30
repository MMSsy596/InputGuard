using System.Globalization;
using System.Text;

namespace InputGuard.Core.Productivity;

/// <summary>
/// Deterministic single-pass dynamic variable expander for Text Snippets.
/// Supports {{date}}, {{isodate}}, {{time}}, {{datetime}}, {{day}}, and {{clip}}.
/// Guarantees O(N) non-recursive expansion (if {{clip}} contains "{{clip}}", it is never re-expanded)
/// and leaves unknown tokens (e.g. {{user.name}} in Vue/Mustache code) untouched.
/// </summary>
public static class SnippetTemplateExpander
{
    public static string Expand(string? template, DateTimeOffset localNow, string? currentClipboardText = null)
    {
        if (string.IsNullOrEmpty(template))
        {
            return string.Empty;
        }

        if (!template.Contains("{{", StringComparison.Ordinal))
        {
            return template;
        }

        string safeClip = SanitizeClipboardInsert(currentClipboardText);
        var sb = new StringBuilder(Math.Min(ClipboardHistoryManager.MaxEntryTextLength, template.Length + 64));

        int i = 0;
        while (i < template.Length)
        {
            if (i + 3 < template.Length && template[i] == '{' && template[i + 1] == '{')
            {
                int closeIdx = template.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (closeIdx > i + 2 && (closeIdx - (i + 2)) <= 24)
                {
                    string token = template[(i + 2)..closeIdx].Trim().ToLowerInvariant();
                    string? replacement = ResolveToken(token, localNow, safeClip);
                    if (replacement is not null)
                    {
                        AppendBounded(sb, replacement);
                        i = closeIdx + 2;
                        continue;
                    }
                }
            }

            if (sb.Length < ClipboardHistoryManager.MaxEntryTextLength)
            {
                sb.Append(template[i]);
            }

            i++;
        }

        return sb.ToString();
    }

    private static string? ResolveToken(string lowerToken, DateTimeOffset now, string safeClip) =>
        lowerToken switch
        {
            "date" => now.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            "isodate" => now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "time" => now.ToString("HH:mm", CultureInfo.InvariantCulture),
            "datetime" => now.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
            "day" => FormatVietnameseWeekday(now.DayOfWeek),
            "clip" => safeClip,
            _ => null
        };

    private static string FormatVietnameseWeekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "Thứ Hai",
        DayOfWeek.Tuesday => "Thứ Ba",
        DayOfWeek.Wednesday => "Thứ Tư",
        DayOfWeek.Thursday => "Thứ Năm",
        DayOfWeek.Friday => "Thứ Sáu",
        DayOfWeek.Saturday => "Thứ Bảy",
        _ => "Chủ Nhật"
    };

    private static string SanitizeClipboardInsert(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        string cleaned = raw.Replace("\0", string.Empty, StringComparison.Ordinal);
        return cleaned.Length > 16_384 ? cleaned[..16_384] : cleaned;
    }

    private static void AppendBounded(StringBuilder sb, string chunk)
    {
        int remaining = ClipboardHistoryManager.MaxEntryTextLength - sb.Length;
        if (remaining <= 0 || chunk.Length == 0)
        {
            return;
        }

        if (chunk.Length <= remaining)
        {
            sb.Append(chunk);
        }
        else
        {
            sb.Append(chunk.AsSpan(0, remaining));
        }
    }
}
