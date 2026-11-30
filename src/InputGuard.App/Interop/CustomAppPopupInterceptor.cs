using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using InputGuard.Core.Productivity;

namespace InputGuard.App.Interop;

/// <summary>
/// Zero-idle-CPU Win32 WinEvent subscriber (WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS)
/// that captures custom non-Windows notification popups and unread badge jumps from desktop messaging apps
/// (such as Zalo PC, Telegram Desktop custom popups, Viber, WeChat, FMess, Skype, LINE, Lark)
/// that bypass Windows Notification Platform (wpndatabase.db).
/// </summary>
public sealed class CustomAppPopupInterceptor : IDisposable
{
    private readonly NotificationFeedBuffer _feedBuffer;
    private readonly WinRtOcrService _ocrService;
    private readonly NativeMethods.WinEventDelegate _winEventCallback;

    private readonly Dictionary<string, int> _lastUnreadByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastRichPopupAtByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, DateTimeOffset> _recentShownHwnds = new();

    private nint _hookHandle;
    private bool _isDisposed;

    public CustomAppPopupInterceptor(NotificationFeedBuffer feedBuffer, WinRtOcrService ocrService)
    {
        _feedBuffer = feedBuffer ?? throw new ArgumentNullException(nameof(feedBuffer));
        _ocrService = ocrService ?? throw new ArgumentNullException(nameof(ocrService));
        _winEventCallback = OnWinEventReceived; // Keep delegate rooted against GC
    }

    public event Action<IslandNotificationItem>? NotificationCaptured;

    public void SyncRunningState(bool shouldListen)
    {
        if (_isDisposed)
        {
            return;
        }

        if (!shouldListen)
        {
            StopHook();
            return;
        }

        if (_hookHandle == 0)
        {
            _hookHandle = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_SHOW,
                NativeMethods.EVENT_OBJECT_NAMECHANGE,
                0,
                _winEventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        }
    }

    private void StopHook()
    {
        if (_hookHandle != 0)
        {
            _ = NativeMethods.UnhookWinEvent(_hookHandle);
            _hookHandle = 0;
        }
    }

    private void OnWinEventReceived(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        // Only inspect top-level window objects (OBJID_WINDOW == 0, CHILDID_SELF == 0)
        if (hwnd == 0 || idObject != 0 || idChild != 0)
        {
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_SHOW)
        {
            InspectNewlyShownWindow(hwnd);
        }
        else if (eventType == NativeMethods.EVENT_OBJECT_NAMECHANGE)
        {
            InspectWindowTitleChange(hwnd);
        }
    }

    private void InspectNewlyShownWindow(nint hwnd)
    {
        try
        {
            if (!NativeMethods.IsWindowVisible(hwnd) || !NativeMethods.GetWindowRect(hwnd, out var rect))
            {
                return;
            }

            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;

            // Custom desktop toast popups (Zalo PC, Telegram Qt popup, Unigram, Viber, WeChat) are corner banners
            if (width is < 140 or > 640 || height is < 34 or > 300)
            {
                return;
            }

            nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            bool isPopupOverlay = (exStyle & NativeMethods.WS_EX_TOPMOST) != 0
                || (exStyle & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE)) != 0;
            if (!isPopupOverlay)
            {
                return;
            }

            string cls = ReadWindowClass(hwnd);
            if (cls is "#32768" or "tooltips_class32" or "SysShadow" or "IME" or "MSCTFIME UI" or " Shell_TrayWnd")
            {
                return;
            }

            // Verify anchored near left or right edge of its monitor (corner toast geometry)
            nint hMon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (hMon != 0)
            {
                var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                if (NativeMethods.GetMonitorInfoW(hMon, ref mi))
                {
                    bool nearRight = Math.Abs(mi.rcMonitor.Right - rect.Right) <= 240;
                    bool nearLeft = Math.Abs(rect.Left - mi.rcMonitor.Left) <= 240;
                    if (!nearRight && !nearLeft)
                    {
                        return;
                    }
                }
            }

            var (procName, exePath) = TryGetProcessInfoForWindow(hwnd);
            if (!WpnToastPayloadParser.TryClassifyCustomPopupProcess(procName, out string appName, exePath))
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_recentShownHwnds.TryGetValue(hwnd, out var prevAt) && (now - prevAt).TotalMilliseconds < 1400)
            {
                return;
            }

            _recentShownHwnds[hwnd] = now;
            if (_recentShownHwnds.Count > 32)
            {
                _recentShownHwnds.Clear();
                _recentShownHwnds[hwnd] = now;
            }

