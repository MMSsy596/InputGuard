namespace InputGuard.Core.Configuration;

public enum DynamicIslandIdleMode
{
    CompactPill = 0,
    AutoHideWhenIdle = 1
}

public sealed record DynamicIslandConfig
{
    public bool EnableDynamicIsland { get; init; } = true;

    public DynamicIslandIdleMode IdleMode { get; init; } = DynamicIslandIdleMode.CompactPill;

    public bool ShowMediaPlayer { get; init; } = true;

    public bool OverrideVolumeAndBrightnessOsd { get; init; } = true;

    public bool InterceptSystemNotifications { get; init; } = true;

    public bool SuppressDuplicateSystemToastBanner { get; init; } = true;

    public bool AutoHideInFullscreen { get; init; } = true;

    public IReadOnlyList<string> MutedNotificationApps { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> DisabledMonitorDeviceNames { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ControlCenterActions { get; init; } = DynamicIslandControlActions.DefaultIds;

    public static DynamicIslandConfig CreateDefault() => new();

    public bool IsMonitorEnabled(string? deviceName)
    {
        if (!EnableDynamicIsland)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(deviceName) || DisabledMonitorDeviceNames is null || DisabledMonitorDeviceNames.Count == 0)
        {
            return true;
        }

        string clean = deviceName.Trim();
        for (int i = 0; i < DisabledMonitorDeviceNames.Count; i++)
        {
            if (string.Equals(DisabledMonitorDeviceNames[i]?.Trim(), clean, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public ConfigValidationResult Validate()
    {
        if (!Enum.IsDefined(IdleMode))
        {
            return ConfigValidationResult.Invalid("Chế độ hiển thị chờ của Dynamic Island không hợp lệ.");
        }

        return ConfigValidationResult.Valid;
    }
}

public static class DynamicIslandControlActions
{
    public sealed record ActionDefinition(
        string Id,
        string Icon,
        string Label,
        string Description,
        bool IsPrimaryStyle = false);

    public static readonly IReadOnlyList<ActionDefinition> All =
    [
        new("palette", "⚡", "Lệnh", "Mở Thanh lệnh nhanh (Ctrl+Alt+Space)"),
        new("screenshot", "📸", "Chụp", "Chụp vùng màn hình & chú thích"),
        new("ocr", "🔍", "OCR", "Chụp vùng đọc chữ OCR"),
        new("color", "🎨", "Màu", "Kính lúp hút mã màu màn hình"),
        new("clipboard", "📋", "Clip", "Mở Lịch sử Clipboard & Gõ tắt"),
        new("privacy", "🛡️", "Che", "Bật màn chắn riêng tư toàn màn hình"),
        new("night", "🌙", "Đêm", "Bật / tắt lọc ánh sáng xanh ban đêm"),
        new("awake", "☕", "Tỉnh", "Bật / tắt chế độ chống ngủ máy"),
        new("pomodoro", "⏱️", "Pomo", "Bật / dừng đồng hồ tập trung Pomodoro"),
        new("lock", "🔒", "Khóa", "Khóa bàn phím & chuột ngay lập tức", IsPrimaryStyle: true),
        new("note", "📝", "Ghi chú", "Bật / tắt Ghi chú nổi Liquid Glass"),
        new("widget", "🧩", "Widget", "Bật / tắt Widget nổi trên màn hình"),
        new("pin", "📌", "Ghim", "Ghim cửa sổ hiện tại luôn nổi trên cùng"),
        new("screenoff", "🖥️", "Tắt MH", "Tắt màn hình ngay để tiết kiệm điện"),
        new("settings", "⚙️", "Cài đặt", "Mở cửa sổ Cài đặt InputGuard"),
        new("qrscan", "📷", "Quét QR", "Kéo vùng hoặc chọn cửa sổ/tab để nhận diện mã QR"),
        new("qrgen", "📲", "Tạo QR", "Tạo mã QR từ văn bản & lưu hoặc sao chép ảnh")
    ];

    public static readonly IReadOnlyList<string> DefaultIds =
    [
        "palette",
        "screenshot",
        "ocr",
        "color",
        "clipboard",
        "privacy",
        "night",
        "awake",
        "pomodoro",
        "lock"
    ];

    public static ActionDefinition? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        string clean = id.Trim();
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, clean, StringComparison.OrdinalIgnoreCase))
            {
                return All[i];
            }
        }

        return null;
    }

    public static IReadOnlyList<string> Normalize(IReadOnlyList<string>? configuredIds)
    {
        if (configuredIds is null)
        {
            return DefaultIds;
        }

        var result = new List<string>(configuredIds.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < configuredIds.Count; i++)
        {
            ActionDefinition? def = FindById(configuredIds[i]);
            if (def is not null && seen.Add(def.Id))
            {
                result.Add(def.Id);
            }
        }

        return result;
    }
}
