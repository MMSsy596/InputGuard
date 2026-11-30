using InputGuard.Core.Persistence;

namespace InputGuard.Core.Productivity;

public sealed record ClipboardEntryRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Text { get; init; } = string.Empty;

    public DateTimeOffset CapturedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool IsPinned { get; init; }

    public string SourceTag { get; init; } = "Clipboard";

    public bool IsStructurallyValid() =>
        !string.IsNullOrWhiteSpace(Id)
        && !string.IsNullOrWhiteSpace(Text)
        && Text.Length <= ClipboardHistoryManager.MaxEntryTextLength
        && CapturedAtUtc != default;
}

public sealed record TextSnippetRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Title { get; init; } = string.Empty;

    public string Trigger { get; init; } = string.Empty;

    public string Content { get; init; } = string.Empty;

    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool IsStructurallyValid() =>
        !string.IsNullOrWhiteSpace(Id)
        && !string.IsNullOrWhiteSpace(Title)
        && Title.Length <= 100
        && Trigger is not null
        && Trigger.Length <= 40
        && !string.IsNullOrWhiteSpace(Content)
        && Content.Length <= ClipboardHistoryManager.MaxEntryTextLength;
}

public sealed record ClipboardStoreSnapshot
{
    public const int CurrentVersion = 1;

    public int SchemaVersion { get; init; } = CurrentVersion;

    public IReadOnlyList<ClipboardEntryRecord> Entries { get; init; } = Array.Empty<ClipboardEntryRecord>();

    public IReadOnlyList<TextSnippetRecord> Snippets { get; init; } = Array.Empty<TextSnippetRecord>();

    public bool IsStructurallyValid()
    {
        if (SchemaVersion != CurrentVersion || Entries is null || Snippets is null)
        {
            return false;
        }

        if (Entries.Count > ClipboardHistoryManager.HardCeilingEntries || Snippets.Count > 300)
        {
            return false;
        }

        var entryIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in Entries)
        {
            if (e is null || !e.IsStructurallyValid() || !entryIds.Add(e.Id))
            {
                return false;
            }
        }

