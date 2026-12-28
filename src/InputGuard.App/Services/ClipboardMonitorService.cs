using System.Runtime.InteropServices;
using System.Windows.Interop;
using InputGuard.App.Interop;
using InputGuard.Core.Productivity;
using InputGuard.Core.Runtime;

namespace InputGuard.App.Services;

/// <summary>
/// Passive Win32 clipboard listener (WM_CLIPBOARDUPDATE) with password-manager exclusion,
/// self-write feedback suppression, and auto-paste into target windows.
/// </summary>
public sealed class ClipboardMonitorService : IDisposable
{
    private readonly LockCoordinator _coordinator;
    private readonly ClipboardHistoryManager _historyManager;
    private HwndSource? _hwndSource;
    private bool _listenerAdded;

    private uint _fmtExcludeMonitor;
    private uint _fmtCanIncludeHistory;
    private uint _fmtViewerIgnore;

    private int _writeVersion;
    private long _suppressSelfCaptureUntilTickMs;
    private string? _lastSelfWrittenText;

    public event Action<string>? ExternalTextCopied;

    public ClipboardMonitorService(LockCoordinator coordinator, ClipboardHistoryManager historyManager)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    public void EnsureStarted()
    {
        if (_hwndSource is not null)
        {
            return;
        }

        _fmtExcludeMonitor = NativeMethods.RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
        _fmtCanIncludeHistory = NativeMethods.RegisterClipboardFormatW("CanIncludeInClipboardHistory");
        _fmtViewerIgnore = NativeMethods.RegisterClipboardFormatW("ClipboardViewerIgnore");

        var parameters = new HwndSourceParameters("InputGuardClipboardListener")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
        _listenerAdded = NativeMethods.AddClipboardFormatListener(_hwndSource.Handle);
    }

    public async Task CopyTextToClipboardAsync(
        string text,
        bool recordInHistory = true,
        string sourceTag = "InputGuard")
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (!await TryWriteTextAsync(text, 750)) return;

