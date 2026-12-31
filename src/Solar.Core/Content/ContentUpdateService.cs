using Microsoft.Extensions.Logging;
using Solar.Core.Mods;
using Solar.Core.Versions;

namespace Solar.Core.Content;

/// <summary>单个本地资源检查兼容更新后的结果状态。</summary>
public enum ContentUpdateStatus
{
    UpdateAvailable,
    UpToDate,
    NoCompatibleVersion,
    UnsupportedEnvironment,
    NotMatched,
    Error,
}

/// <summary>单个本地资源的更新检查结果。</summary>
public sealed record ContentUpdateCheckResult(
    ContentUpdateStatus Status,
    ModVersion? Candidate = null,
    string? Message = null);

/// <summary>执行一次资源更新后的最新状态。</summary>
public sealed record ContentUpdateApplyResult(
    ContentPack Pack,
    ContentMetadata Metadata,
    ContentOnlineMatch OnlineMatch,
    IReadOnlyList<string>? ArchivedBackupPaths = null);

public interface IContentUpdateService
{
    /// <summary>
    /// 按目标版本的 Minecraft 版本与 ModLoader 严格筛选兼容更新。
    /// 绝不跳过版本/加载器限制盲目升级到全站最新版，也不会将正式版自动升级为 Alpha/Beta。
    /// </summary>
    Task<ContentUpdateCheckResult> CheckUpdateAsync(
        ContentKind kind,
        GameVersion? targetVersion,
        ContentPack pack,
        ContentMetadata metadata,
        ContentOnlineMatch? onlineMatch,
        CancellationToken ct = default);

    /// <summary>
    /// 安全应用一次更新：先下载新文件并校验 SHA-1，再将旧文件原地归档为 <c>.bak</c> 备份，
    /// 同时保留原文件的 <c>.disabled</c> 启用/禁用状态。
    /// </summary>
    Task<ContentUpdateApplyResult> ApplyUpdateAsync(
        ContentKind kind,
        string gameDirectory,
        ContentPack currentPack,
        ContentOnlineMatch currentMatch,
        ModVersion targetVersion,
        CancellationToken ct = default);

    /// <summary>
    /// 安全应用一次更新，并一并将同模组的其他旧版文件归档为 <c>.bak</c>。
    /// 若传入 <paramref name="targetGameVersion"/>，替换前会校验新 jar 内声明的加载器版本下限。
    /// </summary>
    Task<ContentUpdateApplyResult> ApplyUpdateAsync(
        ContentKind kind,
        string gameDirectory,
        ContentPack currentPack,
        ContentOnlineMatch currentMatch,
        ModVersion targetVersion,
        IReadOnlyList<ContentPack>? extraObsoletePacks,
        GameVersion? targetGameVersion = null,
        CancellationToken ct = default) =>
        ApplyUpdateAsync(kind, gameDirectory, currentPack, currentMatch, targetVersion, ct);

    /// <summary>
    /// 安全应用一次更新，并支持 <paramref name="keepOldInLibrary"/>（分叉升级时将旧文件保留在 <c>modslibrary/</c> 供其他集使用）。
    /// </summary>
    Task<ContentUpdateApplyResult> ApplyUpdateAsync(
        ContentKind kind,
        string gameDirectory,
        ContentPack currentPack,
        ContentOnlineMatch currentMatch,
        ModVersion targetVersion,
        IReadOnlyList<ContentPack>? extraObsoletePacks,
        GameVersion? targetGameVersion,
        bool keepOldInLibrary,
        CancellationToken ct = default) =>
        ApplyUpdateAsync(kind, gameDirectory, currentPack, currentMatch, targetVersion, extraObsoletePacks, targetGameVersion, ct);
}

