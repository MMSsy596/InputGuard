using InputGuard.Core.Input;

namespace InputGuard.Core.Configuration;

public sealed record ProductivityConfig
{
    public const int DefaultLanRemotePort = 49820;
    public const int DefaultMaxClipboardItems = 40;
    public const int DefaultPomodoroMinutes = 25;
    public const int DefaultTimerAlarmSnoozeMinutes = 10;
    public const int MaxTimerAlarmRingMinutes = 10;
    public const int DefaultNightWarmStrengthPercent = 35;

    public bool EnableProductivityShortcuts { get; init; } = true;

    public HotkeyChord CommandPaletteHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.Space);

    public HotkeyChord ClipboardHubHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.V);

    public HotkeyChord ScreenOcrHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.O);

    public HotkeyChord ColorPickerHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.C);

    public HotkeyChord PinWindowTopmostHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.T);

    public HotkeyChord ScreenshotAnnotateHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.S);

    public HotkeyChord PrivacyCurtainHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.B);

    public HotkeyChord SnapLeftHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.Left);

    public HotkeyChord SnapRightHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.Right);

    public HotkeyChord SnapCenterHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.Up);

    public HotkeyChord MicMuteHotkey { get; init; } =
        new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.M);

    public bool EnableClipboardHistory { get; init; } = true;

    public bool EnableSnippetAutoExpand { get; init; } = true;

    public int MaxClipboardItems { get; init; } = DefaultMaxClipboardItems;

    public bool KeepSystemAwake { get; init; } = false;

    public string PreferredOcrLanguageTag { get; init; } = "auto";

    public int PomodoroFocusMinutes { get; init; } = DefaultPomodoroMinutes;

    public int TimerAlarmSnoozeMinutes { get; init; } = DefaultTimerAlarmSnoozeMinutes;

    public bool EnableLanRemote { get; init; } = false;

    public int LanRemotePort { get; init; } = DefaultLanRemotePort;

    /// <summary>
    /// 0 = Disabled; 1..120 = Auto-lock InputGuard after N minutes of keyboard/mouse inactivity (skipped when Keep-Awake is active).
    /// </summary>
    public int AutoLockIdleMinutes { get; init; } = 0;

    public bool EnableNightWarmFilter { get; init; } = false;

    public int NightWarmStrengthPercent { get; init; } = DefaultNightWarmStrengthPercent;

    public bool AutoScheduleNightFilter { get; init; } = false;

    public bool MuteAudioDuringPrivacyCurtain { get; init; } = true;

    public bool ShowBatteryAndNetworkAlerts { get; init; } = true;

    public DynamicIslandConfig Island { get; init; } = DynamicIslandConfig.CreateDefault();

    public static ProductivityConfig CreateDefault() => new();

    public ProductivityConfig Normalize(HotkeyChord? unlockHotkey = null)
    {
        var cmd = CommandPaletteHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.Space);
        var clip = ClipboardHubHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.V);
        var ocr = ScreenOcrHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.O);
        var color = ColorPickerHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.C);
        var pin = PinWindowTopmostHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.T);
        var shot = ScreenshotAnnotateHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.S);
        var priv = PrivacyCurtainHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.B);
        var sLeft = SnapLeftHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.Left);
        var sRight = SnapRightHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.Right);
        var sCenter = SnapCenterHotkey ?? new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.Up);

        var reserved = new List<HotkeyChord> { cmd, clip, ocr, color, pin, shot, priv, sLeft, sRight, sCenter };
        if (unlockHotkey is not null)
        {
            reserved.Add(unlockHotkey);
            reserved.Add(unlockHotkey.GetCompanionSettingsChord());
        }

        HotkeyChord mic = MicMuteHotkey ?? ResolveConflictFreeDefaultMicChord(reserved);

        return this with
        {
            CommandPaletteHotkey = cmd,
            ClipboardHubHotkey = clip,
            ScreenOcrHotkey = ocr,
            ColorPickerHotkey = color,
            PinWindowTopmostHotkey = pin,
            ScreenshotAnnotateHotkey = shot,
            PrivacyCurtainHotkey = priv,
            SnapLeftHotkey = sLeft,
            SnapRightHotkey = sRight,
            SnapCenterHotkey = sCenter,
            MicMuteHotkey = mic,
            PreferredOcrLanguageTag = string.IsNullOrWhiteSpace(PreferredOcrLanguageTag) ? "auto" : PreferredOcrLanguageTag.Trim(),
            TimerAlarmSnoozeMinutes = TimerAlarmSnoozeMinutes == 0 ? DefaultTimerAlarmSnoozeMinutes : Math.Clamp(TimerAlarmSnoozeMinutes, 1, 60),
            NightWarmStrengthPercent = NightWarmStrengthPercent == 0 ? DefaultNightWarmStrengthPercent : Math.Clamp(NightWarmStrengthPercent, 10, 70),
            Island = Island ?? DynamicIslandConfig.CreateDefault()
        };
    }

    private static HotkeyChord ResolveConflictFreeDefaultMicChord(IReadOnlyList<HotkeyChord> existing)
    {
        HotkeyChord[] candidates =
        {
            new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.M),
            new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Shift, VirtualKeys.M),
            new(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, VirtualKeys.M)
        };

        foreach (var cand in candidates)
        {
            if (!existing.Contains(cand))
            {
                return cand;
            }
        }

        return candidates[0];
    }

    public ConfigValidationResult Validate(HotkeyChord unlockHotkey)
    {
        if (MaxClipboardItems is < 10 or > 200)
        {
            return ConfigValidationResult.Invalid("Giới hạn lịch sử Clipboard phải nằm trong khoảng 10 đến 200 mục.");
        }

        if (LanRemotePort is < 1024 or > 65535)
        {
            return ConfigValidationResult.Invalid("Cổng Phone Web Remote phải nằm trong khoảng 1024 đến 65535.");
        }

        if (PomodoroFocusMinutes is < 1 or > 180)
        {
            return ConfigValidationResult.Invalid("Thời lượng tập trung Pomodoro phải từ 1 đến 180 phút.");
        }

        if (TimerAlarmSnoozeMinutes is < 1 or > 60)
        {
            return ConfigValidationResult.Invalid("Thời gian nhắc lại báo thức hẹn giờ phải từ 1 đến 60 phút.");
        }

        if (AutoLockIdleMinutes is < 0 or > 120)
        {
            return ConfigValidationResult.Invalid("Thời gian tự khóa khi rời máy phải từ 0 (tắt) đến 120 phút.");
        }

        if (NightWarmStrengthPercent is < 10 or > 70)
        {
            return ConfigValidationResult.Invalid("Cường độ lọc ánh sáng xanh ban đêm phải từ 10% đến 70%.");
        }

        if (Island is null)
        {
            return ConfigValidationResult.Invalid("Cấu hình Dynamic Island bị thiếu.");
        }

        var islandCheck = Island.Validate();
        if (!islandCheck.IsValid)
        {
            return islandCheck;
        }

        (string Name, HotkeyChord? Chord)[] chords =
        {
            ("Thanh lệnh nhanh (Command Palette)", CommandPaletteHotkey),
            ("Clipboard & Snippets", ClipboardHubHotkey),
            ("Chụp vùng đọc chữ OCR", ScreenOcrHotkey),
            ("Hút mã màu màn hình", ColorPickerHotkey),
            ("Ghim cửa sổ nổi (Always-on-Top)", PinWindowTopmostHotkey),
            ("Chụp màn hình Đánh dấu nhanh", ScreenshotAnnotateHotkey),
            ("Màn chắn riêng tư (Privacy Blur)", PrivacyCurtainHotkey),
            ("Chia cửa sổ 1/2 Trái", SnapLeftHotkey),
            ("Chia cửa sổ 1/2 Phải", SnapRightHotkey),
            ("Căn giữa cửa sổ 78%", SnapCenterHotkey),
            ("Tắt / Bật Microphone nhanh", MicMuteHotkey)
        };

        var seen = new Dictionary<HotkeyChord, string>
        {
            [unlockHotkey] = "Phím tắt Khóa / Mở khóa",
            [unlockHotkey.GetCompanionSettingsChord()] = "Phím tắt mở Cài đặt"
        };

        foreach (var (name, chord) in chords)
        {
            if (chord is null)
            {
                return ConfigValidationResult.Invalid($"Chưa thiết lập phím tắt cho {name}.");
            }

            var check = chord.Validate();
            if (!check.IsValid)
            {
                return ConfigValidationResult.Invalid($"{name}: {check.ErrorMessage}");
            }

            if (seen.TryGetValue(chord, out string? conflictWith))
            {
                return ConfigValidationResult.Invalid(
                    $"Phím tắt {chord.ToDisplayString()} của \"{name}\" bị trùng với \"{conflictWith}\".");
            }

            seen[chord] = name;
        }

        return ConfigValidationResult.Valid;
    }
}
