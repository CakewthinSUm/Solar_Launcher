using System.Text.Json.Nodes;
using Solar.Core.Content;
using Solar.Core.Launch;
using Solar.Core.Modpacks;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;
using Solar.Mcp.Protocol;
using Solar.Mcp.Runtime;

namespace Solar.Mcp.Tools;

/// <summary>Mod / 资源包 / 光影 / 存档 / 数据包 / 整合包的查询、批量开关、下载、更新、导入导出与删除。</summary>
public sealed class ContentAndModTools(
    IVersionRepository versionRepository,
    IContentManager contentManager,
    IContentMetadataReader metadataReader,
    IContentOnlineLookupService onlineLookup,
    IContentUpdateService updateService,
    IModCatalogService catalogService,
    IModInstaller modInstaller,
    IModpackService modpackService,
    IGameProcessManager processManager,
    MinecraftPaths minecraftPaths,
    McpJobManager jobManager,
    McpChangeNotifier changeNotifier) : IMcpToolProvider
{
    public IEnumerable<McpToolRegistration> GetTools()
    {
        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_content",
                Description = "列出指定版本（或共享目录）的 mods / resourcepacks / shaderpacks / saves，包含启用状态（.disabled）、本地解析出的 Mod ID/版本/依赖，以及可选在线项目反查。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["version_id"] = McpSchema.String("目标版本 ID；留空则读取共享 .minecraft 目录。"),
                    ["kind"] = McpSchema.String("内容类型，默认 mods。", "mods", "resourcepacks", "shaderpacks", "saves"),
                    ["include_metadata"] = McpSchema.Bool("是否解析 jar/zip/level.dat 内嵌元数据（Mod ID、版本、依赖），默认 true。"),
                    ["resolve_online"] = McpSchema.Bool("是否按 SHA-1 反查在线 Modrinth 项目信息（较慢），默认 false。"),
                    ["filter"] = McpSchema.String("可选关键字筛选（匹配文件名、Mod 名或 Mod ID）。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            ListContentAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "toggle_content",
                Description = "批量启用或禁用指定版本里的 Mod / 资源包 / 光影（通过增删 .disabled 后缀）。支持一次传入多个文件名，非常适合二分法排查 Mod 冲突。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID；留空则操作共享目录。"),
                        ["kind"] = McpSchema.String("内容类型，默认 mods。", "mods", "resourcepacks", "shaderpacks"),
                        ["file_names"] = McpSchema.StringArray("要切换的文件名列表（可传含或不含 .disabled 的文件名）。"),
                        ["enabled"] = McpSchema.Bool("true 为启用，false 为禁用。"),
                    },
                    "file_names", "enabled"),
                Annotations = new McpToolAnnotations { IdempotentHint = true },
            },
            McpPermissionLevel.Standard,
            ToggleContentAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "search_online_content",
                Description = "在 Modrinth 与 CurseForge 聚合搜索 Mod / 整合包 / 资源包 / 光影 / 数据包（自动使用已配置的 MCIM 镜像降级）。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["query"] = McpSchema.String("搜索关键词，例如 sodium、iris、create、jei。"),
                        ["type"] = McpSchema.String("项目类型，默认 mod。", "mod", "modpack", "resourcepack", "shader", "datapack"),
                        ["game_version"] = McpSchema.String("可选 MC 版本过滤，如 1.21.4。"),
                        ["loader"] = McpSchema.String("可选加载器过滤（仅 type=mod 有效）。", "forge", "neoforge", "fabric", "quilt"),
                        ["source"] = McpSchema.String("可选指定源。", "all", "modrinth", "curseforge"),
                        ["sort"] = McpSchema.String("排序方式，默认 relevance。", "relevance", "downloads", "updated", "newest"),
                        ["limit"] = McpSchema.Integer("返回条数，默认 15。", 1, 50),
                    },
                    "query"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true, OpenWorldHint = true },
            },
            McpPermissionLevel.ReadOnly,
            SearchOnlineContentAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "get_online_versions",
                Description = "查询 Modrinth / CurseForge 某个项目适配指定 MC 版本与加载器的可下载文件列表。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["source"] = McpSchema.String("来源平台。", "modrinth", "curseforge"),
                        ["project_id"] = McpSchema.String("项目 ID 或 Modrinth slug。"),
                        ["type"] = McpSchema.String("项目类型，默认 mod。", "mod", "modpack", "resourcepack", "shader", "datapack"),
                        ["game_version"] = McpSchema.String("可选 MC 版本过滤。"),
                        ["loader"] = McpSchema.String("可选加载器过滤。", "forge", "neoforge", "fabric", "quilt"),
                        ["limit"] = McpSchema.Integer("最多返回条数，默认 15。", 1, 50),
                    },
                    "source", "project_id"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true, OpenWorldHint = true },
            },
            McpPermissionLevel.ReadOnly,
            GetOnlineVersionsAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "install_online_content",
                Description = "从 Modrinth / CurseForge 下载并安装 Mod / 资源包 / 光影 / 数据包到指定版本，自动展开并补全必需前置依赖（带 SHA-1 校验）。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID（强烈建议传入，自动按其 MC 版本与加载器匹配最佳文件）。"),
                        ["source"] = McpSchema.String("来源平台。", "modrinth", "curseforge"),
                        ["project_id"] = McpSchema.String("项目 ID 或 Modrinth slug。"),
                        ["type"] = McpSchema.String("内容类型，默认 mod。", "mod", "resourcepack", "shader", "datapack"),
                        ["mod_version_id"] = McpSchema.String("可选指定版本文件 ID；留空则自动挑选适配目标版本的最新正式版。"),
                        ["install_dependencies"] = McpSchema.Bool("是否自动递归安装必需前置 Mod，默认 true。"),
                        ["overwrite"] = McpSchema.Bool("已存在同名文件时是否覆盖，默认 false。"),
                        ["world"] = McpSchema.String("当 type=datapack 时必填：目标存档文件夹名。"),
                    },
                    "source", "project_id"),
                Annotations = new McpToolAnnotations { OpenWorldHint = true },
            },
            McpPermissionLevel.Standard,
            InstallOnlineContentAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "install_modpack",
                Description = "从 Modrinth（.mrpack）或 CurseForge 下载并安装整合包，自动新建隔离版本并下载全部 Mod；以异步后台任务执行并返回 job_id。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["source"] = McpSchema.String("来源平台。", "modrinth", "curseforge"),
                        ["project_id"] = McpSchema.String("整合包项目 ID。"),
                        ["mod_version_id"] = McpSchema.String("可选指定整合包版本 ID；留空则自动选最新版。"),
                        ["version_name"] = McpSchema.String("可选自定义安装后的版本名称。"),
                    },
                    "source", "project_id"),
                Annotations = new McpToolAnnotations { OpenWorldHint = true },
            },
            McpPermissionLevel.Standard,
            InstallModpackAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "check_content_updates",
                Description = "按 SHA-1 反查指定版本已安装的 Mod / 资源包 / 光影，并严格按当前 MC 版本与加载器检查哪些条目有兼容更新。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID。"),
                        ["kind"] = McpSchema.String("内容类型，默认 mods。", "mods", "resourcepacks", "shaderpacks"),
                        ["file_names"] = McpSchema.StringArray("可选：仅检查指定文件名列表，留空则检查全部。"),
                        ["force_refresh"] = McpSchema.Bool("是否强制忽略本地 SHA-1 缓存，默认 false。"),
                    },
                    "version_id"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true, OpenWorldHint = true },
            },
            McpPermissionLevel.ReadOnly,
            CheckContentUpdatesAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "update_content",
                Description = "将指定版本的一个或多个 Mod / 资源包 / 光影安全更新到兼容最新版本（带 SHA-1 校验、备份回滚并保留 .disabled 状态）。多文件批量更新时走异步任务。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID。"),
                        ["kind"] = McpSchema.String("内容类型，默认 mods。", "mods", "resourcepacks", "shaderpacks"),
                        ["file_names"] = McpSchema.StringArray("要更新的文件名列表；传空数组或省略时更新所有可更新条目。"),
                    },
                    "version_id"),
                Annotations = new McpToolAnnotations { OpenWorldHint = true },
            },
            McpPermissionLevel.Standard,
            UpdateContentAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "import_local_content",
                Description = "将本机已有文件或目录（.jar / 资源包 / 光影 / 存档 .zip 或世界文件夹）导入指定版本。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID；留空则导入共享目录。"),
                        ["kind"] = McpSchema.String("内容类型。", "mods", "resourcepacks", "shaderpacks", "saves"),
                        ["source_path"] = McpSchema.String("本机源文件路径或文件夹路径。"),
                        ["overwrite"] = McpSchema.Bool("同名条目已存在时是否覆盖，默认 false。"),
                    },
                    "kind", "source_path"),
            },
            McpPermissionLevel.Standard,
            ImportLocalContentAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "export_save_zip",
                Description = "将指定版本的某个存档打包导出为 ZIP 备份（在大幅修改 Mod 前建议先备份存档）。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID；留空则使用共享目录。"),
                        ["save_name"] = McpSchema.String("存档文件夹名称。"),
                        ["output_zip_path"] = McpSchema.String("可选输出 ZIP 完整路径；留空则自动输出到该版本 .solar/save-backups/ 目录。"),
                    },
                    "save_name"),
            },
            McpPermissionLevel.Standard,
            ExportSaveZipAsync);

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "delete_content",
                Description = "删除指定版本中的某个 Mod / 资源包 / 光影 / 存档（需完全控制权限；优先建议先使用 toggle_content 禁用）。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID；留空则操作共享目录。"),
                        ["kind"] = McpSchema.String("内容类型。", "mods", "resourcepacks", "shaderpacks", "saves"),
                        ["file_name"] = McpSchema.String("要删除的条目名。"),
                    },
                    "kind", "file_name"),
                Annotations = new McpToolAnnotations { DestructiveHint = true },
            },
            McpPermissionLevel.Full,
            DeleteContentAsync);
    }

    private async Task<McpToolCallResult> ListContentAsync(JsonObject args, CancellationToken ct)
    {
        var (version, gameDir) = await ResolveTargetDirectoryAsync(args, ct).ConfigureAwait(false);
        var kind = ParseContentKind(McpSchema.GetString(args, "kind"));
        var includeMeta = McpSchema.GetBool(args, "include_metadata") ?? true;
        var resolveOnline = McpSchema.GetBool(args, "resolve_online") ?? false;
        var filter = McpSchema.GetString(args, "filter")?.Trim();

        var packs = contentManager.List(kind, gameDir);
        var metaMap = new Dictionary<string, ContentMetadata>(StringComparer.OrdinalIgnoreCase);

        if (includeMeta || resolveOnline)
        {
            foreach (var p in packs)
            {
                ct.ThrowIfCancellationRequested();
                metaMap[p.Name] = metadataReader.Read(kind, p, computeHash: resolveOnline && !p.IsDirectory);
            }
        }

        IReadOnlyDictionary<string, ContentOnlineMatch> onlineMap =
            new Dictionary<string, ContentOnlineMatch>(StringComparer.OrdinalIgnoreCase);
        if (resolveOnline && kind != ContentKind.Saves)
        {
            var hashes = metaMap.Values
                .Select(m => m.Sha1)
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (hashes.Length > 0)
            {
                onlineMap = await onlineLookup.LookupBySha1Async(hashes, forceRefresh: false, ct).ConfigureAwait(false);
            }
        }

        var items = new List<object>();
        foreach (var p in packs)
        {
            metaMap.TryGetValue(p.Name, out var meta);
            ContentOnlineMatch? match = null;
            if (meta?.Sha1 is { } sha1)
            {
                onlineMap.TryGetValue(sha1, out match);
            }

            if (!string.IsNullOrWhiteSpace(filter))
            {
                var hit = p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                          || (meta?.Name?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
                          || (meta?.ModId?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
                          || (match?.Project.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!hit)
                {
                    continue;
                }
            }

            items.Add(new
            {
                fileName = p.Name,
                displayName = p.DisplayName,
                enabled = p.IsEnabled,
                isDirectory = p.IsDirectory,
                sizeBytes = p.SizeBytes,
                modifiedAt = p.ModifiedAt,
                metadata = meta is null ? null : new
                {
                    name = meta.Name,
                    modId = meta.ModId,
                    version = meta.Version,
                    loader = meta.Loader,
                    authors = meta.Authors,
                    dependencies = meta.Dependencies,
                    sha1 = meta.Sha1,
                    formatInfo = meta.FormatInfo,
                    gameInfo = meta.GameInfo,
                },
                online = match is null ? null : new
                {
                    source = match.Project.Source.ToString(),
                    projectId = match.Project.Id,
                    title = match.Project.Title,
                    versionId = match.VersionId,
                    versionNumber = match.VersionNumber,
                },
            });
        }

        return McpToolCallResult.SuccessJson(new
        {
            versionId = version?.Id,
            kind = kind.ToString(),
            directory = contentManager.GetContentDirectory(kind, gameDir),
            total = items.Count,
            enabledCount = packs.Count(p => p.IsEnabled),
            disabledCount = packs.Count(p => p.IsDisabled),
            items,
        });
    }

    private async Task<McpToolCallResult> ToggleContentAsync(JsonObject args, CancellationToken ct)
    {
        var (version, gameDir) = await ResolveTargetDirectoryAsync(args, ct).ConfigureAwait(false);
        var kind = ParseContentKind(McpSchema.GetString(args, "kind"));
        if (kind == ContentKind.Saves)
        {
            return McpToolCallResult.Error("存档不支持启用/禁用切换。");
        }

        if (version is not null && IsVersionRunning(version.Id))
        {
            return McpToolCallResult.Error($"版本「{version.Id}」正在运行，文件可能被游戏锁定，请先关闭游戏再切换 Mod。");
        }

        var fileNames = McpSchema.GetStringArray(args, "file_names");
        if (fileNames.Count == 0)
        {
            return McpToolCallResult.Error("file_names 不能为空。");
        }

        var enabled = McpSchema.GetBool(args, "enabled")
                      ?? throw new ArgumentException("缺少必需参数：enabled");

        var packs = contentManager.List(kind, gameDir);
        var changed = new List<object>();
        var notFound = new List<string>();
        var errors = new List<object>();

        foreach (var targetName in fileNames)
        {
            var pack = FindPackByName(packs, targetName);
            if (pack is null)
            {
                notFound.Add(targetName);
                continue;
            }

            try
            {
                var updated = contentManager.SetEnabled(kind, gameDir, pack, enabled);
                changed.Add(new { before = pack.Name, after = updated.Name, enabled = updated.IsEnabled });
            }
            catch (Exception ex)
            {
                errors.Add(new { fileName = targetName, error = ex.Message });
            }
        }

        if (changed.Count > 0)
        {
            changeNotifier.Notify(McpChangeKind.Content, version?.Id, $"切换 {changed.Count} 项 {kind}");
        }

        return McpToolCallResult.SuccessJson(new
        {
            versionId = version?.Id,
            kind = kind.ToString(),
            targetEnabled = enabled,
            changedCount = changed.Count,
            changed,
            notFound,
            errors,
        });
    }

    private async Task<McpToolCallResult> SearchOnlineContentAsync(JsonObject args, CancellationToken ct)
    {
        var text = McpSchema.RequireString(args, "query");
        var type = ParseProjectType(McpSchema.GetString(args, "type"));
        var gameVersion = McpSchema.GetString(args, "game_version")?.Trim();
        var loader = McpSchema.HasKey(args, "loader") && type.UsesLoader()
            ? VersionTools.ParseLoader(McpSchema.GetString(args, "loader"))
            : (ModLoader?)null;
        if (loader == ModLoader.Vanilla)
        {
            loader = null;
        }

        ModSource? source = McpSchema.GetString(args, "source")?.Trim().ToLowerInvariant() switch
        {
            "modrinth" => ModSource.Modrinth,
            "curseforge" => ModSource.CurseForge,
            _ => null,
        };

        var sort = McpSchema.GetString(args, "sort")?.Trim().ToLowerInvariant() switch
        {
            "downloads" => ModSort.Downloads,
            "updated" => ModSort.Updated,
            "newest" => ModSort.Newest,
            _ => ModSort.Relevance,
        };

        var limit = Math.Clamp(McpSchema.GetInt(args, "limit") ?? 15, 1, 50);

        var page = await catalogService.SearchAsync(new ModSearchQuery
        {
            Text = text,
            Type = type,
            GameVersion = string.IsNullOrWhiteSpace(gameVersion) ? null : gameVersion,
            Loader = loader,
            Source = source,
            Sort = sort,
            Limit = limit,
        }, ct).ConfigureAwait(false);

        return McpToolCallResult.SuccessJson(new
        {
            totalHits = page.TotalHits,
            failedSources = page.FailedSources.Select(s => s.ToString()),
            items = page.Items.Select(p => new
            {
                source = p.Source.ToString(),
                projectId = p.Id,
                slug = p.Slug,
                title = p.Title,
                summary = p.Summary,
                author = p.Author,
                downloads = p.Downloads,
                updatedAt = p.UpdatedAt,
                loaders = p.Loaders.Select(l => l.ToString()),
                projectType = p.ProjectType.ToString(),
                websiteUrl = p.WebsiteUrl,
            }),
        });
    }

    private async Task<McpToolCallResult> GetOnlineVersionsAsync(JsonObject args, CancellationToken ct)
    {
        var source = ParseModSource(McpSchema.RequireString(args, "source"));
        var projectId = McpSchema.RequireString(args, "project_id");
        var type = ParseProjectType(McpSchema.GetString(args, "type"));
        var gameVersion = McpSchema.GetString(args, "game_version")?.Trim();
        var loader = McpSchema.HasKey(args, "loader") && type.UsesLoader()
            ? VersionTools.ParseLoader(McpSchema.GetString(args, "loader"))
            : (ModLoader?)null;
        if (loader == ModLoader.Vanilla)
        {
            loader = null;
        }

        var limit = Math.Clamp(McpSchema.GetInt(args, "limit") ?? 15, 1, 50);
        var versions = await catalogService.GetVersionsAsync(source, projectId, new ModVersionQuery
        {
            Type = type,
            GameVersion = string.IsNullOrWhiteSpace(gameVersion) ? null : gameVersion,
            Loader = loader,
            Limit = limit,
        }, ct).ConfigureAwait(false);

        return McpToolCallResult.SuccessJson(new
        {
            source = source.ToString(),
            projectId,
            count = versions.Count,
            versions = versions.Take(limit).Select(v => new
            {
                versionId = v.Id,
                name = v.Name,
                versionNumber = v.VersionNumber,
                releaseType = v.ReleaseType.ToString(),
                publishedAt = v.PublishedAt,
                gameVersions = v.GameVersions,
                loaders = v.Loaders.Select(l => l.ToString()),
                fileName = v.File.FileName,
                fileSize = v.File.Size,
                requiredDependencies = v.Dependencies
                    .Where(d => d.Kind == ModDependencyKind.Required)
                    .Select(d => new { projectId = d.ProjectId, versionId = d.VersionId }),
            }),
        });
    }

    private async Task<McpToolCallResult> InstallOnlineContentAsync(JsonObject args, CancellationToken ct)
    {
        var source = ParseModSource(McpSchema.RequireString(args, "source"));
        var projectId = McpSchema.RequireString(args, "project_id");
        var type = ParseProjectType(McpSchema.GetString(args, "type"));
        if (type == ModProjectType.Modpack)
        {
            return McpToolCallResult.Error("整合包请使用 install_modpack 工具安装。");
        }

        var versionId = McpSchema.GetString(args, "version_id")?.Trim();
        GameVersion? targetGame = null;
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            targetGame = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false);
            if (targetGame is null)
            {
                return McpToolCallResult.Error($"找不到版本：{versionId}");
            }
        }

        var world = McpSchema.GetString(args, "world")?.Trim();
        var overwrite = McpSchema.GetBool(args, "overwrite") ?? false;
        var installDeps = McpSchema.GetBool(args, "install_dependencies") ?? true;
        var requestedModVersionId = McpSchema.GetString(args, "mod_version_id")?.Trim();

        var project = await catalogService.GetProjectAsync(source, projectId, ct).ConfigureAwait(false);
        var mcVersion = targetGame?.MinecraftVersion;
        var loader = type.UsesLoader() && targetGame is { Loader: not ModLoader.Vanilla }
            ? targetGame.Loader
            : (ModLoader?)null;

        var candidates = await catalogService.GetVersionsAsync(source, project.Id, new ModVersionQuery
        {
            Type = type,
            GameVersion = mcVersion,
            Loader = loader,
            Limit = 50,
        }, ct).ConfigureAwait(false);

        ModVersion? chosen;
        if (!string.IsNullOrWhiteSpace(requestedModVersionId))
        {
            chosen = candidates.FirstOrDefault(v =>
                string.Equals(v.Id, requestedModVersionId, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            chosen = candidates
                .OrderBy(v => v.ReleaseType)
                .ThenByDescending(v => v.PublishedAt ?? DateTimeOffset.MinValue)
                .FirstOrDefault();
        }

        if (chosen is null)
        {
            return McpToolCallResult.Error(
                $"未找到适配 {mcVersion ?? "任意版本"} {loader?.ToString() ?? ""} 的可下载文件（项目：{project.Title}）。");
        }

        ModInstallPlan plan;
        if (installDeps && type.UsesLoader())
        {
            plan = await catalogService.BuildInstallPlanAsync(project, chosen, mcVersion, loader, ct)
                .ConfigureAwait(false);
        }
        else
        {
            plan = new ModInstallPlan([
                new ModInstallItem(project, chosen, ModDependencyKind.Required, AlreadyInstalled: false, IsAvailable: true),
            ]);
        }

        var unavailable = plan.Items
            .Where(i => !i.IsAvailable)
            .Select(i => i.Project.Title)
            .ToArray();

        var result = await modInstaller.InstallAsync(
            targetGame,
            type,
            plan,
            world: world,
            overwrite: overwrite,
            ct: ct).ConfigureAwait(false);

        changeNotifier.Notify(McpChangeKind.Content, targetGame?.Id, $"安装 {project.Title}");
        return McpToolCallResult.SuccessJson(new
        {
            project = project.Title,
            version = chosen.VersionNumber,
            installedCount = result.Installed,
            skippedCount = result.Skipped,
            files = result.Files,
            unavailableDependencies = unavailable,
            targetDirectory = modInstaller.GetContentDirectory(targetGame, type, world),
        });
    }

    private async Task<McpToolCallResult> InstallModpackAsync(JsonObject args, CancellationToken ct)
    {
        var source = ParseModSource(McpSchema.RequireString(args, "source"));
        var projectId = McpSchema.RequireString(args, "project_id");
        var requestedVerId = McpSchema.GetString(args, "mod_version_id")?.Trim();
        var customVersionName = McpSchema.GetString(args, "version_name")?.Trim();

        var project = await catalogService.GetProjectAsync(source, projectId, ct).ConfigureAwait(false);
        var versions = await catalogService.GetVersionsAsync(source, project.Id, new ModVersionQuery
        {
            Type = ModProjectType.Modpack,
            Limit = 30,
        }, ct).ConfigureAwait(false);

        var chosen = !string.IsNullOrWhiteSpace(requestedVerId)
            ? versions.FirstOrDefault(v => string.Equals(v.Id, requestedVerId, StringComparison.OrdinalIgnoreCase))
            : versions.OrderBy(v => v.ReleaseType).ThenByDescending(v => v.PublishedAt ?? DateTimeOffset.MinValue).FirstOrDefault();

        if (chosen is null)
        {
            return McpToolCallResult.Error($"未找到整合包「{project.Title}」的可用版本。");
        }

        var job = jobManager.StartJob(
            "install_modpack",
            $"安装整合包 {project.Title}",
            async ctx =>
            {
                ModpackPlan? plan = null;
                try
                {
                    var progress = new Progress<ModpackInstallProgress>(p =>
                        ctx.Report(
                            p.Stage.ToString().ToLowerInvariant(),
                            string.IsNullOrWhiteSpace(p.CurrentFile) ? p.Message : $"{p.Message} ({p.CurrentFile})",
                            p.Total > 0 ? (double)p.Completed / p.Total : 0));

                    plan = await modpackService.CreatePlanAsync(chosen, progress, ctx.CancellationToken)
                        .ConfigureAwait(false);
                    var installResult = await modpackService.InstallAsync(
                            plan,
                            string.IsNullOrWhiteSpace(customVersionName) ? null : customVersionName,
                            progress,
                            ctx.CancellationToken)
                        .ConfigureAwait(false);

                    changeNotifier.Notify(McpChangeKind.Versions, installResult.Version.Id, $"安装整合包 {project.Title}");
                    return new
                    {
                        versionId = installResult.Version.Id,
                        minecraftVersion = installResult.Version.MinecraftVersion,
                        loader = installResult.Version.DisplayLoader,
                        installedFiles = installResult.InstalledFiles,
                        skippedFiles = installResult.SkippedFiles,
                        overrideFiles = installResult.OverrideFiles,
                        failedFiles = installResult.FailedFiles,
                    };
                }
                finally
                {
                    if (plan is not null)
                    {
                        modpackService.Cleanup(plan);
                    }
                }
            });

        return McpToolCallResult.SuccessJson(new
        {
            message = $"已启动后台任务安装整合包「{project.Title}」，请调用 get_job_status 查询进度。",
            job,
        });
    }

    private async Task<McpToolCallResult> CheckContentUpdatesAsync(JsonObject args, CancellationToken ct)
    {
        var versionId = McpSchema.RequireString(args, "version_id");
        var version = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false);
        if (version is null)
        {
            return McpToolCallResult.Error($"找不到版本：{versionId}");
        }

        var kind = ParseContentKind(McpSchema.GetString(args, "kind"));
        if (kind == ContentKind.Saves)
        {
            return McpToolCallResult.Error("存档不支持自动检查更新。");
        }

        var filterNames = McpSchema.GetStringArray(args, "file_names");
        var forceRefresh = McpSchema.GetBool(args, "force_refresh") ?? false;
        var gameDir = minecraftPaths.ResolveGameDirectory(version.Id, version.VersionIsolation);

        var packs = contentManager.List(kind, gameDir)
            .Where(p => !p.IsDirectory)
            .Where(p => filterNames.Count == 0 || filterNames.Any(f => MatchesFileName(p, f)))
            .ToArray();

        var metaByName = new Dictionary<string, ContentMetadata>(StringComparer.OrdinalIgnoreCase);
        var hashes = new List<string>();
        foreach (var p in packs)
        {
            var meta = metadataReader.Read(kind, p, computeHash: true);
            metaByName[p.Name] = meta;
            if (!string.IsNullOrWhiteSpace(meta.Sha1))
            {
                hashes.Add(meta.Sha1);
            }
        }

        var onlineMap = await onlineLookup.LookupBySha1Async(hashes, forceRefresh, ct).ConfigureAwait(false);
        var results = new List<object>();
        var updatableCount = 0;

        foreach (var p in packs)
        {
            ct.ThrowIfCancellationRequested();
            var meta = metaByName[p.Name];
            ContentOnlineMatch? match = null;
            if (meta.Sha1 is { } sha1)
            {
                onlineMap.TryGetValue(sha1, out match);
            }

            var check = await updateService.CheckUpdateAsync(kind, version, p, meta, match, ct).ConfigureAwait(false);
            if (check.Status == ContentUpdateStatus.UpdateAvailable)
            {
                updatableCount++;
            }

            results.Add(new
            {
                fileName = p.Name,
                enabled = p.IsEnabled,
                status = check.Status.ToString(),
                message = check.Message,
                currentVersion = match?.VersionNumber ?? meta.Version,
                candidateVersion = check.Candidate?.VersionNumber,
                candidateFileName = check.Candidate?.File.FileName,
                candidateReleaseType = check.Candidate?.ReleaseType.ToString(),
                projectTitle = match?.Project.Title,
            });
        }

        return McpToolCallResult.SuccessJson(new
        {
            versionId = version.Id,
            environment = $"{version.MinecraftVersion} · {version.DisplayLoader}",
            kind = kind.ToString(),
            checkedCount = results.Count,
            updatableCount,
            items = results,
        });
    }

    private async Task<McpToolCallResult> UpdateContentAsync(JsonObject args, CancellationToken ct)
    {
        var versionId = McpSchema.RequireString(args, "version_id");
        var version = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false);
        if (version is null)
        {
            return McpToolCallResult.Error($"找不到版本：{versionId}");
        }

        if (IsVersionRunning(version.Id))
        {
            return McpToolCallResult.Error($"版本「{version.Id}」正在运行，请先关闭游戏后再更新 Mod。");
        }

        var kind = ParseContentKind(McpSchema.GetString(args, "kind"));
        if (kind == ContentKind.Saves)
        {
            return McpToolCallResult.Error("存档不支持自动更新。");
        }

        var requestedNames = McpSchema.GetStringArray(args, "file_names");
        var gameDir = minecraftPaths.ResolveGameDirectory(version.Id, version.VersionIsolation);

        var job = jobManager.StartJob(
            "update_content",
            $"更新 {version.Id} 的 {kind}",
            async ctx =>
            {
                var token = ctx.CancellationToken;
                var packs = contentManager.List(kind, gameDir)
                    .Where(p => !p.IsDirectory)
                    .Where(p => requestedNames.Count == 0 || requestedNames.Any(f => MatchesFileName(p, f)))
                    .ToArray();

                ctx.Report("scanning", $"正在匹配 {packs.Length} 个本地文件…", 0.1);
                var metaByName = new Dictionary<string, ContentMetadata>(StringComparer.OrdinalIgnoreCase);
                var hashes = new List<string>();
                foreach (var p in packs)
                {
                    var m = metadataReader.Read(kind, p, computeHash: true);
                    metaByName[p.Name] = m;
                    if (!string.IsNullOrWhiteSpace(m.Sha1))
                    {
                        hashes.Add(m.Sha1);
                    }
                }

                var onlineMap = await onlineLookup.LookupBySha1Async(hashes, forceRefresh: false, token)
                    .ConfigureAwait(false);

                var updated = new List<object>();
                var skipped = new List<object>();
                var failed = new List<object>();

                for (var i = 0; i < packs.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var pack = packs[i];
                    var meta = metaByName[pack.Name];
                    ctx.Report("updating", $"正在检查并更新 {pack.DisplayName} ({i + 1}/{packs.Length})", 0.15 + 0.85 * i / Math.Max(1, packs.Length));

                    if (meta.Sha1 is null || !onlineMap.TryGetValue(meta.Sha1, out var match))
                    {
                        skipped.Add(new { fileName = pack.Name, reason = "未匹配到在线项目" });
                        continue;
                    }

                    var check = await updateService.CheckUpdateAsync(kind, version, pack, meta, match, token)
                        .ConfigureAwait(false);
                    if (check.Status != ContentUpdateStatus.UpdateAvailable || check.Candidate is null)
                    {
                        skipped.Add(new { fileName = pack.Name, reason = check.Message ?? check.Status.ToString() });
                        continue;
                    }

                    try
                    {
                        var applied = await updateService.ApplyUpdateAsync(kind, gameDir, pack, match, check.Candidate, token)
                            .ConfigureAwait(false);
                        updated.Add(new
                        {
                            before = pack.Name,
                            after = applied.Pack.Name,
                            version = applied.OnlineMatch.VersionNumber,
                        });
                    }
                    catch (Exception ex)
                    {
                        failed.Add(new { fileName = pack.Name, error = ex.Message });
                    }
                }

                if (updated.Count > 0)
                {
                    changeNotifier.Notify(McpChangeKind.Content, version.Id, $"更新 {updated.Count} 个 {kind}");
                }

                return new
                {
                    updatedCount = updated.Count,
                    skippedCount = skipped.Count,
                    failedCount = failed.Count,
                    updated,
                    skipped,
                    failed,
                };
            });

        return McpToolCallResult.SuccessJson(new
        {
            message = $"已启动后台任务更新 {version.Id} 的 {kind}，请调用 get_job_status 查询进度。",
            job,
        });
    }

    private async Task<McpToolCallResult> ImportLocalContentAsync(JsonObject args, CancellationToken ct)
    {
        var (version, gameDir) = await ResolveTargetDirectoryAsync(args, ct).ConfigureAwait(false);
        var kind = ParseContentKind(McpSchema.RequireString(args, "kind"));
        var sourcePath = McpSchema.RequireString(args, "source_path");
        var overwrite = McpSchema.GetBool(args, "overwrite") ?? false;

        await contentManager.ImportAsync(kind, gameDir, sourcePath, overwrite, ct).ConfigureAwait(false);
        changeNotifier.Notify(McpChangeKind.Content, version?.Id, $"导入 {Path.GetFileName(sourcePath)}");
        return McpToolCallResult.SuccessJson(new
        {
            imported = true,
            versionId = version?.Id,
            kind = kind.ToString(),
            targetDirectory = contentManager.GetContentDirectory(kind, gameDir),
        });
    }

    private async Task<McpToolCallResult> ExportSaveZipAsync(JsonObject args, CancellationToken ct)
    {
        var (version, gameDir) = await ResolveTargetDirectoryAsync(args, ct).ConfigureAwait(false);
        var saveName = McpSchema.RequireString(args, "save_name");

        var saves = contentManager.List(ContentKind.Saves, gameDir);
        var savePack = saves.FirstOrDefault(s => string.Equals(s.Name, saveName, StringComparison.OrdinalIgnoreCase));
        if (savePack is null)
        {
            return McpToolCallResult.Error($"在 {gameDir} 中找不到存档：{saveName}");
        }

        var outputZip = McpSchema.GetString(args, "output_zip_path")?.Trim();
        if (string.IsNullOrWhiteSpace(outputZip))
        {
            var backupDir = version is not null
                ? Path.Combine(minecraftPaths.GetVersionSettingsDirectory(version.Id), "save-backups")
                : Path.Combine(minecraftPaths.MinecraftRoot, ".solar-save-backups");
            Directory.CreateDirectory(backupDir);
            outputZip = Path.Combine(backupDir, ContentManager.BuildSaveArchiveFileName(savePack.Name, savePack.Name));
        }

        var count = await contentManager.ExportSaveZipAsync(gameDir, savePack, outputZip, ct: ct)
            .ConfigureAwait(false);

        return McpToolCallResult.SuccessJson(new
        {
            exported = true,
            saveName = savePack.Name,
            packedFiles = count,
            zipPath = outputZip,
        });
    }

    private async Task<McpToolCallResult> DeleteContentAsync(JsonObject args, CancellationToken ct)
    {
        var (version, gameDir) = await ResolveTargetDirectoryAsync(args, ct).ConfigureAwait(false);
        var kind = ParseContentKind(McpSchema.RequireString(args, "kind"));
        var fileName = McpSchema.RequireString(args, "file_name");

        if (version is not null && IsVersionRunning(version.Id))
        {
            return McpToolCallResult.Error($"版本「{version.Id}」正在运行，拒绝删除内容文件。请先关闭游戏。");
        }

        var packs = contentManager.List(kind, gameDir);
        var target = FindPackByName(packs, fileName);
        if (target is null)
        {
            return McpToolCallResult.Error($"找不到要删除的条目：{fileName}");
        }

        contentManager.Delete(kind, gameDir, target);
        changeNotifier.Notify(McpChangeKind.Content, version?.Id, $"删除 {target.Name}");
        return McpToolCallResult.SuccessJson(new
        {
            deleted = true,
            versionId = version?.Id,
            kind = kind.ToString(),
            fileName = target.Name,
        });
    }

    private async Task<(GameVersion? Version, string GameDirectory)> ResolveTargetDirectoryAsync(
        JsonObject args,
        CancellationToken ct)
    {
        var versionId = McpSchema.GetString(args, "version_id")?.Trim();
        if (string.IsNullOrWhiteSpace(versionId))
        {
            return (null, minecraftPaths.MinecraftRoot);
        }

        var version = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"找不到版本：{versionId}");
        return (version, minecraftPaths.ResolveGameDirectory(version.Id, version.VersionIsolation));
    }

    private bool IsVersionRunning(string versionId) =>
        processManager.ActiveSessions.Any(s => string.Equals(s.Version.Id, versionId, StringComparison.OrdinalIgnoreCase));

    private static ContentPack? FindPackByName(IReadOnlyList<ContentPack> packs, string name) =>
        packs.FirstOrDefault(p => MatchesFileName(p, name));

    private static bool MatchesFileName(ContentPack pack, string name) =>
        string.Equals(pack.Name, name, StringComparison.OrdinalIgnoreCase)
        || string.Equals(pack.DisplayName, name, StringComparison.OrdinalIgnoreCase);

    private static ContentKind ParseContentKind(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "resourcepacks" or "resourcepack" => ContentKind.ResourcePacks,
        "shaderpacks" or "shaderpack" or "shaders" => ContentKind.ShaderPacks,
        "saves" or "worlds" => ContentKind.Saves,
        _ => ContentKind.Mods,
    };

    private static ModProjectType ParseProjectType(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "modpack" => ModProjectType.Modpack,
        "resourcepack" => ModProjectType.ResourcePack,
        "shader" or "shaders" => ModProjectType.Shader,
        "datapack" => ModProjectType.DataPack,
        _ => ModProjectType.Mod,
    };

    private static ModSource ParseModSource(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "modrinth" => ModSource.Modrinth,
        "curseforge" => ModSource.CurseForge,
        _ => throw new ArgumentException($"不支持的来源：{raw}，仅支持 modrinth 或 curseforge。"),
    };
}
