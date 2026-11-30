using System.Globalization;

namespace InputGuard.Core.Productivity;

public sealed record DropShelfItem(
    string Id,
    string FileName,
    string FullPath,
    long SizeBytes,
    string FormattedSize,
    string SourceTag,
    DateTimeOffset AddedAtUtc);

/// <summary>
/// Thread-safe file holding shelf for Dynamic Island Drop Zone &amp; 2-way LAN Phone File Transfer.
/// Enforces referential integrity (prunes missing files automatically) and strict filename sanitization
/// against path traversal or reserved Windows device names.
/// </summary>
public sealed class DropShelfManager
{
    public const int MaxShelfItems = 25;
    public const long MaxRemoteUploadBytes = 250L * 1024 * 1024; // 250 MB

    private static readonly HashSet<string> ReservedDosNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly object _sync = new();
    private readonly List<DropShelfItem> _items = new();

    public event Action? Changed;

    public int AddExistingFiles(IEnumerable<string> candidatePaths, string sourceTag = "Khay kéo thả")
    {
        ArgumentNullException.ThrowIfNull(candidatePaths);
        int addedCount = 0;

        lock (_sync)
        {
            PruneMissingFilesUnsafe();

            foreach (string rawPath in candidatePaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                string fullPath;
                FileInfo fi;
                try
                {
                    fullPath = Path.GetFullPath(rawPath);
                    fi = new FileInfo(fullPath);
                    if (!fi.Exists)
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                int existingIdx = _items.FindIndex(x => string.Equals(x.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    var prev = _items[existingIdx];
                    _items.RemoveAt(existingIdx);
                    _items.Insert(0, prev with
                    {
                        SizeBytes = fi.Length,
                        FormattedSize = FormatFileSize(fi.Length),
                        AddedAtUtc = DateTimeOffset.UtcNow
                    });
                    addedCount++;
                    continue;
                }

                _items.Insert(0, new DropShelfItem(
                    Guid.NewGuid().ToString("N"),
                    fi.Name,
                    fullPath,
                    fi.Length,
                    FormatFileSize(fi.Length),
                    sourceTag,
                    DateTimeOffset.UtcNow));

                addedCount++;
                while (_items.Count > MaxShelfItems)
                {
                    _items.RemoveAt(_items.Count - 1);
                }
            }
        }

        if (addedCount > 0)
        {
            Changed?.Invoke();
        }

        return addedCount;
    }

    public IReadOnlyList<DropShelfItem> GetItems()
    {
        lock (_sync)
        {
            PruneMissingFilesUnsafe();
            return _items.ToList();
        }
    }

    public DropShelfItem? TryGetItemById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        lock (_sync)
        {
            PruneMissingFilesUnsafe();
            return _items.FirstOrDefault(x => string.Equals(x.Id, id.Trim(), StringComparison.Ordinal));
        }
    }

    public bool RemoveItem(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        bool removed;
        lock (_sync)
        {
            removed = _items.RemoveAll(x => string.Equals(x.Id, id.Trim(), StringComparison.Ordinal)) > 0;
        }

        if (removed)
        {
            Changed?.Invoke();
        }

        return removed;
    }

    public void Clear()
    {
        bool hadAny;
        lock (_sync)
        {
            hadAny = _items.Count > 0;
            _items.Clear();
        }

        if (hadAny)
        {
            Changed?.Invoke();
        }
    }

    public static string SanitizeIncomingFileName(string? rawFileName)
    {
        if (string.IsNullOrWhiteSpace(rawFileName))
        {
            return $"file_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        }

        // Strip any directory components (/ or \)
        string trimmed = rawFileName.Trim();
        int slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        string leaf = slash >= 0 && slash + 1 < trimmed.Length ? trimmed[(slash + 1)..] : trimmed;

        char[] invalid = Path.GetInvalidFileNameChars();
        Span<char> cleanBuf = stackalloc char[Math.Min(leaf.Length, 140)];
        int len = 0;

        foreach (char c in leaf)
        {
            if (len >= cleanBuf.Length) break;
            bool isBad = char.IsControl(c) || Array.IndexOf(invalid, c) >= 0;
            cleanBuf[len++] = isBad ? '_' : c;
        }

        string clean = new string(cleanBuf[..len]).Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(clean) || clean is "." or "..")
        {
            return $"file_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        }

        string stem = Path.GetFileNameWithoutExtension(clean);
        string ext = Path.GetExtension(clean);
        if (ReservedDosNames.Contains(stem))
        {
            clean = $"_{stem}{ext}";
        }

        return clean;
    }

    public static string ResolveUniqueTargetPath(string targetDirectory, string rawFileName)
    {
        Directory.CreateDirectory(targetDirectory);
        string safeName = SanitizeIncomingFileName(rawFileName);
        string candidate = Path.Combine(targetDirectory, safeName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(safeName);
        string ext = Path.GetExtension(safeName);
        for (int i = 1; i <= 9999; i++)
        {
            string numbered = Path.Combine(targetDirectory, $"{stem} ({i}){ext}");
            if (!File.Exists(numbered))
            {
                return numbered;
            }
        }

        return Path.Combine(targetDirectory, $"{Guid.NewGuid():N}{ext}");
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb.ToString("0.#", CultureInfo.InvariantCulture)} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb.ToString("0.##", CultureInfo.InvariantCulture)} MB";
        double gb = mb / 1024.0;
        return $"{gb.ToString("0.##", CultureInfo.InvariantCulture)} GB";
    }

    private void PruneMissingFilesUnsafe()
    {
        _items.RemoveAll(item => !File.Exists(item.FullPath));
    }
}
