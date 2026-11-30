using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using InputGuard.Core.Auth;
using InputGuard.Core.Productivity;
using InputGuard.Core.Remote;
using InputGuard.Core.Runtime;

namespace InputGuard.App.Services;

/// <summary>
/// Lightweight user-mode (asInvoker) LAN HTTP/1.1 server built over TcpListener.
/// Restricts connections strictly to private LAN / loopback IPv4 addresses, enforces token/PIN auth
/// via RemoteSessionGate + LockCoordinator, and serves a self-contained Liquid Glass Mobile Web Remote.
/// </summary>
public sealed class LanRemoteServerService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly LockCoordinator _coordinator;
    private readonly WindowUtilityService _windowUtility;
    private readonly ClipboardMonitorService _clipboardService;
    private readonly InputGuard.App.Interop.SystemVolumeBrightnessService _volBrightService;
    private readonly DropShelfManager _dropShelf;
    private readonly Action<string> _islandNotifyCallback;
    private readonly RemoteSessionGate _sessionGate = new();
    private readonly object _lifecycleSync = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _boundPort;
    private string? _lastStartError;

    public LanRemoteServerService(
        LockCoordinator coordinator,
        WindowUtilityService windowUtility,
        ClipboardMonitorService clipboardService,
        InputGuard.App.Interop.SystemVolumeBrightnessService volBrightService,
        DropShelfManager dropShelf,
        Action<string> islandNotifyCallback)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _windowUtility = windowUtility ?? throw new ArgumentNullException(nameof(windowUtility));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _volBrightService = volBrightService ?? throw new ArgumentNullException(nameof(volBrightService));
        _dropShelf = dropShelf ?? throw new ArgumentNullException(nameof(dropShelf));
        _islandNotifyCallback = islandNotifyCallback ?? throw new ArgumentNullException(nameof(islandNotifyCallback));
    }

    public bool IsRunning => _listener is not null;

    public int BoundPort => _boundPort;

    public string? LastStartError => _lastStartError;

    public RemoteSessionGate SessionGate => _sessionGate;

    public event Action? StatusChanged;

    public void SyncWithConfig()
    {
        var prod = _coordinator.CurrentConfig.Productivity;
        if (!prod.EnableLanRemote)
        {
            StopServer();
            return;
        }

        if (IsRunning && _boundPort == prod.LanRemotePort)
        {
            return;
        }

        StartServer(prod.LanRemotePort);
    }

    public bool StartServer(int preferredPort)
    {
        lock (_lifecycleSync)
        {
            StopServerUnsafe();

            int[] candidates = { preferredPort, preferredPort + 1, 0 };
            foreach (int port in candidates)
            {
                try
                {
                    var listener = new TcpListener(IPAddress.Any, port);
                    listener.Start(32);

                    _listener = listener;
                    _boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                    _lastStartError = null;

                    var cts = new CancellationTokenSource();
                    _cts = cts;
                    _ = AcceptLoopAsync(listener, cts.Token);
                    break;
                }
                catch (Exception ex)
                {
                    _lastStartError = ex.Message;
                }
            }
        }

        StatusChanged?.Invoke();
        return IsRunning;
    }

    public void StopServer()
    {
        bool wasRunning;
        lock (_lifecycleSync)
        {
            wasRunning = _listener is not null;
            StopServerUnsafe();
        }

        if (wasRunning)
        {
            _sessionGate.RevokeAllSessions();
            StatusChanged?.Invoke();
        }
    }

    private void StopServerUnsafe()
    {
        if (_cts is not null)
        {
            try { _cts.Cancel(); } catch { /* ignore */ }
            _cts.Dispose();
            _cts = null;
        }

        if (_listener is not null)
        {
            try { _listener.Stop(); } catch { /* ignore */ }
            _listener = null;
        }

        _boundPort = 0;
    }

    public static IReadOnlyList<string> GetLocalLanIpv4Addresses()
    {
        var prioritized = new List<(int Priority, string Ip)>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                string desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                bool isVirtual = desc.Contains("virtual")
                    || desc.Contains("vmware")
                    || desc.Contains("vbox")
                    || desc.Contains("wsl")
                    || desc.Contains("hyper-v")
                    || desc.Contains("docker");

                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.Any.Equals(g.Address));

                foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    if (!LocalHttpTransport.IsAllowedRemoteAddress(ua.Address, loopbackOnly: false))
                    {
                        continue;
                    }

                    int priority = (hasGateway ? 0 : 10) + (isVirtual ? 20 : 0) +
                        (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : 2);
                    prioritized.Add((priority, ua.Address.ToString()));
                }
            }
        }
        catch
        {
            // Fallback below
        }

        var distinct = prioritized
            .OrderBy(x => x.Priority)
            .Select(x => x.Ip)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinct.Count == 0)
        {
            distinct.Add("127.0.0.1");
        }

        return distinct;
    }

    public string BuildPairingUrl(string hostIp)
    {
        int port = _boundPort > 0 ? _boundPort : _coordinator.CurrentConfig.Productivity.LanRemotePort;
        string secret = _sessionGate.GetOrRefreshPairingSecret();
        return $"http://{hostIp}:{port}/?pair={secret}";
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
                _ = HandleClientSafeAsync(client, token);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch
            {
                client?.Dispose();
                if (token.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientSafeAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                if (client.Client.RemoteEndPoint is not IPEndPoint remoteEp
                    || !LocalHttpTransport.IsAllowedRemoteAddress(remoteEp.Address, loopbackOnly: false))
                {
                    return;
                }

                client.ReceiveTimeout = 60000;
                client.SendTimeout = 60000;

                using NetworkStream stream = client.GetStream();
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                headerCts.CancelAfter(TimeSpan.FromSeconds(8));

                var req = await LocalHttpTransport.ReadHttpRequestAsync(
                    stream,
                    "/api/files/upload",
                    DropShelfManager.MaxRemoteUploadBytes,
                    headerCts.Token);
                if (req is null)
                {
                    return;
                }

                bool isFileStreamRoute = req.Value.Path is "/api/files/upload" or "/api/files/download";
                using var routeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                routeCts.CancelAfter(isFileStreamRoute ? TimeSpan.FromMinutes(3) : TimeSpan.FromSeconds(8));

                await RouteRequestAsync(stream, req.Value, routeCts.Token);
            }
            catch
            {
                // Drop malformed or timed-out client cleanly
            }
        }
    }

    private async Task RouteRequestAsync(NetworkStream stream, LocalHttpRequest req, CancellationToken token)
    {
        if (!_coordinator.CurrentConfig.Productivity.EnableLanRemote)
        {
            await WriteJsonAsync(stream, 403, new { ok = false, message = "Remote đang tắt." }, token);
            return;
        }

        if (req.Method == "GET" && (req.Path == "/" || req.Path == "/index.html"))
        {
            await WriteHtmlAsync(stream, MobileWebAppHtml, token);
            return;
        }

        if (req.Method == "POST" && req.Path == "/api/auth")
        {
            await HandleAuthAsync(stream, req.Body, token);
            return;
        }

        // All subsequent endpoints require a valid Bearer session token (or query token for native browser file download)
        req.Headers.TryGetValue("Authorization", out string? authHeader);
        if (string.IsNullOrWhiteSpace(authHeader) && req.Query.TryGetValue("token", out string? queryToken))
        {
            authHeader = queryToken;
        }

        if (!_sessionGate.ValidateSessionToken(authHeader))
        {
            await WriteJsonAsync(stream, 401, new { ok = false, unauthorized = true, message = "Phiên điều khiển hết hạn hoặc chưa xác thực." }, token);
            return;
        }

        if (req.Method == "GET" && req.Path == "/api/status")
        {
            var status = BuildStatusDto();
            await WriteJsonAsync(stream, 200, new { ok = true, status }, token);
            return;
        }

        if (req.Method == "GET" && req.Path == "/api/files")
        {
            var files = _dropShelf.GetItems().Select(f => new
            {
                id = f.Id,
                fileName = f.FileName,
                formattedSize = f.FormattedSize,
                sourceTag = f.SourceTag
            });
            await WriteJsonAsync(stream, 200, new { ok = true, files }, token);
            return;
        }

        if (req.Method == "GET" && req.Path == "/api/files/download")
        {
            await HandleFileDownloadAsync(stream, req, token);
            return;
        }

        if (req.Method == "POST" && req.Path == "/api/files/upload")
        {
            await HandleFileUploadStreamingAsync(stream, req, token);
            return;
        }

        if (req.Method == "POST" && req.Path == "/api/command")
        {
            await HandleCommandAsync(stream, req.Body, token);
            return;
        }

        await WriteJsonAsync(stream, 404, new { ok = false, message = "Endpoint không tồn tại." }, token);
    }

    private async Task HandleFileDownloadAsync(NetworkStream stream, LocalHttpRequest req, CancellationToken token)
    {
        if (_coordinator.IsLocked)
        {
            await WriteJsonAsync(stream, 409, new { ok = false, message = "Máy đang khóa, không thể tải file." }, token);
            return;
        }

        req.Query.TryGetValue("id", out string? fileId);
        DropShelfItem? item = _dropShelf.TryGetItemById(fileId);
        if (item is null || !File.Exists(item.FullPath))
        {
            await WriteJsonAsync(stream, 404, new { ok = false, message = "File không còn trong khay tạm." }, token);
            return;
        }

        using var fs = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65_536, useAsync: true);
        string encodedName = Uri.EscapeDataString(item.FileName);
        string header =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            $"Content-Disposition: attachment; filename*=UTF-8''{encodedName}\r\n" +
            $"Content-Length: {fs.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, token);

        byte[] chunk = new byte[65_536];
        while (true)
        {
            int n = await fs.ReadAsync(chunk, token);
            if (n <= 0) break;
            await stream.WriteAsync(chunk.AsMemory(0, n), token);
        }
    }

    private async Task HandleFileUploadStreamingAsync(NetworkStream stream, LocalHttpRequest req, CancellationToken token)
    {
        if (_coordinator.IsLocked)
        {
            await WriteJsonAsync(stream, 409, new { ok = false, message = "Máy đang khóa, vui lòng mở khóa trước khi gửi file." }, token);
            return;
        }

        if (req.RawContentLength <= 0 || req.RawContentLength > DropShelfManager.MaxRemoteUploadBytes)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, message = "Dung lượng file không hợp lệ (tối đa 250 MB/file)." }, token);
            return;
        }

        req.Headers.TryGetValue("X-File-Name", out string? rawHeaderName);
        string decodedName = string.Empty;
        if (!string.IsNullOrWhiteSpace(rawHeaderName))
        {
            try { decodedName = Uri.UnescapeDataString(rawHeaderName); } catch { decodedName = rawHeaderName; }
        }

        string dropDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "InputGuard_Drop");
        string destPath = DropShelfManager.ResolveUniqueTargetPath(dropDir, decodedName);

        bool completedCleanly = false;
        try
        {
            using (var fs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 65_536, useAsync: true))
            {
                long written = 0;
                if (req.InitialBodyChunk.Length > 0)
                {
                    await fs.WriteAsync(req.InitialBodyChunk, token);
                    written += req.InitialBodyChunk.Length;
                }

                byte[] buf = new byte[65_536];
                while (written < req.RawContentLength)
                {
                    int toRead = (int)Math.Min(buf.Length, req.RawContentLength - written);
                    int n = await stream.ReadAsync(buf.AsMemory(0, toRead), token);
                    if (n <= 0)
                    {
                        break;
                    }

                    await fs.WriteAsync(buf.AsMemory(0, n), token);
                    written += n;
                }

                await fs.FlushAsync(token);
                completedCleanly = written == req.RawContentLength;
            }

            if (!completedCleanly)
            {
                try { File.Delete(destPath); } catch { /* ignore */ }
                await WriteJsonAsync(stream, 400, new { ok = false, message = "Truyền file bị ngắt giữa chừng." }, token);
                return;
            }

            _dropShelf.AddExistingFiles(new[] { destPath }, "Phone AirDrop");
            string leafName = Path.GetFileName(destPath);
            var disp = System.Windows.Application.Current?.Dispatcher;
            if (disp is not null)
            {
                _ = disp.BeginInvoke(() => _islandNotifyCallback($"Đã nhận file: {leafName}"));
            }

            await WriteJsonAsync(stream, 200, new { ok = true, fileName = leafName, message = $"Đã gửi {leafName} lên PC!" }, token);
        }
        catch
        {
            if (!completedCleanly && File.Exists(destPath))
            {
                try { File.Delete(destPath); } catch { /* ignore */ }
            }
            throw;
        }
    }

    private async Task HandleAuthAsync(NetworkStream stream, string body, CancellationToken token)
    {
        RemoteAuthRequest? authReq;
        try
        {
            authReq = JsonSerializer.Deserialize<RemoteAuthRequest>(body, JsonOpts);
        }
        catch
        {
            await WriteJsonAsync(stream, 400, new { ok = false, message = "Dữ liệu xác thực không hợp lệ." }, token);
            return;
        }

        if (authReq is null)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, message = "Thiếu thông tin xác thực." }, token);
            return;
        }

        // Mode 1: QR Quick-Pair secret
        if (!string.IsNullOrWhiteSpace(authReq.PairingSecret))
        {
            if (_sessionGate.TryVerifyPairingSecretAndIssueSession(authReq.PairingSecret, out string qrToken, out string qrErr))
            {
                StatusChanged?.Invoke();
                await WriteJsonAsync(stream, 200, new { ok = true, token = qrToken, status = BuildStatusDto() }, token);
            }
            else
            {
                await WriteJsonAsync(stream, 403, new { ok = false, message = qrErr }, token);
            }

            return;
        }

        // Mode 2: InputGuard PIN / Windows Password
        if (_sessionGate.IsRateLimited(out TimeSpan wait))
        {
            await WriteJsonAsync(stream, 429, new { ok = false, message = $"Tạm khóa thử lại. Chờ {Math.Ceiling(wait.TotalSeconds):0} giây." }, token);
            return;
        }

        UnlockOutcome verify = await _coordinator.VerifyOwnerPasswordAsync(authReq.PinOrPassword, token);
        if (verify.Status == UnlockStatus.Succeeded)
        {
            string issued = _sessionGate.RecordVerifiedPasswordAndIssueSession();
            StatusChanged?.Invoke();
            await WriteJsonAsync(stream, 200, new { ok = true, token = issued, status = BuildStatusDto() }, token);
            return;
        }

        string err = _sessionGate.RecordFailedPasswordAttempt();
        await WriteJsonAsync(stream, 403, new { ok = false, message = err }, token);
    }

    private async Task HandleCommandAsync(NetworkStream stream, string body, CancellationToken token)
    {
        RemoteCommandRequest? cmd;
        try
        {
            cmd = JsonSerializer.Deserialize<RemoteCommandRequest>(body, JsonOpts);
        }
        catch
        {
            await WriteJsonAsync(stream, 400, new { ok = false, message = "Lệnh không hợp lệ." }, token);
            return;
        }

        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Action))
        {
            await WriteJsonAsync(stream, 400, new { ok = false, message = "Thiếu tên lệnh." }, token);
            return;
        }

        string action = cmd.Action.Trim().ToLowerInvariant();
        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        switch (action)
        {
            case "lock":
            {
                OperationResult res = dispatcher is not null
                    ? await await dispatcher.InvokeAsync(() => _coordinator.EngageLockAsync(token))
                    : await _coordinator.EngageLockAsync(token);

                await WriteJsonAsync(stream, res.Success ? 200 : 400, new { ok = res.Success, message = res.Message, status = BuildStatusDto() }, token);
                return;
            }

            case "unlock":
            {
                OperationResult res = dispatcher is not null
                    ? await await dispatcher.InvokeAsync(() => _coordinator.UnlockFromPairedRemoteAsync(token))
                    : await _coordinator.UnlockFromPairedRemoteAsync(token);

                await WriteJsonAsync(stream, res.Success ? 200 : 400, new { ok = res.Success, message = res.Message, status = BuildStatusDto() }, token);
                return;
            }

            case "move":
                if (!_coordinator.IsLocked)
                {
                    WindowUtilityService.MoveMouseRelative(cmd.Dx, cmd.Dy);
                }
                await WriteJsonAsync(stream, 200, new { ok = true }, token);
                return;

            case "click":
                if (!_coordinator.IsLocked)
                {
                    WindowUtilityService.SendMouseClick(cmd.Button);
                }
                await WriteJsonAsync(stream, 200, new { ok = true }, token);
                return;

            case "scroll":
                if (!_coordinator.IsLocked)
                {
                    WindowUtilityService.SendMouseWheel(cmd.WheelDelta);
                }
                await WriteJsonAsync(stream, 200, new { ok = true }, token);
                return;

            case "text":
                if (_coordinator.IsLocked)
                {
                    await WriteJsonAsync(stream, 409, new { ok = false, message = "Máy đang khóa, hãy mở khóa trước khi gõ văn bản." }, token);
                    return;
                }

                WindowUtilityService.SendUnicodeString(cmd.Text);
                await WriteJsonAsync(stream, 200, new { ok = true, message = "Đã nhập văn bản lên PC." }, token);
                return;

            case "key":
                if (!RemoteSessionGate.TryParseSafeKey(cmd.Key, out RemoteKeyCommand keyCmd))
                {
                    await WriteJsonAsync(stream, 400, new { ok = false, message = "Phím điều khiển không hợp lệ." }, token);
                    return;
                }

                WindowUtilityService.SendRemoteKeyCommand(keyCmd, _coordinator.IsLocked);
                await WriteJsonAsync(stream, 200, new { ok = true }, token);
                return;

            case "keep_awake":
                _windowUtility.SetKeepAwake(!_windowUtility.IsKeepAwakeActive);
                await WriteJsonAsync(stream, 200, new
                {
                    ok = true,
                    message = _windowUtility.IsKeepAwakeActive ? "Đã bật chống ngủ (Keep Awake)." : "Đã tắt chống ngủ.",
                    status = BuildStatusDto()
                }, token);
                return;

            case "monitor_off":
                _ = WindowUtilityService.TurnOffMonitorsDelayedAsync();
                await WriteJsonAsync(stream, 200, new { ok = true, message = "Đang tắt màn hình máy tính..." }, token);
                return;

            case "clipboard_get":
            {
                if (_coordinator.IsLocked)
                {
                    await WriteJsonAsync(stream, 409, new { ok = false, message = "Máy đang khóa, không đọc Clipboard." }, token);
                    return;
                }

                string clipText = dispatcher is not null
                    ? await dispatcher.InvokeAsync(ClipboardMonitorService.TryGetCurrentClipboardText)
                    : string.Empty;

                await WriteJsonAsync(stream, 200, new { ok = true, text = clipText }, token);
                return;
            }

            case "clipboard_set":
            {
                if (_coordinator.IsLocked || string.IsNullOrEmpty(cmd.Text))
                {
                    await WriteJsonAsync(stream, 400, new { ok = false, message = "Không thể chép khi máy đang khóa hoặc nội dung rỗng." }, token);
                    return;
                }

                string bounded = cmd.Text.Length > 16_384 ? cmd.Text[..16_384] : cmd.Text;
                if (dispatcher is not null)
                {
                    await await dispatcher.InvokeAsync(() => _clipboardService.CopyTextToClipboardAsync(bounded, recordInHistory: true, sourceTag: "Phone Remote"));
                }

                await WriteJsonAsync(stream, 200, new { ok = true, message = "Đã chép vào Clipboard trên PC." }, token);
                return;
            }

            case "brightness_delta":
            {
                int delta = Math.Clamp(cmd.WheelDelta, -25, 25);
                if (dispatcher is not null)
                {
                    await dispatcher.InvokeAsync(() => _volBrightService.AdjustBrightnessDelta(delta));
                }

                var b = _volBrightService.CurrentBrightness;
                await WriteJsonAsync(stream, 200, new
                {
                    ok = b.IsSupported,
                    message = b.IsSupported ? $"Độ sáng: {b.BrightnessPercent}%" : "Màn hình rời không hỗ trợ chỉnh độ sáng phần mềm."
                }, token);
                return;
            }

            case "island_ping":
            {
                string msg = (cmd.Text ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(msg))
                {
                    await WriteJsonAsync(stream, 400, new { ok = false, message = "Nội dung thông báo trống." }, token);
                    return;
                }

                string cleanMsg = msg.Length > 160 ? msg[..160] : msg;
                if (dispatcher is not null)
                {
                    await dispatcher.InvokeAsync(() => _islandNotifyCallback(cleanMsg));
                }

                await WriteJsonAsync(stream, 200, new { ok = true, message = "Đã hiển thị lên Dynamic Island!" }, token);
                return;
            }

            default:
                await WriteJsonAsync(stream, 400, new { ok = false, message = "Lệnh chưa được hỗ trợ." }, token);
                return;
        }
    }

    private RemoteStatusDto BuildStatusDto() => new(
        _coordinator.IsLocked,
        _windowUtility.IsKeepAwakeActive,
        Environment.MachineName,
        _sessionGate.ActiveSessionCount);

    private static Task WriteJsonAsync(NetworkStream stream, int statusCode, object payload, CancellationToken token) =>
        LocalHttpTransport.WriteJsonAsync(stream, statusCode, payload, token);

    private static Task WriteHtmlAsync(NetworkStream stream, string html, CancellationToken token) =>
        LocalHttpTransport.WriteHtmlAsync(stream, html, token);

    public void Dispose()
    {
        StopServer();
    }

    private const string MobileWebAppHtml = """
<!DOCTYPE html>
<html lang="vi">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no" />
<title>InputGuard — Liquid Glass Remote</title>
<style>
  :root {
    --glass-bg: rgba(255, 255, 255, 0.10);
    --glass-border: rgba(255, 255, 255, 0.24);
    --accent: #38bdf8;
    --green: #10b981;
    --amber: #f59e0b;
    --danger: #ef4444;
  }
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  body {
    margin: 0; padding: 14px 14px 32px;
    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
    color: #f8fafc;
    min-height: 100vh;
    background: radial-gradient(circle at 15% 10%, #1e3a8a 0%, #0f172a 48%, #020617 100%);
  }
  .card {
    background: var(--glass-bg);
    backdrop-filter: blur(22px); -webkit-backdrop-filter: blur(22px);
    border: 1px solid var(--glass-border);
    border-radius: 22px;
    padding: 15px;
    margin-bottom: 12px;
    box-shadow: 0 12px 32px rgba(0,0,0,0.32);
  }
  .row { display: flex; gap: 8px; align-items: center; }
  .grid2 { display: grid; grid-template-columns: 1fr 1fr; gap: 8px; }
  .grid3 { display: grid; grid-template-columns: repeat(3, 1fr); gap: 8px; }
  .grid4 { display: grid; grid-template-columns: repeat(4, 1fr); gap: 7px; }
  button {
    appearance: none; border: 1px solid rgba(255,255,255,0.22);
    background: rgba(255,255,255,0.12);
    color: #f8fafc; font-weight: 600; font-size: 14px;
    padding: 12px 10px; border-radius: 14px; cursor: pointer;
    transition: transform 0.08s ease, background 0.15s ease;
  }
  button:active { transform: scale(0.95); background: rgba(255,255,255,0.24); }
  .btn-primary { background: linear-gradient(135deg, rgba(56,189,248,0.45), rgba(37,99,235,0.55)); border-color: rgba(125,211,252,0.55); }
  .btn-unlock { background: linear-gradient(135deg, rgba(16,185,129,0.48), rgba(5,150,105,0.58)); border-color: rgba(110,231,183,0.55); }
  .btn-lock { background: linear-gradient(135deg, rgba(245,158,11,0.45), rgba(217,119,6,0.55)); border-color: rgba(252,211,77,0.55); }
  input, textarea {
    width: 100%; background: rgba(15,23,42,0.55); color: #fff;
    border: 1px solid rgba(255,255,255,0.24); border-radius: 13px;
    padding: 11px 13px; font-size: 15px; outline: none;
  }
  input:focus, textarea:focus { border-color: var(--accent); }
  .pill {
    display: inline-flex; align-items: center; gap: 6px;
    padding: 5px 11px; border-radius: 999px; font-size: 12.5px; font-weight: 600;
    background: rgba(255,255,255,0.12); border: 1px solid rgba(255,255,255,0.2);
  }
  .dot { width: 8px; height: 8px; border-radius: 50%; background: var(--green); }
  #trackpad {
    height: 205px; border-radius: 18px;
    background: linear-gradient(160deg, rgba(255,255,255,0.13), rgba(15,23,42,0.45));
    border: 1px solid rgba(255,255,255,0.26);
    display: flex; flex-direction: column; align-items: center; justify-content: center;
    touch-action: none; user-select: none; text-align: center; color: rgba(248,250,252,0.68);
    margin-bottom: 9px;
  }
  #toast {
    position: fixed; bottom: 16px; left: 50%; transform: translateX(-50%);
    background: rgba(15,23,42,0.88); border: 1px solid rgba(255,255,255,0.28);
    padding: 9px 16px; border-radius: 999px; font-size: 13px;
    opacity: 0; pointer-events: none; transition: opacity 0.2s; z-index: 99;
  }
  .hidden { display: none !important; }
  h3 { margin: 0 0 10px; font-size: 14.5px; color: #cbd5e1; font-weight: 600; }
</style>
</head>
<body>
  <div id="authView" class="card">
    <h2 style="margin:0 0 6px;font-size:19px;">🔒 InputGuard Remote</h2>
    <p style="margin:0 0 14px;font-size:13.5px;color:#cbd5e1;">Nhập Mã PIN ứng dụng hoặc Mật khẩu máy tính (hoặc quét mã QR trong Cài đặt để ghép nối nhanh).</p>
    <input id="pinInput" type="password" placeholder="Nhập mã PIN / mật khẩu..." autocomplete="off" />
    <button class="btn-primary" style="width:100%;margin-top:10px;" onclick="loginWithPin()">Kết nối điều khiển</button>
    <div id="authErr" style="color:#fca5a5;font-size:13px;margin-top:9px;"></div>
  </div>

  <div id="remoteView" class="hidden">
    <div class="card" style="display:flex;justify-content:space-between;align-items:center;">
      <div>
        <div id="pcName" style="font-weight:700;font-size:16.5px;">Máy tính</div>
        <div id="subState" style="font-size:12.5px;color:#94a3b8;margin-top:2px;">Đang đồng bộ...</div>
      </div>
      <div class="pill"><span id="statusDot" class="dot"></span><span id="statusLabel">Sẵn sàng</span></div>
    </div>

    <div class="card">
      <h3>Bảo mật &amp; Màn hình</h3>
      <div class="grid2" style="margin-bottom:8px;">
        <button class="btn-lock" onclick="sendCmd({action:'lock'})">🔒 Khóa thao tác</button>
        <button class="btn-unlock" onclick="sendCmd({action:'unlock'})">🔓 Mở khóa ngay</button>
      </div>
      <div class="grid2">
        <button id="awakeBtn" onclick="sendCmd({action:'keep_awake'})">☕ Chống ngủ</button>
        <button onclick="sendCmd({action:'monitor_off'})">🌙 Tắt màn hình</button>
      </div>
    </div>

    <div class="card">
      <h3>Bàn di chuột đa điểm (Trackpad)</h3>
      <div id="trackpad">
        <div style="font-size:22px;margin-bottom:4px;">🖱️</div>
        <div style="font-size:13px;">Vuốt 1 ngón di chuột • Chạm 1 ngón Click Trái<br/>Chạm 2 ngón Click Phải • Vuốt 2 ngón Cuộn trang</div>
      </div>
      <div class="grid4">
        <button onclick="sendCmd({action:'click',button:'left'})">Trái</button>
        <button onclick="sendCmd({action:'scroll',wheelDelta:240})">Cuộn ▲</button>
        <button onclick="sendCmd({action:'scroll',wheelDelta:-240})">Cuộn ▼</button>
        <button onclick="sendCmd({action:'click',button:'right'})">Phải</button>
      </div>
    </div>

    <div class="card">
      <h3>Âm lượng, Độ sáng &amp; Đa phương tiện</h3>
      <div class="grid3" style="margin-bottom:8px;">
        <button onclick="sendKey('VolumeMute')">🔇 Tắt tiếng</button>
        <button onclick="sendKey('VolumeDown')">🔉 Âm -</button>
        <button onclick="sendKey('VolumeUp')">🔊 Âm +</button>
      </div>
      <div class="grid2" style="margin-bottom:8px;">
        <button onclick="sendCmd({action:'brightness_delta',wheelDelta:-8})">🔅 Độ sáng -</button>
        <button onclick="sendCmd({action:'brightness_delta',wheelDelta:8})">☀️ Độ sáng +</button>
      </div>
      <div class="grid3">
        <button onclick="sendKey('MediaPrev')">⏮ Trước</button>
        <button class="btn-primary" onclick="sendKey('MediaPlayPause')">⏯ Phát/Dừng</button>
        <button onclick="sendKey('MediaNext')">⏭ Tiếp</button>
      </div>
    </div>

    <div class="card">
      <h3>Bàn phím Tiếng Việt &amp; Đồng bộ Clipboard</h3>
      <textarea id="txtBox" rows="2" placeholder="Nhập văn bản hoặc giọng nói để gõ/chép sang PC..."></textarea>
      <div class="grid2" style="margin-top:8px;margin-bottom:10px;">
        <button class="btn-primary" onclick="pushText()">⌨️ Gõ lên PC</button>
        <button onclick="pingIsland()">🏝️ Hiện lên Island</button>
        <button onclick="pushClip()">📋 Chép sang PC</button>
        <button onclick="pullClip()">📥 Lấy Clip PC</button>
      </div>
      <div class="grid4" style="margin-bottom:7px;">
        <button onclick="sendKey('Escape')">Esc</button>
        <button onclick="sendKey('Tab')">Tab</button>
        <button onclick="sendKey('Backspace')">⌫ Xóa</button>
        <button onclick="sendKey('Enter')">⏎ Enter</button>
      </div>
      <div class="grid4">
        <button onclick="sendKey('Left')">◀</button>
        <button onclick="sendKey('Up')">▲</button>
        <button onclick="sendKey('Down')">▼</button>
        <button onclick="sendKey('Right')">▶</button>
      </div>
      <div class="grid2" style="margin-top:7px;">
        <button onclick="sendKey('AltTab')">🗔 Chuyển cửa sổ</button>
        <button onclick="sendKey('ShowDesktop')">🖥️ Hiện Desktop</button>
      </div>
    </div>

    <div class="card">
      <h3>📂 Truyền Ảnh &amp; File 2 chiều (Wi-Fi AirDrop — Không nén)</h3>
      <input id="filePicker" type="file" multiple class="hidden" onchange="uploadSelectedFiles(this.files)" />
      <div class="grid2" style="margin-bottom:9px;">
        <button class="btn-primary" onclick="document.getElementById('filePicker').click()">📤 Gửi Ảnh/File lên PC</button>
        <button onclick="refreshShelfFiles()">🔄 Làm mới Khay PC</button>
      </div>
      <div id="uploadStatus" style="font-size:12px;color:#38bdf8;margin-bottom:6px;"></div>
      <div id="shelfList" style="font-size:12.5px;color:#cbd5e1;">Kéo file thả vào Dynamic Island trên PC để tải ngay về điện thoại.</div>
    </div>
  </div>

  <div id="toast"></div>

<script>
  let token = sessionStorage.getItem('ig_remote_token') || '';
  const toastEl = document.getElementById('toast');
  let toastTimer = null;

  function showToast(msg) {
    if (!msg) return;
    toastEl.textContent = msg;
    toastEl.style.opacity = '1';
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toastEl.style.opacity = '0', 1800);
  }

  function haptic() { try { navigator.vibrate && navigator.vibrate(10); } catch(e){} }

  async function api(path, method, bodyObj) {
    const headers = { 'Content-Type': 'application/json' };
    if (token) headers['Authorization'] = 'Bearer ' + token;
    const res = await fetch(path, {
      method, headers,
      body: bodyObj ? JSON.stringify(bodyObj) : undefined
    });
    const data = await res.json();
    if (res.status === 401) {
      token = '';
      sessionStorage.removeItem('ig_remote_token');
      showAuthView('Phiên đã hết hạn, vui lòng xác thực lại.');
    }
    return data;
  }

  function showAuthView(err) {
    document.getElementById('authView').classList.remove('hidden');
    document.getElementById('remoteView').classList.add('hidden');
    document.getElementById('authErr').textContent = err || '';
  }

  function applyStatus(st) {
    if (!st) return;
    document.getElementById('authView').classList.add('hidden');
    document.getElementById('remoteView').classList.remove('hidden');
    document.getElementById('pcName').textContent = '💻 ' + st.machineName;
    document.getElementById('statusLabel').textContent = st.isLocked ? 'Đang khóa' : 'Đang mở';
    document.getElementById('statusDot').style.background = st.isLocked ? '#f59e0b' : '#10b981';
    document.getElementById('subState').textContent = st.isKeepAwakeActive
      ? 'Chống ngủ màn hình: ĐANG BẬT'
      : 'Điều khiển thời gian thực qua Wi-Fi';
    document.getElementById('awakeBtn').textContent = st.isKeepAwakeActive ? '☕ Tắt chống ngủ' : '☕ Bật chống ngủ';
  }

  async function loginWithPin() {
    haptic();
    const pin = document.getElementById('pinInput').value;
    const res = await api('/api/auth', 'POST', { pinOrPassword: pin });
    if (res.ok && res.token) {
      token = res.token;
      sessionStorage.setItem('ig_remote_token', token);
      document.getElementById('pinInput').value = '';
      applyStatus(res.status);
    } else {
      document.getElementById('authErr').textContent = res.message || 'Xác thực thất bại.';
    }
  }

  async function sendCmd(payload) {
    haptic();
    const res = await api('/api/command', 'POST', payload);
    if (res.status) applyStatus(res.status);
    if (res.message) showToast(res.message);
  }

  function sendKey(keyName) { sendCmd({ action: 'key', key: keyName }); }

  async function pushText() {
    const box = document.getElementById('txtBox');
    if (!box.value) return;
    const res = await api('/api/command', 'POST', { action: 'text', text: box.value });
    if (res.ok) { box.value = ''; showToast('Đã gõ lên PC'); }
    else showToast(res.message);
  }

  async function pushClip() {
    const box = document.getElementById('txtBox');
    if (!box.value) return;
    const res = await api('/api/command', 'POST', { action: 'clipboard_set', text: box.value });
    showToast(res.message || 'Đã chép');
  }

  async function pingIsland() {
    const box = document.getElementById('txtBox');
    if (!box.value) return;
    const res = await api('/api/command', 'POST', { action: 'island_ping', text: box.value });
    if (res.ok) { box.value = ''; }
    showToast(res.message || 'Đã gửi lên Dynamic Island');
  }

  async function refreshShelfFiles() {
    if (!token) return;
    const res = await api('/api/files', 'GET');
    const host = document.getElementById('shelfList');
    if (!res.ok || !res.files || res.files.length === 0) {
      host.innerHTML = 'Khay tạm trên PC đang trống (kéo thả file vào Dynamic Island để chia sẻ).';
      return;
    }
    host.innerHTML = '';
    res.files.forEach(f => {
      const row = document.createElement('div');
      row.style.cssText = 'display:flex;justify-content:space-between;align-items:center;padding:7px 9px;margin-bottom:6px;background:rgba(15,23,42,0.55);border-radius:11px;border:1px solid rgba(255,255,255,0.14);';
      const label = document.createElement('span');
      label.style.cssText = 'overflow:hidden;text-overflow:ellipsis;white-space:nowrap;margin-right:8px;';
      label.textContent = '📄 ' + f.fileName + ' (' + f.formattedSize + ')';
      const link = document.createElement('a');
      link.href = '/api/files/download?id=' + encodeURIComponent(f.id) + '&token=' + encodeURIComponent(token);
      link.textContent = '⬇️ Tải';
      link.style.cssText = 'color:#38bdf8;font-weight:700;text-decoration:none;flex-shrink:0;padding:4px 8px;background:rgba(56,189,248,0.16);border-radius:8px;';
      row.appendChild(label);
      row.appendChild(link);
      host.appendChild(row);
    });
  }

  async function uploadSelectedFiles(fileList) {
    if (!fileList || fileList.length === 0) return;
    const statusEl = document.getElementById('uploadStatus');
    for (let i = 0; i < fileList.length; i++) {
      const file = fileList[i];
      statusEl.textContent = 'Đang gửi (' + (i + 1) + '/' + fileList.length + '): ' + file.name + '...';
      try {
        const res = await fetch('/api/files/upload', {
          method: 'POST',
          headers: {
            'Authorization': 'Bearer ' + token,
            'X-File-Name': encodeURIComponent(file.name)
          },
          body: file
        });
        const data = await res.json();
        showToast(data.message || 'Đã gửi file');
      } catch (err) {
        showToast('Lỗi truyền file: ' + file.name);
      }
    }
    statusEl.textContent = '✓ Hoàn tất gửi file (lưu tại Downloads\\InputGuard_Drop & trên Dynamic Island)';
    document.getElementById('filePicker').value = '';
    await refreshShelfFiles();
  }

  async function pullClip() {
    haptic();
    const res = await api('/api/command', 'POST', { action: 'clipboard_get' });
    if (res.ok) {
      document.getElementById('txtBox').value = res.text || '';
      showToast(res.text ? 'Đã lấy Clipboard từ PC' : 'Clipboard PC đang trống');
    } else showToast(res.message);
  }

  // Multi-touch trackpad with smooth batching
  const pad = document.getElementById('trackpad');
  let lastX = 0, lastY = 0, moved = false, startTs = 0, maxTouches = 0;
  let accumDx = 0, accumDy = 0, accumWheel = 0, flushScheduled = false;

  function flushMove() {
    flushScheduled = false;
    if (accumDx !== 0 || accumDy !== 0) {
      const dx = Math.round(accumDx), dy = Math.round(accumDy);
      accumDx = 0; accumDy = 0;
      api('/api/command', 'POST', { action: 'move', dx, dy });
    }
    if (accumWheel !== 0) {
      const w = Math.round(accumWheel);
      accumWheel = 0;
      api('/api/command', 'POST', { action: 'scroll', wheelDelta: w });
    }
  }

  pad.addEventListener('touchstart', e => {
    e.preventDefault();
    maxTouches = Math.max(maxTouches, e.touches.length);
    if (e.touches.length === 1) {
      lastX = e.touches[0].clientX;
      lastY = e.touches[0].clientY;
      moved = false;
      startTs = Date.now();
    } else if (e.touches.length === 2) {
      lastY = (e.touches[0].clientY + e.touches[1].clientY) / 2;
    }
  }, { passive: false });

  pad.addEventListener('touchmove', e => {
    e.preventDefault();
    if (e.touches.length === 1 && maxTouches === 1) {
      const cx = e.touches[0].clientX, cy = e.touches[0].clientY;
      const rawDx = cx - lastX, rawDy = cy - lastY;
      if (Math.abs(rawDx) > 2 || Math.abs(rawDy) > 2) moved = true;
      const speed = Math.hypot(rawDx, rawDy);
      const gain = speed > 14 ? 2.1 : 1.45;
      accumDx += rawDx * gain;
      accumDy += rawDy * gain;
      lastX = cx; lastY = cy;
    } else if (e.touches.length === 2) {
      moved = true;
      const midY = (e.touches[0].clientY + e.touches[1].clientY) / 2;
      const dy = midY - lastY;
      accumWheel += dy * 4.5;
      lastY = midY;
    }
    if (!flushScheduled) {
      flushScheduled = true;
      setTimeout(flushMove, 28);
    }
  }, { passive: false });

  pad.addEventListener('touchend', e => {
    e.preventDefault();
    if (e.touches.length === 0) {
      const elapsed = Date.now() - startTs;
      if (!moved && elapsed < 260) {
        haptic();
        api('/api/command', 'POST', { action: 'click', button: maxTouches >= 2 ? 'right' : 'left' });
      }
      maxTouches = 0;
    }
  }, { passive: false });

  (async function init() {
    const params = new URLSearchParams(location.search);
    const pairSecret = params.get('pair');
    if (pairSecret) {
      history.replaceState({}, document.title, '/');
      const res = await api('/api/auth', 'POST', { pairingSecret: pairSecret });
      if (res.ok && res.token) {
        token = res.token;
        sessionStorage.setItem('ig_remote_token', token);
        applyStatus(res.status);
        await refreshShelfFiles();
        showToast('Đã ghép nối thành công!');
        return;
      }
    }
    if (token) {
      const st = await api('/api/status', 'GET');
      if (st.ok) { applyStatus(st.status); await refreshShelfFiles(); return; }
    }
    showAuthView('');
  })();

  setInterval(async () => {
    if (token && !document.hidden) {
      try { const st = await api('/api/status', 'GET'); if (st.ok) applyStatus(st.status); } catch(e){}
    }
  }, 4000);
</script>
</body>
</html>
""";
}
