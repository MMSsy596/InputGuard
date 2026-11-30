namespace InputGuard.Core.Input;

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4
}

public sealed record HotkeyValidationResult(bool IsValid, string? ErrorMessage)
{
    public static readonly HotkeyValidationResult Valid = new(true, null);
    public static HotkeyValidationResult Invalid(string message) => new(false, message);
}

/// <summary>
/// Represents the unlock keyboard shortcut (default: Ctrl + Alt + U).
/// </summary>
public sealed record HotkeyChord(HotkeyModifiers Modifiers, int VirtualKey)
{
    public static HotkeyChord Default => new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, VirtualKeys.U);

    public HotkeyValidationResult Validate()
    {
        // Reject unknown modifier bits
        const HotkeyModifiers allowedMask = HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Shift;
        if ((Modifiers & ~allowedMask) != 0)
        {
            return HotkeyValidationResult.Invalid("Phím bổ trợ (modifier) không hợp lệ.");
        }

        // Require at least Ctrl or Alt so typing normal/uppercase text never accidentally triggers it
        bool hasCtrlOrAlt = Modifiers.HasFlag(HotkeyModifiers.Ctrl) || Modifiers.HasFlag(HotkeyModifiers.Alt);
        if (!hasCtrlOrAlt)
        {
            return HotkeyValidationResult.Invalid("Tổ hợp mở khóa bắt buộc phải có ít nhất Ctrl hoặc Alt.");
        }

        // Require at least 2 modifiers unless using Function keys F1-F12, to avoid accidental child/pet triggers
        int modifierCount =
            (Modifiers.HasFlag(HotkeyModifiers.Ctrl) ? 1 : 0)
            + (Modifiers.HasFlag(HotkeyModifiers.Alt) ? 1 : 0)
            + (Modifiers.HasFlag(HotkeyModifiers.Shift) ? 1 : 0);

        bool isFunctionKey = VirtualKey >= VirtualKeys.F1 && VirtualKey <= VirtualKeys.F12;
        if (modifierCount < 2 && !isFunctionKey)
        {
            return HotkeyValidationResult.Invalid("Nên kết hợp ít nhất 2 phím bổ trợ (ví dụ Ctrl + Alt + phím) để tránh bấm nhầm.");
        }

        if (!VirtualKeys.IsAllowedHotkeyMainKey(VirtualKey))
        {
            return HotkeyValidationResult.Invalid("Phím chính chỉ chấp nhận chữ cái (A-Z), chữ số (0-9) hoặc F1-F12.");
        }

        // Guard against Alt+F4 which is a universal close shortcut
        if (Modifiers == HotkeyModifiers.Alt && VirtualKey == (VirtualKeys.F1 + 3))
        {
            return HotkeyValidationResult.Invalid("Không thể dùng Alt + F4 làm phím mở khóa.");
        }

        return HotkeyValidationResult.Valid;
    }

    public string ToDisplayString()
    {
        var parts = new List<string>(4);
        if (Modifiers.HasFlag(HotkeyModifiers.Ctrl))
        {
            parts.Add("Ctrl");
        }

        if (Modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            parts.Add("Alt");
        }

        if (Modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            parts.Add("Shift");
        }

        parts.Add(VirtualKeys.FormatKeyName(VirtualKey));
        return string.Join(" + ", parts);
    }

    /// <summary>
    /// Computes the companion global shortcut to open Settings when hidden from the System Tray
    /// (e.g. Ctrl + Alt + U -> Ctrl + Alt + Shift + U).
    /// </summary>
    public HotkeyChord GetCompanionSettingsChord()
    {
        if (!Modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            return new HotkeyChord(Modifiers | HotkeyModifiers.Shift, VirtualKey);
        }

        int altKey = VirtualKey == VirtualKeys.U ? (VirtualKeys.A + ('S' - 'A')) : VirtualKeys.U;
        return new HotkeyChord(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Shift, altKey);
    }
}
