namespace Solar.Core.Launch;

public enum GameLogSource
{
    StandardOutput,
    StandardError,
}

public enum GameLogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
    Fatal = 4,
}

/// <summary>单行游戏进程输出日志。</summary>
public sealed record GameLogEntry(
    DateTimeOffset Timestamp,
    GameLogLevel Level,
    GameLogSource Source,
    string Text);

/// <summary>从原始游戏输出中识别日志级别。</summary>
public static class GameLogParser
{
    public static GameLogLevel DetectLevel(string line, GameLogSource source)
    {
        if (string.IsNullOrEmpty(line))
        {
            return source == GameLogSource.StandardError ? GameLogLevel.Warn : GameLogLevel.Info;
        }

        if (line.Contains("/FATAL]", StringComparison.Ordinal)
            || line.Contains("[FATAL]", StringComparison.Ordinal))
        {
            return GameLogLevel.Fatal;
        }

        if (line.Contains("/ERROR]", StringComparison.Ordinal)
            || line.Contains("[ERROR]", StringComparison.Ordinal)
            || line.Contains("[STDERR]", StringComparison.Ordinal))
        {
            return GameLogLevel.Error;
        }

        if (line.Contains("/WARN]", StringComparison.Ordinal)
            || line.Contains("[WARN]", StringComparison.Ordinal))
        {
            return GameLogLevel.Warn;
        }

        if (line.Contains("/DEBUG]", StringComparison.Ordinal)
            || line.Contains("[DEBUG]", StringComparison.Ordinal)
            || line.Contains("/TRACE]", StringComparison.Ordinal)
            || line.Contains("[TRACE]", StringComparison.Ordinal))
        {
            return GameLogLevel.Debug;
        }

        if (line.Contains("/INFO]", StringComparison.Ordinal)
            || line.Contains("[INFO]", StringComparison.Ordinal))
        {
            return GameLogLevel.Info;
        }

        if (line.Contains("# A fatal error has been detected", StringComparison.Ordinal))
        {
            return GameLogLevel.Fatal;
        }

        if (line.StartsWith("Exception in thread", StringComparison.Ordinal)
            || line.StartsWith("Caused by:", StringComparison.Ordinal)
            || line.StartsWith("Error:", StringComparison.Ordinal)
            || line.Contains("OutOfMemoryError", StringComparison.Ordinal)
            || line.Contains("UnsupportedClassVersionError", StringComparison.Ordinal))
        {
            return GameLogLevel.Error;
        }

        return source == GameLogSource.StandardError ? GameLogLevel.Warn : GameLogLevel.Info;
    }
}
