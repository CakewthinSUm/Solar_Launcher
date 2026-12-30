using System.Text;
using System.Text.RegularExpressions;
using Solar.Core.Versions;

namespace Solar.Core.Launch;

public sealed record CrashAnalysisContext(
    GameVersion Version,
    string GameDirectory,
    string LauncherLogPath,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    int? ExitCode,
    bool OccurredDuringStartup,
    string? StartupFailureReason = null,
    string? JavaPath = null,
    int MaxMemoryMb = 0,
    IReadOnlyList<GameLogEntry>? BufferedLogs = null);

public interface ICrashAnalyzer
{
    CrashAnalysisResult Analyze(CrashAnalysisContext context);

    CrashAnalysisResult Analyze(GameProcessSession session, string? startupFailureReason = null);

    /// <summary>对指定版本游戏目录中的最新崩溃报告与日志执行离线诊断。</summary>
    CrashAnalysisResult AnalyzeDirectory(GameVersion version, string gameDirectory);
}

/// <summary>
/// 收集本次启动产生的各类日志与崩溃报告，按中文规则库分析原因并提取疑似 Mod。
/// </summary>
public sealed partial class CrashAnalyzer : ICrashAnalyzer
{
    private const int MaxFileReadBytes = 256 * 1024;
    private const int HalfReadBytes = 128 * 1024;

