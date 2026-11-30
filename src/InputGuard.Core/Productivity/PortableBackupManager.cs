using System.Text.Json;
using InputGuard.Core.Configuration;
using InputGuard.Core.Input;

namespace InputGuard.Core.Productivity;

public sealed record PortableBackupDocument
{
    public const string ExpectedFormatId = "InputGuard.PortableBackup";
    public const int CurrentVersion = 1;

    public string FormatId { get; init; } = ExpectedFormatId;

    public int SchemaVersion { get; init; } = CurrentVersion;

    public DateTimeOffset ExportedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public HotkeyChord? UnlockHotkey { get; init; }

    public LockTargetRules? LockTargets { get; init; }

    public bool ShowLockHud { get; init; } = true;

    public bool AutoHideLockNotice { get; init; } = true;

    public bool EnableBlindQuickUnlock { get; init; } = true;

    public bool ShowVirtualKeyboardByDefault { get; init; } = false;

    public bool HideFromSystemTray { get; init; } = true;

    public bool AllowVolumeKeys { get; init; } = true;

    public bool AllowMediaKeys { get; init; } = false;

    public bool SuppressMouseHover { get; init; } = true;

    public bool BlockSoftShutdown { get; init; } = true;

    public bool PersistAcrossReboot { get; init; } = true;

    public bool StartInTrayWithWindows { get; init; } = true;

    public ProductivityConfig? Productivity { get; init; }

    public AppearanceConfig? Appearance { get; init; }

    public IReadOnlyList<TextSnippetRecord> Snippets { get; init; } = Array.Empty<TextSnippetRecord>();

    public IReadOnlyList<ClipboardEntryRecord> PinnedClipboardEntries { get; init; } = Array.Empty<ClipboardEntryRecord>();

    public StickyNoteState? StickyNote { get; init; }
}

public sealed record ValidatedBackupImportPlan(
    bool IsValid,
    string ErrorMessage,
    AppConfig? MergedConfig,
    IReadOnlyList<TextSnippetRecord> Snippets,
    IReadOnlyList<ClipboardEntryRecord> PinnedEntries,
    StickyNoteState? StickyNote)
{
    public static ValidatedBackupImportPlan Invalid(string error) =>
        new(false, error, null, Array.Empty<TextSnippetRecord>(), Array.Empty<ClipboardEntryRecord>(), null);
}

