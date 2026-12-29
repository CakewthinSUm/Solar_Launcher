using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Solar.Mcp.Protocol;

public static class McpJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static readonly JsonSerializerOptions PrettyOptions = new(Options)
    {
        WriteIndented = true,
    };

    public static string SerializeResult(object value) =>
        JsonSerializer.Serialize(value, PrettyOptions);
}

public sealed record JsonRpcRequest
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    [JsonPropertyName("id")]
    public JsonNode? Id { get; init; }

    [JsonPropertyName("method")]
    public string Method { get; init; } = "";

    [JsonPropertyName("params")]
    public JsonObject? Params { get; init; }

    [JsonIgnore]
    public bool IsNotification => Id is null;
}

public sealed record JsonRpcResponse
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    [JsonPropertyName("id")]
    public JsonNode? Id { get; init; }

    [JsonPropertyName("result")]
    public object? Result { get; init; }

    [JsonPropertyName("error")]
    public JsonRpcError? Error { get; init; }

    public static JsonRpcResponse Ok(JsonNode? id, object result) => new()
    {
        Id = id?.DeepClone(),
        Result = result,
    };

    public static JsonRpcResponse Fail(JsonNode? id, int code, string message, object? data = null) => new()
    {
        Id = id?.DeepClone(),
        Error = new JsonRpcError(code, message, data),
    };
}

public sealed record JsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data")] object? Data = null);

public static class JsonRpcErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
}

public sealed record McpToolDefinition
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("inputSchema")]
    public required JsonObject InputSchema { get; init; }

    [JsonPropertyName("annotations")]
    public McpToolAnnotations? Annotations { get; init; }
}

public sealed record McpToolAnnotations
{
    [JsonPropertyName("readOnlyHint")]
    public bool? ReadOnlyHint { get; init; }

    [JsonPropertyName("destructiveHint")]
    public bool? DestructiveHint { get; init; }

    [JsonPropertyName("idempotentHint")]
    public bool? IdempotentHint { get; init; }

    [JsonPropertyName("openWorldHint")]
    public bool? OpenWorldHint { get; init; }
}

public sealed record McpContentBlock(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text);

public sealed record McpToolCallResult
{
    [JsonPropertyName("content")]
    public required IReadOnlyList<McpContentBlock> Content { get; init; }

    [JsonPropertyName("isError")]
    public bool? IsError { get; init; }

    public static McpToolCallResult SuccessText(string text) => new()
    {
        Content = [new McpContentBlock("text", text)],
    };

    public static McpToolCallResult SuccessJson(object payload) => new()
    {
        Content = [new McpContentBlock("text", McpJson.SerializeResult(payload))],
    };

    public static McpToolCallResult Error(string message) => new()
    {
        Content = [new McpContentBlock("text", message)],
        IsError = true,
    };
}

public sealed record McpResourceDefinition
{
    [JsonPropertyName("uri")]
    public required string Uri { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; init; }
}

public sealed record McpResourceTemplateDefinition
{
    [JsonPropertyName("uriTemplate")]
    public required string UriTemplate { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; init; }
}

public sealed record McpResourceContent
{
    [JsonPropertyName("uri")]
    public required string Uri { get; init; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; init; }

    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

public sealed record McpPromptArgument
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("required")]
    public bool Required { get; init; }
}

public sealed record McpPromptDefinition
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("arguments")]
    public IReadOnlyList<McpPromptArgument>? Arguments { get; init; }
}

public sealed record McpPromptMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] McpContentBlock Content);

public sealed record McpPromptResult(
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("messages")] IReadOnlyList<McpPromptMessage> Messages);
