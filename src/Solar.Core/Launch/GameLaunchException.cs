namespace Solar.Core.Launch;

/// <summary>启动阶段失败异常，附带结构化崩溃诊断、简要摘要与日志路径。</summary>
public sealed class GameLaunchException : InvalidOperationException
{
    public GameLaunchException(
        string summary,
        string? details,
        CrashAnalysisResult? crashAnalysis,
        string? logPath = null,
        Exception? innerException = null)
        : base(BuildMessage(summary, details, logPath), innerException)
    {
        Summary = summary;
        Details = string.IsNullOrWhiteSpace(details) ? null : details.Trim();
        CrashAnalysis = crashAnalysis;
        LogPath = string.IsNullOrWhiteSpace(logPath) ? null : logPath;
    }

    public string Summary { get; }

    public string? Details { get; }

    public CrashAnalysisResult? CrashAnalysis { get; }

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
