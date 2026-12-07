namespace Solar.Core.Launch;

/// <summary>启动阶段失败异常，附带结构化崩溃诊断与日志路径。</summary>
public sealed class GameLaunchException(
    string message,
    CrashAnalysisResult? crashAnalysis,
    string? logPath = null,
    Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
    public CrashAnalysisResult? CrashAnalysis { get; } = crashAnalysis;

    public string? LogPath { get; } = logPath;
}
