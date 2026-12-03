using System.Security.Cryptography;
using System.Text;

namespace Solar.Core.Security;

/// <summary>
/// 基于 Windows DPAPI（<see cref="DataProtectionScope.CurrentUser"/>）的本地敏感数据加解密工具。
/// <para>
/// 密文与当前 Windows 登录用户绑定：同一用户在同一台机器上可无缝解密，
/// 其它用户或拷到别的机器都无法还原明文。非 Windows 平台（如 Linux CI 跑 Core 单测）退回透传。
/// </para>
/// </summary>
public static class DataProtection
{
    private const string StringPrefix = "dpapi:";
    private static readonly byte[] Entropy = "SolarLauncher.DPAPI.v1"u8.ToArray();

    /// <summary>使用当前 Windows 用户的 DPAPI 加密字节数组。</summary>
    public static byte[] ProtectBytes(byte[] plain)
    {
        if (!OperatingSystem.IsWindows())
        {
            return plain;
        }

        return ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
    }

    /// <summary>解密由 <see cref="ProtectBytes"/> 加密的字节数组。</summary>
    public static byte[] UnprotectBytes(byte[] cipher)
    {
        if (!OperatingSystem.IsWindows())
        {
            return cipher;
        }

        return ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
    }

    /// <summary>
    /// 加密敏感字符串（如 CurseForge API Key），返回带 <c>dpapi:</c> 前缀的 Base64 文本。
    /// 空白字符串保持原样，避免把空配置写成密文。
    /// </summary>
    public static string? ProtectString(string? plain)
    {
        if (string.IsNullOrWhiteSpace(plain))
        {
            return plain;
        }

        if (plain.StartsWith(StringPrefix, StringComparison.Ordinal))
        {
            return plain;
        }

        if (!OperatingSystem.IsWindows())
        {
            return plain;
        }

        var protectedBytes = ProtectBytes(Encoding.UTF8.GetBytes(plain));
        return StringPrefix + Convert.ToBase64String(protectedBytes);
    }

    /// <summary>
    /// 解密敏感字符串：带 <c>dpapi:</c> 前缀则解密，否则按旧版明文原样返回（向后兼容）。
    /// 若密文损坏或换机无法解密，返回 null 而不是让配置加载崩溃。
    /// </summary>
    public static string? UnprotectString(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(StringPrefix, StringComparison.Ordinal))
        {
            return stored;
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var cipher = Convert.FromBase64String(stored[StringPrefix.Length..]);
            var plain = UnprotectBytes(cipher);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }
}
