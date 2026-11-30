using System.Text;

namespace InputGuard.Core.Productivity;

public readonly record struct SnippetMatchResult(
    bool IsMatch,
    string Trigger,
    string Title,
    string Content,
    int BackspaceCount)
{
    public static readonly SnippetMatchResult None = new(false, string.Empty, string.Empty, string.Empty, 0);
}

/// <summary>
/// Deterministic O(1) rolling character buffer for Zero-UI Global Text Expansion.
/// Enforces strict word-boundary matching so URLs (https://site.com/mail) and mid-word substrings
/// (e.g. "sushi" vs trigger "hi") never false-fire.
/// </summary>
public sealed class SnippetTriggerMatcher
{
    public const int MaxRollingChars = 48;

    private readonly StringBuilder _buffer = new(MaxRollingChars);

    public int CurrentLength => _buffer.Length;

    public void Reset() => _buffer.Clear();

    public void HandleBackspace()
    {
        if (_buffer.Length > 0)
        {
            _buffer.Length--;
        }
    }

    public void AppendChar(char ch)
    {
        if (char.IsControl(ch))
        {
            return;
        }

        if (_buffer.Length >= MaxRollingChars)
        {
            _buffer.Remove(0, (_buffer.Length - MaxRollingChars) + 1);
        }

        _buffer.Append(ch);
    }

    /// <summary>
    /// Evaluates whether the text typed right before a Space/Tab delimiter matches a configured snippet trigger
    /// at a clean word boundary. Clears the buffer on match; appends a space boundary otherwise.
    /// </summary>
    public SnippetMatchResult EvaluateOnWordDelimiter(IReadOnlyList<TextSnippetRecord> snippets)
    {
        if (_buffer.Length < 2 || snippets is null || snippets.Count == 0)
        {
            AppendBoundarySpace();
            return SnippetMatchResult.None;
        }

        string current = _buffer.ToString();
        TextSnippetRecord? bestMatch = null;
        string bestTrigger = string.Empty;

        for (int i = 0; i < snippets.Count; i++)
        {
            TextSnippetRecord candidate = snippets[i];
            if (candidate is null
                || string.IsNullOrWhiteSpace(candidate.Trigger)
                || string.IsNullOrEmpty(candidate.Content))
            {
                continue;
            }

            string trig = candidate.Trigger.Trim();
            if (trig.Length < 2 || trig.Length > current.Length)
            {
                continue;
            }

            if (!current.EndsWith(trig, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int prefixIdx = current.Length - trig.Length;
            bool isAtWordBoundary = prefixIdx == 0 || char.IsWhiteSpace(current[prefixIdx - 1]);
            if (!isAtWordBoundary)
            {
                continue;
            }

            // Prefer longest matching trigger so "/email" wins over "/mail"
            if (trig.Length > bestTrigger.Length)
            {
                bestMatch = candidate;
                bestTrigger = trig;
            }
        }

        if (bestMatch is not null)
        {
            _buffer.Clear();
            return new SnippetMatchResult(
                IsMatch: true,
                Trigger: bestTrigger,
                Title: bestMatch.Title,
                Content: bestMatch.Content,
                BackspaceCount: bestTrigger.Length);
        }

        AppendBoundarySpace();
        return SnippetMatchResult.None;
    }

    private void AppendBoundarySpace()
    {
        if (_buffer.Length == 0 || _buffer[^1] != ' ')
        {
            AppendChar(' ');
        }
    }
}
