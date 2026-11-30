using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace InputGuard.App.Services;

internal readonly record struct LocalHttpRequest(
    string Method,
    string Path,
    Dictionary<string, string> Query,
    Dictionary<string, string> Headers,
    string Body,
    long RawContentLength,
    byte[] InitialBodyChunk);

/// <summary>
/// Shared lightweight HTTP/1.1 transport primitives for local loopback/LAN endpoints
/// (Phone Web Remote and Bot Control API).
/// </summary>
internal static class LocalHttpTransport
{
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static bool IsAllowedRemoteAddress(IPAddress address, bool loopbackOnly = false)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (loopbackOnly)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsPrivateOrLoopbackIpv4(address.GetAddressBytes());
        }

        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal;
    }

    public static async Task<LocalHttpRequest?> ReadHttpRequestAsync(
        NetworkStream stream,
        string? streamingUploadPath,
        long maxStreamingUploadBytes,
        CancellationToken token)
    {
        byte[] buf = new byte[24_576];
        int totalRead = 0;
        int headerEnd = -1;

        while (totalRead < 8_192)
        {
            int n = await stream.ReadAsync(buf.AsMemory(totalRead, 8_192 - totalRead), token);
            if (n <= 0)
            {
                return null;
            }

            totalRead += n;
            headerEnd = buf.AsSpan(0, totalRead).IndexOf("\r\n\r\n"u8);
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return null;
        }

        string headerText = Encoding.ASCII.GetString(buf, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        string[] requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
        {
            return null;
        }

        string rawTarget = requestLine[1];
        int qIdx = rawTarget.IndexOf('?');
        string cleanPath = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        var query = ParseQueryString(qIdx >= 0 && qIdx + 1 < rawTarget.Length ? rawTarget[(qIdx + 1)..] : string.Empty);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        long contentLen = 0;
        if (headers.TryGetValue("Content-Length", out string? clRaw))
        {
            if (!long.TryParse(clRaw, out contentLen) || contentLen < 0)
            {
                return null;
            }
        }

        int bodyStart = headerEnd + 4;
        int alreadyHaveBody = Math.Max(0, totalRead - bodyStart);

        if (!string.IsNullOrEmpty(streamingUploadPath)
            && string.Equals(cleanPath, streamingUploadPath, StringComparison.OrdinalIgnoreCase))
        {
            if (contentLen > maxStreamingUploadBytes)
            {
                return null;
            }

            byte[] initialChunk = alreadyHaveBody > 0
                ? buf.AsSpan(bodyStart, (int)Math.Min(alreadyHaveBody, contentLen)).ToArray()
                : Array.Empty<byte>();

            return new LocalHttpRequest(
                requestLine[0].ToUpperInvariant(),
                cleanPath,
                query,
                headers,
                string.Empty,
                contentLen,
                initialChunk);
        }

        if (contentLen > 16_384)
        {
            return null;
        }

        int smallLen = (int)contentLen;
        while (alreadyHaveBody < smallLen)
        {
            int n = await stream.ReadAsync(buf.AsMemory(bodyStart + alreadyHaveBody, smallLen - alreadyHaveBody), token);
            if (n <= 0)
            {
                break;
            }

            alreadyHaveBody += n;
        }

        string body = smallLen > 0
            ? Encoding.UTF8.GetString(buf, bodyStart, Math.Min(smallLen, alreadyHaveBody))
            : string.Empty;

        return new LocalHttpRequest(
            requestLine[0].ToUpperInvariant(),
            cleanPath,
            query,
            headers,
            body,
            contentLen,
            Array.Empty<byte>());
    }

    public static Task WriteJsonAsync(NetworkStream stream, int statusCode, object payload, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
        return WriteResponseAsync(stream, statusCode, "application/json; charset=utf-8", body, token);
    }

    public static Task WriteHtmlAsync(NetworkStream stream, string html, CancellationToken token)
    {
        byte[] body = Encoding.UTF8.GetBytes(html);
        return WriteResponseAsync(stream, 200, "text/html; charset=utf-8", body, token);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string contentType,
        byte[] body,
        CancellationToken token)
    {
        string statusText = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            409 => "Conflict",
            429 => "Too Many Requests",
            _ => "Error"
        };

        string header =
            $"HTTP/1.1 {statusCode} {statusText}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, token);
        await stream.WriteAsync(body, token);
    }

    private static Dictionary<string, string> ParseQueryString(string rawQuery)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(rawQuery))
        {
            return dict;
        }

        foreach (string part in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                string k = Uri.UnescapeDataString(part[..eq]);
                string v = Uri.UnescapeDataString(part[(eq + 1)..]);
                dict[k] = v;
            }
        }

        return dict;
    }

    private static bool IsPrivateOrLoopbackIpv4(byte[] b)
    {
        if (b.Length != 4)
        {
            return false;
        }

        // 127.0.0.0/8, 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16
        return b[0] == 127
            || b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }
}
