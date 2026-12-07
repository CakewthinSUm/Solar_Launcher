using System.Text;

namespace Solar.Core.Launch;

public enum CrashCauseKind
{
    Unknown,
    OutOfMemory,
    JavaVersionMismatch,
    JvmArgumentsInvalid,
    ModDependencyOrConflict,
    ModMixinFailure,
    ModLoadingFailure,
    GraphicsDriverOrOpenGl,
    JvmNativeCrash,
    CorruptedFileOrConfig,
    LaunchTimeout,
}

/// <summary>结构化的游戏崩溃诊断结论。</summary>
public sealed record CrashAnalysisResult
{
    public CrashCauseKind Kind { get; init; } = CrashCauseKind.Unknown;

    public string Title { get; init; } = "";

    public string Summary { get; init; } = "";

    public IReadOnlyList<string> Suggestions { get; init; } = [];

    public IReadOnlyList<string> SuspectedMods { get; init; } = [];

    public string VersionId { get; init; } = "";

    public string VersionName { get; init; } = "";

    public string MinecraftVersion { get; init; } = "";

    public string LoaderDisplay { get; init; } = "";

    public int? ExitCode { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public TimeSpan RunDuration { get; init; }

    public bool OccurredDuringStartup { get; init; }

    public string LauncherLogPath { get; init; } = "";

    public string? CrashReportPath { get; init; }

    public string? HsErrLogPath { get; init; }

    public string? LatestLogPath { get; init; }

    public string KeyLogExcerpt { get; init; } = "";

    public string? JavaPath { get; init; }

    public int MaxMemoryMb { get; init; }

    public string? GameDirectory { get; init; }

    public string ExitCodeDisplay => FormatExitCode(ExitCode);

    public static string FormatExitCode(int? exitCode) => exitCode is { } c
        ? (c < 0 ? $"{c} (0x{unchecked((uint)c):X8})" : c.ToString())
        : "未知";

    public string PrimaryDirectory
    {
        get
        {
            var file = PrimaryFilePath;
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                return dir;
            }

            if (!string.IsNullOrWhiteSpace(GameDirectory) && Directory.Exists(GameDirectory))
            {
                return GameDirectory;
            }

            return Path.GetDirectoryName(LauncherLogPath) ?? "";
        }
    }

    public string PrimaryFilePath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(CrashReportPath) && File.Exists(CrashReportPath))
            {
                return CrashReportPath;
            }

            if (!string.IsNullOrWhiteSpace(HsErrLogPath) && File.Exists(HsErrLogPath))
            {
                return HsErrLogPath;
            }

            return LauncherLogPath;
        }
    }

    public string FormatPlainTextSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Solar Launcher 游戏崩溃诊断报告 ===");
        sb.AppendLine($"版本：{VersionName} ({MinecraftVersion} · {LoaderDisplay})");
        sb.AppendLine($"阶段：{(OccurredDuringStartup ? "启动阶段" : "运行阶段")}");
        sb.AppendLine($"退出码：{ExitCodeDisplay}");
        sb.AppendLine($"启动时间：{StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"运行时长：{FormatDuration(RunDuration)}");
        if (!string.IsNullOrWhiteSpace(JavaPath))
        {
            sb.AppendLine($"Java：{CrashDataRedactor.Redact(JavaPath)}");
        }

        if (MaxMemoryMb > 0)
        {
            sb.AppendLine($"最大内存：{MaxMemoryMb} MB");
        }

        sb.AppendLine();
        sb.AppendLine($"诊断结论：{Title}");
        sb.AppendLine($"原因说明：{Summary}");

        if (SuspectedMods.Count > 0)
        {
            sb.AppendLine($"疑似相关模组：{string.Join("、", SuspectedMods)}");
        }

        if (Suggestions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("排查建议：");
            for (var i = 0; i < Suggestions.Count; i++)
            {
                sb.AppendLine($"{i + 1}. {Suggestions[i]}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("日志文件：");
        sb.AppendLine($"- 启动器捕获日志：{CrashDataRedactor.Redact(LauncherLogPath)}");
        if (!string.IsNullOrWhiteSpace(CrashReportPath))
        {
            sb.AppendLine($"- 游戏崩溃报告：{CrashDataRedactor.Redact(CrashReportPath)}");
        }

        if (!string.IsNullOrWhiteSpace(HsErrLogPath))
        {
            sb.AppendLine($"- JVM 原生崩溃日志：{CrashDataRedactor.Redact(HsErrLogPath)}");
        }

        if (!string.IsNullOrWhiteSpace(LatestLogPath))
        {
            sb.AppendLine($"- latest.log：{CrashDataRedactor.Redact(LatestLogPath)}");
        }

        if (!string.IsNullOrWhiteSpace(KeyLogExcerpt))
        {
            sb.AppendLine();
            sb.AppendLine("--- 关键日志摘要 ---");
            sb.AppendLine(KeyLogExcerpt);
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        if (duration.TotalMinutes < 1)
        {
            return $"{Math.Max(0, (int)duration.TotalSeconds)} 秒";
        }

        if (duration.TotalHours < 1)
        {
            return $"{(int)duration.TotalMinutes} 分 {duration.Seconds} 秒";
        }

        return $"{(int)duration.TotalHours} 小时 {duration.Minutes} 分";
    }
}