public sealed class ContentUpdateService(
    IModCatalogService catalog,
    IModFileDownloader downloader,
    IContentMetadataReader metadataReader,
    ILogger<ContentUpdateService> logger) : IContentUpdateService
{
    public async Task<ContentUpdateCheckResult> CheckUpdateAsync(
        ContentKind kind,
        GameVersion? targetVersion,
        ContentPack pack,
        ContentMetadata metadata,
        ContentOnlineMatch? onlineMatch,
        CancellationToken ct = default)
    {
        if (kind == ContentKind.Saves || pack.IsDirectory)
        {
            return new ContentUpdateCheckResult(ContentUpdateStatus.UnsupportedEnvironment, Message: "此类型不支持自动检查更新。");
        }

        if (targetVersion is null || string.IsNullOrWhiteSpace(targetVersion.MinecraftVersion))
        {
            return new ContentUpdateCheckResult(ContentUpdateStatus.UnsupportedEnvironment, Message: "请先选择目标游戏版本。");
        }

        var mcVersion = targetVersion.MinecraftVersion.Trim();
        var isMod = kind == ContentKind.Mods;
        if (isMod && targetVersion.Loader == ModLoader.Vanilla)
        {
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.UnsupportedEnvironment,
                Message: "当前版本是原版（未安装 ModLoader），不会自动匹配 Mod 更新。");
        }

        if (onlineMatch is null)
        {
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.NotMatched,
                Message: "未匹配到在线项目，无法自动检查更新。");
        }

        var projectType = ToProjectType(kind);
        var loader = isMod ? targetVersion.Loader : (ModLoader?)null;
        var envLabel = FormatEnvironment(mcVersion, loader);

        // 跨版本 / 跨加载器防误更：避免在 1.21.4 Fabric 下把仓库中 1.20.1 Forge 的 Mod 误升成 1.21.4
        if (onlineMatch.GameVersions is { Count: > 0 } matchMcVersions
            && !matchMcVersions.Contains(mcVersion, StringComparer.OrdinalIgnoreCase))
        {
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.UnsupportedEnvironment,
                Message: $"该文件适配 {string.Join("/", matchMcVersions.Take(3))}，与当前版本 {envLabel} 不匹配，已跳过跨版本更新。");
        }

        if (isMod && loader is not null && onlineMatch.Loaders is { Count: > 0 } matchLoaders
            && !IsLoaderListCompatible(matchLoaders, loader.Value))
        {
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.UnsupportedEnvironment,
                Message: $"该文件加载器（{string.Join("/", matchLoaders)}）与当前版本 {envLabel} 不匹配，已跳过跨加载器更新。");
        }

        if (isMod && loader is not null && !string.IsNullOrWhiteSpace(metadata.Loader)
            && TryParseLoaderName(metadata.Loader, out var localLoader)
            && !IsLoaderCompatible(localLoader, loader.Value))
        {
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.UnsupportedEnvironment,
                Message: $"该文件本地标识为 {metadata.Loader}，与当前版本 {envLabel} 不匹配，已跳过跨加载器更新。");
        }

        IReadOnlyList<ModVersion> versions;
        try
        {
            versions = await catalog.GetVersionsAsync(
                onlineMatch.Project.Source,
                onlineMatch.Project.Id,
                new ModVersionQuery
                {
                    Type = projectType,
                    GameVersion = mcVersion,
                    Loader = loader,
                    IncludeIncompatible = false,
                    Limit = 100,
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "检查 {Title} 的更新失败", onlineMatch.Project.Title);
            return new ContentUpdateCheckResult(ContentUpdateStatus.Error, Message: ex.Message);
        }

        return EvaluateUpdate(versions, kind, mcVersion, loader, metadata.Sha1, onlineMatch, envLabel);
    }

    /// <summary>纯逻辑评估函数，便于单元测试严格验证版本/加载器/发布渠道与降级防护。</summary>
    internal static ContentUpdateCheckResult EvaluateUpdate(
        IReadOnlyList<ModVersion> versions,
        ContentKind kind,
        string mcVersion,
        ModLoader? loader,
        string? currentSha1,
        ContentOnlineMatch onlineMatch,
        string? environmentLabel = null)
    {
        var isMod = kind == ContentKind.Mods;
        var envLabel = environmentLabel ?? FormatEnvironment(mcVersion, isMod ? loader : null);

        // 严格客户端过滤：绝不信任上游或缓存返回未标注兼容当前 MC / ModLoader 的版本
        var compatible = versions
            .Where(v => IsStrictlyCompatible(v, isMod, mcVersion, loader))
            .OrderByDescending(v => v.PublishedAt ?? DateTimeOffset.MinValue)
            .ToList();

        if (compatible.Count == 0)
        {
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.NoCompatibleVersion,
                Message: $"没有找到适配 {envLabel} 的可用版本。");
        }

        var currentIndex = FindCurrentIndex(compatible, onlineMatch.VersionId, currentSha1);
        var currentReleaseType = currentIndex >= 0
            ? compatible[currentIndex].ReleaseType
            : onlineMatch.ReleaseType ?? ModReleaseType.Release;
        var currentPublishedAt = currentIndex >= 0
            ? compatible[currentIndex].PublishedAt
            : onlineMatch.PublishedAt;

        // 发布渠道保护：正式版不自动升级为 Beta/Alpha；Beta 不自动升级为 Alpha
        var allowedCandidates = compatible
            .Where(v => IsReleaseChannelAllowed(currentReleaseType, v.ReleaseType))
            .ToList();

        if (allowedCandidates.Count == 0)
        {
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.UpToDate,
                Message: $"当前已是适配 {envLabel} 的最新稳定版本。");
        }

        var best = allowedCandidates[0];
        if (IsSameVersion(best, onlineMatch.VersionId, currentSha1))
        {
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.UpToDate,
                Message: $"当前已是适配 {envLabel} 的最新版本。");
        }

        // 防止降级：若双方都有发布时间，要求候选版发布时间严格晚于当前版
        if (best.PublishedAt is { } bestTime && currentPublishedAt is { } curTime)
        {
            if (bestTime <= curTime)
            {
                return new ContentUpdateCheckResult(
                    ContentUpdateStatus.UpToDate,
                    Message: $"当前已是适配 {envLabel} 的最新版本（已跳过不兼容的其他版本）。");
            }
        }
        else if (currentIndex >= 0)
        {
            // 若当前版本在兼容列表中但缺少时间戳，只有排在它之前的才算更新
            var bestIndexInFull = compatible.FindIndex(v => v.Id == best.Id);
            if (bestIndexInFull < 0 || bestIndexInFull >= currentIndex)
            {
                return new ContentUpdateCheckResult(
                    ContentUpdateStatus.UpToDate,
                    Message: $"当前已是适配 {envLabel} 的最新版本。");
            }
        }
        else if (currentPublishedAt is not null && best.PublishedAt is null)
        {
            // 当前版本不在这个兼容列表中且候选没有发布时间，保守不推荐盲目替换
            return new ContentUpdateCheckResult(
                ContentUpdateStatus.NoCompatibleVersion,
                Message: $"无法确认 {best.VersionNumber} 是否新于当前版本（目标环境：{envLabel}）。");
        }

        return new ContentUpdateCheckResult(
            ContentUpdateStatus.UpdateAvailable,
            Candidate: best,
            Message: $"发现适配 {envLabel} 的新版本：{FormatVersion(best)}");
    }

    public Task<ContentUpdateApplyResult> ApplyUpdateAsync(
        ContentKind kind,
        string gameDirectory,
        ContentPack currentPack,
        ContentOnlineMatch currentMatch,
        ModVersion targetVersion,
        CancellationToken ct = default) =>
        ApplyUpdateAsync(kind, gameDirectory, currentPack, currentMatch, targetVersion, extraObsoletePacks: null, targetGameVersion: null, ct);

    public Task<ContentUpdateApplyResult> ApplyUpdateAsync(
        ContentKind kind,
        string gameDirectory,
        ContentPack currentPack,
        ContentOnlineMatch currentMatch,
        ModVersion targetVersion,
        IReadOnlyList<ContentPack>? extraObsoletePacks,
        GameVersion? targetGameVersion = null,
        CancellationToken ct = default) =>
        ApplyUpdateAsync(kind, gameDirectory, currentPack, currentMatch, targetVersion, extraObsoletePacks, targetGameVersion, keepOldInLibrary: false, ct);

    public async Task<ContentUpdateApplyResult> ApplyUpdateAsync(
        ContentKind kind,
        string gameDirectory,
        ContentPack currentPack,
        ContentOnlineMatch currentMatch,
        ModVersion targetVersion,
        IReadOnlyList<ContentPack>? extraObsoletePacks,
        GameVersion? targetGameVersion,
        bool keepOldInLibrary,
        CancellationToken ct = default)
    {
        if (currentPack.IsDirectory || kind == ContentKind.Saves)
        {
            throw new InvalidOperationException("当前条目不支持自动更新。");
        }

        var isMod = kind == ContentKind.Mods;
        var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
        var modsDir = Path.Combine(gameDirectory, ContentFolders.GetFolderName(kind));
        var targetDir = isMod && currentPack.IsInLibrary ? libraryDir : modsDir;
        Directory.CreateDirectory(targetDir);

        var safeTarget = ModInstaller.ResolveSafeFilePath(targetDir, targetVersion.File.FileName);
        if (!currentPack.IsInLibrary && currentPack.IsDisabled)
        {
            safeTarget += ContentPack.DisabledSuffix;
        }

        var oldPath = Path.GetFullPath(currentPack.FullPath);
        var root = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!oldPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{oldPath} 不在 {targetDir} 内，已拒绝更新。");
        }

        // 先下载到唯一临时文件并校验 SHA-1，若本地 mods/ 或 modslibrary/ 已存在相同 SHA-1 的目标文件则直接复用（零重复下载）
        var stagingPath = Path.Combine(targetDir, $".{Path.GetFileName(safeTarget)}.{Guid.NewGuid():N}.updating");
        var tempOldPath = Path.Combine(targetDir, $".{Path.GetFileName(oldPath)}.{Guid.NewGuid():N}.updating-old");
        var movedOldToTemp = false;
        var reusedLocalFile = false;
        var archivedPaths = new List<string>();

        try
        {
            var reusableSource = isMod
                ? FindReusableFileBySha1(modsDir, libraryDir, targetVersion.File.FileName, targetVersion.File.Sha1, oldPath)
                : null;

            if (reusableSource is not null)
            {
                File.Copy(reusableSource, stagingPath, overwrite: true);
                reusedLocalFile = true;
                logger.LogInformation("更新 {Title} 复用本地同 SHA-1 文件: {Path}", currentMatch.Project.Title, reusableSource);
            }
            else
            {
                await downloader.DownloadAsync(targetVersion.File, stagingPath, ct).ConfigureAwait(false);
            }

            if (isMod && targetGameVersion is not null)
            {
                var compat = ModLoaderCompatibilityChecker.Check(stagingPath, targetGameVersion);
                if (!compat.IsCompatible)
                {
                    throw new InvalidOperationException(compat.Reason ?? "新版本与当前加载器版本不兼容，已取消替换。");
                }
            }

            if (File.Exists(oldPath))
            {
                try
                {
                    File.Move(oldPath, tempOldPath);
                    movedOldToTemp = true;
                }
                catch (IOException ex)
                {
                    throw new IOException("无法替换原文件（可能正在被游戏占用），请先关闭游戏再重试。", ex);
                }
            }

            // 如果目标位置已有同名文件（非原文件本身），也安全替换
            if (File.Exists(safeTarget) && !string.Equals(safeTarget, oldPath, StringComparison.OrdinalIgnoreCase))
            {
                var conflictBackup = Path.Combine(targetDir, $".{Path.GetFileName(safeTarget)}.{Guid.NewGuid():N}.conflict");
                File.Move(safeTarget, conflictBackup);
                try
                {
                    File.Move(stagingPath, safeTarget, overwrite: false);
                    TryDelete(conflictBackup);
                }
                catch
                {
                    TryMoveBack(conflictBackup, safeTarget);
                    throw;
                }
            }
            else
            {
                File.Move(stagingPath, safeTarget, overwrite: true);
            }

            if (movedOldToTemp)
            {
                if (isMod && keepOldInLibrary && !string.Equals(safeTarget, oldPath, StringComparison.OrdinalIgnoreCase))
                {
                    // 分叉升级：将旧文件保留在 modslibrary/ 供其他 Mod 集继续使用
                    Directory.CreateDirectory(libraryDir);
                    var baseOldName = ModProfileService.NormalizeBaseFileName(currentPack.Name);
                    var libraryKeepPath = Path.Combine(libraryDir, baseOldName);
                    try
                    {
                        if (!File.Exists(libraryKeepPath))
                        {
                            File.Move(tempOldPath, libraryKeepPath);
                            logger.LogInformation("分叉升级：已将旧版保留至 modslibrary/{Name}", baseOldName);
                        }
                        else
                        {
                            TryDelete(tempOldPath);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "将旧版本保留至 modslibrary 失败: {Path}", libraryKeepPath);
                        TryMoveBack(tempOldPath, ContentBackupHelper.BuildBackupPath(oldPath));
                    }
                }
                else
                {
                    var finalBackupPath = ContentBackupHelper.BuildBackupPath(oldPath);
                    try
                    {
                        File.Move(tempOldPath, finalBackupPath);
                        archivedPaths.Add(finalBackupPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "将旧版本归档为 .bak 失败: {Path}", finalBackupPath);
                        TryDelete(tempOldPath);
                    }
                }
            }

            // 如果是从同目录/仓库复用且不是旧文件本身，若来源恰好在 modslibrary/ 而新文件进了 mods/，清掉重复副本（保留其他集引用不受影响）
            if (reusedLocalFile && reusableSource is not null
                && !string.Equals(Path.GetFullPath(reusableSource), Path.GetFullPath(safeTarget), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetDirectoryName(Path.GetFullPath(reusableSource)), Path.GetFullPath(libraryDir), StringComparison.OrdinalIgnoreCase)
                && !currentPack.IsInLibrary)
            {
                TryDelete(reusableSource);
            }

            if (extraObsoletePacks is { Count: > 0 })
            {
                foreach (var extra in extraObsoletePacks)
                {
                    if (extra.IsDirectory)
                    {
                        continue;
                    }

                    var extraFull = Path.GetFullPath(extra.FullPath);
                    if (string.Equals(extraFull, oldPath, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extraFull, safeTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        var extraDir = isMod && extra.IsInLibrary ? libraryDir : modsDir;
                        if (ContentBackupHelper.ArchiveToBackup(extraDir, extraFull) is { } extraBackup)
                        {
                            archivedPaths.Add(extraBackup);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        logger.LogWarning(ex, "归档同模组旧版本失败: {Path}", extraFull);
                    }
                }
            }
        }
        catch
        {
            TryDelete(stagingPath);
            if (movedOldToTemp && !File.Exists(oldPath))
            {
                TryMoveBack(tempOldPath, oldPath);
            }

            throw;
        }

        var fileInfo = new FileInfo(safeTarget);
        var updatedPack = new ContentPack(
            fileInfo.Name,
            safeTarget,
            IsDirectory: false,
            fileInfo.Exists ? fileInfo.Length : 0,
            fileInfo.Exists ? fileInfo.LastWriteTimeUtc : DateTimeOffset.UtcNow,
            IsInLibrary: currentPack.IsInLibrary);

        var updatedMetadata = metadataReader.Read(kind, updatedPack, computeHash: false);
        var sha1 = !string.IsNullOrWhiteSpace(targetVersion.File.Sha1)
            ? targetVersion.File.Sha1.ToLowerInvariant()
            : metadataReader.ComputeSha1(updatedPack);
        if (!string.IsNullOrWhiteSpace(sha1))
        {
            updatedMetadata = updatedMetadata with { Sha1 = sha1 };
        }

        var updatedMatch = currentMatch with
        {
            VersionId = targetVersion.Id,
            VersionNumber = string.IsNullOrWhiteSpace(targetVersion.VersionNumber) ? null : targetVersion.VersionNumber,
            VersionName = string.IsNullOrWhiteSpace(targetVersion.Name) ? null : targetVersion.Name,
            GameVersions = targetVersion.GameVersions,
            Loaders = targetVersion.Loaders,
            PublishedAt = targetVersion.PublishedAt,
            ReleaseType = targetVersion.ReleaseType,
        };

        logger.LogInformation("已更新 {Title} → {File}（已备份 {BackupCount} 个旧文件）", currentMatch.Project.Title, updatedPack.Name, archivedPaths.Count);
        return new ContentUpdateApplyResult(updatedPack, updatedMetadata, updatedMatch, archivedPaths);
    }

    internal static bool IsStrictlyCompatible(ModVersion version, bool isMod, string mcVersion, ModLoader? loader)
    {
        if (version.GameVersions.Count == 0
            || !version.GameVersions.Contains(mcVersion, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!isMod)
        {
            return true;
        }

        if (loader is null or ModLoader.Vanilla)
        {
            return false;
        }

        return version.Loaders.Count > 0 && version.Loaders.Contains(loader.Value);
    }

    private static bool IsLoaderCompatible(ModLoader fileLoader, ModLoader targetLoader) =>
        fileLoader == targetLoader || (targetLoader == ModLoader.Quilt && fileLoader == ModLoader.Fabric);

    private static bool IsLoaderListCompatible(IReadOnlyList<ModLoader> fileLoaders, ModLoader targetLoader) =>
        fileLoaders.Any(l => IsLoaderCompatible(l, targetLoader));

    private static bool TryParseLoaderName(string raw, out ModLoader loader)
    {
        loader = ModLoader.Vanilla;
        var trimmed = raw.Trim();
        if (trimmed.Equals("Fabric", StringComparison.OrdinalIgnoreCase))
        {
            loader = ModLoader.Fabric;
            return true;
        }

        if (trimmed.Equals("Quilt", StringComparison.OrdinalIgnoreCase))
        {
            loader = ModLoader.Quilt;
            return true;
        }

        if (trimmed.Equals("NeoForge", StringComparison.OrdinalIgnoreCase))
        {
            loader = ModLoader.NeoForge;
            return true;
        }

        if (trimmed.Equals("Forge", StringComparison.OrdinalIgnoreCase))
        {
            loader = ModLoader.Forge;
            return true;
        }

        return false;
    }

    private string? FindReusableFileBySha1(
        string modsDir,
        string libraryDir,
        string targetFileName,
        string? expectedSha1,
        string excludeFullPath)
    {
        if (string.IsNullOrWhiteSpace(expectedSha1))
        {
            return null;
        }

        var expected = expectedSha1.Trim();
        var candidates = new[]
        {
            Path.Combine(modsDir, targetFileName),
            Path.Combine(modsDir, targetFileName + ContentPack.DisabledSuffix),
            Path.Combine(libraryDir, targetFileName),
            Path.Combine(libraryDir, targetFileName + ContentPack.DisabledSuffix),
        };

        var excluded = Path.GetFullPath(excludeFullPath);
        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            var full = Path.GetFullPath(candidate);
            if (string.Equals(full, excluded, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(full);
                var pack = new ContentPack(info.Name, full, IsDirectory: false, info.Length, info.LastWriteTimeUtc);
                var sha1 = metadataReader.ComputeSha1(pack);
                if (!string.IsNullOrWhiteSpace(sha1) && string.Equals(sha1, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return full;
                }
            }
            catch (IOException)
            {
            }
        }

        return null;
    }

    private static bool IsReleaseChannelAllowed(ModReleaseType current, ModReleaseType candidate) =>
        current switch
        {
            ModReleaseType.Release => candidate == ModReleaseType.Release,
            ModReleaseType.Beta => candidate is ModReleaseType.Release or ModReleaseType.Beta,
            _ => true,
        };

    private static int FindCurrentIndex(List<ModVersion> compatible, string? currentVersionId, string? currentSha1)
    {
        for (var i = 0; i < compatible.Count; i++)
        {
            if (IsSameVersion(compatible[i], currentVersionId, currentSha1))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsSameVersion(ModVersion candidate, string? currentVersionId, string? currentSha1)
    {
        if (!string.IsNullOrWhiteSpace(currentVersionId)
            && string.Equals(candidate.Id, currentVersionId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(currentSha1)
            && !string.IsNullOrWhiteSpace(candidate.File.Sha1)
            && string.Equals(candidate.File.Sha1, currentSha1, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool ShouldIncludeInUpdate(ContentPack pack, bool onlyEnabled) =>
        !pack.IsDirectory && (!onlyEnabled || pack.IsEnabled);

    public static string FormatEnvironment(string? mcVersion, ModLoader? loader)
    {
        if (string.IsNullOrWhiteSpace(mcVersion))
        {
            return "未知版本";
        }

        if (loader is null or ModLoader.Vanilla)
        {
            return mcVersion.Trim();
        }

        return $"{mcVersion.Trim()} · {loader.Value}";
    }

    private static string FormatVersion(ModVersion version) =>
        !string.IsNullOrWhiteSpace(version.VersionNumber) ? version.VersionNumber : version.Name;

    private static ModProjectType ToProjectType(ContentKind kind) => kind switch
    {
        ContentKind.ResourcePacks => ModProjectType.ResourcePack,
        ContentKind.ShaderPacks => ModProjectType.Shader,
        _ => ModProjectType.Mod,
    };

    private static void TryMoveBack(string backup, string original)
    {
        try
        {
            if (File.Exists(backup))
            {
                File.Move(backup, original, overwrite: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