/// <summary>
/// Exports and validates portable InputGuard backups (shortcuts, Island settings, Snippets, Pinned Clipboard, Sticky Note).
/// Security invariants:
/// - Never exports raw password hashes or unpinned transient clipboard history.
/// - Import is strictly fail-closed: validates FormatId, SchemaVersion, LockTargets, Hotkeys, Snippets, and StickyNote
///   while preserving the current machine's owner authentication credentials so an imported file can never cause lockout.
/// </summary>
public static class PortableBackupManager
{
    public const int MaxBackupJsonChars = 4 * 1024 * 1024; // 4 MB ceiling

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 32
    };

    public static string CreateExportJson(
        AppConfig config,
        IReadOnlyList<TextSnippetRecord> snippets,
        IReadOnlyList<ClipboardEntryRecord> allClipboardEntries,
        StickyNoteState? stickyNote)
    {
        ArgumentNullException.ThrowIfNull(config);

        var pinnedOnly = (allClipboardEntries ?? Array.Empty<ClipboardEntryRecord>())
            .Where(e => e is not null && e.IsPinned && e.IsStructurallyValid())
            .Take(200)
            .ToList();

        var validSnippets = (snippets ?? Array.Empty<TextSnippetRecord>())
            .Where(s => s is not null && s.IsStructurallyValid())
            .Take(300)
            .ToList();

        var doc = new PortableBackupDocument
        {
            FormatId = PortableBackupDocument.ExpectedFormatId,
            SchemaVersion = PortableBackupDocument.CurrentVersion,
            ExportedAtUtc = DateTimeOffset.UtcNow,
            UnlockHotkey = config.UnlockHotkey,
            LockTargets = config.LockTargets,
            ShowLockHud = config.ShowLockHud,
            AutoHideLockNotice = config.AutoHideLockNotice,
            EnableBlindQuickUnlock = config.EnableBlindQuickUnlock,
            ShowVirtualKeyboardByDefault = config.ShowVirtualKeyboardByDefault,
            HideFromSystemTray = config.HideFromSystemTray,
            AllowVolumeKeys = config.AllowVolumeKeys,
            AllowMediaKeys = config.AllowMediaKeys,
            SuppressMouseHover = config.SuppressMouseHover,
            BlockSoftShutdown = config.BlockSoftShutdown,
            PersistAcrossReboot = config.PersistAcrossReboot,
            StartInTrayWithWindows = config.StartInTrayWithWindows,
            Productivity = config.Productivity,
            Appearance = config.Appearance,
            Snippets = validSnippets,
            PinnedClipboardEntries = pinnedOnly,
            StickyNote = stickyNote is not null && stickyNote.IsStructurallyValid() ? stickyNote : null
        };

        return JsonSerializer.Serialize(doc, JsonOpts);
    }

    public static ValidatedBackupImportPlan ValidateAndPrepareImport(string? rawJson, AppConfig currentConfig)
    {
        ArgumentNullException.ThrowIfNull(currentConfig);

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return ValidatedBackupImportPlan.Invalid("File sao lưu trống hoặc không hợp lệ.");
        }

        if (rawJson.Length > MaxBackupJsonChars)
        {
            return ValidatedBackupImportPlan.Invalid("File sao lưu vượt quá giới hạn an toàn (4 MB).");
        }

        PortableBackupDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<PortableBackupDocument>(rawJson, JsonOpts);
        }
        catch
        {
            return ValidatedBackupImportPlan.Invalid("Không thể đọc định dạng JSON của file sao lưu.");
        }

        if (doc is null
            || !string.Equals(doc.FormatId, PortableBackupDocument.ExpectedFormatId, StringComparison.Ordinal))
        {
            return ValidatedBackupImportPlan.Invalid("File được chọn không phải là bản sao lưu InputGuard hợp lệ.");
        }

        if (doc.SchemaVersion != PortableBackupDocument.CurrentVersion)
        {
            return ValidatedBackupImportPlan.Invalid($"Phiên bản file sao lưu (v{doc.SchemaVersion}) không được hỗ trợ.");
        }

        if (doc.UnlockHotkey is null || !doc.UnlockHotkey.Validate().IsValid)
        {
            return ValidatedBackupImportPlan.Invalid("Phím tắt mở khóa trong file sao lưu không hợp lệ.");
        }

        if (doc.LockTargets is null || !doc.LockTargets.HasAnyEffectiveTarget())
        {
            return ValidatedBackupImportPlan.Invalid("Phạm vi khóa trong file sao lưu bị trống hoặc không hợp lệ.");
        }

        if (doc.Productivity is null)
        {
            return ValidatedBackupImportPlan.Invalid("Cấu hình Tiện ích trong file sao lưu bị thiếu.");
        }

        if (doc.Snippets is null || doc.Snippets.Count > 300)
        {
            return ValidatedBackupImportPlan.Invalid("Danh sách Mẫu gõ tắt trong file sao lưu vượt quá giới hạn 300 mục.");
        }

        var cleanSnippets = new List<TextSnippetRecord>(doc.Snippets.Count);
        var snippetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snip in doc.Snippets)
        {
            if (snip is null || !snip.IsStructurallyValid())
            {
                return ValidatedBackupImportPlan.Invalid("Phát hiện Mẫu gõ tắt bị hỏng cấu trúc trong file sao lưu.");
            }

            if (!snippetIds.Add(snip.Id))
            {
                return ValidatedBackupImportPlan.Invalid("Phát hiện ID Mẫu gõ tắt bị trùng lặp trong file sao lưu.");
            }

            cleanSnippets.Add(snip);
        }

        if (doc.PinnedClipboardEntries is null || doc.PinnedClipboardEntries.Count > 200)
        {
            return ValidatedBackupImportPlan.Invalid("Danh sách mục Clipboard ghim vượt quá giới hạn 200 mục.");
        }

        var cleanPinned = new List<ClipboardEntryRecord>(doc.PinnedClipboardEntries.Count);
        var entryIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in doc.PinnedClipboardEntries)
        {
            if (entry is null || !entry.IsStructurallyValid())
            {
                return ValidatedBackupImportPlan.Invalid("Phát hiện mục Clipboard ghim không hợp lệ trong file sao lưu.");
            }

            if (!entryIds.Add(entry.Id))
            {
                return ValidatedBackupImportPlan.Invalid("Phát hiện ID mục Clipboard bị trùng lặp trong file sao lưu.");
            }

            cleanPinned.Add(entry with { IsPinned = true });
        }

        if (doc.StickyNote is not null && !doc.StickyNote.IsStructurallyValid())
        {
            return ValidatedBackupImportPlan.Invalid("Dữ liệu Ghi chú nổi trong file sao lưu không hợp lệ.");
        }

        // Preserve owner authentication settings on the current machine (never allow backup import to erase PIN/auth!)
        AppConfig candidate = (currentConfig with
        {
            SchemaVersion = AppConfig.CurrentSchemaVersion,
            UnlockHotkey = doc.UnlockHotkey,
            LockTargets = doc.LockTargets,
            ShowLockHud = doc.ShowLockHud,
            AutoHideLockNotice = doc.AutoHideLockNotice,
            EnableBlindQuickUnlock = doc.EnableBlindQuickUnlock,
            ShowVirtualKeyboardByDefault = doc.ShowVirtualKeyboardByDefault,
            HideFromSystemTray = doc.HideFromSystemTray,
            AllowVolumeKeys = doc.AllowVolumeKeys,
            AllowMediaKeys = doc.AllowMediaKeys,
            SuppressMouseHover = doc.SuppressMouseHover,
            BlockSoftShutdown = doc.BlockSoftShutdown,
            PersistAcrossReboot = doc.PersistAcrossReboot,
            StartInTrayWithWindows = doc.StartInTrayWithWindows,
            Productivity = doc.Productivity.Normalize(doc.UnlockHotkey),
            Appearance = (doc.Appearance ?? currentConfig.Appearance).Normalize()
        }).MigrateIfNeeded(out _);

        ConfigValidationResult check = candidate.Validate();
        if (!check.IsValid)
        {
            return ValidatedBackupImportPlan.Invalid(check.ErrorMessage ?? "Cấu hình trong file sao lưu không vượt qua kiểm tra an toàn.");
        }

        return new ValidatedBackupImportPlan(
            IsValid: true,
            ErrorMessage: string.Empty,
            MergedConfig: candidate,
            Snippets: cleanSnippets,
            PinnedEntries: cleanPinned,
            StickyNote: doc.StickyNote);
    }
}
