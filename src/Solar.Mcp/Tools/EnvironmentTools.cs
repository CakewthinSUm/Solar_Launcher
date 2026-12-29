using System.Text.Json.Nodes;
using Solar.Core.Accounts;
using Solar.Core.Java;
using Solar.Core.Launch;
using Solar.Core.Memory;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Updates;
using Solar.Mcp.Protocol;
using Solar.Mcp.Runtime;

namespace Solar.Mcp.Tools;

/// <summary>环境诊断、Java 管理、MC 文件夹、全局设置与启动器只读更新检查。</summary>
public sealed class EnvironmentTools(
    AppPaths appPaths,
    MinecraftPaths minecraftPaths,
    ISettingsService settings,
    IMinecraftFolderService folderService,
    IJavaDetector javaDetector,
    IJavaDownloadService javaDownloader,
    ISystemMemoryInfo systemMemory,
    IMemoryAllocationService memoryService,
    IAccountStore accountStore,
    IUpdateService updateService,
    IGameProcessManager processManager,
    ModCache modCache,
    ModHttp modHttp,
    McpJobManager jobManager,
    McpChangeNotifier changeNotifier) : IMcpToolProvider
{
    public IEnumerable<McpToolRegistration> GetTools()
    {
        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "get_environment_info",
                Description = "获取宿主机内存、本机 Java 列表、当前激活的 .minecraft 目录、账户登录状态（已脱敏）与启动器运行态概览。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["force_refresh_java"] = McpSchema.Bool("是否强制重新全盘扫描 Java，默认 false。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            GetEnvironmentInfoAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_mc_folders",
                Description = "列出已登记的所有 .minecraft 文件夹及当前激活项。",
                InputSchema = McpSchema.Object(),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            (_, _) =>
            {
                var active = folderService.GetActiveFolder();
                var folders = folderService.GetFolders().Select(f => new
                {
                    id = f.Id,
                    name = f.Name,
                    path = folderService.ResolvePath(f),
                    isActive = string.Equals(f.Id, active.Id, StringComparison.OrdinalIgnoreCase),
                    selectedVersionId = f.SelectedVersionId,
                });
                return Task.FromResult(McpToolCallResult.SuccessJson(new { activeFolderId = active.Id, folders }));
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "switch_mc_folder",
                Description = "切换当前激活的 .minecraft 文件夹。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["folder_id"] = McpSchema.String("目标 MC 文件夹 ID（可从 list_mc_folders 获取）。"),
                    },
                    "folder_id"),
                Annotations = new McpToolAnnotations { IdempotentHint = true },
            },
            McpPermissionLevel.Standard,
            async (args, ct) =>
            {
                var folderId = McpSchema.RequireString(args, "folder_id");
                var folder = await folderService.SetActiveFolderAsync(folderId, ct).ConfigureAwait(false);
                changeNotifier.Notify(McpChangeKind.Folders, detail: folder.Id);
                return McpToolCallResult.SuccessJson(new
                {
                    id = folder.Id,
                    name = folder.Name,
                    path = folderService.ResolvePath(folder),
                });
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "add_mc_folder",
                Description = "登记一个新的 .minecraft 游戏文件夹并可选立即激活。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["name"] = McpSchema.String("显示名称。"),
                        ["path"] = McpSchema.String("文件夹完整路径。"),
                        ["activate"] = McpSchema.Bool("添加后是否立即激活，默认 true。"),
                    },
                    "name", "path"),
            },
            McpPermissionLevel.Full,
            async (args, ct) =>
            {
                var name = McpSchema.RequireString(args, "name");
                var path = McpSchema.RequireString(args, "path");
                var activate = McpSchema.GetBool(args, "activate") ?? true;
                var folder = await folderService.AddFolderAsync(name, path, activate, ct).ConfigureAwait(false);
                changeNotifier.Notify(McpChangeKind.Folders, detail: folder.Id);
                return McpToolCallResult.SuccessJson(new
                {
                    id = folder.Id,
                    name = folder.Name,
                    path = folderService.ResolvePath(folder),
                    activated = activate,
                });
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "detect_java",
                Description = "扫描本机已安装及启动器托管的 Java 运行时，或探测指定路径的 java.exe。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["force_refresh"] = McpSchema.Bool("是否清除缓存重新扫描，默认 false。"),
                    ["probe_path"] = McpSchema.String("可选：单独探测某个 java.exe / JDK 目录的版本信息。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            async (args, ct) =>
            {
                var probePath = McpSchema.GetString(args, "probe_path");
                if (!string.IsNullOrWhiteSpace(probePath))
                {
                    var probed = await javaDetector.ProbeAsync(probePath.Trim(), ct).ConfigureAwait(false);
                    return probed is null
                        ? McpToolCallResult.Error($"无法从路径探测到有效 Java：{probePath}")
                        : McpToolCallResult.SuccessJson(FormatJava(probed));
                }

                var force = McpSchema.GetBool(args, "force_refresh") ?? false;
                var runtimes = await javaDetector.DetectAsync(force, ct).ConfigureAwait(false);
                return McpToolCallResult.SuccessJson(new
                {
                    count = runtimes.Count,
                    runtimes = runtimes.Select(FormatJava),
                });
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "download_java_runtime",
                Description = "自动从 Mojang 官方清单下载并托管安装指定主版本的 Java 运行时（8 / 17 / 21 / 25），以异步任务运行并返回 job_id。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["major_version"] = McpSchema.Integer("Java 主版本号，例如 8、17、21 或 25。", 8, 25),
                    },
                    "major_version"),
                Annotations = new McpToolAnnotations { OpenWorldHint = true },
            },
            McpPermissionLevel.Standard,
            (args, _) =>
            {
                var major = McpSchema.GetInt(args, "major_version")
                            ?? throw new ArgumentException("缺少必需参数：major_version");

                var req = major switch
                {
                    <= 8 => new JavaRequirement(8, 8, "jre-legacy"),
                    <= 17 => new JavaRequirement(17, 17, "java-runtime-gamma"),
                    <= 21 => new JavaRequirement(21, 21, "java-runtime-delta"),
                    _ => new JavaRequirement(major, null, "java-runtime-epsilon"),
                };

                var job = jobManager.StartJob(
                    "download_java",
                    $"下载 Java {req.MinMajor}",
                    async ctx =>
                    {
                        var progress = new Progress<JavaDownloadProgress>(p =>
                            ctx.Report(
                                "downloading",
                                string.IsNullOrWhiteSpace(p.CurrentFile)
                                    ? $"正在下载 Java {req.MinMajor} ({p.CompletedFiles}/{p.TotalFiles})"
                                    : $"正在下载 {p.CurrentFile} ({p.CompletedFiles}/{p.TotalFiles})",
                                p.Ratio));

                        var runtime = await javaDownloader
                            .DownloadForRequirementAsync(req, progress, ctx.CancellationToken)
                            .ConfigureAwait(false);
                        javaDetector.InvalidateCache();
                        changeNotifier.Notify(McpChangeKind.Java, detail: runtime.DisplayName);
                        return FormatJava(runtime);
                    });

                return Task.FromResult(McpToolCallResult.SuccessJson(new
                {
                    message = $"已启动后台任务下载 Java {req.MinMajor}，请使用 get_job_status 查询进度。",
                    job,
                }));
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "get_launcher_settings",
                Description = "读取 Solar Launcher 全局设置（敏感凭据如 CurseForgeApiKey、McpAuthToken 永不暴露明文）。",
                InputSchema = McpSchema.Object(),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            (_, _) => Task.FromResult(McpToolCallResult.SuccessJson(FormatSanitizedSettings(settings.Current))));

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "update_launcher_settings",
                Description = "局部更新全局启动器设置（需完全控制权限；禁止通过 MCP 修改 MCP 开关、端口、权限或鉴权密钥）。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["memory_allocation_mode"] = McpSchema.String("内存分配模式。", "automatic", "manual"),
                    ["max_memory_mb"] = McpSchema.Integer("手动模式下的最大内存（MB）。", 512, 65536),
                    ["java_path"] = McpSchema.String("全局默认 java.exe 路径；传空字符串表示自动选择。"),
                    ["auto_download_java"] = McpSchema.Bool("缺少匹配 Java 时是否自动下载。"),
                    ["extra_jvm_arguments"] = McpSchema.String("全局额外 JVM 参数。"),
                    ["extra_game_arguments"] = McpSchema.String("全局额外游戏参数。"),
                    ["download_threads"] = McpSchema.Integer("并发下载线程数。", 1, 32),
                    ["download_mirror_url"] = McpSchema.String("游戏下载镜像根地址，空字符串表示直连 Mojang。"),
                    ["mod_source_preference"] = McpSchema.String("Mod 源偏好。", "auto", "mirror_first", "mirror_only"),
                    ["mod_mirror_url"] = McpSchema.String("Mod 镜像根地址。"),
                    ["auto_open_log_window"] = McpSchema.Bool("启动游戏时是否自动打开日志窗。"),
                    ["default_isolation_scope"] = McpSchema.String("新建版本默认隔离档位。", "off", "modable", "unstable", "modable_or_unstable", "all"),
                }),
            },
            McpPermissionLevel.Full,
            UpdateLauncherSettingsAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "check_launcher_update",
                Description = "只读检查 Solar Launcher 是否有新版本可用（仅查询发布信息，不下载也不重启启动器）。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["channel"] = McpSchema.String("可选覆盖通道。", "auto", "stable", "prerelease"),
                    ["force"] = McpSchema.Bool("是否强制忽略冷却检查，默认 false。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true, OpenWorldHint = true },
            },
            McpPermissionLevel.ReadOnly,
            CheckLauncherUpdateAsync);
    }

    private async Task<McpToolCallResult> GetEnvironmentInfoAsync(JsonObject args, CancellationToken ct)
    {
        var forceJava = McpSchema.GetBool(args, "force_refresh_java") ?? false;
        var runtimes = await javaDetector.DetectAsync(forceJava, ct).ConfigureAwait(false);
        var activeFolder = folderService.GetActiveFolder();

        var memInfo = systemMemory.GetCurrent();
        var totalMem = memInfo.TotalMb;
        var availMem = memInfo.AvailableMb;
        var recommendedMem = memoryService.Recommend(MemoryAllocationService.CountMods(minecraftPaths.MinecraftRoot));

        GameAccount? activeAccount = null;
        if (!string.IsNullOrWhiteSpace(accountStore.ActiveAccountId))
        {
            activeAccount = await accountStore.GetAsync(accountStore.ActiveAccountId, ct).ConfigureAwait(false);
        }

        return McpToolCallResult.SuccessJson(new
        {
            launcher = new
            {
                currentVersion = updateService.Runtime.CurrentVersion.ToString(),
                architecture = updateService.Runtime.ArchitectureRid,
                distribution = updateService.Runtime.DistributionKind.ToString(),
                dataRoot = CrashDataRedactor.Redact(appPaths.Data),
                mcpPermissionLevel = settings.Current.McpPermissionLevel.ToString(),
            },
            memory = new
            {
                totalPhysicalMb = totalMem,
                availablePhysicalMb = availMem,
                allocationMode = settings.Current.MemoryAllocationMode.ToString(),
                configuredMaxMb = settings.Current.MaxMemoryMb,
                recommendedMb = recommendedMem,
            },
            activeMinecraftFolder = new
            {
                id = activeFolder.Id,
                name = activeFolder.Name,
                path = minecraftPaths.MinecraftRoot,
                selectedVersionId = activeFolder.SelectedVersionId,
            },
            account = new
            {
                signedIn = activeAccount is not null,
                username = activeAccount?.Username,
                type = activeAccount is not null ? "msa" : (string?)null,
            },
            activeSessionsCount = processManager.ActiveSessions.Count,
            recentSessionsCount = processManager.RecentSessions.Count,
            javaRuntimes = runtimes.Select(FormatJava),
        });
    }

    private async Task<McpToolCallResult> UpdateLauncherSettingsAsync(JsonObject args, CancellationToken ct)
    {
        var s = settings.Current;
        var modSourceChanged = false;

        if (McpSchema.GetString(args, "memory_allocation_mode") is { } memMode)
        {
            s.MemoryAllocationMode = memMode.Equals("manual", StringComparison.OrdinalIgnoreCase)
                ? MemoryAllocationMode.Manual
                : MemoryAllocationMode.Automatic;
        }

        if (McpSchema.GetInt(args, "max_memory_mb") is { } maxMem)
        {
            s.MaxMemoryMb = MemoryAllocator.Clamp(maxMem);
        }

        if (McpSchema.HasKey(args, "java_path"))
        {
            var raw = McpSchema.GetString(args, "java_path");
            s.JavaPath = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }

        if (McpSchema.GetBool(args, "auto_download_java") is { } autoJava)
        {
            s.AutoDownloadJava = autoJava;
        }

        if (McpSchema.HasKey(args, "extra_jvm_arguments"))
        {
            s.ExtraJvmArguments = McpSchema.GetString(args, "extra_jvm_arguments")?.Trim() ?? "";
        }

        if (McpSchema.HasKey(args, "extra_game_arguments"))
        {
            s.ExtraGameArguments = McpSchema.GetString(args, "extra_game_arguments")?.Trim() ?? "";
        }

        if (McpSchema.GetInt(args, "download_threads") is { } threads)
        {
            s.DownloadThreads = Math.Clamp(threads, 1, 32);
        }

        if (McpSchema.HasKey(args, "download_mirror_url"))
        {
            var mirror = McpSchema.GetString(args, "download_mirror_url");
            s.DownloadMirrorUrl = string.IsNullOrWhiteSpace(mirror) ? null : mirror.Trim();
        }

        if (McpSchema.GetString(args, "mod_source_preference") is { } pref)
        {
            var next = pref.ToLowerInvariant() switch
            {
                "mirror_first" => ModSourcePreference.MirrorFirst,
                "mirror_only" => ModSourcePreference.MirrorOnly,
                _ => ModSourcePreference.Auto,
            };
            if (s.ModSourcePreference != next)
            {
                s.ModSourcePreference = next;
                modSourceChanged = true;
            }
        }

        if (McpSchema.HasKey(args, "mod_mirror_url"))
        {
            var nextMirror = McpSchema.GetString(args, "mod_mirror_url");
            var normalized = string.IsNullOrWhiteSpace(nextMirror) ? null : nextMirror.Trim();
            if (!string.Equals(s.ModMirrorUrl, normalized, StringComparison.Ordinal))
            {
                s.ModMirrorUrl = normalized;
                modSourceChanged = true;
            }
        }

        if (McpSchema.GetBool(args, "auto_open_log_window") is { } autoLog)
        {
            s.AutoOpenLogWindow = autoLog;
        }

        if (McpSchema.GetString(args, "default_isolation_scope") is { } scope)
        {
            s.DefaultIsolationScope = scope.ToLowerInvariant() switch
            {
                "off" => VersionIsolationScope.Off,
                "modable" => VersionIsolationScope.Modable,
                "unstable" => VersionIsolationScope.Unstable,
                "modable_or_unstable" => VersionIsolationScope.ModableOrUnstable,
                _ => VersionIsolationScope.All,
            };
        }

        await settings.SaveAsync(ct).ConfigureAwait(false);
        if (modSourceChanged)
        {
            modCache.Clear();
            modHttp.ResetHostHealth();
        }

        changeNotifier.Notify(McpChangeKind.Settings);
        return McpToolCallResult.SuccessJson(FormatSanitizedSettings(s));
    }

    private async Task<McpToolCallResult> CheckLauncherUpdateAsync(JsonObject args, CancellationToken ct)
    {
        UpdateChannel? channel = McpSchema.GetString(args, "channel")?.ToLowerInvariant() switch
        {
            "stable" => UpdateChannel.Stable,
            "prerelease" => UpdateChannel.Prerelease,
            "auto" => UpdateChannel.Auto,
            _ => null,
        };
        var force = McpSchema.GetBool(args, "force") ?? false;

        var result = await updateService.CheckForUpdatesAsync(channel, force, ct).ConfigureAwait(false);
        var update = result.AvailableUpdate;
        return McpToolCallResult.SuccessJson(new
        {
            hasUpdate = result.HasUpdate,
            currentVersion = result.CurrentVersion.ToString(),
            latestVersion = update?.Version.ToString(),
            tagName = update?.TagName,
            title = update?.Title,
            isPrerelease = update?.IsPrerelease,
            publishedAt = update?.PublishedAt,
            releasePageUrl = update?.ReleasePageUrl,
            releaseNotes = update?.ReleaseNotes,
            message = result.Message,
            note = "出于安全与连接稳定性考虑，MCP 仅提供只读版本查询；如需升级请在 Solar Launcher 界面内确认更新。",
        });
    }

    private static object FormatJava(JavaRuntime j) => new
    {
        path = j.Path,
        version = j.Version,
        majorVersion = j.MajorVersion,
        is64Bit = j.Is64Bit,
        isJdk = j.IsJdk,
        vendor = j.Vendor,
        source = j.Source.ToString(),
        displayName = j.DisplayName,
    };

    private static object FormatSanitizedSettings(LauncherSettings s) => new
    {
        memoryAllocationMode = s.MemoryAllocationMode.ToString(),
        maxMemoryMb = s.MaxMemoryMb,
        javaPath = s.JavaPath,
        autoDownloadJava = s.AutoDownloadJava,
        extraJvmArguments = s.ExtraJvmArguments,
        extraGameArguments = s.ExtraGameArguments,
        downloadThreads = s.DownloadThreads,
        downloadMirrorUrl = s.DownloadMirrorUrl,
        modSourcePreference = s.ModSourcePreference.ToString(),
        modMirrorUrl = s.ModMirrorUrl,
        hasCurseForgeApiKey = !string.IsNullOrWhiteSpace(s.CurseForgeApiKey),
        afterLaunchAction = s.AfterLaunchAction.ToString(),
        autoOpenLogWindow = s.AutoOpenLogWindow,
        defaultIsolationScope = s.DefaultIsolationScope.ToString(),
        gameLanguage = s.GameLanguage.ToString(),
        updateChannel = s.UpdateChannel.ToString(),
        autoCheckUpdates = s.AutoCheckUpdates,
        mcpEnabled = s.McpEnabled,
        mcpPort = s.McpPort,
        mcpPermissionLevel = s.McpPermissionLevel.ToString(),
    };
}
