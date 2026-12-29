using System.Text.Json.Nodes;
using Solar.Core.Addons;
using Solar.Core.Content;
using Solar.Core.Java;
using Solar.Core.Launch;
using Solar.Core.Loaders;
using Solar.Core.Minecraft;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;
using Solar.Mcp.Protocol;
using Solar.Mcp.Runtime;

namespace Solar.Mcp.Tools;

/// <summary>游戏版本（实例）列表、配置修改、下载创建、加载器升级、文件修复、重命名与删除。</summary>
public sealed class VersionTools(
    IVersionRepository repository,
    IVersionManifestService manifestService,
    ILoaderVersionService loaderVersionService,
    ILoaderInstaller loaderInstaller,
    IAddonCatalog addonCatalog,
    IOptiFineService optiFineService,
    ILiteLoaderService liteLoaderService,
    IVersionCreationService creationService,
    IGameLaunchService launchService,
    IGameProcessManager processManager,
    IContentManager contentManager,
    IJavaDetector javaDetector,
    IJavaDownloadService javaDownloader,
    IMinecraftFolderService folderService,
    ISettingsService settings,
    MinecraftPaths minecraftPaths,
    McpJobManager jobManager,
    McpChangeNotifier changeNotifier) : IMcpToolProvider
{
    public IEnumerable<McpToolRegistration> GetTools()
    {
        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_versions",
                Description = "列出当前 MC 文件夹内已安装的所有游戏版本（实例），包含加载器、隔离状态、游戏目录与 Mod 数量。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["include_hidden"] = McpSchema.Bool("是否包含隐藏版本，默认 false。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            ListVersionsAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "get_version",
                Description = "获取单个游戏版本的完整详情与独立设置（内存、Java、JVM/游戏参数、窗口、隔离目录、Mod/存档计数）。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("版本文件夹 ID。"),
                    },
                    "version_id"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            GetVersionAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "update_version_settings",
                Description = "修改指定版本的独立设置（内存上限、Java 路径、额外 JVM/游戏参数、版本隔离、窗口尺寸/全屏/标题、收藏/隐藏）。传 null 或空字符串可清除单版本覆盖。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID。"),
                        ["display_name"] = McpSchema.String("自定义显示名称，空字符串恢复默认。"),
                        ["max_memory_mb"] = McpSchema.Integer("单版本最大内存（MB），传 0 表示清除覆盖并跟随全局。", 0, 65536),
                        ["java_path"] = McpSchema.String("单版本 Java 路径；传 \"auto\" 强制自动匹配；传空字符串跟随全局。"),
                        ["extra_jvm_arguments"] = McpSchema.String("单版本额外 JVM 参数，追加在全局参数之后。"),
                        ["extra_game_arguments"] = McpSchema.String("单版本额外游戏参数，追加在全局参数之后。"),
                        ["version_isolation"] = McpSchema.Bool("是否开启版本隔离。"),
                        ["window_width"] = McpSchema.Integer("自定义窗口宽度，传 0 恢复默认。", 0, 7680),
                        ["window_height"] = McpSchema.Integer("自定义窗口高度，传 0 恢复默认。", 0, 4320),
                        ["fullscreen"] = McpSchema.Bool("是否全屏启动。"),
                        ["custom_window_title"] = McpSchema.String("自定义游戏窗口标题。"),
                        ["is_favorite"] = McpSchema.Bool("是否收藏。"),
                        ["is_hidden"] = McpSchema.Bool("是否隐藏。"),
                        ["select_as_active"] = McpSchema.Bool("是否同时将该版本设为当前选中版本。"),
                    },
                    "version_id"),
            },
            McpPermissionLevel.Standard,
            UpdateVersionSettingsAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_available_mc_versions",
                Description = "查询可下载的 Minecraft 官方版本列表（支持按 release/snapshot/old_beta/old_alpha 筛选与关键字过滤）。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["type"] = McpSchema.String("版本类型过滤，默认 release。", "release", "snapshot", "old_beta", "old_alpha", "all"),
                    ["search"] = McpSchema.String("可选版本号前缀/关键字过滤，例如 1.21 或 1.20.1。"),
                    ["limit"] = McpSchema.Integer("返回最大条数，默认 30。", 1, 200),
                    ["force_refresh"] = McpSchema.Bool("是否强制刷新清单缓存，默认 false。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true, OpenWorldHint = true },
            },
            McpPermissionLevel.ReadOnly,
            ListAvailableMcVersionsAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_available_loaders_and_addons",
                Description = "查询指定 Minecraft 版本可用的模组加载器（Forge/NeoForge/Fabric/Quilt）与附加组件（OptiFine/Fabric API/OptiFabric/LiteLoader）版本列表。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["mc_version"] = McpSchema.String("Minecraft 版本号，例如 1.21.4 或 1.20.1。"),
                        ["loader"] = McpSchema.String("可选仅查单个加载器。", "forge", "neoforge", "fabric", "quilt", "all"),
                        ["include_addons"] = McpSchema.Bool("是否同时查询 OptiFine / Fabric API / LiteLoader，默认 false。"),
                        ["limit"] = McpSchema.Integer("每类最多返回条数，默认 15。", 1, 50),
                    },
                    "mc_version"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true, OpenWorldHint = true },
            },
            McpPermissionLevel.ReadOnly,
            ListAvailableLoadersAndAddonsAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "create_game_version",
                Description = "下载并创建一个新的 Minecraft 游戏版本（自动安装加载器、补齐原版 jar/libraries/assets 及可选 Fabric API / OptiFine），以异步后台任务执行并返回 job_id。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["mc_version"] = McpSchema.String("Minecraft 版本号，例如 1.21.4。"),
                        ["name"] = McpSchema.String("可选自定义版本文件夹名称，不传则按版本与加载器自动命名。"),
                        ["loader"] = McpSchema.String("模组加载器，默认 vanilla。", "vanilla", "forge", "neoforge", "fabric", "quilt"),
                        ["loader_version"] = McpSchema.String("可选指定加载器版本号；留空则自动挑选最新推荐/稳定版。"),
                        ["install_fabric_api"] = McpSchema.Bool("Fabric/Quilt 版本是否顺带安装匹配版本的 Fabric API，默认 false。"),
                        ["install_optifine"] = McpSchema.Bool("是否安装匹配的最新 OptiFine，默认 false。"),
                        ["version_isolation"] = McpSchema.Bool("是否开启版本隔离；留空则按全局隔离策略决定。"),
                    },
                    "mc_version"),
                Annotations = new McpToolAnnotations { OpenWorldHint = true },
            },
            McpPermissionLevel.Standard,
            CreateGameVersionAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "upgrade_version_loader",
                Description = "原地升级或切换已有版本的加载器小版本（例如升级 Fabric / NeoForge / Forge 版本），保留存档与 mods 目录；以异步后台任务执行。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标已有版本 ID。"),
                        ["loader"] = McpSchema.String("目标加载器（留空则沿用当前版本的加载器）。", "forge", "neoforge", "fabric", "quilt"),
                        ["loader_version"] = McpSchema.String("目标加载器版本号（留空则自动选最新稳定版）。"),
                    },
                    "version_id"),
                Annotations = new McpToolAnnotations { OpenWorldHint = true },
            },
            McpPermissionLevel.Standard,
            UpgradeVersionLoaderAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "repair_or_prepare_version",
                Description = "校验并补全指定版本缺失的游戏文件、依赖库、资源文件与加载器（不启动游戏），以异步后台任务执行。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID。"),
                    },
                    "version_id"),
                Annotations = new McpToolAnnotations { IdempotentHint = true, OpenWorldHint = true },
            },
            McpPermissionLevel.Standard,
            RepairOrPrepareVersionAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "rename_version",
                Description = "重命名游戏版本文件夹及对应 JSON / jar 文件（版本运行中会拒绝执行）。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("当前版本 ID。"),
                        ["new_id"] = McpSchema.String("新的版本 ID（文件夹名）。"),
                    },
                    "version_id", "new_id"),
            },
            McpPermissionLevel.Standard,
            RenameVersionAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "delete_version",
                Description = "永久删除整个游戏版本文件夹（包含其隔离目录下的存档与模组，不可恢复，需完全控制权限）。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("要删除的版本 ID。"),
                        ["confirm_version_id"] = McpSchema.String("二次确认：必须与 version_id 完全一致。"),
                    },
                    "version_id", "confirm_version_id"),
                Annotations = new McpToolAnnotations { DestructiveHint = true },
            },
            McpPermissionLevel.Full,
            DeleteVersionAsync);
    }

    private async Task<McpToolCallResult> ListVersionsAsync(JsonObject args, CancellationToken ct)
    {
        var includeHidden = McpSchema.GetBool(args, "include_hidden") ?? false;
        var all = await repository.GetAllAsync(ct).ConfigureAwait(false);
        var selectedId = folderService.GetSelectedVersionId();

        var filtered = all
            .Where(v => includeHidden || !v.IsHidden)
            .Select(v => FormatVersionSummary(v, selectedId))
            .ToArray();

        return McpToolCallResult.SuccessJson(new
        {
            minecraftRoot = minecraftPaths.MinecraftRoot,
            selectedVersionId = selectedId,
            count = filtered.Length,
            versions = filtered,
        });
    }

    private async Task<McpToolCallResult> GetVersionAsync(JsonObject args, CancellationToken ct)
    {
        var versionId = McpSchema.RequireString(args, "version_id");
        var version = await repository.GetAsync(versionId, ct).ConfigureAwait(false);
        if (version is null)
        {
            return McpToolCallResult.Error($"找不到版本：{versionId}");
        }

        var gameDir = minecraftPaths.ResolveGameDirectory(version.Id, version.VersionIsolation);
        var mods = contentManager.List(ContentKind.Mods, gameDir);
        var saves = contentManager.List(ContentKind.Saves, gameDir);
        var resourcePacks = contentManager.List(ContentKind.ResourcePacks, gameDir);
        var shaderPacks = contentManager.List(ContentKind.ShaderPacks, gameDir);
        var running = processManager.ActiveSessions.Where(s => string.Equals(s.Version.Id, version.Id, StringComparison.OrdinalIgnoreCase)).ToArray();

        return McpToolCallResult.SuccessJson(new
        {
            id = version.Id,
            name = version.Name,
            minecraftVersion = version.MinecraftVersion,
            loader = version.Loader.ToString(),
            loaderVersion = version.LoaderVersion,
            displayLoader = version.DisplayLoader,
            optiFineVersion = version.OptiFineVersion,
            liteLoaderVersion = version.LiteLoaderVersion,
            isModable = version.IsModable,
            versionIsolation = version.VersionIsolation,
            loaderInstalled = version.LoaderInstalled,
            gameDirectory = gameDir,
            versionDirectory = minecraftPaths.GetVersionDirectory(version.Id),
            settings = new
            {
                displayName = version.Settings.DisplayName,
                maxMemoryMb = version.MaxMemoryMb,
                javaPath = version.JavaPath,
                extraJvmArguments = version.ExtraJvmArguments,
                extraGameArguments = version.ExtraGameArguments,
                windowWidth = version.WindowWidth,
                windowHeight = version.WindowHeight,
                fullscreen = version.Fullscreen,
                customWindowTitle = version.CustomWindowTitle,
                isFavorite = version.IsFavorite,
                isHidden = version.IsHidden,
                lastPlayedAt = version.LastPlayedAt,
                companionMods = version.CompanionMods,
            },
            counts = new
            {
                modsTotal = mods.Count,
                modsEnabled = mods.Count(m => m.IsEnabled),
                modsDisabled = mods.Count(m => m.IsDisabled),
                saves = saves.Count,
                resourcePacks = resourcePacks.Count,
                shaderPacks = shaderPacks.Count,
            },
            runningSessions = running.Select(s => new { sessionId = s.Id, pid = s.ProcessId, state = s.State.ToString() }),
        });
    }

    private async Task<McpToolCallResult> UpdateVersionSettingsAsync(JsonObject args, CancellationToken ct)
    {
        var versionId = McpSchema.RequireString(args, "version_id");
        var version = await repository.GetAsync(versionId, ct).ConfigureAwait(false);
        if (version is null)
        {
            return McpToolCallResult.Error($"找不到版本：{versionId}");
        }

        if (McpSchema.HasKey(args, "display_name"))
        {
            var dn = McpSchema.GetString(args, "display_name");
            version.Settings.DisplayName = string.IsNullOrWhiteSpace(dn) ? null : dn.Trim();
        }

        if (McpSchema.GetInt(args, "max_memory_mb") is { } mem)
        {
            version.MaxMemoryMb = mem <= 0 ? null : Math.Clamp(mem, 512, 65536);
        }

        if (McpSchema.HasKey(args, "java_path"))
        {
            var jp = McpSchema.GetString(args, "java_path");
            version.JavaPath = string.IsNullOrWhiteSpace(jp) ? null : jp.Trim();
        }

        if (McpSchema.HasKey(args, "extra_jvm_arguments"))
        {
            var jvm = McpSchema.GetString(args, "extra_jvm_arguments");
            version.ExtraJvmArguments = string.IsNullOrWhiteSpace(jvm) ? null : jvm.Trim();
        }

        if (McpSchema.HasKey(args, "extra_game_arguments"))
        {
            var game = McpSchema.GetString(args, "extra_game_arguments");
            version.ExtraGameArguments = string.IsNullOrWhiteSpace(game) ? null : game.Trim();
        }

        if (McpSchema.GetBool(args, "version_isolation") is { } iso)
        {
            version.VersionIsolation = iso;
        }

        if (McpSchema.GetInt(args, "window_width") is { } width)
        {
            version.WindowWidth = width <= 0 ? null : width;
        }

        if (McpSchema.GetInt(args, "window_height") is { } height)
        {
            version.WindowHeight = height <= 0 ? null : height;
        }

        if (McpSchema.GetBool(args, "fullscreen") is { } fs)
        {
            version.Fullscreen = fs;
        }

        if (McpSchema.HasKey(args, "custom_window_title") )
        {
            var title = McpSchema.GetString(args, "custom_window_title");
            version.CustomWindowTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        }

        if (McpSchema.GetBool(args, "is_favorite") is { } fav)
        {
            version.IsFavorite = fav;
        }

        if (McpSchema.GetBool(args, "is_hidden") is { } hidden)
        {
            version.IsHidden = hidden;
        }

        await repository.SaveSettingsAsync(version, ct).ConfigureAwait(false);

        if (McpSchema.GetBool(args, "select_as_active") == true)
        {
            await folderService.SetSelectedVersionAsync(version.Id, ct).ConfigureAwait(false);
        }

        changeNotifier.Notify(McpChangeKind.Versions, version.Id, "更新版本设置");
        return McpToolCallResult.SuccessJson(new
        {
            updated = true,
            version = FormatVersionSummary(version, folderService.GetSelectedVersionId()),
        });
    }

    private async Task<McpToolCallResult> ListAvailableMcVersionsAsync(JsonObject args, CancellationToken ct)
    {
        var typeFilter = McpSchema.GetString(args, "type")?.Trim().ToLowerInvariant() ?? "release";
        var search = McpSchema.GetString(args, "search")?.Trim();
        var limit = Math.Clamp(McpSchema.GetInt(args, "limit") ?? 30, 1, 200);
        var force = McpSchema.GetBool(args, "force_refresh") ?? false;

        var manifest = await manifestService.GetManifestAsync(force, ct).ConfigureAwait(false);
        var query = manifest.Versions.AsEnumerable();

        if (typeFilter != "all")
        {
            query = query.Where(v => string.Equals(v.Type, typeFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(v => v.Id.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var items = query.Take(limit).Select(v => new
        {
            id = v.Id,
            type = v.Type,
            releaseTime = v.ReleaseTime,
        }).ToArray();

        return McpToolCallResult.SuccessJson(new
        {
            latestRelease = manifest.Latest?.Release,
            latestSnapshot = manifest.Latest?.Snapshot,
            count = items.Length,
            versions = items,
        });
    }

    private async Task<McpToolCallResult> ListAvailableLoadersAndAddonsAsync(JsonObject args, CancellationToken ct)
    {
        var mcVersion = McpSchema.RequireString(args, "mc_version");
        var loaderArg = McpSchema.GetString(args, "loader")?.Trim().ToLowerInvariant() ?? "all";
        var includeAddons = McpSchema.GetBool(args, "include_addons") ?? false;
        var limit = Math.Clamp(McpSchema.GetInt(args, "limit") ?? 15, 1, 50);

        ModLoader[] targetLoaders = loaderArg switch
        {
            "forge" => [ModLoader.Forge],
            "neoforge" => [ModLoader.NeoForge],
            "fabric" => [ModLoader.Fabric],
            "quilt" => [ModLoader.Quilt],
            _ => [ModLoader.Fabric, ModLoader.NeoForge, ModLoader.Forge, ModLoader.Quilt],
        };

        var loaders = new Dictionary<string, object>();
        foreach (var loader in targetLoaders)
        {
            try
            {
                var list = await loaderVersionService.GetVersionsAsync(loader, mcVersion, ct).ConfigureAwait(false);
                loaders[loader.ToString().ToLowerInvariant()] = list
                    .Take(limit)
                    .Select(v => new { version = v.Version, isStable = v.IsStable })
                    .ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loaders[loader.ToString().ToLowerInvariant()] = new { error = ex.Message };
            }
        }

        Dictionary<string, object>? addons = null;
        if (includeAddons)
        {
            addons = new Dictionary<string, object>();
            try
            {
                var ofBuilds = await optiFineService.GetBuildsAsync(mcVersion, ct).ConfigureAwait(false);
                addons["optifine"] = ofBuilds.Take(limit)
                    .Select(b => new { version = b.Version, display = b.DisplayVersion, forgeVersion = b.ForgeVersion })
                    .ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                addons["optifine"] = new { error = ex.Message };
            }

            try
            {
                var fapi = await addonCatalog.GetFabricApiAsync(mcVersion, ModLoader.Fabric, ct).ConfigureAwait(false);
                addons["fabricApi"] = fapi.Take(limit)
                    .Select(a => new { version = a.VersionNumber, fileName = a.FileName })
                    .ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                addons["fabricApi"] = new { error = ex.Message };
            }

            try
            {
                var ll = await liteLoaderService.GetBuildsAsync(mcVersion, ct).ConfigureAwait(false);
                if (ll.Count > 0)
                {
                    addons["liteloader"] = ll.Take(limit).Select(b => new { version = b.Version }).ToArray();
                }
            }
            catch
            {
            }
        }

        return McpToolCallResult.SuccessJson(new { mcVersion, loaders, addons });
    }

    private Task<McpToolCallResult> CreateGameVersionAsync(JsonObject args, CancellationToken _)
    {
        var mcVersion = McpSchema.RequireString(args, "mc_version");
        var customName = McpSchema.GetString(args, "name")?.Trim();
        var loader = ParseLoader(McpSchema.GetString(args, "loader"));
        var requestedLoaderVersion = McpSchema.GetString(args, "loader_version")?.Trim();
        var installFabricApi = McpSchema.GetBool(args, "install_fabric_api") ?? false;
        var installOptiFine = McpSchema.GetBool(args, "install_optifine") ?? false;
        var explicitIsolation = McpSchema.GetBool(args, "version_isolation");

        var title = string.IsNullOrWhiteSpace(customName)
            ? $"创建版本 {mcVersion} ({loader})"
            : $"创建版本 {customName}";

        var job = jobManager.StartJob(
            "create_version",
            title,
            async ctx =>
            {
                var ct = ctx.CancellationToken;
                string? loaderVersion = requestedLoaderVersion;

                if (loader != ModLoader.Vanilla && string.IsNullOrWhiteSpace(loaderVersion))
                {
                    ctx.Report("resolving_loader", $"正在获取 {mcVersion} 的 {loader} 版本列表…", 0.05);
                    var available = await loaderVersionService.GetVersionsAsync(loader, mcVersion, ct).ConfigureAwait(false);
                    var picked = available.FirstOrDefault(v => v.IsStable) ?? available.FirstOrDefault()
                        ?? throw new InvalidOperationException($"没有找到适配 Minecraft {mcVersion} 的 {loader} 版本。");
                    loaderVersion = picked.Version;
                }

                AddonModVersion? fabricApi = null;
                if (installFabricApi && loader is ModLoader.Fabric or ModLoader.Quilt)
                {
                    ctx.Report("resolving_addons", "正在匹配 Fabric API…", 0.1);
                    var fapiList = await addonCatalog.GetFabricApiAsync(mcVersion, loader, ct).ConfigureAwait(false);
                    fabricApi = fapiList.FirstOrDefault();
                }

                OptiFineBuild? optiFine = null;
                if (installOptiFine)
                {
                    ctx.Report("resolving_addons", "正在匹配 OptiFine…", 0.12);
                    var builds = await optiFineService.GetBuildsAsync(mcVersion, ct).ConfigureAwait(false);
                    optiFine = builds.FirstOrDefault();
                }

                var components = new ComponentSelection
                {
                    Loader = loader,
                    LoaderVersion = loaderVersion,
                    FabricApi = fabricApi,
                    OptiFine = optiFine,
                };

                var isolation = explicitIsolation ?? VersionIsolationPolicy.ShouldIsolate(
                    settings.Current.DefaultIsolationScope,
                    components.NeedsIsolation,
                    unstable: VersionIsolationPolicy.IsUnstable(null, mcVersion));

                var request = new VersionCreateRequest(
                    Name: customName ?? "",
                    MinecraftVersion: mcVersion,
                    Components: components,
                    VersionIsolation: isolation);

                var progress = new Progress<VersionCreateProgress>(p =>
                    ctx.Report(p.Stage.ToString().ToLowerInvariant(), p.Message, p.Ratio));

                var created = await creationService.CreateAsync(request, progress, ct).ConfigureAwait(false);
                changeNotifier.Notify(McpChangeKind.Versions, created.Id, "创建游戏版本");
                return FormatVersionSummary(created, folderService.GetSelectedVersionId());
            });

        return Task.FromResult(McpToolCallResult.SuccessJson(new
        {
            message = "已启动后台任务下载并创建游戏版本，请调用 get_job_status 查询进度。",
            job,
        }));
    }

    private async Task<McpToolCallResult> UpgradeVersionLoaderAsync(JsonObject args, CancellationToken ct)
    {
        var versionId = McpSchema.RequireString(args, "version_id");
        var version = await repository.GetAsync(versionId, ct).ConfigureAwait(false);
        if (version is null)
        {
            return McpToolCallResult.Error($"找不到版本：{versionId}");
        }

        if (IsVersionRunning(version.Id))
        {
            return McpToolCallResult.Error($"版本「{version.Id}」正在运行，请先使用 stop_game 关闭游戏后再升级加载器。");
        }

        var targetLoader = McpSchema.HasKey(args, "loader")
            ? ParseLoader(McpSchema.GetString(args, "loader"))
            : version.Loader;

        if (targetLoader == ModLoader.Vanilla)
        {
            return McpToolCallResult.Error("原版无法升级加载器；请通过 loader 参数指定 forge / neoforge / fabric / quilt。");
        }

        var requestedLoaderVer = McpSchema.GetString(args, "loader_version")?.Trim();

        var job = jobManager.StartJob(
            "upgrade_loader",
            $"升级 {version.Id} 的 {targetLoader}",
            async ctx =>
            {
                var token = ctx.CancellationToken;
                var targetVer = requestedLoaderVer;
                if (string.IsNullOrWhiteSpace(targetVer))
                {
                    ctx.Report("resolving", $"正在查询 {version.MinecraftVersion} 的最新 {targetLoader}…", 0.1);
                    var list = await loaderVersionService.GetVersionsAsync(targetLoader, version.MinecraftVersion, token)
                        .ConfigureAwait(false);
                    var best = list.FirstOrDefault(v => v.IsStable) ?? list.FirstOrDefault()
                        ?? throw new InvalidOperationException($"没有找到适配 {version.MinecraftVersion} 的 {targetLoader} 版本。");
                    targetVer = best.Version;
                }

                var javaPath = await ResolveJavaPathForLoaderAsync(version, token).ConfigureAwait(false);
                var progress = new Progress<LoaderInstallProgress>(p =>
                    ctx.Report("installing_loader", p.Stage, p.Total > 0 ? (double)p.Current / p.Total : 0.4));

                await loaderInstaller.InstallAsync(
                    targetLoader,
                    version.MinecraftVersion,
                    targetVer,
                    javaPath,
                    progress,
                    token,
                    targetVersionId: version.Id).ConfigureAwait(false);

                version.Loader = targetLoader;
                version.LoaderVersion = targetVer;
                version.IsModable = true;
                version.LoaderInstalled = true;
                await repository.SaveSettingsAsync(version, token).ConfigureAwait(false);

                ctx.Report("preparing", "正在补全加载器依赖文件…", 0.8);
                await launchService.PrepareAsync(version, ct: token).ConfigureAwait(false);

                changeNotifier.Notify(McpChangeKind.Versions, version.Id, $"升级加载器至 {targetLoader} {targetVer}");
                return new
                {
                    versionId = version.Id,
                    minecraftVersion = version.MinecraftVersion,
                    loader = targetLoader.ToString(),
                    loaderVersion = targetVer,
                };
            });

        return McpToolCallResult.SuccessJson(new
        {
            message = $"已启动后台任务将 {version.Id} 的加载器更新为 {targetLoader}，请调用 get_job_status 查询进度。",
            job,
        });
    }

    private async Task<McpToolCallResult> RepairOrPrepareVersionAsync(JsonObject args, CancellationToken ct)
    {
        var versionId = McpSchema.RequireString(args, "version_id");
        var version = await repository.GetAsync(versionId, ct).ConfigureAwait(false);
        if (version is null)
        {
            return McpToolCallResult.Error($"找不到版本：{versionId}");
        }

        var job = jobManager.StartJob(
            "repair_version",
            $"补全/修复版本 {version.Id}",
            async ctx =>
            {
                var dlProgress = new Progress<Solar.Core.Download.DownloadProgress>(p =>
                    ctx.Report("downloading", string.IsNullOrWhiteSpace(p.CurrentFile) ? "正在补全文件…" : p.CurrentFile, p.Ratio));
                var stageProgress = new Progress<LaunchStageChanged>(s =>
                    ctx.Report(s.Stage.ToString().ToLowerInvariant(), s.Message, s.Ratio));

                await launchService.PrepareAsync(version, dlProgress, stageProgress, ctx.CancellationToken)
                    .ConfigureAwait(false);
                return new { versionId = version.Id, status = "ready" };
            });

        return McpToolCallResult.SuccessJson(new
        {
            message = $"已启动后台任务补全版本 {version.Id} 的缺失文件，请调用 get_job_status 查询进度。",
            job,
        });
    }

    private async Task<McpToolCallResult> RenameVersionAsync(JsonObject args, CancellationToken ct)
    {
        var oldId = McpSchema.RequireString(args, "version_id");
        var newId = McpSchema.RequireString(args, "new_id");

        if (IsVersionRunning(oldId))
        {
            return McpToolCallResult.Error($"版本「{oldId}」正在运行，请先关闭游戏后再重命名。");
        }

        var renamed = await repository.RenameAsync(oldId, newId, ct).ConfigureAwait(false);
        if (string.Equals(folderService.GetSelectedVersionId(), oldId, StringComparison.OrdinalIgnoreCase))
        {
            await folderService.SetSelectedVersionAsync(renamed.Id, ct).ConfigureAwait(false);
        }

        changeNotifier.Notify(McpChangeKind.Versions, renamed.Id, $"重命名 {oldId} -> {renamed.Id}");
        return McpToolCallResult.SuccessJson(FormatVersionSummary(renamed, folderService.GetSelectedVersionId()));
    }

    private async Task<McpToolCallResult> DeleteVersionAsync(JsonObject args, CancellationToken ct)
    {
        var versionId = McpSchema.RequireString(args, "version_id");
        var confirmId = McpSchema.RequireString(args, "confirm_version_id");

        if (!string.Equals(versionId, confirmId, StringComparison.Ordinal))
        {
            return McpToolCallResult.Error("confirm_version_id 必须与 version_id 完全一致，已取消删除。");
        }

        if (IsVersionRunning(versionId))
        {
            return McpToolCallResult.Error($"版本「{versionId}」正在运行，拒绝删除。请先调用 stop_game 关闭游戏。");
        }

        var existing = await repository.GetAsync(versionId, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return McpToolCallResult.Error($"找不到版本：{versionId}");
        }

        await repository.DeleteAsync(versionId, ct).ConfigureAwait(false);
        if (string.Equals(folderService.GetSelectedVersionId(), versionId, StringComparison.OrdinalIgnoreCase))
        {
            await folderService.SetSelectedVersionAsync(null, ct).ConfigureAwait(false);
        }

        changeNotifier.Notify(McpChangeKind.Versions, versionId, "删除版本");
        return McpToolCallResult.SuccessJson(new { deleted = true, versionId });
    }

    private async Task<string> ResolveJavaPathForLoaderAsync(GameVersion version, CancellationToken ct)
    {
        var configured = version.JavaPath is { Length: > 0 } vp && !vp.Equals(JavaSelectionValues.Auto, StringComparison.OrdinalIgnoreCase)
            ? vp
            : settings.Current.JavaPath;

        if (!string.IsNullOrWhiteSpace(configured) && (File.Exists(configured) || Directory.Exists(configured)))
        {
            var probed = await javaDetector.ProbeAsync(configured, ct).ConfigureAwait(false);
            return probed?.Path ?? configured;
        }

        var runtimes = await javaDetector.DetectAsync(ct).ConfigureAwait(false);
        if (runtimes.Count > 0)
        {
            return runtimes[0].Path;
        }

        if (settings.Current.AutoDownloadJava)
        {
            var downloaded = await javaDownloader
                .DownloadForRequirementAsync(new JavaRequirement(21), ct: ct)
                .ConfigureAwait(false);
            return downloaded.Path;
        }

        throw new InvalidOperationException("本机没有可用的 Java，无法执行加载器安装。");
    }

    private bool IsVersionRunning(string versionId) =>
        processManager.ActiveSessions.Any(s => string.Equals(s.Version.Id, versionId, StringComparison.OrdinalIgnoreCase));

    private object FormatVersionSummary(GameVersion v, string? selectedId)
    {
        var gameDir = minecraftPaths.ResolveGameDirectory(v.Id, v.VersionIsolation);
        var mods = contentManager.List(ContentKind.Mods, gameDir);
        return new
        {
            id = v.Id,
            name = v.Name,
            minecraftVersion = v.MinecraftVersion,
            loader = v.Loader.ToString(),
            loaderVersion = v.LoaderVersion,
            displayLoader = v.DisplayLoader,
            versionIsolation = v.VersionIsolation,
            gameDirectory = gameDir,
            isSelected = string.Equals(v.Id, selectedId, StringComparison.OrdinalIgnoreCase),
            isFavorite = v.IsFavorite,
            isHidden = v.IsHidden,
            modsEnabled = mods.Count(m => m.IsEnabled),
            modsDisabled = mods.Count(m => m.IsDisabled),
            lastPlayedAt = v.LastPlayedAt,
        };
    }

    internal static ModLoader ParseLoader(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "forge" => ModLoader.Forge,
        "neoforge" => ModLoader.NeoForge,
        "fabric" => ModLoader.Fabric,
        "quilt" => ModLoader.Quilt,
        _ => ModLoader.Vanilla,
    };
}
