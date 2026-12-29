using System.Text;
using System.Text.Json.Nodes;
using Solar.Core.Launch;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;
using Solar.Mcp.Protocol;

namespace Solar.Mcp.Tools;

/// <summary>游戏启动预检、启停控制、实时/离线日志查询与结构化崩溃诊断闭环。</summary>
public sealed class LaunchAndDebugTools(
    IVersionRepository versionRepository,
    IGameLaunchService launchService,
    IGameProcessManager processManager,
    ICrashAnalyzer crashAnalyzer,
    ICrashReportExporter crashExporter,
    MinecraftPaths minecraftPaths,
    AppPaths appPaths) : IMcpToolProvider
{
    private const int MaxLogChars = 48_000;

    public IEnumerable<McpToolRegistration> GetTools()
    {
        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "dry_run_launch",
                Description = "启动预检（不下载文件、不启动进程）：检查 Java 版本匹配、内存分配、游戏目录、账户状态、缺失核心文件，并输出脱敏后的完整 JVM 与游戏启动参数。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID。"),
                    },
                    "version_id"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            async (args, ct) =>
            {
                var versionId = McpSchema.RequireString(args, "version_id");
                var version = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false);
                if (version is null)
                {
                    return McpToolCallResult.Error($"找不到版本：{versionId}");
                }

                var result = await launchService.DryRunAsync(version, ct).ConfigureAwait(false);
                return McpToolCallResult.SuccessJson(result);
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "launch_game",
                Description = "启动指定 Minecraft 版本。支持立即返回（wait_mode=started，推荐防超时）或等待游戏窗口出现/启动崩溃（wait_mode=window）。启动失败时直接返回结构化崩溃分析。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID。"),
                        ["wait_mode"] = McpSchema.String("等待模式：started（拉起进程即返回 session_id，默认）/ window（等待窗口出现或崩溃）。", "started", "window"),
                        ["timeout_seconds"] = McpSchema.Integer("wait_mode=window 时的等待超时秒数，默认 90，最大 300。", 10, 300),
                    },
                    "version_id"),
            },
            McpPermissionLevel.Standard,
            LaunchGameAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_game_sessions",
                Description = "列出当前运行中及最近结束的游戏进程会话（含 PID、状态、退出码、运行时长与是否有崩溃分析）。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["include_recent"] = McpSchema.Bool("是否包含最近已退出的历史会话，默认 true。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            (args, _) =>
            {
                var includeRecent = McpSchema.GetBool(args, "include_recent") ?? true;
                var active = processManager.ActiveSessions.Select(FormatSession).ToArray();
                var recent = includeRecent
                    ? processManager.RecentSessions.Select(FormatSession).ToArray()
                    : [];
                return Task.FromResult(McpToolCallResult.SuccessJson(new { active, recent }));
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "stop_game",
                Description = "强制结束指定运行中的游戏进程会话（支持按 session_id 或 version_id 匹配）。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["session_id"] = McpSchema.String("游戏会话 GUID（来自 launch_game 或 list_game_sessions）。"),
                    ["version_id"] = McpSchema.String("可选：若未传 session_id，则停止该版本所有运行中会话。"),
                }),
            },
            McpPermissionLevel.Standard,
            StopGameAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "get_game_logs",
                Description = "读取脱敏后的游戏日志。支持从实时会话缓冲增量读取（session_id），或从磁盘读取 latest.log / debug.log / 最新 crash-report / hs_err / 启动器 crash.log。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["session_id"] = McpSchema.String("优先：目标游戏会话 ID。"),
                    ["version_id"] = McpSchema.String("读取离线磁盘日志时的版本 ID。"),
                    ["source"] = McpSchema.String("日志源：auto（默认）/ buffer / latest_log / debug_log / crash_report / hs_err / launcher_crash。", "auto", "buffer", "latest_log", "debug_log", "crash_report", "hs_err", "launcher_crash"),
                    ["tail_lines"] = McpSchema.Integer("返回末尾行数，默认 120，最大 1000。", 1, 1000),
                    ["level"] = McpSchema.String("可选日志级别过滤。", "all", "error", "warn"),
                    ["keyword"] = McpSchema.String("可选关键字过滤（不区分大小写）。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            GetGameLogsAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "analyze_crash",
                Description = "执行结构化 Minecraft 崩溃诊断：识别 OOM / Java 不匹配 / Mod 依赖冲突 / Mixin 注入失败 / OpenGL / 配置损坏等根因，提取疑似 Mod 与排查建议。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["session_id"] = McpSchema.String("可选：指定崩溃的游戏会话 ID。"),
                    ["version_id"] = McpSchema.String("可选：对指定版本游戏目录中的最新崩溃报告与 latest.log 执行离线分析。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            AnalyzeCrashAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "export_crash_bundle",
                Description = "将指定会话或版本的崩溃诊断结果、崩溃报告与日志打包为脱敏 ZIP 文件。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["session_id"] = McpSchema.String("可选：游戏会话 ID。"),
                    ["version_id"] = McpSchema.String("可选：版本 ID（离线分析后导出）。"),
                    ["output_zip_path"] = McpSchema.String("可选导出 ZIP 路径；留空则导出到启动器 logs/ 目录。"),
                }),
            },
            McpPermissionLevel.Standard,
            ExportCrashBundleAsync);
    }

    private async Task<McpToolCallResult> LaunchGameAsync(JsonObject args, CancellationToken ct)
    {
        var versionId = McpSchema.RequireString(args, "version_id");
        var version = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false);
        if (version is null)
        {
            return McpToolCallResult.Error($"找不到版本：{versionId}");
        }

        var waitMode = McpSchema.GetString(args, "wait_mode")?.Trim().ToLowerInvariant() ?? "started";
        var waitForWindow = waitMode == "window";
        var timeoutSeconds = Math.Clamp(McpSchema.GetInt(args, "timeout_seconds") ?? 90, 10, 300);

        try
        {
            var session = await launchService.LaunchSessionAsync(
                version,
                new LaunchOptions(WaitForWindow: waitForWindow, WindowTimeout: TimeSpan.FromSeconds(timeoutSeconds)),
                ct: ct).ConfigureAwait(false);

            return McpToolCallResult.SuccessJson(new
            {
                launched = true,
                waitMode,
                session = FormatSession(session),
                tip = waitForWindow
                    ? "游戏窗口已就绪。"
                    : "游戏进程已拉起，可使用 list_game_sessions 与 get_game_logs 跟踪加载过程与报错。",
            });
        }
        catch (GameLaunchException ex)
        {
            return McpToolCallResult.SuccessJson(new
            {
                launched = false,
                error = ex.Summary,
                details = CrashDataRedactor.Redact(ex.Details),
                crashAnalysis = ex.CrashAnalysis is null ? null : FormatCrashAnalysis(ex.CrashAnalysis),
            });
        }
    }

    private Task<McpToolCallResult> StopGameAsync(JsonObject args, CancellationToken _)
    {
        var sessionIdStr = McpSchema.GetString(args, "session_id")?.Trim();
        var versionId = McpSchema.GetString(args, "version_id")?.Trim();

        var targets = new List<GameProcessSession>();
        if (!string.IsNullOrWhiteSpace(sessionIdStr))
        {
            if (!Guid.TryParse(sessionIdStr, out var sid))
            {
                return Task.FromResult(McpToolCallResult.Error($"无效的 session_id：{sessionIdStr}"));
            }

            var found = processManager.ActiveSessions.FirstOrDefault(s => s.Id == sid);
            if (found is not null)
            {
                targets.Add(found);
            }
        }
        else if (!string.IsNullOrWhiteSpace(versionId))
        {
            targets.AddRange(processManager.ActiveSessions.Where(s =>
                string.Equals(s.Version.Id, versionId, StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            return Task.FromResult(McpToolCallResult.Error("请至少提供 session_id 或 version_id。"));
        }

        if (targets.Count == 0)
        {
            return Task.FromResult(McpToolCallResult.Error("未找到匹配的运行中游戏会话。"));
        }

        foreach (var s in targets)
        {
            s.Kill();
        }

        return Task.FromResult(McpToolCallResult.SuccessJson(new
        {
            stoppedCount = targets.Count,
            stopped = targets.Select(s => new { sessionId = s.Id, versionId = s.Version.Id, pid = s.ProcessId }),
        }));
    }

    private async Task<McpToolCallResult> GetGameLogsAsync(JsonObject args, CancellationToken ct)
    {
        var sessionIdStr = McpSchema.GetString(args, "session_id")?.Trim();
        var versionId = McpSchema.GetString(args, "version_id")?.Trim();
        var source = McpSchema.GetString(args, "source")?.Trim().ToLowerInvariant() ?? "auto";
        var tailLines = Math.Clamp(McpSchema.GetInt(args, "tail_lines") ?? 120, 1, 1000);
        var levelFilter = McpSchema.GetString(args, "level")?.Trim().ToLowerInvariant() ?? "all";
        var keyword = McpSchema.GetString(args, "keyword")?.Trim();

        if (source == "launcher_crash")
        {
            var crashLog = Path.Combine(appPaths.Logs, "crash.log");
            return ReadFileAsLogResult(crashLog, "launcher_crash", tailLines, levelFilter, keyword);
        }

        GameProcessSession? session = null;
        if (!string.IsNullOrWhiteSpace(sessionIdStr) && Guid.TryParse(sessionIdStr, out var sid))
        {
            session = FindSession(sid);
            if (session is null)
            {
                return McpToolCallResult.Error($"找不到会话：{sessionIdStr}");
            }
        }

        if (session is not null && source is "auto" or "buffer")
        {
            var buffered = session.GetBufferedLogs();
            var lines = buffered.Select(e => e.Text).ToList();
            return FormatFilteredLines(
                lines,
                source: "session_buffer",
                filePath: session.LogPath,
                tailLines,
                levelFilter,
                keyword,
                extra: new { sessionId = session.Id, state = session.State.ToString(), totalBufferedLines = buffered.Count });
        }

        string? gameDir = session?.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            if (!string.IsNullOrWhiteSpace(versionId))
            {
                var ver = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false);
                if (ver is null)
                {
                    return McpToolCallResult.Error($"找不到版本：{versionId}");
                }

                gameDir = minecraftPaths.ResolveGameDirectory(ver.Id, ver.VersionIsolation);
            }
            else
            {
                gameDir = minecraftPaths.MinecraftRoot;
            }
        }

        var path = source switch
        {
            "debug_log" => Path.Combine(gameDir, "logs", "debug.log"),
            "crash_report" => FindLatestFile(Path.Combine(gameDir, "crash-reports"), "crash-*.txt"),
            "hs_err" => FindLatestFile(gameDir, "hs_err_pid*.log"),
            _ => Path.Combine(gameDir, "logs", "latest.log"),
        };

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return McpToolCallResult.Error($"在 {gameDir} 中未找到对应的日志文件（source={source}）。");
        }

        return ReadFileAsLogResult(path, source, tailLines, levelFilter, keyword);
    }

    private async Task<McpToolCallResult> AnalyzeCrashAsync(JsonObject args, CancellationToken ct)
    {
        var analysis = await ResolveCrashAnalysisAsync(args, ct).ConfigureAwait(false);
        return McpToolCallResult.SuccessJson(FormatCrashAnalysis(analysis));
    }

    private async Task<McpToolCallResult> ExportCrashBundleAsync(JsonObject args, CancellationToken ct)
    {
        var analysis = await ResolveCrashAnalysisAsync(args, ct).ConfigureAwait(false);
        var outputZip = McpSchema.GetString(args, "output_zip_path")?.Trim();
        if (string.IsNullOrWhiteSpace(outputZip))
        {
            Directory.CreateDirectory(appPaths.Logs);
            var safe = string.IsNullOrWhiteSpace(analysis.VersionId) ? "game" : analysis.VersionId;
            outputZip = Path.Combine(appPaths.Logs, $"SolarCrash-{safe}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }

        await crashExporter.ExportZipAsync(analysis, outputZip, ct).ConfigureAwait(false);
        return McpToolCallResult.SuccessJson(new
        {
            exported = true,
            zipPath = outputZip,
            crashTitle = analysis.Title,
        });
    }

    private async Task<CrashAnalysisResult> ResolveCrashAnalysisAsync(JsonObject args, CancellationToken ct)
    {
        var sessionIdStr = McpSchema.GetString(args, "session_id")?.Trim();
        var versionId = McpSchema.GetString(args, "version_id")?.Trim();

        if (!string.IsNullOrWhiteSpace(sessionIdStr))
        {
            if (!Guid.TryParse(sessionIdStr, out var sid))
            {
                throw new ArgumentException($"无效的 session_id：{sessionIdStr}");
            }

            var session = FindSession(sid)
                ?? throw new InvalidOperationException($"找不到游戏会话：{sessionIdStr}");
            return session.CrashAnalysis ?? crashAnalyzer.Analyze(session);
        }

        if (!string.IsNullOrWhiteSpace(versionId))
        {
            var latestSessionForVersion = processManager.RecentSessions
                .FirstOrDefault(s => string.Equals(s.Version.Id, versionId, StringComparison.OrdinalIgnoreCase)
                                     && s.CrashAnalysis is not null);
            if (latestSessionForVersion?.CrashAnalysis is { } cached)
            {
                return cached;
            }

            var version = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"找不到版本：{versionId}");
            var gameDir = minecraftPaths.ResolveGameDirectory(version.Id, version.VersionIsolation);
            return crashAnalyzer.AnalyzeDirectory(version, gameDir);
        }

        var latestCrashed = processManager.RecentSessions.FirstOrDefault(s => s.CrashAnalysis is not null);
        if (latestCrashed?.CrashAnalysis is { } latest)
        {
            return latest;
        }

        throw new InvalidOperationException("请提供 session_id 或 version_id（当前没有最近的崩溃会话缓存）。");
    }

    private GameProcessSession? FindSession(Guid id) =>
        processManager.ActiveSessions.FirstOrDefault(s => s.Id == id)
        ?? processManager.RecentSessions.FirstOrDefault(s => s.Id == id);

    private static McpToolCallResult ReadFileAsLogResult(
        string path,
        string source,
        int tailLines,
        string levelFilter,
        string? keyword)
    {
        if (!File.Exists(path))
        {
            return McpToolCallResult.Error($"找不到日志文件：{CrashDataRedactor.Redact(path)}");
        }

        var lines = new List<string>();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
        }

        return FormatFilteredLines(lines, source, path, tailLines, levelFilter, keyword);
    }

    private static McpToolCallResult FormatFilteredLines(
        List<string> allLines,
        string source,
        string filePath,
        int tailLines,
        string levelFilter,
        string? keyword,
        object? extra = null)
    {
        IEnumerable<string> filtered = allLines;

        if (levelFilter == "error")
        {
            filtered = filtered.Where(l =>
                l.Contains("/ERROR]", StringComparison.OrdinalIgnoreCase)
                || l.Contains("/FATAL]", StringComparison.OrdinalIgnoreCase)
                || l.Contains("Exception", StringComparison.Ordinal)
                || l.Contains("Caused by:", StringComparison.Ordinal)
                || l.Contains("Error:", StringComparison.Ordinal));
        }
        else if (levelFilter == "warn")
        {
            filtered = filtered.Where(l =>
                l.Contains("/WARN]", StringComparison.OrdinalIgnoreCase)
                || l.Contains("/ERROR]", StringComparison.OrdinalIgnoreCase)
                || l.Contains("/FATAL]", StringComparison.OrdinalIgnoreCase)
                || l.Contains("Exception", StringComparison.Ordinal));
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            filtered = filtered.Where(l => l.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        var selected = filtered.TakeLast(tailLines).ToArray();
        var joined = CrashDataRedactor.Redact(string.Join('\n', selected));
        var truncated = false;
        if (joined.Length > MaxLogChars)
        {
            joined = "... [已截断较早日志] ...\n" + joined[^MaxLogChars..];
            truncated = true;
        }

        return McpToolCallResult.SuccessJson(new
        {
            source,
            filePath = CrashDataRedactor.Redact(filePath),
            totalLines = allLines.Count,
            returnedLines = selected.Length,
            truncated,
            extra,
            content = joined,
        });
    }

    private static string? FindLatestFile(string directory, string pattern)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        try
        {
            return new DirectoryInfo(directory)
                .EnumerateFiles(pattern)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault()
                ?.FullName;
        }
        catch
        {
            return null;
        }
    }

    internal static object FormatSession(GameProcessSession s) => new
    {
        sessionId = s.Id,
        versionId = s.Version.Id,
        versionName = s.Version.Name,
        minecraftVersion = s.Version.MinecraftVersion,
        loader = s.Version.DisplayLoader,
        pid = s.ProcessId,
        state = s.State.ToString(),
        isActive = s.IsActive,
        reachedRunning = s.ReachedRunning,
        startedAt = s.StartedAt,
        exitedAt = s.ExitedAt,
        elapsedSeconds = (int)Math.Max(0, s.Elapsed.TotalSeconds),
        exitCode = s.ExitCode,
        maxMemoryMb = s.MaxMemoryMb,
        gameDirectory = s.GameDirectory,
        logPath = CrashDataRedactor.Redact(s.LogPath),
        hasCrashAnalysis = s.CrashAnalysis is not null,
        crashTitle = s.CrashAnalysis?.Title,
    };

    internal static object FormatCrashAnalysis(CrashAnalysisResult a) => new
    {
        kind = a.Kind.ToString(),
        title = a.Title,
        summary = a.Summary,
        suspectedMods = a.SuspectedMods,
        suggestions = a.Suggestions,
        versionId = a.VersionId,
        versionName = a.VersionName,
        minecraftVersion = a.MinecraftVersion,
        loader = a.LoaderDisplay,
        exitCode = a.ExitCode,
        exitCodeDisplay = a.ExitCodeDisplay,
        occurredDuringStartup = a.OccurredDuringStartup,
        runDurationSeconds = (int)Math.Max(0, a.RunDuration.TotalSeconds),
        maxMemoryMb = a.MaxMemoryMb,
        javaPath = CrashDataRedactor.Redact(a.JavaPath),
        crashReportPath = CrashDataRedactor.Redact(a.CrashReportPath),
        hsErrLogPath = CrashDataRedactor.Redact(a.HsErrLogPath),
        latestLogPath = CrashDataRedactor.Redact(a.LatestLogPath),
        keyLogExcerpt = CrashDataRedactor.Redact(a.KeyLogExcerpt),
    };
}
