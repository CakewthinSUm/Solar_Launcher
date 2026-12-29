using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Solar.Core.Settings;
using Solar.Mcp.Protocol;

namespace Solar.Mcp.Server;

public sealed record McpServerStatus(
    bool IsRunning,
    int Port,
    string EndpointUrl,
    string? LastError);

/// <summary>
/// 内嵌本地 MCP Streamable HTTP 服务端（仅绑定 <c>127.0.0.1</c>）。
/// <para>
/// 安全防线：
/// <list type="bullet">
/// <item>严格仅监听本机回环 <c>http://127.0.0.1:&lt;port&gt;/</c>；</item>
/// <item>校验 <c>Host</c> 与 <c>Origin</c> 头，防御浏览器 DNS Rebinding 与跨站 CSRF；</item>
/// <item>强制校验随机密钥 <c>Authorization: Bearer &lt;token&gt;</c>（常量时间比对）。</item>
/// </list>
/// </para>
/// </summary>
public sealed class McpHttpServer(
    McpServerEngine engine,
    ISettingsService settings,
    ILogger<McpHttpServer> logger) : IDisposable
{
    private const int MaxBodyBytes = 4 * 1024 * 1024;

    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _activePort;
    private string? _lastError;

    public event EventHandler<McpServerStatus>? StatusChanged;

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _listener is { IsListening: true };
            }
        }
    }

    public McpServerStatus GetStatus()
    {
        lock (_lifecycleLock)
        {
            var running = _listener is { IsListening: true };
            var port = running ? _activePort : Math.Clamp(settings.Current.McpPort, 1024, 65535);
            return new McpServerStatus(running, port, McpTokenGenerator.BuildEndpointUrl(port), _lastError);
        }
    }

    public void Start(int? portOverride = null)
    {
        var port = Math.Clamp(portOverride ?? settings.Current.McpPort, 1024, 65535);

        lock (_lifecycleLock)
        {
            if (_listener is { IsListening: true } && _activePort == port)
            {
                return;
            }

            StopLocked();

            if (string.IsNullOrWhiteSpace(settings.Current.McpAuthToken))
            {
                _lastError = "未配置 MCP 随机鉴权密钥，已拒绝启动。";
                RaiseStatusChanged(GetStatusUnsafe());
                throw new InvalidOperationException(_lastError);
            }

            var listener = new HttpListener();
            var prefix = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(prefix);

            try
            {
                listener.Start();
            }
            catch (Exception ex)
            {
                listener.Close();
                _lastError = $"无法监听端口 {port}（可能已被其他程序占用）：{ex.Message}";
                logger.LogError(ex, "启动 MCP HTTP 服务失败: {Prefix}", prefix);
                RaiseStatusChanged(GetStatusUnsafe());
                throw new InvalidOperationException(_lastError, ex);
            }

            _listener = listener;
            _activePort = port;
            _lastError = null;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, ct), ct);
            logger.LogInformation("Solar Launcher MCP 服务已启动: {Url}", McpTokenGenerator.BuildEndpointUrl(port));
        }

        RaiseStatusChanged(GetStatus());
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopLocked();
        }

        RaiseStatusChanged(GetStatus());
    }

    /// <summary>按当前 <see cref="ISettingsService"/> 状态同步启停或切换端口。</summary>
    public void SyncWithSettings()
    {
        if (settings.Current.McpEnabled)
        {
            Start(settings.Current.McpPort);
        }
        else
        {
            Stop();
        }
    }

    private void StopLocked()
    {
        var cts = _cts;
        var listener = _listener;
        _cts = null;
        _listener = null;
        _acceptLoop = null;
        _sessions.Clear();

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }

            cts.Dispose();
        }

        if (listener is not null)
        {
            try
            {
                listener.Stop();
                listener.Close();
            }
            catch
            {
            }

            logger.LogInformation("Solar Launcher MCP 服务已停止");
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "MCP HTTP 监听异常");
                if (!listener.IsListening)
                {
                    break;
                }

                continue;
            }

            _ = Task.Run(() => HandleContextSafeAsync(context, ct), ct);
        }
    }

    private async Task HandleContextSafeAsync(HttpListenerContext context, CancellationToken ct)
    {
        try
        {
            await HandleContextAsync(context, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "处理 MCP HTTP 请求时发生未捕获异常");
            try
            {
                await WriteJsonAsync(
                    context.Response,
                    500,
                    JsonRpcResponse.Fail(null, JsonRpcErrorCodes.InternalError, "内部服务器错误。"),
                    ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch
            {
            }
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context, CancellationToken ct)
    {
        var req = context.Request;
        var resp = context.Response;

        if (!IsAllowedHost(req.UserHostName))
        {
            await WritePlainAsync(resp, 403, "Forbidden: invalid Host header", ct).ConfigureAwait(false);
            return;
        }

        var origin = req.Headers["Origin"];
        if (!IsAllowedOrigin(origin))
        {
            await WritePlainAsync(resp, 403, "Forbidden: cross-origin requests are not allowed", ct).ConfigureAwait(false);
            return;
        }

        var path = req.Url?.AbsolutePath ?? "/";
        if (!string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, "/mcp/", StringComparison.OrdinalIgnoreCase))
        {
            await WritePlainAsync(resp, 404, "Not Found (use /mcp)", ct).ConfigureAwait(false);
            return;
        }

        var authHeader = req.Headers["Authorization"];
        if (!McpTokenGenerator.VerifyBearerToken(authHeader, settings.Current.McpAuthToken))
        {
            resp.Headers["WWW-Authenticate"] = "Bearer realm=\"solar-launcher-mcp\"";
            await WriteJsonAsync(
                resp,
                401,
                new { error = "unauthorized", message = "无效或缺失 Bearer 鉴权密钥。" },
                ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(req.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            var sid = req.Headers["Mcp-Session-Id"];
            if (!string.IsNullOrWhiteSpace(sid))
            {
                _sessions.TryRemove(sid, out _);
            }

            resp.StatusCode = 204;
            return;
        }

        if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            resp.Headers["Allow"] = "POST, DELETE";
            await WritePlainAsync(resp, 405, "Method Not Allowed: use POST /mcp for JSON-RPC requests", ct)
                .ConfigureAwait(false);
            return;
        }

        if (!string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            resp.Headers["Allow"] = "POST, DELETE";
            await WritePlainAsync(resp, 405, "Method Not Allowed", ct).ConfigureAwait(false);
            return;
        }

        var body = await ReadBoundedBodyAsync(req, ct).ConfigureAwait(false);
        if (body is null)
        {
            await WriteJsonAsync(
                resp,
                413,
                JsonRpcResponse.Fail(null, JsonRpcErrorCodes.InvalidRequest, "请求体超过 4 MB 上限。"),
                ct).ConfigureAwait(false);
            return;
        }

        if (!McpServerEngine.TryParseRequestPayload(body, out var rpcRequests, out var isBatch, out var parseError))
        {
            await WriteJsonAsync(
                resp,
                400,
                JsonRpcResponse.Fail(null, JsonRpcErrorCodes.ParseError, parseError ?? "JSON 解析失败。"),
                ct).ConfigureAwait(false);
            return;
        }

        var sessionId = req.Headers["Mcp-Session-Id"];
        var isInitialize = rpcRequests.Any(r => string.Equals(r.Method, "initialize", StringComparison.Ordinal));
        if (isInitialize)
        {
            sessionId = Guid.NewGuid().ToString("N");
            _sessions[sessionId] = DateTimeOffset.UtcNow;
        }
        else if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _sessions[sessionId] = DateTimeOffset.UtcNow;
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            resp.Headers["Mcp-Session-Id"] = sessionId;
        }

        var responses = new List<JsonRpcResponse>();
        foreach (var rpc in rpcRequests)
        {
            var result = await engine.HandleAsync(rpc, ct).ConfigureAwait(false);
            if (result is not null)
            {
                responses.Add(result);
            }
        }

        if (responses.Count == 0)
        {
            resp.StatusCode = 202;
            return;
        }

        if (isBatch)
        {
            await WriteJsonAsync(resp, 200, responses, ct).ConfigureAwait(false);
        }
        else
        {
            await WriteJsonAsync(resp, 200, responses[0], ct).ConfigureAwait(false);
        }
    }

    internal static bool IsAllowedHost(string? hostHeader)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        var host = hostHeader.Trim();
        var colon = host.LastIndexOf(':');
        if (colon > 0 && !host.StartsWith('['))
        {
            host = host[..colon];
        }

        return host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || host.Equals("[::1]", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }

        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback;
    }

    private static async Task<string?> ReadBoundedBodyAsync(HttpListenerRequest req, CancellationToken ct)
    {
        if (req.ContentLength64 > MaxBodyBytes)
        {
            return null;
        }

        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await req.InputStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > MaxBodyBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task WriteJsonAsync(
        HttpListenerResponse resp,
        int statusCode,
        object payload,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, McpJson.Options);
        var bytes = Encoding.UTF8.GetBytes(json);
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static async Task WritePlainAsync(
        HttpListenerResponse resp,
        int statusCode,
        string text,
        CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        resp.StatusCode = statusCode;
        resp.ContentType = "text/plain; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private McpServerStatus GetStatusUnsafe()
    {
        var running = _listener is { IsListening: true };
        var port = running ? _activePort : Math.Clamp(settings.Current.McpPort, 1024, 65535);
        return new McpServerStatus(running, port, McpTokenGenerator.BuildEndpointUrl(port), _lastError);
    }

    private void RaiseStatusChanged(McpServerStatus status) => StatusChanged?.Invoke(this, status);

    public void Dispose() => Stop();
}