            _lastRichPopupAtByApp[appName] = now;
            _ = CaptureAndReadCustomPopupAsync(hwnd, appName, exePath);
        }
        catch
        {
            // Never throw inside WinEvent callback
        }
    }

    private async Task CaptureAndReadCustomPopupAsync(nint hwnd, string appName, string? exePath)
    {
        try
        {
            // Allow 210ms for Electron / Qt popup fade-in animation to paint its text
            await Task.Delay(210).ConfigureAwait(false);

            if (!NativeMethods.IsWindowVisible(hwnd) || !NativeMethods.GetWindowRect(hwnd, out var rect))
            {
                return;
            }

            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w is < 140 or > 650 || h is < 32 or > 320)
            {
                return;
            }

            string headline = "Tin nhắn mới";
            string detail = $"Vừa nhận thông báo từ {appName}";
            string? previewKey = null;

            using (var popupBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(popupBmp))
                {
                    g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                }

                previewKey = AppIconResolver.StoreInMemoryPreview(popupBmp);

                OcrRecognitionOutcome ocr = await _ocrService.RecognizeBitmapAsync(popupBmp, "auto").ConfigureAwait(false);
                if (ocr.Success && !string.IsNullOrWhiteSpace(ocr.Text))
                {
                    string[] lines = ocr.Text
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(l => l.Length >= 2 && !string.Equals(l, appName, StringComparison.OrdinalIgnoreCase))
                        .ToArray();

                    if (lines.Length >= 2)
                    {
                        headline = lines[0];
                        detail = string.Join(" • ", lines.Skip(1).Take(4));
                    }
                    else if (lines.Length == 1)
                    {
                        headline = lines[0];
                        detail = string.Empty;
                    }
                }
            }

            _lastRichPopupAtByApp[appName] = DateTimeOffset.UtcNow;
            if (_feedBuffer.TryAccept(
                appName,
                headline,
                detail,
                out var accepted,
                iconSource: exePath,
                fallbackIconSource: appName,
                previewImageSource: previewKey) && accepted is not null)
            {
                NotificationCaptured?.Invoke(accepted);
            }
        }
        catch
        {
            // Best-effort capture
        }
    }

    private void InspectWindowTitleChange(nint hwnd)
    {
        try
        {
            string title = ReadWindowTitle(hwnd);
            if (title.Length == 0)
            {
                return;
            }

            bool hasParen = title.Contains('(') && title.Contains(')');
            if (!hasParen)
            {
                // Quick check if title exactly matches a tracked app name -> reset unread baseline to 0
                if (_lastUnreadByApp.ContainsKey(title))
                {
                    _lastUnreadByApp[title] = 0;
                }
                return;
            }

            if (!WpnToastPayloadParser.TryExtractUnreadCountFromTitle(title, out int unreadCount))
            {
                return;
            }

            var (procName, exePath) = TryGetProcessInfoForWindow(hwnd);
            if (!WpnToastPayloadParser.TryClassifyCustomPopupProcess(procName, out string appName, exePath))
            {
                return;
            }

            int prevCount = _lastUnreadByApp.TryGetValue(appName, out int existing) ? existing : 0;
            _lastUnreadByApp[appName] = unreadCount;

            if (unreadCount <= prevCount)
            {
                return;
            }

            _ = EmitFallbackUnreadBadgeAfterGraceAsync(appName, unreadCount, exePath);
        }
        catch
        {
            // Never throw inside WinEvent callback
        }
    }

    private async Task EmitFallbackUnreadBadgeAfterGraceAsync(string appName, int unreadCount, string? exePath)
    {
        await Task.Delay(520).ConfigureAwait(false);

        // Skip if a richer popup or WPN toast from the same app already arrived within the last 2.2 seconds
        if (_lastRichPopupAtByApp.TryGetValue(appName, out var lastRich)
            && (DateTimeOffset.UtcNow - lastRich).TotalMilliseconds < 2200)
        {
            return;
        }

        var recent = _feedBuffer.GetRecent();
        if (recent.Count > 0
            && string.Equals(recent[0].AppName, appName, StringComparison.OrdinalIgnoreCase)
            && (DateTimeOffset.UtcNow - recent[0].ReceivedAtUtc).TotalMilliseconds < 2200)
        {
            return;
        }

        if (_feedBuffer.TryAccept(
            appName,
            $"Có tin nhắn mới ({unreadCount} chưa đọc)",
            null,
            out var item,
            iconSource: exePath,
            fallbackIconSource: appName) && item is not null)
        {
            NotificationCaptured?.Invoke(item);
        }
    }

    private static string ReadWindowClass(nint hwnd)
    {
        char[] buf = new char[64];
        int len = NativeMethods.GetClassNameW(hwnd, buf, buf.Length);
        return len > 0 ? new string(buf, 0, len) : string.Empty;
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        char[] buf = new char[128];
        int len = NativeMethods.GetWindowTextW(hwnd, buf, buf.Length);
        return len > 0 ? new string(buf, 0, len).Trim() : string.Empty;
    }

    private static (string? BaseName, string? FullExePath) TryGetProcessInfoForWindow(nint hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
        {
            return (null, null);
        }

        nint hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0)
        {
            return (null, null);
        }

        try
        {
            char[] pathBuf = new char[512];
            uint size = (uint)pathBuf.Length;
            if (!NativeMethods.QueryFullProcessImageNameW(hProc, 0, pathBuf, ref size) || size == 0)
            {
                return (null, null);
            }

            string fullPath = new string(pathBuf, 0, (int)size);
            return (Path.GetFileNameWithoutExtension(fullPath), fullPath);
        }
        finally
        {
            NativeMethods.CloseHandle(hProc);
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        StopHook();
    }
}
