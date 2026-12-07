namespace Solar.Core.Launch;

/// <summary>
/// 启动流程失败异常，拆分简要摘要、日志尾部与完整日志路径，供 UI 分层展示。
/// 继承 <see cref="InvalidOperationException"/> 以保持与既有调用方和测试的兼容。
/// </summary>
public sealed class LaunchException : InvalidOperationException
{
    public LaunchException(string summary, string? details = null, string? logPath = null)
        : base(BuildMessage(summary, details, logPath))
    {
        Summary = summary;
        Details = string.IsNullOrWhiteSpace(details) ? null : details.Trim();
        LogPath = string.IsNullOrWhiteSpace(logPath) ? null : logPath;
    }

    public string Summary { get; }

    public string? Details { get; }

    public string? LogPath { get; }

    private static string BuildMessage(string summary, string? details, string? logPath)
    {
        var parts = new List<string>(3) { summary };

        if (!string.IsNullOrWhiteSpace(details))
        {
            parts.Add(details.Trim());
        }

        if (!string.IsNullOrWhiteSpace(logPath))
        {
            parts.Add($"完整日志：{logPath}");
        }

        return string.Join('\n', parts);
    }
}
