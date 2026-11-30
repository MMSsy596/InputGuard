using InputGuard.Core.Input;

namespace InputGuard.Core.Productivity;

public sealed record OcrCandidateResult(
    string LanguageTag,
    string DisplayLabel,
    string ExtractedText);

public sealed record OcrDownloadablePackInfo(
    string TessLangCode,
    string DisplayName,
    string TrainedDataUrl);

/// <summary>
/// Deterministic multi-language OCR result evaluator and downloadable language pack catalog.
/// Ensures Chinese/CJK, Vietnamese (with full tone/diacritic marks), and English text are each
/// selected accurately without single-language blind spots.
/// </summary>
public static class OcrCandidateSelector
{
    public const string NuGetTesseractPackageUrl = "https://api.nuget.org/v3-flatcontainer/tesseract/5.2.0/tesseract.5.2.0.nupkg";

    private static readonly OcrDownloadablePackInfo[] DownloadablePacks =
    [
        new(
            "vie",
            "Tiếng Việt (Chuẩn dấu Tiếng Việt Offline)",
            "https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/main/vie.traineddata"),
        new(
            "chi_sim",
            "Tiếng Trung Giản thể (简体中文 Offline)",
            "https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/main/chi_sim.traineddata"),
        new(
            "jpn",
            "Tiếng Nhật (日本語 Offline)",
            "https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/main/jpn.traineddata"),
        new(
            "kor",
            "Tiếng Hàn (한국어 Offline)",
            "https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/main/kor.traineddata")
    ];

    public static IReadOnlyList<OcrDownloadablePackInfo> AvailableAddons => DownloadablePacks;