        if (recordInHistory && _coordinator.CurrentConfig.Productivity.EnableClipboardHistory)
        {
            await _historyManager.RecordClipboardTextAsync(
                text,
                _coordinator.CurrentConfig.Productivity.MaxClipboardItems,
                sourceTag);
        }
    }

    public async Task PasteTextToWindowAsync(string text, nint targetHwnd)
    {
        if (string.IsNullOrEmpty(text) || _coordinator.IsLocked)
        {
            return;
        }

        if (!await TryWriteTextAsync(text, 900))
        {
            return;
        }

        if (targetHwnd != 0 && NativeMethods.IsWindowVisible(targetHwnd))
        {
            uint sequence = NativeMethods.GetClipboardSequenceNumber();
            WindowFocusHelper.ForceForegroundWindow(targetHwnd);
            await Task.Delay(65);
            if (!CanPaste(sequence, targetHwnd)) return;
            WindowUtilityService.SendCtrlV();
        }
    }

    public async Task PasteSnippetTemplateToWindowAsync(string rawSnippetTemplate, nint targetHwnd)
    {
        if (string.IsNullOrEmpty(rawSnippetTemplate) || _coordinator.IsLocked)
        {
            return;
        }

        string currentClip = TryGetCurrentClipboardText();
        string expanded = SnippetTemplateExpander.Expand(rawSnippetTemplate, DateTimeOffset.Now, currentClip);
        await PasteTextToWindowAsync(expanded, targetHwnd);
    }

    /// <summary>
    /// Expands a matched snippet in-place at the current caret:
    /// - Resolves dynamic variables ({{date}}, {{time}}, {{datetime}}, {{isodate}}, {{day}}, {{clip}}) in O(N) non-recursively.
    /// - Single-line snippets (&lt;= 220 chars) use direct UTF-16 SendInput so the user's Clipboard (including images/files) is never touched.
    /// - Multi-line or long snippets paste atomically via Ctrl+V (so Enter doesn't prematurely submit chat messages) and restore prior Clipboard text.
    /// </summary>
    public async Task ExpandSnippetAtCaretAsync(int backspaceCount, string snippetContent)
    {
        if (string.IsNullOrEmpty(snippetContent) || _coordinator.IsLocked)
        {
            return;
        }

        string previousText = TryGetCurrentClipboardText();
        string expandedContent = SnippetTemplateExpander.Expand(snippetContent, DateTimeOffset.Now, previousText);
        if (string.IsNullOrEmpty(expandedContent))
        {
            return;
        }

        bool isSingleLineShort = expandedContent.Length <= 220
            && !expandedContent.Contains('\n')
            && !expandedContent.Contains('\r');

        if (isSingleLineShort)
        {
            WindowUtilityService.SendBackspaces(backspaceCount);
            WindowUtilityService.SendUnicodeString(expandedContent);
            return;
        }

        nint target = NativeMethods.GetForegroundWindow();
        if (target == 0 || !await TryWriteTextAsync(expandedContent, 1400)) return;

        uint sequence = NativeMethods.GetClipboardSequenceNumber();
        if (CanPaste(sequence, target))
        {
            WindowUtilityService.SendBackspaces(backspaceCount);
            await Task.Delay(25);
            if (CanPaste(sequence, target)) WindowUtilityService.SendCtrlV();
            await Task.Delay(180);
        }

        // Không ghi đè nội dung mới mà người dùng vừa sao chép trong lúc chờ dán.
        if (!string.IsNullOrEmpty(previousText) && previousText != expandedContent
            && NativeMethods.GetClipboardSequenceNumber() == sequence)
        {
            await TryWriteTextAsync(previousText, 900);
        }
    }

    private bool CanPaste(uint sequence, nint target) =>
        !_coordinator.IsLocked && NativeMethods.GetForegroundWindow() == target
        && NativeMethods.GetClipboardSequenceNumber() == sequence;

    public static string TryGetCurrentClipboardText()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText()
                ? System.Windows.Clipboard.GetText()
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private async Task<bool> TryWriteTextAsync(string text, int suppressionMs)
    {
        int version = ++_writeVersion;
        uint sequence = NativeMethods.GetClipboardSequenceNumber();
        var data = new System.Windows.Forms.DataObject();
        data.SetText(text);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (_coordinator.IsLocked || version != _writeVersion
                || NativeMethods.GetClipboardSequenceNumber() != sequence) return false;

            try
            {
                // Tắt cơ chế chờ đồng bộ của Clipboard, thử lại trên cùng luồng STA sau khi nhường UI.
                System.Windows.Forms.Clipboard.SetDataObject(data, true, 0, 0);
                _lastSelfWrittenText = text;
                Interlocked.Exchange(ref _suppressSelfCaptureUntilTickMs, Environment.TickCount64 + suppressionMs);
                return true;
            }
            catch (ExternalException) when (attempt < 3)
            {
                await Task.Delay(25);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
        {
            handled = true;
            OnClipboardUpdated();
        }

        return 0;
    }

    private async void OnClipboardUpdated()
    {
        if (_coordinator.IsLocked)
        {
            return;
        }

        // Honour password manager / sensitive clipboard exclusion markers
        if ((_fmtExcludeMonitor != 0 && NativeMethods.IsClipboardFormatAvailable(_fmtExcludeMonitor))
            || (_fmtViewerIgnore != 0 && NativeMethods.IsClipboardFormatAvailable(_fmtViewerIgnore)))
        {
            return;
        }

        if (_fmtCanIncludeHistory != 0 && NativeMethods.IsClipboardFormatAvailable(_fmtCanIncludeHistory))
        {
            try
            {
                var dataObj = System.Windows.Clipboard.GetDataObject();
                if (dataObj?.GetData("CanIncludeInClipboardHistory") is System.IO.MemoryStream ms
                    && ms.Length >= 4)
                {
                    Span<byte> buf = stackalloc byte[4];
                    if (ms.Read(buf) == 4 && BitConverter.ToInt32(buf) == 0)
                    {
                        return;
                    }
                }
            }
            catch
            {
                // Ignore custom format stream errors
            }
        }

        string text = TryGetCurrentClipboardText();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        long suppressUntil = Interlocked.Read(ref _suppressSelfCaptureUntilTickMs);
        if (Environment.TickCount64 <= suppressUntil
            && string.Equals(text, _lastSelfWrittenText, StringComparison.Ordinal))
        {
            return;
        }

        ExternalTextCopied?.Invoke(text);

        if (_coordinator.CurrentConfig.Productivity.EnableClipboardHistory)
        {
            await _historyManager.RecordClipboardTextAsync(
                text,
                _coordinator.CurrentConfig.Productivity.MaxClipboardItems,
                "Copy");
        }
    }

    public void Dispose()
    {
        _writeVersion++;
        if (_hwndSource is not null)
        {
            if (_listenerAdded && _hwndSource.Handle != 0)
            {
                NativeMethods.RemoveClipboardFormatListener(_hwndSource.Handle);
                _listenerAdded = false;
            }

            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }
}
