using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Solar.Mcp.Server;

/// <summary>生成与脱敏展示 MCP Bearer Token，并拼装常用客户端的配置 JSON。</summary>
public static class McpTokenGenerator
{
    public const int DefaultPort = 27182;

    /// <summary>生成 32 字节（43 字符 URL-safe Base64）的高熵随机令牌。</summary>
    public static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>界面展示用脱敏令牌，仅保留前 6 位与后 4 位。</summary>
    public static string MaskToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "未生成";
        }

        var trimmed = token.Trim();
        if (trimmed.Length <= 12)
        {
            return new string('•', trimmed.Length);
        }

        return $"{trimmed[..6]}••••••••{trimmed[^4..]}";
    }

    /// <summary>常量时间校验 Bearer Token，防止时序侧信道泄露。</summary>
    public static bool VerifyBearerToken(string? authorizationHeader, string? expectedToken)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader) || string.IsNullOrWhiteSpace(expectedToken))
        {
            return false;
        }

        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var provided = authorizationHeader[prefix.Length..].Trim();
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedToken.Trim());
        return providedBytes.Length == expectedBytes.Length
               && CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    public static string BuildEndpointUrl(int port) =>
        $"http://127.0.0.1:{Math.Clamp(port, 1024, 65535)}/mcp";

    /// <summary>生成可直接粘贴到 Cursor / Windsurf / Antigravity / Claude Code 等客户端的 MCP JSON 配置。</summary>
    public static string BuildClientConfigJson(int port, string token)
    {
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["solar-launcher"] = new
                {
                    type = "streamable-http",
                    url = BuildEndpointUrl(port),
                    headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = $"Bearer {token}",
                    },
                },
            },
        };

        return JsonSerializer.Serialize(config, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}