    public static OcrDownloadablePackInfo? GetAddonByCode(string? tessCode) =>
        DownloadablePacks.FirstOrDefault(p => string.Equals(p.TessLangCode, tessCode, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Validates and canonicalizes a single or '+'-combined Tesseract language specification (e.g. "vie+chi_sim").
    /// Returns empty array if any token is empty or unknown.
    /// </summary>
    public static IReadOnlyList<string> ParseValidAddonSpec(string? tessSpec)
    {
        if (string.IsNullOrWhiteSpace(tessSpec))
        {
            return Array.Empty<string>();
        }

        string raw = tessSpec.Trim();
        if (raw.StartsWith("tess:", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[5..];
        }

        string[] parts = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > 3)
        {
            return Array.Empty<string>();
        }

        var normalized = new List<string>(parts.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in parts)
        {
            var pack = GetAddonByCode(p);
            if (pack is null)
            {
                return Array.Empty<string>();
            }

            if (seen.Add(pack.TessLangCode))
            {
                normalized.Add(pack.TessLangCode);
            }
        }

        return normalized;
    }

    public static IReadOnlyList<(string CombinedSpec, string DisplayName)> GetCombinedAddonEntries(
        IEnumerable<string> installedSingleCodes)
    {
        var installed = new HashSet<string>(installedSingleCodes ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var list = new List<(string, string)>();
        if (!installed.Contains("vie"))
        {
            return list;
        }

        if (installed.Contains("chi_sim"))
        {
            list.Add(("vie+chi_sim", "🌐 Đa ngữ cùng câu: Tiếng Việt + Tiếng Trung + Anh"));
        }

        if (installed.Contains("jpn"))
        {
            list.Add(("vie+jpn", "🌐 Đa ngữ cùng câu: Tiếng Việt + Tiếng Nhật + Anh"));
        }

        if (installed.Contains("kor"))
        {
            list.Add(("vie+kor", "🌐 Đa ngữ cùng câu: Tiếng Việt + Tiếng Hàn + Anh"));
        }

        return list;
    }

    /// <summary>
    /// Selects the combined multi-script Tesseract spec (such as "vie+chi_sim") when candidates indicate
    /// mixed CJK + Vietnamese text within the same captured region.
    /// </summary>
    public static string? SelectBestCombinedSpecForMixedText(
        IEnumerable<string> installedSingleCodes,
        IReadOnlyList<OcrCandidateResult> initialCandidates)
    {
        if (initialCandidates is null || initialCandidates.Count == 0)
        {
            return null;
        }

        var installed = new HashSet<string>(installedSingleCodes ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        if (!installed.Contains("vie"))
        {
            return null;
        }

        bool hasVietText = initialCandidates.Any(c => CountVietnameseSpecificChars(c.ExtractedText) >= 1
            && ContainsMultiLetterLatinWord(c.ExtractedText));
        if (!hasVietText)
        {
            return null;
        }

        int hanziCount = 0;
        int kanaCount = 0;
        int hangulCount = 0;
        foreach (var cand in initialCandidates)
        {
            foreach (char c in cand.ExtractedText)
            {
                if ((c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF')) hanziCount++;
                else if (c is >= '\u3040' and <= '\u30FF') kanaCount++;
                else if (c is >= '\uAC00' and <= '\uD7AF') hangulCount++;
            }
        }

        if (kanaCount > 0 && installed.Contains("jpn"))
        {
            return "vie+jpn";
        }

        if (hangulCount > 0 && installed.Contains("kor"))
        {
            return "vie+kor";
        }

        if (hanziCount > 0 && installed.Contains("chi_sim"))
        {
            return "vie+chi_sim";
        }

        return null;
    }

    /// <summary>
    /// Selects the highest-fidelity OCR output among multiple language engine runs on the same image.
    /// </summary>
    public static OcrCandidateResult? SelectBestResult(
        IReadOnlyList<OcrCandidateResult> candidates,
        string? preferredLanguageTag = "auto")
    {
        if (candidates is null || candidates.Count == 0)
        {
            return null;
        }

        var nonEmpty = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.ExtractedText))
            .ToList();

        if (nonEmpty.Count == 0)
        {
            return null;
        }

        // If user explicitly pinned a specific language and that engine produced valid text, honor it first
        if (!string.IsNullOrWhiteSpace(preferredLanguageTag)
            && !string.Equals(preferredLanguageTag, "auto", StringComparison.OrdinalIgnoreCase))
        {
            var exact = nonEmpty.FirstOrDefault(c =>
                string.Equals(c.LanguageTag, preferredLanguageTag, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        if (nonEmpty.Count == 1)
        {
            return nonEmpty[0];
        }

        // Check whether ANY candidate found real CJK characters or Vietnamese-specific diacritics
        bool anyHasCjk = nonEmpty.Any(c => CountCjkCharacters(c.ExtractedText) > 0);
        bool anyHasVietMarks = nonEmpty.Any(c =>
            (anyHasCjk && CountVietnameseSpecificChars(c.ExtractedText) >= 1 && ContainsMultiLetterLatinWord(c.ExtractedText))
            || CountVietnameseSpecificChars(c.ExtractedText) >= 2);

        OcrCandidateResult best = nonEmpty[0];
        double bestScore = ScoreCandidate(best, anyHasCjk, anyHasVietMarks);

        for (int i = 1; i < nonEmpty.Count; i++)
        {
            double score = ScoreCandidate(nonEmpty[i], anyHasCjk, anyHasVietMarks);
            if (score > bestScore)
            {
                bestScore = score;
                best = nonEmpty[i];
            }
        }

        return best;
    }

    public static int CountCjkCharacters(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int count = 0;
        foreach (char c in text)
        {
            if ((c >= '\u4E00' && c <= '\u9FFF')     // CJK Unified Ideographs
                || (c >= '\u3400' && c <= '\u4DBF')  // CJK Extension A
                || (c >= '\u3040' && c <= '\u30FF')  // Hiragana & Katakana
                || (c >= '\uAC00' && c <= '\uD7AF')) // Hangul Syllables
            {
                count++;
            }
        }

        return count;
    }

    public static int CountVietnameseSpecificChars(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int count = 0;
        foreach (char c in text)
        {
            // Extended Vietnamese vowels/tones (Ạ-ỹ) or ă, â, đ, ê, ô, ơ, ư + common acute/grave/tilde vowels
            if ((c >= '\u1EA0' && c <= '\u1EF9')
                || c is 'ă' or 'Ă' or 'â' or 'Â' or 'đ' or 'Đ' or 'ê' or 'Ê'
                    or 'ô' or 'Ô' or 'ơ' or 'Ơ' or 'ư' or 'Ư'
                    or 'á' or 'à' or 'ã' or 'é' or 'è' or 'í' or 'ì' or 'ó' or 'ò' or 'õ' or 'ú' or 'ù' or 'ý'
                    or 'Á' or 'À' or 'Ã' or 'É' or 'È' or 'Í' or 'Ì' or 'Ó' or 'Ò' or 'Õ' or 'Ú' or 'Ù' or 'Ý')
            {
                count++;
            }
        }

        return count;
    }

    private static double ScoreCandidate(OcrCandidateResult c, bool imageHasCjk, bool imageHasViet)
    {
        string text = c.ExtractedText;
        int cjk = CountCjkCharacters(text);
        int viet = CountVietnameseSpecificChars(text);
        int lettersAndDigits = 0;
        int spaces = 0;
        int noiseSymbols = 0;

        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                lettersAndDigits++;
            }
            else if (ch == ' ')
            {
                spaces++;
            }
            else if (!char.IsWhiteSpace(ch) && ch is not ('.' or ',' or ':' or ';' or '-' or '/' or '(' or ')' or '!' or '?' or '"' or '\'' or '%' or '+' or '='))
            {
                noiseSymbols++;
            }
        }

        double score = lettersAndDigits + (spaces * 0.35) - (noiseSymbols * 1.5);

        if (imageHasCjk)
        {
            // Each recognized CJK ideograph carries high semantic density; heavily reward engines that preserve CJK
            score += cjk * 14.0;
        }

        if (imageHasViet && IsVietnameseEngine(c.LanguageTag))
        {
            // Strongly prefer native Vietnamese OCR when real Vietnamese diacritics are detected
            score += (viet * 8.5) + 12.0;
        }
        else if (!imageHasCjk && !imageHasViet && c.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            // Pure ASCII / English: prefer en-US over CJK/Vietnamese engines for cleaner English word spacing & dictionary
            score += 10.0 + (spaces * 1.2);
        }

        // Mixed-script synergy: when both CJK and Vietnamese diacritics exist in one sentence,
        // a candidate preserving BOTH scripts simultaneously wins over either single-language pass.
        if (imageHasCjk && imageHasViet && cjk > 0 && viet > 0)
        {
            score += 36.0;
        }

        return score;
    }

    private static bool ContainsMultiLetterLatinWord(string text)
    {
        int run = 0;
        foreach (char c in text)
        {
            if ((c is >= 'A' and <= 'Z') || (c is >= 'a' and <= 'z') || (c >= '\u00C0' && c <= '\u024F') || (c >= '\u1EA0' && c <= '\u1EF9'))
            {
                run++;
                if (run >= 2)
                {
                    return true;
                }
            }
            else
            {
                run = 0;
            }
        }

        return false;
    }

    private static bool IsVietnameseEngine(string tag) =>
        tag.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
        || tag.Contains("vie", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Windows.Media.Ocr inserts an ASCII space between every individual CJK character/punctuation token
    /// (e.g. "你 好 世 界 ， 欢 迎"). Collapses spaces strictly between adjacent CJK/Kana/fullwidth punctuation
    /// while preserving spaces around Latin/Vietnamese words and numbers.
    /// </summary>
    public static string NormalizeCjkInterCharacterSpacing(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            char ch = input[i];
            if (ch == ' ' && sb.Length > 0 && i + 1 < input.Length)
            {
                char prev = sb[^1];
                int nextIdx = i + 1;
                while (nextIdx < input.Length && input[nextIdx] == ' ')
                {
                    nextIdx++;
                }

                if (nextIdx < input.Length && IsCjkOrFullwidthToken(prev) && IsCjkOrFullwidthToken(input[nextIdx]))
                {
                    i = nextIdx - 1;
                    continue;
                }
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static bool IsCjkOrFullwidthToken(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u3000' and <= '\u30FF')
            or (>= '\uFF01' and <= '\uFF60');
}

public sealed record OcrWindowLayoutPlan(
    double WindowLeftDip,
    double WindowTopDip,
    double WindowWidthDip,
    double WindowHeightDip,
    double EditorWidthDip,
    double EditorHeightDip,
    double RecommendedFontSize);

/// <summary>
/// Computes size and screen placement for the OCR result window so the editable text viewport
/// matches the user's captured screen region dimensions and aligns directly beside/below/above it
/// for 1:1 line and character comparison.
/// </summary>
public static class OcrWindowLayoutCalculator
{
    public const double MinToolbarWidthDip = 430.0;
    public const double MinEditorWidthDip = 160.0;
    public const double MinEditorHeightDip = 58.0;
    public const double HorizontalChromeDip = 38.0;
    public const double VerticalChromeDip = 142.0;
    public const double TopEditorOffsetDip = 85.0;
    public const double LeftEditorOffsetDip = 18.0;

    public static OcrWindowLayoutPlan ComputeLayout(
        double selectionLeftDip,
        double selectionTopDip,
        double selectionWidthDip,
        double selectionHeightDip,
        ScreenRect workAreaDip,
        int recognizedLineCount)
    {
        double safeSelW = Math.Max(40.0, selectionWidthDip);
        double safeSelH = Math.Max(24.0, selectionHeightDip);

        double maxWindowW = Math.Max(MinToolbarWidthDip, workAreaDip.Width - 16.0);
        double maxWindowH = Math.Max(MinEditorHeightDip + VerticalChromeDip, workAreaDip.Height - 16.0);
        double maxEditorW = Math.Max(MinEditorWidthDip, maxWindowW - HorizontalChromeDip);
        double maxEditorH = Math.Max(MinEditorHeightDip, maxWindowH - VerticalChromeDip);

        double editorW = Math.Clamp(safeSelW, MinEditorWidthDip, maxEditorW);
        double editorH = Math.Clamp(safeSelH, MinEditorHeightDip, maxEditorH);

        double windowW = Math.Clamp(Math.Max(MinToolbarWidthDip, editorW + HorizontalChromeDip), MinToolbarWidthDip, maxWindowW);
        double windowH = Math.Clamp(editorH + VerticalChromeDip, MinEditorHeightDip + VerticalChromeDip, maxWindowH);

        double alignedLeft = Math.Clamp(
            selectionLeftDip - LeftEditorOffsetDip,
            workAreaDip.Left + 4.0,
            Math.Max(workAreaDip.Left + 4.0, workAreaDip.Right - windowW - 4.0));

        double selRight = selectionLeftDip + safeSelW;
        double selBottom = selectionTopDip + safeSelH;

        double spaceBelow = workAreaDip.Bottom - selBottom;
        double spaceAbove = selectionTopDip - workAreaDip.Top;
        double spaceRight = workAreaDip.Right - selRight;
        double spaceLeft = selectionLeftDip - workAreaDip.Left;

        double windowLeft = alignedLeft;
        double windowTop;

        const double gap = 8.0;
        if (spaceBelow >= windowH + gap)
        {
            // Place immediately below the captured region, horizontally aligned column-for-column
            windowTop = selBottom + gap;
        }
        else if (spaceAbove >= windowH + gap)
        {
            // Near bottom of screen -> place immediately above, still horizontally aligned
            windowTop = selectionTopDip - windowH - gap;
        }
        else if (spaceRight >= windowW + gap)
        {
            // Tall region -> place side-by-side on the right with editor top aligned to selection top
            windowLeft = selRight + gap;
            windowTop = Math.Clamp(
                selectionTopDip - TopEditorOffsetDip,
                workAreaDip.Top + 4.0,
                Math.Max(workAreaDip.Top + 4.0, workAreaDip.Bottom - windowH - 4.0));
        }
        else if (spaceLeft >= windowW + gap)
        {
            // Tall region near right edge -> place side-by-side on the left
            windowLeft = selectionLeftDip - windowW - gap;
            windowTop = Math.Clamp(
                selectionTopDip - TopEditorOffsetDip,
                workAreaDip.Top + 4.0,
                Math.Max(workAreaDip.Top + 4.0, workAreaDip.Bottom - windowH - 4.0));
        }
        else
        {
            // Very large full-screen capture -> align as close as possible while keeping inside work area
            windowTop = Math.Clamp(
                selectionTopDip - TopEditorOffsetDip,
                workAreaDip.Top + 4.0,
                Math.Max(workAreaDip.Top + 4.0, workAreaDip.Bottom - windowH - 4.0));
        }

        double estLinePx = editorH / Math.Max(1, recognizedLineCount);
        double fontSize = Math.Clamp(estLinePx * 0.60, 11.2, 15.0);

        return new OcrWindowLayoutPlan(
            WindowLeftDip: Math.Round(windowLeft, 1),
            WindowTopDip: Math.Round(windowTop, 1),
            WindowWidthDip: Math.Round(windowW, 1),
            WindowHeightDip: Math.Round(windowH, 1),
            EditorWidthDip: Math.Round(editorW, 1),
            EditorHeightDip: Math.Round(editorH, 1),
            RecommendedFontSize: Math.Round(fontSize, 1));
    }
}