    private static readonly HashSet<string> IgnoredModIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "minecraft",
        "java",
        "fabricloader",
        "fabric-loader",
        "forge",
        "fml",
        "neoforge",
        "quilt_loader",
        "mixinextras",
    };

    private static readonly string[] GraphicsDriverDlls =
    [
        "nvoglv64.dll",
        "nvoglv32.dll",
        "atio6axx.dll",
        "atig6pxx.dll",
        "ig7icd64.dll",
        "ig9icd64.dll",
        "igd10iumd64.dll",
        "opengl32.dll",
    ];

    public CrashAnalysisResult Analyze(GameProcessSession session, string? startupFailureReason = null) =>
        Analyze(new CrashAnalysisContext(
            session.Version,
            session.GameDirectory,
            session.LogPath,
            session.StartedAt,
            session.ExitedAt ?? DateTimeOffset.Now,
            session.ExitCode,
            !session.ReachedRunning,
            startupFailureReason ?? session.StartupFailureReason,
            session.JavaPath,
            session.MaxMemoryMb,
            session.GetBufferedLogs()));

    public CrashAnalysisResult AnalyzeDirectory(GameVersion version, string gameDirectory) =>
        Analyze(new CrashAnalysisContext(
            version,
            gameDirectory,
            LauncherLogPath: "",
            StartedAt: DateTimeOffset.MinValue,
            EndedAt: DateTimeOffset.Now,
            ExitCode: null,
            OccurredDuringStartup: false,
            JavaPath: version.JavaPath,
            MaxMemoryMb: version.MaxMemoryMb ?? 0));

    public CrashAnalysisResult Analyze(CrashAnalysisContext context)
    {
        var lowerBoundUtc = context.StartedAt.UtcDateTime > DateTime.MinValue.AddSeconds(5)
            ? context.StartedAt.UtcDateTime.AddSeconds(-3)
            : DateTime.MinValue;
        var crashReportPath = FindLatestFile(
            Path.Combine(context.GameDirectory, "crash-reports"),
            "crash-*.txt",
            lowerBoundUtc);
        var hsErrLogPath = FindLatestFile(
            context.GameDirectory,
            "hs_err_pid*.log",
            lowerBoundUtc);
        var latestLogCandidate = Path.Combine(context.GameDirectory, "logs", "latest.log");
        var latestLogPath = File.Exists(latestLogCandidate)
                            && File.GetLastWriteTimeUtc(latestLogCandidate) >= lowerBoundUtc
            ? latestLogCandidate
            : null;

        var launcherLogText = ReadLauncherLog(context);
        var crashReportText = ReadBoundedFile(crashReportPath);
        var hsErrText = ReadBoundedFile(hsErrLogPath);
        var latestLogText = string.IsNullOrWhiteSpace(launcherLogText) ? ReadBoundedFile(latestLogPath) : "";

        var filteredLauncherLog = NormalizeLog4jXml(StripChatLines(launcherLogText));
        var filteredLatestLog = NormalizeLog4jXml(StripChatLines(latestLogText));
        var combinedSearchText = string.Join(
            "\n",
            new[] { context.StartupFailureReason ?? "", crashReportText, hsErrText, filteredLauncherLog, filteredLatestLog }
                .Where(s => !string.IsNullOrWhiteSpace(s)));

        var suspectedMods = ExtractSuspectedMods(crashReportText, filteredLauncherLog, filteredLatestLog);
        var (kind, title, summary, suggestions) = MatchRule(
            context,
            combinedSearchText,
            crashReportText,
            hsErrText,
            hsErrLogPath,
            suspectedMods);

        var keyExcerpt = BuildKeyLogExcerpt(
            crashReportText,
            hsErrText,
            filteredLauncherLog,
            filteredLatestLog,
            context.StartupFailureReason);

        var duration = context.EndedAt - context.StartedAt;
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return new CrashAnalysisResult
        {
            Kind = kind,
            Title = title,
            Summary = summary,
            Suggestions = suggestions,
            SuspectedMods = suspectedMods,
            VersionId = context.Version.Id,
            VersionName = context.Version.Name,
            MinecraftVersion = context.Version.MinecraftVersion,
            LoaderDisplay = context.Version.DisplayLoader,
            ExitCode = context.ExitCode,
            StartedAt = context.StartedAt,
            RunDuration = duration,
            OccurredDuringStartup = context.OccurredDuringStartup,
            LauncherLogPath = context.LauncherLogPath,
            CrashReportPath = crashReportPath,
            HsErrLogPath = hsErrLogPath,
            LatestLogPath = latestLogPath,
            KeyLogExcerpt = CrashDataRedactor.Redact(keyExcerpt),
            JavaPath = context.JavaPath,
            MaxMemoryMb = context.MaxMemoryMb,
            GameDirectory = context.GameDirectory,
        };
    }

    private static (CrashCauseKind Kind, string Title, string Summary, IReadOnlyList<string> Suggestions) MatchRule(
        CrashAnalysisContext context,
        string combined,
        string crashReportText,
        string hsErrText,
        string? hsErrLogPath,
        IReadOnlyList<string> suspectedMods)
    {
        if (!string.IsNullOrWhiteSpace(context.StartupFailureReason)
            && context.StartupFailureReason.Contains("等待游戏窗口超时", StringComparison.Ordinal))
        {
            return (
                CrashCauseKind.LaunchTimeout,
                "等待游戏窗口超时",
                "游戏进程已启动，但在 5 分钟内未能出现主窗口，可能卡在模组加载或网络/资源初始化阶段。",
                [
                    "打开完整日志确认最后停在哪一个模组或初始化步骤。",
                    "如果安装了大型整合包，首次加载耗时较长，可尝试重新启动一次或关闭冲突的渲染/后台加载 Mod。",
                    "检查是否有安全软件拦截了游戏窗口创建或网络请求。",
                ]);
        }

        if (ContainsAny(
                combined,
                "java.lang.OutOfMemoryError",
                "GC overhead limit exceeded",
                "There is insufficient memory for the Java Runtime Environment",
                "Native memory allocation (malloc) failed",
                "OutOfMemoryError"))
        {
            var isNativeOrSystemOom = ContainsAny(
                combined,
                "There is insufficient memory for the Java Runtime Environment",
                "Native memory allocation (malloc) failed",
                "Out of Memory Error");

            if (isNativeOrSystemOom)
            {
                return (
                    CrashCauseKind.OutOfMemory,
                    "系统可用内存不足",
                    "操作系统或原生内存耗尽，JVM 无法继续向系统申请内存页面。",
                    [
                        "关闭浏览器、视频软件或其他占用大量内存的后台程序后重试。",
                        "若在设置中手动分配了过高的游戏内存，请适当调低或切回「自动分配」，为系统留出余量。",
                        "检查 Windows 虚拟内存（页面文件）是否被关闭或磁盘空间不足。",
                    ]);
            }

            return (
                CrashCauseKind.OutOfMemory,
                "游戏分配内存不足 (OutOfMemoryError)",
                "JVM 堆内存或元空间已耗尽，常见于大型整合包、高清材质或同时开启光影。",
                [
                    "在「设置 → 内存分配」中适当调高最大内存（如 6144 MB 或 8192 MB），或切回「自动分配」。",
                    "如果开启了高倍光影或高分辨率资源包，尝试降低视距或更换低分辨率资源包。",
                    "检查额外 JVM 参数中是否存在冲突的 `-Xmx` / `-Xms` 设置。",
                ]);
        }

        if (ContainsAny(
                combined,
                "Unrecognized option:",
                "Unrecognized VM option",
                "Could not create the Java Virtual Machine",
                "Improperly specified VM option")
            || (!string.IsNullOrWhiteSpace(context.StartupFailureReason)
                && context.StartupFailureReason.Contains("Java 启动失败", StringComparison.Ordinal)))
        {
            return (
                CrashCauseKind.JvmArgumentsInvalid,
                "JVM 启动参数无效或虚拟机创建失败",
                "当前选用的 Java 无法识别部分启动参数，或内存/参数配置非法导致虚拟机无法创建。",
                [
                    "检查「设置」及当前版本设置中的「额外 JVM 参数」，移除与当前 Java 版本不兼容的标志（如旧版 CMS/G1 参数）。",
                    "确认手动分配的内存没有超出当前系统或 32 位 Java 的上限（请务必使用 64 位 Java）。",
                ]);
        }

        if (ContainsAny(
                combined,
                "UnsupportedClassVersionError",
                "has been compiled by a more recent version of the Java Runtime"))
        {
            var requiredJava = TryDetectRequiredJavaVersion(combined);
            var versionHint = requiredJava is > 0
                ? $"需要 Java {requiredJava} 及以上版本运行。"
                : "当前选用的 Java 版本过旧，无法加载游戏或模组。";

            return (
                CrashCauseKind.JavaVersionMismatch,
                "Java 版本不匹配",
                versionHint,
                [
                    requiredJava is > 0
                        ? $"请安装并在「设置 / 版本设置」中选择 Java {requiredJava}（推荐 64 位 JDK/JRE），或清空自定义 Java 路径让启动器自动选择。"
                        : "请在「设置 / 版本设置」中切换匹配的 Java 版本，或清空自定义 Java 路径让启动器自动选择。",
                    "现代 Minecraft（1.20.5+）通常需要 Java 21，1.18–1.20.4 需要 Java 17，1.16.5 及更早版本通常使用 Java 8。",
                ]);
        }

        if (ContainsAny(
                combined,
                "ModResolutionException",
                "Some of your mods are incompatible",
                "Incompatible mod set!",
                "MissingModsException",
                "Missing or unsupported mandatory dependencies",
                "DuplicateModsFoundException",
                "Duplicate mod id",
                "Found duplicate mods"))
        {
            return DiagnoseModDependencyOrConflict(combined, suspectedMods);
        }

        if (ContainsAny(
                combined,
                "MixinApplyError",
                "MixinTransformerError",
                "MixinPrepareError",
                "InvalidInjectionException",
                "InjectionError"))
        {
            var modHint = suspectedMods.Count > 0
                ? $"Mixin 注入阶段发生冲突，疑似相关模组：{string.Join("、", suspectedMods)}。"
                : "模组在字节码注入（Mixin）阶段发生冲突，通常由两个修改相同游戏逻辑的模组不兼容引起。";

            var suggestions = new List<string>();
            if (combined.Contains("optifine", StringComparison.OrdinalIgnoreCase))
            {
                suggestions.Add("检测到 OptiFine，与 Mixin / Sodium / Iris 存在较高冲突风险，建议移除后重新启动。");
            }

            suggestions.Add(suspectedMods.Count > 0
                ? $"优先尝试更新或暂时禁用疑似模组（{string.Join("、", suspectedMods)}）后重新启动。"
                : "尝试使用二分法逐批禁用近期新增或更新的模组以定位冲突源。");
            suggestions.Add("确认 OptiFine / 渲染优化类模组与当前加载器及光影模组（Iris / Oculus）版本兼容。");

            return (
                CrashCauseKind.ModMixinFailure,
                "模组 Mixin 注入冲突",
                modHint,
                suggestions);
        }

        if (ContainsAny(
                combined,
                "ModLoadingException",
                "LoadingFailedException",
                "Failed to create mod instance",
                "EntrypointException",
                "Could not execute entrypoint"))
        {
            var modHint = suspectedMods.Count > 0
                ? $"加载器在初始化模组时发生异常，疑似模组：{string.Join("、", suspectedMods)}。"
                : "某个模组在初始化入口时抛出异常，导致游戏无法继续加载。";

            var suggestions = new List<string>();
            if (combined.Contains("optifine", StringComparison.OrdinalIgnoreCase))
            {
                suggestions.Add("检测到 OptiFine，与 Mixin / Sodium / Iris 存在较高冲突风险，建议移除后重新启动。");
            }

            suggestions.Add("查看关键日志摘要中异常堆栈指向的模组名称，检查其配置文件是否损坏或版本是否匹配。");
            suggestions.Add("若仅服务端模组被错误放入客户端（或缺少客户端前置库），请移除对应模组后重试。");

            return (
                CrashCauseKind.ModLoadingFailure,
                "模组初始化加载失败",
                modHint,
                suggestions);
        }

        if (ContainsAny(
                combined,
                "GLFW error 65542",
                "GLFW error 65543",
                "WGL: The driver does not appear to support OpenGL",
                "Pixel format not accelerated")
            || ContainsAnyOrdinalIgnoreCase(combined, GraphicsDriverDlls))
        {
            return (
                CrashCauseKind.GraphicsDriverOrOpenGl,
                "显卡驱动或 OpenGL 渲染异常",
                "游戏窗口初始化或 OpenGL 渲染驱动底层崩溃（常见于显卡驱动异常、远程桌面环境或光影渲染冲突）。",
                [
                    "前往显卡官网（NVIDIA / AMD / Intel）更新或回滚稳定版显卡驱动；笔记本电脑请确认游戏运行在独立显卡上。",
                    "避免在 Windows 远程桌面（RDP）或无硬件加速环境下启动游戏。",
                    "如果开启了光影或安装了渲染优化模组，尝试暂时关闭光影或移除相关渲染模组。",
                ]);
        }

        if (!string.IsNullOrWhiteSpace(hsErrLogPath)
            || !string.IsNullOrWhiteSpace(hsErrText)
            || ContainsAny(
                combined,
                "A fatal error has been detected by the Java Runtime Environment",
                "EXCEPTION_ACCESS_VIOLATION")
            || context.ExitCode is -1073741819 or -1073740791 or -1073740940)
        {
            return (
                CrashCauseKind.JvmNativeCrash,
                "Java 虚拟机底层发生致命错误",
                "JVM 在本地代码（Native）层发生访问违规或致命异常并生成了错误转储。",
                [
                    "优先排查显卡驱动与系统超频/内存稳定性；若开启了录制软件/游戏覆盖层（如部分屏幕叠加层），可先关闭测试。",
                    "尝试更换另一个发行版或更新版本的 64 位 Java（如 Eclipse Temurin / Azul Zulu）。",
                    "如安装了包含本地 DLL 的模组或资源包，可暂时禁用后验证。",
                ]);
        }

        if (ContainsAny(
                combined,
                "ZipException",
                "ZipError",
                "JsonSyntaxException",
                "TomlParsingException",
                "ConfigLoadingException"))
        {
            return (
                CrashCauseKind.CorruptedFileOrConfig,
                "游戏文件、模组压缩包或配置损坏",
                "读取某个 jar/zip 文件或配置文件（JSON/TOML）时格式解析失败。",
                [
                    "检查报错堆栈前后出现的文件路径，若指向 `config/` 下的配置文件，可尝试备份后删除让游戏重建。",
                    "若报错指向 `mods/` 下的某个 jar 包，说明下载不完整，请重新下载该模组。",
                ]);
        }

        var exitDisplay = CrashAnalysisResult.FormatExitCode(context.ExitCode);
        var defaultSummary = context.OccurredDuringStartup
            ? $"游戏在启动窗口出现前异常退出（退出码 {exitDisplay}）。"
            : $"游戏在运行过程中意外退出（退出码 {exitDisplay}），未匹配到已知高频崩溃模式。";

        return (
            CrashCauseKind.Unknown,
            "游戏异常退出",
            defaultSummary,
            [
                "查看下方「关键日志摘要」，重点关注末尾的 `ERROR`、`Exception` 或 `Caused by` 行。",
                "若使用了模组，可尝试导出脱敏日志包（.zip）发给社区或模组作者协助排查。",
            ]);
    }

    private static int? TryDetectRequiredJavaVersion(string text)
    {
        var match = ClassFileVersionRegex().Match(text);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var major) || major < 52)
        {
            return null;
        }

        return major - 44;
    }

    private static IReadOnlyList<string> ExtractSuspectedMods(params string[] sources)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string raw)
        {
            var id = raw.Trim().Trim('\'', '"', '`', ',', '.', ':', ';');
            if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || IgnoredModIds.Contains(id))
            {
                return;
            }

            if (seen.Add(id))
            {
                found.Add(id);
            }
        }

        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            // Fabric / Quilt: Suspected Mods: 区块
            var suspectedIdx = source.IndexOf("Suspected Mods:", StringComparison.OrdinalIgnoreCase);
            if (suspectedIdx >= 0)
            {
                var block = source[suspectedIdx..];
                var lines = block.Split('\n');
                for (var i = 1; i < lines.Length && i <= 10; i++)
                {
                    var line = lines[i].TrimEnd('\r');
                    if (string.IsNullOrWhiteSpace(line) || !char.IsWhiteSpace(line[0]))
                    {
                        break;
                    }

                    var parenMatch = FabricSuspectedModRegex().Match(line);
                    if (parenMatch.Success)
                    {
                        AddCandidate($"{parenMatch.Groups[1].Value.Trim()} ({parenMatch.Groups[2].Value})");
                    }
                    else
                    {
                        var trimmed = line.Trim();
                        if (!trimmed.Equals("None", StringComparison.OrdinalIgnoreCase))
                        {
                            AddCandidate(trimmed);
                        }
                    }
                }
            }

            foreach (Match m in MixinApplyForModRegex().Matches(source))
            {
                AddCandidate(m.Groups[1].Value);
            }

            foreach (Match m in MixinJsonRegex().Matches(source))
            {
                AddCandidate(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            }

            foreach (Match m in ForgeModFileRegex().Matches(source))
            {
                var filePath = m.Groups[1].Value.Trim();
                var fileName = Path.GetFileName(filePath);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    AddCandidate(fileName);
                }
            }

            foreach (Match m in ForgeModIdRegex().Matches(source))
            {
                AddCandidate(m.Groups[1].Value);
            }

            foreach (Match m in ForgeFailureForModRegex().Matches(source))
            {
                AddCandidate(m.Groups[1].Value);
            }

            foreach (Match m in FabricResolutionModRegex().Matches(source))
            {
                var display = m.Groups[1].Value.Trim();
                var id = m.Groups[2].Value.Trim();
                if (!IgnoredModIds.Contains(id))
                {
                    AddCandidate($"{display} ({id})");
                }
            }

            if (found.Count >= 8)
            {
                break;
            }
        }

        return found.Take(8).ToArray();
    }

    private static string BuildKeyLogExcerpt(
        string crashReportText,
        string hsErrText,
        string launcherLogText,
        string latestLogText,
        string? startupFailureReason)
    {
        if (!string.IsNullOrWhiteSpace(crashReportText))
        {
            var lines = SplitLines(crashReportText);
            return string.Join('\n', lines.Take(40));
        }

        if (!string.IsNullOrWhiteSpace(hsErrText))
        {
            var lines = SplitLines(hsErrText);
            return string.Join('\n', lines.Take(35));
        }

        var logText = !string.IsNullOrWhiteSpace(launcherLogText) ? launcherLogText : latestLogText;
        if (!string.IsNullOrWhiteSpace(logText))
        {
            var lines = SplitLines(logText);
            var tail = lines.TakeLast(35).ToList();
            var errorLines = lines
                .Where(l => l.Contains("/ERROR]", StringComparison.Ordinal)
                            || l.Contains("/FATAL]", StringComparison.Ordinal)
                            || l.Contains("Exception", StringComparison.Ordinal)
                            || l.Contains("Caused by:", StringComparison.Ordinal))
                .TakeLast(12)
                .ToList();

            var merged = new List<string>();
            foreach (var l in errorLines)
            {
                if (!tail.Contains(l, StringComparer.Ordinal))
                {
                    merged.Add(l);
                }
            }

            if (merged.Count > 0)
            {
                merged.Add("--- 最近日志尾部 ---");
            }

            merged.AddRange(tail);
            return string.Join('\n', merged);
        }

        return startupFailureReason ?? "";
    }

    private static string ReadLauncherLog(CrashAnalysisContext context)
    {
        if (File.Exists(context.LauncherLogPath))
        {
            var fromFile = ReadBoundedFile(context.LauncherLogPath);
            if (!string.IsNullOrWhiteSpace(fromFile))
            {
                return fromFile;
            }
        }

        if (context.BufferedLogs is { Count: > 0 } buffered)
        {
            return string.Join('\n', buffered.Select(e => e.Text));
        }

        return "";
    }

    private static string? FindLatestFile(string directory, string pattern, DateTime minUtc)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        try
        {
            return new DirectoryInfo(directory)
                .EnumerateFiles(pattern)
                .Where(f => f.LastWriteTimeUtc >= minUtc)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault()
                ?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ReadBoundedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return "";
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (stream.Length <= MaxFileReadBytes)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }

            var head = new byte[HalfReadBytes];
            var headRead = ReadFully(stream, head);

            var tailOffset = Math.Max(headRead, stream.Length - HalfReadBytes);
            stream.Seek(tailOffset, SeekOrigin.Begin);
            var tail = new byte[HalfReadBytes];
            var tailRead = ReadFully(stream, tail);

            return Encoding.UTF8.GetString(head, 0, headRead)
                   + "\n... [中间日志过长已省略] ...\n"
                   + Encoding.UTF8.GetString(tail, 0, tailRead);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static int ReadFully(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static (CrashCauseKind Kind, string Title, string Summary, IReadOnlyList<string> Suggestions) DiagnoseModDependencyOrConflict(
        string combined,
        IReadOnlyList<string> suspectedMods)
    {
        // 1. Fabric Loader 版本过低
        var loaderMatches = FabricLoaderTooLowRegex().Matches(combined);
        var replaceMatch = FabricReplaceLoaderRegex().Match(combined);
        if (loaderMatches.Count > 0 || replaceMatch.Success)
        {
            var requiredVer = replaceMatch.Success
                ? replaceMatch.Groups["req"].Value
                : loaderMatches[0].Groups["req"].Value;
            var currentVer = replaceMatch.Success
                ? replaceMatch.Groups["cur"].Value
                : loaderMatches[0].Groups["cur"].Value;

            var culpritNames = loaderMatches
                .Select(m => $"{m.Groups["name"].Value.Trim()} ({m.Groups["ver"].Value.Trim()})")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var shown = culpritNames.Take(4).ToList();
            var suffix = culpritNames.Count > 4 ? " 等" : "";

            var summary = shown.Count > 0
                ? $"当前 Fabric Loader {currentVer}，需要 ≥ {requiredVer}（{string.Join("、", shown)}{suffix}）。"
                : $"当前 Fabric Loader {currentVer}，需要 ≥ {requiredVer}。";

            return (
                CrashCauseKind.ModDependencyOrConflict,
                "Fabric Loader 版本过低",
                summary,
                [
                    $"升级 Fabric Loader 至 {requiredVer} 或更高版本。",
                    "或在「管理 → Mods」详情页的「旧版备份」中还原。",
                ]);
        }

        // 2. 重复模组冲突
        if (ContainsAny(combined, "DuplicateModsFoundException", "Duplicate mod id", "Found duplicate mods"))
        {
            var dupIds = DuplicateModIdRegex().Matches(combined)
                .Select(m => m.Groups[1].Value.Trim())
                .Where(id => !string.IsNullOrWhiteSpace(id) && !IgnoredModIds.Contains(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var shown = dupIds.Take(4).ToList();
            var suffix = dupIds.Count > 4 ? " 等" : "";

            var summary = shown.Count > 0
                ? $"重复模组：{string.Join("、", shown)}{suffix}。"
                : "mods 目录中存在重复启用的模组。";

            return (
                CrashCauseKind.ModDependencyOrConflict,
                "存在重复模组",
                summary,
                [
                    "在「管理 → Mods」点击「保留最新版」归档历史版本。",
                ]);
        }

        // 3. 缺少必要前置模组
        var fabricMissing = FabricMissingDepRegex().Matches(combined);
        var forgeMissing = ForgeMissingDepRegex().Matches(combined);
        if (fabricMissing.Count > 0 || forgeMissing.Count > 0)
        {
            var missingNames = new List<string>();
            foreach (Match m in fabricMissing)
            {
                var dep = m.Groups["dep"].Value.Trim();
                if (!missingNames.Contains(dep, StringComparer.OrdinalIgnoreCase))
                {
                    missingNames.Add(dep);
                }
            }

            foreach (Match m in forgeMissing)
            {
                var dep = m.Groups["dep"].Value.Trim();
                if (!missingNames.Contains(dep, StringComparer.OrdinalIgnoreCase))
                {
                    missingNames.Add(dep);
                }
            }

            var shown = missingNames.Take(4).ToList();
            var suffix = missingNames.Count > 4 ? " 等" : "";
            return (
                CrashCauseKind.ModDependencyOrConflict,
                "缺少前置模组",
                $"缺少前置：{string.Join("、", shown)}{suffix}。",
                [
                    $"前往「下载 → Mod」安装对应版本的 {string.Join("、", missingNames.Take(3))}。",
                ]);
        }

        // 4. 模组与当前 Minecraft 版本不兼容
        var fabricMcMismatch = FabricMcMismatchRegex().Matches(combined);
        var forgeMcMismatch = ForgeMcMismatchRegex().Matches(combined);
        if (fabricMcMismatch.Count > 0 || forgeMcMismatch.Count > 0)
        {
            var mismatchItems = new List<string>();
            string? currentMc = null;
            foreach (Match m in fabricMcMismatch)
            {
                currentMc ??= m.Groups["cur"].Value.Trim();
                mismatchItems.Add($"{m.Groups["name"].Value.Trim()}（需要 {m.Groups["req"].Value.Trim()}）");
            }

            foreach (Match m in forgeMcMismatch)
            {
                mismatchItems.Add($"{m.Groups["name"].Value.Trim()}（需要 {m.Groups["req"].Value.Trim()}）");
            }

            var deduped = mismatchItems.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var shown = deduped.Take(4).ToList();
            var suffix = deduped.Count > 4 ? " 等" : "";
            var mcText = !string.IsNullOrEmpty(currentMc) ? $"（当前为 {currentMc}）" : "";
            return (
                CrashCauseKind.ModDependencyOrConflict,
                "模组与游戏版本不兼容",
                $"不兼容当前版本{mcText}：{string.Join("、", shown)}{suffix}。",
                [
                    "禁用或更换适配当前游戏版本的模组。",
                ]);
        }

        // 5. 模组之间明确冲突
        var conflictMatches = FabricIncompatibleWithRegex().Matches(combined);
        if (conflictMatches.Count > 0)
        {
            var pairs = conflictMatches
                .Select(m => $"{m.Groups["a"].Value.Trim()} ↔ {m.Groups["b"].Value.Trim()}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var shown = pairs.Take(4).ToList();
            var suffix = pairs.Count > 4 ? " 等" : "";

            return (
                CrashCauseKind.ModDependencyOrConflict,
                "模组之间存在冲突",
                $"模组冲突：{string.Join("、", shown)}{suffix}。",
                [
                    "在「管理 → Mods」中禁用其中一方，或更新至兼容版本。",
                ]);
        }

        var modHint = suspectedMods.Count > 0
            ? $"疑似涉及模组：{string.Join("、", suspectedMods.Take(4))}。"
            : "模组存在前置缺失、版本冲突或重复安装。";

        return (
            CrashCauseKind.ModDependencyOrConflict,
            "模组前置缺失或版本冲突",
            modHint,
            [
                "核对日志中的缺失前置或冲突模组并补齐/移除。",
                "若存在重复模组，在「管理 → Mods」点击「保留最新版」。",
            ]);
    }

    internal static string NormalizeLog4jXml(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("<log4j:Event", StringComparison.Ordinal))
        {
            return text;
        }

        return Log4jEventRegex().Replace(text, match =>
        {
            var level = match.Groups["level"].Value;
            var logger = match.Groups["logger"].Value;
            var msg = match.Groups["msg"].Value.Trim();
            var thr = match.Groups["thr"].Success ? match.Groups["thr"].Value.Trim() : "";
            var head = $"[{logger}/{level}]: {msg}";
            return string.IsNullOrEmpty(thr) ? head : $"{head}\n{thr}";
        });
    }

    private static string StripChatLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var lines = SplitLines(text).Where(l => !l.Contains("[CHAT]", StringComparison.Ordinal));
        return string.Join('\n', lines);
    }

    private static string[] SplitLines(string text) =>
        text.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAnyOrdinalIgnoreCase(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"class file version (\d+)\.\d+")]
    private static partial Regex ClassFileVersionRegex();

    [GeneratedRegex(@"^(.+?)\s*\(([a-zA-Z0-9_-]+)\)$")]
    private static partial Regex FabricSuspectedModRegex();

    [GeneratedRegex(@"(?:Mixin apply for mod|from mod)\s+([a-zA-Z0-9_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MixinApplyForModRegex();

    [GeneratedRegex(@"(?:([a-zA-Z0-9_-]+)\.mixins\.json|mixins\.([a-zA-Z0-9_-]+)\.json)")]
    private static partial Regex MixinJsonRegex();

    [GeneratedRegex(@"Mod File:\s*(.+)$", RegexOptions.Multiline)]
    private static partial Regex ForgeModFileRegex();

    [GeneratedRegex(@"Mod ID:\s*'([^']+)'")]
    private static partial Regex ForgeModIdRegex();

    [GeneratedRegex(@"Failure message:.*?\bfor mod\s+([a-zA-Z0-9_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ForgeFailureForModRegex();

    [GeneratedRegex(@"Mod '([^']+)' \(([a-zA-Z0-9_-]+)\)")]
    private static partial Regex FabricResolutionModRegex();

    [GeneratedRegex(@"Replace mod 'Fabric Loader' \(fabricloader\) (?<cur>[^\s]+) with version (?<req>[^\s]+) or later\.?")]
    private static partial Regex FabricReplaceLoaderRegex();

    [GeneratedRegex(@"Mod '(?<name>[^']+)' \([^)]+\) (?<ver>[^\s]+) requires version (?<req>[^\s]+) or later of mod 'Fabric Loader' \(fabricloader\), but only the wrong version is present: (?<cur>[^!\s]+)!?")]
    private static partial Regex FabricLoaderTooLowRegex();

    [GeneratedRegex(@"Mod '(?<mod>[^']+)' \([^)]+\) [^\r\n]*? requires (?<req>.+?) of '(?<dep>[^']+)' \([^)]+\), which is missing!")]
    private static partial Regex FabricMissingDepRegex();

    [GeneratedRegex(@"Mod (?<mod>[a-zA-Z0-9_-]+) requires (?<dep>[a-zA-Z0-9_-]+) (?<req>[^\r\n]+?)[\r\n]+\s*Currently, \k<dep> is not installed")]
    private static partial Regex ForgeMissingDepRegex();

    [GeneratedRegex(@"Mod '(?<name>[^']+)' \([^)]+\) [^\r\n]*? requires (?<req>.+?) of 'Minecraft' \(minecraft\), but only the wrong version is present: (?<cur>[^!\s]+)!?")]
    private static partial Regex FabricMcMismatchRegex();

    [GeneratedRegex(@"Mod (?<name>[a-zA-Z0-9_-]+) requires minecraft (?<req>[^\r\n]+)")]
    private static partial Regex ForgeMcMismatchRegex();

    [GeneratedRegex(@"Mod '(?<a>[^']+)' \([^)]+\) [^\r\n]*? is incompatible with [^\r\n]*? of mod '(?<b>[^']+)'")]
    private static partial Regex FabricIncompatibleWithRegex();

    [GeneratedRegex(@"(?:Duplicate mod id\s*:?|DuplicateModsFoundException[^\r\n]*?:)\s*'?([a-zA-Z0-9_-]+)'?", RegexOptions.IgnoreCase)]
    private static partial Regex DuplicateModIdRegex();

    [GeneratedRegex(@"<log4j:Event\s+logger=""(?<logger>[^""]*)""\s+[^>]*level=""(?<level>[^""]*)""[^>]*>\s*<log4j:Message><!\[CDATA\[(?<msg>[\s\S]*?)\]\]></log4j:Message>(?:\s*<log4j:Throwable><!\[CDATA\[(?<thr>[\s\S]*?)\]\]></log4j:Throwable>)?\s*</log4j:Event>", RegexOptions.Singleline)]
    private static partial Regex Log4jEventRegex();
}
