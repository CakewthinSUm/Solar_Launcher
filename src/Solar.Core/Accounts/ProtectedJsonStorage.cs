using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Solar.Core.Security;
using XboxAuthNet.Game.Accounts.JsonStorage;

namespace Solar.Core.Accounts;

/// <summary>
/// 供 <see cref="XboxAuthNet.Game.Accounts.JsonXboxGameAccountManager"/> 使用的 DPAPI 加密 JSON 存储。
/// <para>
/// 写入时将整份 Xbox / XSTS / Minecraft 会话 JSON 经 Windows DPAPI 加密后原子落盘（带魔数头），
/// 读取时自动兼容旧版明文 <c>msa-accounts.json</c>——老用户无需重新登录，下次刷新保存即自动升级为密文。
/// </para>
/// </summary>
internal sealed class ProtectedJsonStorage(string filePath, ILogger? logger = null) : IJsonStorage
{
    private static readonly byte[] MagicHeader = "SOLAR_DPAPI\0"u8.ToArray();

    public JsonNode? ReadAsJsonNode()
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            var raw = File.ReadAllBytes(filePath);
            if (raw.Length == 0)
            {
                return null;
            }

            byte[] jsonBytes;
            if (HasMagicHeader(raw))
            {
                var cipher = raw.AsSpan(MagicHeader.Length).ToArray();
                jsonBytes = DataProtection.UnprotectBytes(cipher);
            }
            else
            {
                // 向后兼容旧版明文 msa-accounts.json
                jsonBytes = raw;
            }

            return JsonNode.Parse(jsonBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            logger?.LogWarning(ex, "读取加密账户会话文件失败，按空缓存处理: {Path}", filePath);
            return null;
        }
    }

    public void Write(JsonNode? node, JsonSerializerOptions? options)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var jsonText = node is null ? "{}" : node.ToJsonString(options);
        var plainBytes = Encoding.UTF8.GetBytes(jsonText);
        var protectedBytes = DataProtection.ProtectBytes(plainBytes);

        var payload = new byte[MagicHeader.Length + protectedBytes.Length];
        Buffer.BlockCopy(MagicHeader, 0, payload, 0, MagicHeader.Length);
        Buffer.BlockCopy(protectedBytes, 0, payload, MagicHeader.Length, protectedBytes.Length);

        var temp = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, payload);
            File.Move(temp, filePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    internal static bool IsProtectedPayload(byte[] raw) => HasMagicHeader(raw);

    private static bool HasMagicHeader(byte[] raw) =>
        raw.Length > MagicHeader.Length && raw.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader);
}
