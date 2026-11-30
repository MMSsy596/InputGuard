using InputGuard.Core.Auth;
using InputGuard.Core.Input;

namespace InputGuard.Core.Configuration;

public enum UnlockInputMode
{
    Auto = 0,
    Keyboard = 1,
    Fingerprint = 2
}

public sealed record ConfigValidationResult(bool IsValid, string? ErrorMessage)
{
    public static readonly ConfigValidationResult Valid = new(true, null);
    public static ConfigValidationResult Invalid(string message) => new(false, message);
}

public sealed record AppConfig
{
    public const int CurrentSchemaVersion = 10;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public HotkeyChord UnlockHotkey { get; init; } = HotkeyChord.Default;

    public bool EnableWindowsAuth { get; init; } = true;

    public bool AutoPromptWindowsHello { get; init; } = false;

    public bool EnableAppPassword { get; init; } = false;

    public AppCredentialKind AppPinKind { get; init; } = AppCredentialKind.AlphanumericSymbols;

    public PasswordHashRecord? AppPasswordHash { get; init; }

    public UnlockInputMode PreferredUnlockMode { get; init; } = UnlockInputMode.Auto;

    public UnlockMethod LastUsedUnlockMethod { get; init; } = UnlockMethod.None;

    public LockTargetRules LockTargets { get; init; } = LockTargetRules.CreateFullLock();

    public bool ShowLockHud { get; init; } = true;

    public bool AutoHideLockNotice { get; init; } = true;

    public bool EnableBlindQuickUnlock { get; init; } = true;

    public bool ShowVirtualKeyboardByDefault { get; init; } = false;

    public bool HideFromSystemTray { get; init; } = true;

    public bool RequireAuthOnExitAndSettings { get; init; } = true;

    public bool AllowVolumeKeys { get; init; } = true;

    public bool AllowMediaKeys { get; init; } = true;

    public bool SuppressMouseHover { get; init; } = true;

    public bool BlockSoftShutdown { get; init; } = true;

    public bool PersistAcrossReboot { get; init; } = true;

    public bool StartInTrayWithWindows { get; init; } = true;

    public ProductivityConfig Productivity { get; init; } = ProductivityConfig.CreateDefault();

    public AppearanceConfig Appearance { get; init; } = AppearanceConfig.CreateDefault();

    public BotApiConfig BotApi { get; init; } = BotApiConfig.CreateDefault();

    public static AppConfig CreateDefault() => new();

    public AppConfig MigrateIfNeeded(out bool migrated)
    {
        if (SchemaVersion < CurrentSchemaVersion)
        {
            var effectiveUnlock = UnlockHotkey ?? HotkeyChord.Default;
            migrated = true;
            return this with
            {
                SchemaVersion = CurrentSchemaVersion,
                UnlockHotkey = effectiveUnlock,
                LockTargets = LockTargets ?? LockTargetRules.CreateFullLock(),
                Productivity = (Productivity ?? ProductivityConfig.CreateDefault()).Normalize(effectiveUnlock),
                Appearance = (Appearance ?? AppearanceConfig.CreateDefault()).Normalize(),
                BotApi = (BotApi ?? BotApiConfig.CreateDefault()).Normalize(),
                ShowLockHud = SchemaVersion < 3 ? true : ShowLockHud,
                AutoHideLockNotice = SchemaVersion < 9 ? true : AutoHideLockNotice,
                EnableBlindQuickUnlock = SchemaVersion < 3 ? true : EnableBlindQuickUnlock,
                HideFromSystemTray = SchemaVersion < 4 ? true : HideFromSystemTray,
                RequireAuthOnExitAndSettings = SchemaVersion < 4 ? true : RequireAuthOnExitAndSettings,
                SuppressMouseHover = SchemaVersion < 2 ? true : SuppressMouseHover,
                PersistAcrossReboot = SchemaVersion < 2 ? true : PersistAcrossReboot,
                StartInTrayWithWindows = SchemaVersion < 2 ? true : StartInTrayWithWindows
            };
        }

        migrated = false;
        return this with
        {
            Productivity = (Productivity ?? ProductivityConfig.CreateDefault()).Normalize(UnlockHotkey),
            Appearance = (Appearance ?? AppearanceConfig.CreateDefault()).Normalize(),
            BotApi = (BotApi ?? BotApiConfig.CreateDefault()).Normalize()
        };
    }

    public ConfigValidationResult Validate()
    {
        if (SchemaVersion is < 1 or > CurrentSchemaVersion)
        {
            return ConfigValidationResult.Invalid($"Phiên bản cấu hình không được hỗ trợ: {SchemaVersion}.");
        }

        if (UnlockHotkey is null)
        {
            return ConfigValidationResult.Invalid("Chưa thiết lập phím tắt mở khóa.");
        }

        var hotkeyCheck = UnlockHotkey.Validate();
        if (!hotkeyCheck.IsValid)
        {
            return ConfigValidationResult.Invalid(hotkeyCheck.ErrorMessage ?? "Phím tắt mở khóa không hợp lệ.");
        }

        if (!Enum.IsDefined(PreferredUnlockMode))
        {
            return ConfigValidationResult.Invalid("Chế độ mở khóa ưu tiên không hợp lệ.");
        }

        if (!Enum.IsDefined(AppPinKind))
        {
            return ConfigValidationResult.Invalid("Loại mã PIN ứng dụng không hợp lệ.");
        }

        if (LockTargets is null || !LockTargets.HasAnyEffectiveTarget())
        {
            return ConfigValidationResult.Invalid("Vui lòng chọn ít nhất một thiết bị hoặc hàng bàn phím cần vô hiệu hóa.");
        }

        bool hasValidAppPass = EnableAppPassword && AppPasswordHash is not null && AppPasswordHash.IsStructurallyValid();
        if (EnableAppPassword && !hasValidAppPass)
        {
            return ConfigValidationResult.Invalid("Bạn đã bật mã PIN / mật khẩu riêng nhưng chưa thiết lập mật khẩu hợp lệ.");
        }

        // Guaranteed recovery invariant: at least one valid credential method must exist
        if (!EnableWindowsAuth && !hasValidAppPass)
        {
            return ConfigValidationResult.Invalid("Đảm bảo khôi phục an toàn: Phải bật ít nhất 1 phương thức mở khóa (Vân tay / Windows hoặc Mã PIN riêng của App).");
        }

        if (Productivity is null)
        {
            return ConfigValidationResult.Invalid("Cấu hình tiện ích năng suất bị thiếu.");
        }

        var prodCheck = Productivity.Validate(UnlockHotkey);
        if (!prodCheck.IsValid)
        {
            return prodCheck;
        }

        if (Appearance is null)
        {
            return ConfigValidationResult.Invalid("Cấu hình chủ đề & giao diện bị thiếu.");
        }

        var appCheck = Appearance.Validate();
        if (!appCheck.IsValid)
        {
            return appCheck;
        }

        if (BotApi is null)
        {
            return ConfigValidationResult.Invalid("Cấu hình Bot API bị thiếu.");
        }

        var botCheck = BotApi.Validate(Productivity.EnableLanRemote ? Productivity.LanRemotePort : null);
        if (!botCheck.IsValid)
        {
            return botCheck;
        }

        return ConfigValidationResult.Valid;
    }
}
