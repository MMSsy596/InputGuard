using InputGuard.Core.Input;

namespace InputGuard.Tests;

public sealed class StealthPasswordBufferTests
{
    [Fact]
    public void ProcessKeyEvent_TracksShiftCapsBackspace_AndBuildsSuffixCandidates()
    {
        var buffer = new StealthPasswordBuffer(idleResetMs: 3_500);

        // Stray accidental key 'x' right before typing "Ab1!"
        Assert.Equal(
            StealthBufferSignal.None,
            buffer.ProcessKeyEvent(VirtualKeys.A + ('X' - 'A'), isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 100));

        // Hold Left Shift + 'A' -> 'A'
        buffer.ProcessKeyEvent(VirtualKeys.LShift, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 150);
        buffer.ProcessKeyEvent(VirtualKeys.A, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 180);
        buffer.ProcessKeyEvent(VirtualKeys.LShift, isKeyDown: false, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 200);

        // Type 'b', '9' then Backspace -> removes '9', then '1', then Shift+'1' ('!')
        buffer.ProcessKeyEvent(VirtualKeys.A + 1, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 240);
        buffer.ProcessKeyEvent(VirtualKeys.D9, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 280);
        buffer.ProcessKeyEvent(VirtualKeys.Back, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 310);

        Assert.Equal(
            StealthBufferSignal.CharacterAppended,
            buffer.ProcessKeyEvent(VirtualKeys.D0 + 1, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 350));

        buffer.ProcessKeyEvent(VirtualKeys.RShift, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 380);
        Assert.Equal(
            StealthBufferSignal.CharacterAppended,
            buffer.ProcessKeyEvent(VirtualKeys.D0 + 1, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 410));

        var candidates = buffer.BuildCandidates();
        Assert.Equal("xAb1!", candidates[0]);
        Assert.Contains("Ab1!", candidates);

        // Idle gap > 3.5s resets previous buffer cleanly
        buffer.ProcessKeyEvent(VirtualKeys.RShift, isKeyDown: false, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 450);
        buffer.ProcessKeyEvent(VirtualKeys.NumPad0 + 2, isKeyDown: true, isCapsLockToggled: false, hasCtrlOrAltHeld: false, timestampMs: 5_000);
        Assert.Equal(1, buffer.Length);

        // Many accidental keys mashed before typing password within the 5-second rolling window still preserves trailing match
        var rolling = new StealthPasswordBuffer();
        for (int i = 0; i < 15; i++)
        {
            rolling.ProcessKeyEvent(VirtualKeys.A + (i % 26), isKeyDown: true, false, false, 100 + (i * 50));
        }
        foreach (char d in "2468")
        {
            rolling.ProcessKeyEvent(d, isKeyDown: true, false, false, 1_200 + (d * 2));
        }

        var trailingCandidates = rolling.BuildCandidates();
        Assert.Contains("2468", trailingCandidates);
    }
}
