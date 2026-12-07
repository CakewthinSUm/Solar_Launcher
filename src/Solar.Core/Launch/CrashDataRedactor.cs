using System.Text.RegularExpressions;

namespace Solar.Core.Launch;

/// <summary>对导出与展示的日志文本做敏感信息脱敏（令牌、授权头、用户目录名）。</summary>
public static partial class CrashDataRedactor
{
    public static string Redact(string? text, string? explicitAccessToken = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? "";
        }

        var result = text;

        if (!string.IsNullOrWhiteSpace(explicitAccessToken) && explicitAccessToken.Length >= 8)
        {
            result = result.Replace(explicitAccessToken, "[REDACTED]", StringComparison.Ordinal);
        }

        result = AccessTokenFlagRegex().Replace(result, "--accessToken [REDACTED]");
        result = JsonAccessTokenRegex().Replace(result, "\"--accessToken\", \"[REDACTED]\"");
        result = KeyValueTokenRegex().Replace(result, "$1=[REDACTED]");
        result = SessionIdTokenRegex().Replace(result, "(Session ID is token:[REDACTED])");

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            result = result.Replace(userProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            var forwardSlashProfile = userProfile.Replace('\\', '/');
            if (!string.Equals(forwardSlashProfile, userProfile, StringComparison.Ordinal))
            {
                result = result.Replace(forwardSlashProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            }
        }

        return result;
    }

    [GeneratedRegex(@"--accessToken\s+\S+")]
    private static partial Regex AccessTokenFlagRegex();

    [GeneratedRegex(@"""--accessToken""\s*,\s*""[^""]+""")]
    private static partial Regex JsonAccessTokenRegex();

    [GeneratedRegex(@"(?i)(accessToken|Authorization)\s*[:=]\s*\S+")]
    private static partial Regex KeyValueTokenRegex();

    [GeneratedRegex(@"\(Session ID is token:[^)]+\)")]
    private static partial Regex SessionIdTokenRegex();
}
