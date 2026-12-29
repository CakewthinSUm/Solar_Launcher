using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Solar.Mcp.Prompts;
using Solar.Mcp.Resources;
using Solar.Mcp.Tools;

namespace Solar.Mcp.Protocol;

/// <summary>
/// MCP JSON-RPC 2.0 协议引擎（支持 2025-03-26 / 2025-06-18 / 2024-11-05）。
/// 纯内存无传输层依赖，便于单测直接验证所有协议交互。
/// </summary>
public sealed class McpServerEngine(
    McpToolCatalog tools,
    McpResourceProvider resources,
    McpPromptProvider prompts,
    ILogger<McpServerEngine> logger)
{
    public const string DefaultProtocolVersion = "2025-03-26";

    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2025-06-18",
        "2025-03-26",
        "2024-11-05",
    };

    private static readonly string ServerVersion =
        typeof(McpServerEngine).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            ?.Split('+')[0]
        ?? "0.3.1";

    public async Task<JsonRpcResponse?> HandleAsync(JsonRpcRequest request, CancellationToken ct = default)
    {
        if (!string.Equals(request.JsonRpc, "2.0", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(request.Method))
        {
            return request.IsNotification
                ? null
                : JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InvalidRequest, "无效的 JSON-RPC 2.0 请求。");
        }

        // 所有 notifications/* 按规范不返回响应体（HTTP 返回 202 Accepted）
        if (request.IsNotification || request.Method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return request.Method switch
            {
                "initialize" => HandleInitialize(request),
                "ping" => JsonRpcResponse.Ok(request.Id, new { }),
                "tools/list" => JsonRpcResponse.Ok(request.Id, new { tools = tools.ListDefinitions() }),
                "tools/call" => await HandleToolCallAsync(request, ct).ConfigureAwait(false),
                "resources/list" => JsonRpcResponse.Ok(request.Id, new { resources = resources.ListResources() }),
                "resources/templates/list" => JsonRpcResponse.Ok(
                    request.Id,
                    new { resourceTemplates = resources.ListResourceTemplates() }),
                "resources/read" => await HandleResourceReadAsync(request, ct).ConfigureAwait(false),
                "prompts/list" => JsonRpcResponse.Ok(request.Id, new { prompts = prompts.ListPrompts() }),
                "prompts/get" => await HandlePromptGetAsync(request, ct).ConfigureAwait(false),
                _ => JsonRpcResponse.Fail(
                    request.Id,
                    JsonRpcErrorCodes.MethodNotFound,
                    $"不支持的 MCP 方法：{request.Method}"),
            };
        }
        catch (ArgumentException ex)
        {
            return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InvalidParams, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "处理 MCP 请求失败: {Method}", request.Method);
            return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InternalError, ex.Message);
        }
    }

    private static JsonRpcResponse HandleInitialize(JsonRpcRequest request)
    {
        var requestedVersion = request.Params?["protocolVersion"]?.GetValue<string>();
        var negotiated = !string.IsNullOrWhiteSpace(requestedVersion)
                         && SupportedProtocolVersions.Contains(requestedVersion)
            ? requestedVersion
            : DefaultProtocolVersion;

        return JsonRpcResponse.Ok(request.Id, new
        {
            protocolVersion = negotiated,
            capabilities = new
            {
                tools = new { listChanged = false },
                resources = new { subscribe = false, listChanged = false },
                prompts = new { listChanged = false },
            },
            serverInfo = new
            {
                name = "solar-launcher",
                title = "Solar Launcher MCP",
                version = ServerVersion,
            },
            instructions = "Solar Launcher 内置 MCP 服务：用于排查 Minecraft 崩溃、管理与下载 Mod/游戏版本/整合包、读取实时日志及安全修改配置文件。"
                           + "修改游戏配置前会自动备份；高危删除操作受启动器权限档位限制。",
        });
    }

    private async Task<JsonRpcResponse> HandleToolCallAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var name = request.Params?["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name))
        {
            return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InvalidParams, "缺少 tools/call 参数：name");
        }

        var args = request.Params?["arguments"] as JsonObject;
        var result = await tools.InvokeAsync(name, args, ct).ConfigureAwait(false);
        return JsonRpcResponse.Ok(request.Id, result);
    }

    private async Task<JsonRpcResponse> HandleResourceReadAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var uri = request.Params?["uri"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(uri))
        {
            return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InvalidParams, "缺少 resources/read 参数：uri");
        }

        var content = await resources.ReadResourceAsync(uri, ct).ConfigureAwait(false);
        if (content is null)
        {
            return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InvalidParams, $"找不到资源：{uri}");
        }

        return JsonRpcResponse.Ok(request.Id, new { contents = new[] { content } });
    }

    private async Task<JsonRpcResponse> HandlePromptGetAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var name = request.Params?["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name))
        {
            return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InvalidParams, "缺少 prompts/get 参数：name");
        }

        var args = request.Params?["arguments"] as JsonObject;
        var prompt = await prompts.GetPromptAsync(name, args, ct).ConfigureAwait(false);
        if (prompt is null)
        {
            return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InvalidParams, $"找不到 Prompt：{name}");
        }

        return JsonRpcResponse.Ok(request.Id, prompt);
    }

    public static bool TryParseRequestPayload(
        string json,
        out List<JsonRpcRequest> requests,
        out bool isBatch,
        out string? error)
    {
        requests = [];
        isBatch = false;
        error = null;

        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonObject singleObj)
            {
                var req = singleObj.Deserialize<JsonRpcRequest>(McpJson.Options);
                if (req is null)
                {
                    error = "无法解析 JSON-RPC 请求。";
                    return false;
                }

                requests.Add(req);
                return true;
            }

            if (node is JsonArray array)
            {
                if (array.Count == 0)
                {
                    error = "JSON-RPC 批量请求不能为空数组。";
                    return false;
                }

                isBatch = true;
                foreach (var item in array)
                {
                    var req = item.Deserialize<JsonRpcRequest>(McpJson.Options);
                    if (req is null)
                    {
                        error = "批量请求包含无效条目。";
                        return false;
                    }

                    requests.Add(req);
                }

                return true;
            }

            error = "请求体必须是 JSON 对象或数组。";
            return false;
        }
        catch (JsonException ex)
        {
            error = $"JSON 解析错误：{ex.Message}";
            return false;
        }
    }
}