        var snippetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in Snippets)
        {
            if (s is null || !s.IsStructurallyValid() || !snippetIds.Add(s.Id))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class ClipboardHistoryManager : IDisposable
{
    public const int MaxEntryTextLength = 65_536;
    public const int HardCeilingEntries = 250;

    private readonly AtomicJsonStore<ClipboardStoreSnapshot> _store;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly object _sync = new();

    private readonly List<ClipboardEntryRecord> _entries = new();
    private readonly List<TextSnippetRecord> _snippets = new();

    public ClipboardHistoryManager(AtomicJsonStore<ClipboardStoreSnapshot> store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public event Action? Changed;

    public void Initialize()
    {
        var load = _store.Load();
        lock (_sync)
        {
            _entries.Clear();
            _snippets.Clear();

            if (load.Status == StoreLoadStatus.Found && load.Value is not null)
            {
                _entries.AddRange(load.Value.Entries);
                _snippets.AddRange(load.Value.Snippets);
            }
        }
    }

    public IReadOnlyList<ClipboardEntryRecord> QueryEntries(string? searchQuery = null)
    {
        lock (_sync)
        {
            IEnumerable<ClipboardEntryRecord> q = _entries
                .OrderByDescending(e => e.IsPinned)
                .ThenByDescending(e => e.CapturedAtUtc);

            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                string term = searchQuery.Trim();
                q = q.Where(e =>
                    e.Text.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || e.SourceTag.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            return q.ToList();
        }
    }

    public IReadOnlyList<TextSnippetRecord> QuerySnippets(string? searchQuery = null)
    {
        lock (_sync)
        {
            IEnumerable<TextSnippetRecord> q = _snippets.OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                string term = searchQuery.Trim();
                q = q.Where(s =>
                    s.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || s.Trigger.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || s.Content.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            return q.ToList();
        }
    }

    public async Task<bool> RecordClipboardTextAsync(
        string? rawText,
        int maxUnpinnedItems,
        string sourceTag = "Clipboard",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return false;
        }

        string normalized = rawText.Length > MaxEntryTextLength
            ? rawText[..MaxEntryTextLength]
            : rawText;

        int clampedMax = Math.Clamp(maxUnpinnedItems, 10, 200);
        ClipboardStoreSnapshot snapshot;

        lock (_sync)
        {
            int existingIdx = _entries.FindIndex(e => string.Equals(e.Text, normalized, StringComparison.Ordinal));
            if (existingIdx >= 0)
            {
                var prev = _entries[existingIdx];
                _entries.RemoveAt(existingIdx);
                _entries.Insert(0, prev with
                {
                    CapturedAtUtc = DateTimeOffset.UtcNow,
                    SourceTag = string.IsNullOrWhiteSpace(sourceTag) ? prev.SourceTag : sourceTag
                });
            }
            else
            {
                _entries.Insert(0, new ClipboardEntryRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Text = normalized,
                    CapturedAtUtc = DateTimeOffset.UtcNow,
                    IsPinned = false,
                    SourceTag = string.IsNullOrWhiteSpace(sourceTag) ? "Clipboard" : sourceTag
                });
            }

            EnforceCapacityUnsafe(clampedMax);
            snapshot = BuildSnapshotUnsafe();
        }

        await PersistSnapshotAsync(snapshot, cancellationToken);
        Changed?.Invoke();
        return true;
    }

    public async Task<bool> TogglePinAsync(string entryId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            return false;
        }

        ClipboardStoreSnapshot snapshot;
        lock (_sync)
        {
            int idx = _entries.FindIndex(e => string.Equals(e.Id, entryId, StringComparison.Ordinal));
            if (idx < 0)
            {
                return false;
            }

            _entries[idx] = _entries[idx] with { IsPinned = !_entries[idx].IsPinned };
            snapshot = BuildSnapshotUnsafe();
        }

        await PersistSnapshotAsync(snapshot, cancellationToken);
        Changed?.Invoke();
        return true;
    }

    public async Task<bool> DeleteEntryAsync(string entryId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            return false;
        }

        ClipboardStoreSnapshot snapshot;
        lock (_sync)
        {
            int removed = _entries.RemoveAll(e => string.Equals(e.Id, entryId, StringComparison.Ordinal));
            if (removed == 0)
            {
                return false;
            }

            snapshot = BuildSnapshotUnsafe();
        }

        await PersistSnapshotAsync(snapshot, cancellationToken);
        Changed?.Invoke();
        return true;
    }

    public async Task ClearUnpinnedEntriesAsync(CancellationToken cancellationToken = default)
    {
        ClipboardStoreSnapshot snapshot;
        lock (_sync)
        {
            _entries.RemoveAll(e => !e.IsPinned);
            snapshot = BuildSnapshotUnsafe();
        }

        await PersistSnapshotAsync(snapshot, cancellationToken);
        Changed?.Invoke();
    }

    public async Task<(bool Success, string Message)> UpsertSnippetAsync(
        string? existingId,
        string? title,
        string? trigger,
        string? content,
        CancellationToken cancellationToken = default)
    {
        string cleanTitle = (title ?? string.Empty).Trim();
        string cleanTrigger = (trigger ?? string.Empty).Trim();
        string cleanContent = content ?? string.Empty;

        if (string.IsNullOrWhiteSpace(cleanTitle) || cleanTitle.Length > 100)
        {
            return (false, "Tiêu đề mẫu gõ tắt phải từ 1 đến 100 ký tự.");
        }

        if (cleanTrigger.Length > 40)
        {
            return (false, "Từ khóa tắt không được vượt quá 40 ký tự.");
        }

        if (string.IsNullOrWhiteSpace(cleanContent) || cleanContent.Length > MaxEntryTextLength)
        {
            return (false, "Nội dung mẫu không được để trống.");
        }

        ClipboardStoreSnapshot snapshot;
        lock (_sync)
        {
            if (_snippets.Count >= 300 && string.IsNullOrWhiteSpace(existingId))
            {
                return (false, "Đã đạt giới hạn tối đa 300 mẫu gõ tắt.");
            }

            var record = new TextSnippetRecord
            {
                Id = string.IsNullOrWhiteSpace(existingId) ? Guid.NewGuid().ToString("N") : existingId,
                Title = cleanTitle,
                Trigger = cleanTrigger,
                Content = cleanContent,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            int idx = _snippets.FindIndex(s => string.Equals(s.Id, record.Id, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _snippets[idx] = record;
            }
            else
            {
                _snippets.Add(record);
            }

            snapshot = BuildSnapshotUnsafe();
        }

        await PersistSnapshotAsync(snapshot, cancellationToken);
        Changed?.Invoke();
        return (true, "Đã lưu mẫu gõ tắt.");
    }

    public async Task<bool> DeleteSnippetAsync(string snippetId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(snippetId))
        {
            return false;
        }

        ClipboardStoreSnapshot snapshot;
        lock (_sync)
        {
            int removed = _snippets.RemoveAll(s => string.Equals(s.Id, snippetId, StringComparison.Ordinal));
            if (removed == 0)
            {
                return false;
            }

            snapshot = BuildSnapshotUnsafe();
        }

        await PersistSnapshotAsync(snapshot, cancellationToken);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Atomically merges validated Snippets and Pinned Clipboard items from a portable backup
    /// without losing existing local unpinned history.
    /// </summary>
    public async Task<(int ImportedSnippets, int ImportedPinned)> ImportBackupItemsAsync(
        IReadOnlyList<TextSnippetRecord> snippets,
        IReadOnlyList<ClipboardEntryRecord> pinnedEntries,
        int maxUnpinnedItems = 40,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snippets);
        ArgumentNullException.ThrowIfNull(pinnedEntries);

        int addedOrUpdatedSnippets = 0;
        int addedPinned = 0;
        ClipboardStoreSnapshot snapshot;

        lock (_sync)
        {
            foreach (var incoming in snippets)
            {
                if (incoming is null || !incoming.IsStructurallyValid())
                {
                    continue;
                }

                int byId = _snippets.FindIndex(s => string.Equals(s.Id, incoming.Id, StringComparison.Ordinal));
                int byTrigger = !string.IsNullOrWhiteSpace(incoming.Trigger)
                    ? _snippets.FindIndex(s => string.Equals(s.Trigger.Trim(), incoming.Trigger.Trim(), StringComparison.OrdinalIgnoreCase))
                    : -1;

                int targetIdx = byId >= 0 ? byId : byTrigger;
                if (targetIdx >= 0)
                {
                    _snippets[targetIdx] = incoming with { Id = _snippets[targetIdx].Id };
                    addedOrUpdatedSnippets++;
                }
                else if (_snippets.Count < 300)
                {
                    _snippets.Add(incoming);
                    addedOrUpdatedSnippets++;
                }
            }

            foreach (var pin in pinnedEntries)
            {
                if (pin is null || !pin.IsStructurallyValid())
                {
                    continue;
                }

                int existingIdx = _entries.FindIndex(e => string.Equals(e.Text, pin.Text, StringComparison.Ordinal));
                if (existingIdx >= 0)
                {
                    if (!_entries[existingIdx].IsPinned)
                    {
                        _entries[existingIdx] = _entries[existingIdx] with { IsPinned = true };
                        addedPinned++;
                    }
                }
                else if (_entries.Count < HardCeilingEntries)
                {
                    _entries.Insert(0, pin with { IsPinned = true });
                    addedPinned++;
                }
            }

            EnforceCapacityUnsafe(Math.Clamp(maxUnpinnedItems, 10, 200));
            snapshot = BuildSnapshotUnsafe();
        }

        await PersistSnapshotAsync(snapshot, cancellationToken);
        Changed?.Invoke();
        return (addedOrUpdatedSnippets, addedPinned);
    }

    private void EnforceCapacityUnsafe(int maxUnpinnedItems)
    {
        int unpinnedSeen = 0;
        for (int i = 0; i < _entries.Count;)
        {
            if (_entries[i].IsPinned)
            {
                i++;
                continue;
            }

            unpinnedSeen++;
            if (unpinnedSeen > maxUnpinnedItems)
            {
                _entries.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }

        while (_entries.Count > HardCeilingEntries)
        {
            _entries.RemoveAt(_entries.Count - 1);
        }
    }

    private ClipboardStoreSnapshot BuildSnapshotUnsafe() => new()
    {
        SchemaVersion = ClipboardStoreSnapshot.CurrentVersion,
        Entries = _entries.ToList(),
        Snippets = _snippets.ToList()
    };

    private async Task PersistSnapshotAsync(ClipboardStoreSnapshot snapshot, CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            await _store.SaveAsync(snapshot, cancellationToken);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public void Dispose()
    {
        _saveGate.Dispose();
    }
}
