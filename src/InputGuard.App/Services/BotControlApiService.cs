using System.Net;
using System.Net.Sockets;
using InputGuard.Core.Configuration;
using InputGuard.Core.Remote;
using InputGuard.Core.Runtime;

namespace InputGuard.App.Services;

/// <summary>
/// Dedicated, standalone HTTP/1.1 Control API for Telegram bots and automation scripts.
/// Completely decoupled from Phone Web Remote (EnableLanRemote) and OS Windows Account auth,
/// allowing instant lock/unlock recovery via Bearer / X-Api-Key token even during OS account lockout (1909).
/// </summary>
public sealed class BotControlApiService : IDisposable
{
    private readonly LockCoordinator _coordinator;
    private readonly BotApiAuthenticator _authenticator = new();
    private readonly object _lifecycleSync = new();
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _boundPort;
    private bool _boundLoopbackOnly = true;
    private string? _lastStartError;

    public BotControlApiService(LockCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    public bool IsRunning => _listener is not null;

    public int BoundPort => _boundPort;

    public bool BoundLoopbackOnly => _boundLoopbackOnly;

    public string? LastStartError => _lastStartError;

    public event Action? StatusChanged;

    public void SyncWithConfig()
    {
        BotApiConfig cfg = _coordinator.CurrentConfig.BotApi;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.ApiToken))
        {
            StopServer();
            return;
        }

        if (IsRunning && _boundPort == cfg.Port && _boundLoopbackOnly == cfg.LoopbackOnly)
        {
            return;
        }

        StartServer(cfg.Port, cfg.LoopbackOnly);
    }

    public bool StartServer(int port, bool loopbackOnly)
    {
        lock (_lifecycleSync)
        {
            StopServerUnsafe();

            try
            {
                IPAddress bindAddr = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
                var listener = new TcpListener(bindAddr, port);
                listener.Start(32);

                _listener = listener;
                _boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                _boundLoopbackOnly = loopbackOnly;
                _lastStartError = null;

                var cts = new CancellationTokenSource();
                _cts = cts;
                _ = AcceptLoopAsync(listener, cts.Token);
            }
            catch (Exception ex)
            {
                _lastStartError = ex.Message;
                _boundPort = 0;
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
                bool loopbackOnly = _coordinator.CurrentConfig.BotApi.LoopbackOnly;
                if (client.Client.RemoteEndPoint is not IPEndPoint remoteEp
                    || !LocalHttpTransport.IsAllowedRemoteAddress(remoteEp.Address, loopbackOnly))
                {
                    return;
                }

                client.ReceiveTimeout = 15_000;
                client.SendTimeout = 15_000;

                using NetworkStream stream = client.GetStream();
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                reqCts.CancelAfter(TimeSpan.FromSeconds(8));

                LocalHttpRequest? req = await LocalHttpTransport.ReadHttpRequestAsync(
                    stream,
                    streamingUploadPath: null,
                    maxStreamingUploadBytes: 0,
                    reqCts.Token);

                if (req is null)
                {
                    return;
                }

                await RouteRequestAsync(stream, req.Value, reqCts.Token);
            }
            catch
            {
                // Drop malformed or timed-out client cleanly
            }
        }
    }

    private async Task RouteRequestAsync(NetworkStream stream, LocalHttpRequest req, CancellationToken token)
    {
        BotApiConfig cfg = _coordinator.CurrentConfig.BotApi;
        if (!cfg.Enabled)
        {
            await LocalHttpTransport.WriteJsonAsync(stream, 403, new
            {
                ok = false,
                message = "Bot Control API đang tắt."
            }, token);
            return;
        }

        if (req.Method == "GET" && req.Path == "/api/bot/health")
        {
            await LocalHttpTransport.WriteJsonAsync(stream, 200, new
            {
                ok = true,
                service = "InputGuard.BotApi"
            }, token);
            return;
        }

        req.Headers.TryGetValue("Authorization", out string? authHeader);
        req.Headers.TryGetValue("X-Api-Key", out string? apiKeyHeader);

        BotApiAuthResult auth = _authenticator.ValidateRequest(
            cfg.Enabled,
            cfg.ApiToken,
            authHeader,
            apiKeyHeader);

        if (auth.Status != BotApiAuthStatus.Authorized)
        {
            int statusCode = auth.Status switch
            {
                BotApiAuthStatus.Disabled => 403,
                BotApiAuthStatus.RateLimited => 429,
                _ => 401
            };

            await LocalHttpTransport.WriteJsonAsync(stream, statusCode, new
            {
                ok = false,
                unauthorized = auth.Status == BotApiAuthStatus.Unauthorized,
                retryAfterSeconds = auth.RetryAfterSeconds,
                message = auth.ErrorMessage
            }, token);
            return;
        }

        if (req.Method == "GET" && req.Path == "/api/bot/status")
        {
            await LocalHttpTransport.WriteJsonAsync(stream, 200, new
            {
                ok = true,
                isLocked = _coordinator.IsLocked,
                phase = _coordinator.Phase.ToString(),
                machineName = Environment.MachineName,
                uptimeSeconds = (long)(DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds
            }, token);
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        if (req.Method == "POST" && req.Path == "/api/bot/lock")
        {
            OperationResult res = dispatcher is not null
                ? await await dispatcher.InvokeAsync(() => _coordinator.EngageLockAsync(token))
                : await _coordinator.EngageLockAsync(token);

            await LocalHttpTransport.WriteJsonAsync(stream, res.Success ? 200 : 400, new
            {
                ok = res.Success,
                isLocked = _coordinator.IsLocked,
                phase = _coordinator.Phase.ToString(),
                message = res.Message
            }, token);
            return;
        }

        if (req.Method == "POST" && req.Path == "/api/bot/unlock")
        {
            OperationResult res = dispatcher is not null
                ? await await dispatcher.InvokeAsync(() => _coordinator.UnlockFromBotApiAsync(token))
                : await _coordinator.UnlockFromBotApiAsync(token);

            await LocalHttpTransport.WriteJsonAsync(stream, res.Success ? 200 : 400, new
            {
                ok = res.Success,
                isLocked = _coordinator.IsLocked,
                phase = _coordinator.Phase.ToString(),
                message = res.Message
            }, token);
            return;
        }

        if (req.Path is "/api/bot/lock" or "/api/bot/unlock" or "/api/bot/status" or "/api/bot/health")
        {
            await LocalHttpTransport.WriteJsonAsync(stream, 405, new
            {
                ok = false,
                message = $"Phương thức {req.Method} không được hỗ trợ cho {req.Path}."
            }, token);
            return;
        }

        await LocalHttpTransport.WriteJsonAsync(stream, 404, new
        {
            ok = false,
            message = "Endpoint Bot API không tồn tại."
        }, token);
    }

    public void Dispose()
    {
        StopServer();
    }
}
