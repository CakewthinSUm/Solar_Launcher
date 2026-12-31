using Microsoft.Extensions.Logging;
using Solar.Core.Content;
using Solar.Core.Download;
using Solar.Core.Paths;
using Solar.Core.Versions;

namespace Solar.Core.Mods;

public interface IModInstaller
{
    /// <summary>
    /// 某类内容的落点：
    /// <c>mods</c> / <c>resourcepacks</c> / <c>shaderpacks</c> / <c>saves/&lt;world&gt;/datapacks</c>。
    /// <para>
    /// <paramref name="instance"/> 为 <c>null</c> 时落在共享游戏目录（MC 文件夹根），
    /// 下载页统一用这种方式；传版本时落在该版本实际使用的游戏目录，创建版本装附加 Mod 时用。
    /// </para>
    /// </summary>
    string GetContentDirectory(GameVersion? instance, ModProjectType type, string? world = null);

    /// <summary>某个文件是否已经装好（按文件名判断）；版本为 <c>null</c> 时查共享目录。</summary>
    bool IsInstalled(GameVersion? instance, ModProjectType type, ModFile file, string? world = null);

    /// <summary>存档列表（<c>saves</c> 下带 <c>level.dat</c> 的目录）；版本为 <c>null</c> 时读共享目录。</summary>
    IReadOnlyList<string> GetWorlds(GameVersion? instance);

    /// <summary>安装清单。已存在的文件按 <paramref name="overwrite"/> 决定覆盖还是跳过。</summary>
    Task<ModInstallResult> InstallAsync(
        GameVersion? instance,
        ModProjectType type,
        ModInstallPlan plan,
        string? world = null,
        bool overwrite = false,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default);
}

/// <summary>
/// 把下载好的内容放进游戏目录。
/// <para>
/// 四个约束：
/// 一是不传版本时写到共享游戏目录（MC 文件夹根），与「管理」页保持一致；
/// 传版本时写到该版本实际使用的游戏目录，否则开了隔离的版本读不到创建时装的附加 Mod；
/// 二是保留上游文件名，不做重命名——更新检测和社区排障都依赖原始文件名；
/// 三是数据包只对具体存档生效，必须写进 <c>saves/&lt;world&gt;/datapacks</c>；
/// 四是先下到 <c>.part</c> 再改名，中断时不会留下一个看起来正常的半截文件。
/// </para>
/// </summary>
public sealed class ModInstaller(
    MinecraftPaths paths,
    IModFileDownloader downloader,
    ILogger<ModInstaller> logger,
    IContentMetadataReader? metadataReader = null,
    IModProfileService? modProfiles = null) : IModInstaller
{
    /// <summary>版本为空时用共享游戏目录；否则用版本实际使用的目录。</summary>
    private string ResolveRoot(GameVersion? instance) =>
        instance is null
            ? paths.MinecraftRoot
            : paths.ResolveGameDirectory(instance.Id, instance.VersionIsolation);

    public string GetContentDirectory(GameVersion? instance, ModProjectType type, string? world = null)
    {
        var root = ResolveRoot(instance);

        if (type == ModProjectType.DataPack)
        {
            if (string.IsNullOrWhiteSpace(world))
            {
                throw new InvalidOperationException("数据包必须指定要安装到的存档。");
            }

            // world 来自存档列表，但仍做一次包含性检查，避免外部传入 ../ 或 .. 之类
            var trimmed = world.Trim();
            var name = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(name)
                || name is "." or ".."
                || !string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains(Path.DirectorySeparatorChar)
                || trimmed.Contains(Path.AltDirectorySeparatorChar))
            {
                throw new InvalidOperationException($"无效的存档名：{world}");
            }

            return Path.Combine(root, "saves", name, "datapacks");
        }

        var folder = type.ContentFolder()
                     ?? throw new InvalidOperationException(
                         $"{type.DisplayName()} 没有可安装到的目录；整合包需要创建新版本。");

        return Path.Combine(root, folder);
    }

    public bool IsInstalled(GameVersion? instance, ModProjectType type, ModFile file, string? world = null)
    {
        if (type == ModProjectType.DataPack && string.IsNullOrWhiteSpace(world))
        {
            return false;
        }

        var target = TryResolveSafeFilePath(GetContentDirectory(instance, type, world), file.FileName);
        return target is not null
               && (File.Exists(target) || File.Exists(target + ContentPack.DisabledSuffix));
    }

    public IReadOnlyList<string> GetWorlds(GameVersion? instance)
    {
        var saves = Path.Combine(ResolveRoot(instance), "saves");
        if (!Directory.Exists(saves))
        {
            return [];
        }

        var worlds = new List<(string Name, DateTime Modified)>();

        foreach (var directory in Directory.EnumerateDirectories(saves))
        {
            // 只有带 level.dat 的才是存档；`saves` 里偶尔会有用户放的其他目录
            if (!File.Exists(Path.Combine(directory, "level.dat")))
            {
                continue;
            }

            var name = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.'))
            {
                continue;
            }

            worlds.Add((name, Directory.GetLastWriteTimeUtc(directory)));
        }

        return worlds
            .OrderByDescending(w => w.Modified)
            .Select(w => w.Name)
            .ToList();
    }

    public async Task<ModInstallResult> InstallAsync(
        GameVersion? instance,
        ModProjectType type,
        ModInstallPlan plan,
        string? world = null,
        bool overwrite = false,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var gameDirectory = ResolveRoot(instance);
        var directory = GetContentDirectory(instance, type, world);
        var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
        Directory.CreateDirectory(directory);

        var protectedFiles = type == ModProjectType.Mod
            ? modProfiles?.GetProtectedFileNames(gameDirectory)
            : null;

        var pending = plan.Pending.ToList();
        var installed = 0;
        var skipped = 0;
        var files = new List<string>();

        for (var i = 0; i < pending.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var item = pending[i];
            var version = item.Version!;
            var target = ResolveSafeFilePath(directory, version.File.FileName);
            var disabledTarget = target + ContentPack.DisabledSuffix;
            var libraryCandidate = type == ModProjectType.Mod
                ? TryResolveSafeFilePath(libraryDir, version.File.FileName)
                : null;

            if ((File.Exists(target) || File.Exists(disabledTarget)) && !overwrite)
            {
                skipped++;
                files.Add(version.File.FileName);
                logger.LogInformation("跳过已存在的内容文件: {File}", version.File.FileName);
                progress?.Report(new DownloadProgress(installed + skipped, pending.Count, 0, 0)
                {
                    CurrentFile = version.File.FileName,
                });
                continue;
            }

            // 零重复下载：若 modslibrary/ 中已有同名且 SHA-1 一致的文件，直接移回 mods/ 启用
            var reusedFromLibrary = false;
            if (libraryCandidate is not null && File.Exists(libraryCandidate) && MatchesExpectedSha1(libraryCandidate, version.File.Sha1))
            {
                if (File.Exists(target))
                {
                    File.Delete(target);
                }

                File.Move(libraryCandidate, target);
                reusedFromLibrary = true;
                logger.LogInformation("已从 modslibrary 复用现有文件: {File}", version.File.FileName);
            }
            else
            {
                progress?.Report(new DownloadProgress(installed + skipped, pending.Count, 0, 0)
                {
                    CurrentFile = version.File.FileName,
                });

                await downloader.DownloadAsync(version.File, target, ct).ConfigureAwait(false);
            }

            TryDeleteDisabledSibling(disabledTarget);

            string? installedModId = null;
            if (type == ModProjectType.Mod && metadataReader is not null)
            {
                installedModId = ArchiveObsoleteModVersions(directory, target, gameDirectory, protectedFiles);
            }

            if (type == ModProjectType.Mod)
            {
                modProfiles?.SyncActiveProfileEntry(
                    gameDirectory,
                    version.File.FileName,
                    installedModId,
                    item.Project.Title,
                    enabled: true);
            }

            installed++;
            files.Add(version.File.FileName);
            if (!reusedFromLibrary)
            {
                logger.LogInformation("已安装 {Type} {Name} → {Path}", type.DisplayName(), item.Project.Title, target);
            }
        }

        progress?.Report(new DownloadProgress(installed + skipped, pending.Count, 0, 0));
        return new ModInstallResult(installed, skipped, files);
    }

    /// <summary>
    /// 校验上游返回的文件名，禁止路径穿越（../、绝对路径、目录分隔符或非法字符）。
    /// </summary>
    internal static string ResolveSafeFilePath(string directory, string fileName) =>
        TryResolveSafeFilePath(directory, fileName)
        ?? throw new InvalidOperationException($"无效的远程文件名：{fileName}");

    private static string? TryResolveSafeFilePath(string directory, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var trimmed = fileName.Trim();
        if (trimmed is "." or ".."
            || Path.IsPathRooted(trimmed)
            || trimmed.Contains(Path.DirectorySeparatorChar)
            || trimmed.Contains(Path.AltDirectorySeparatorChar)
            || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
        {
            return null;
        }

        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(directory, trimmed));
        return combined.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? combined : null;
    }

    private void TryDeleteDisabledSibling(string disabledTarget)
    {
        if (!File.Exists(disabledTarget))
        {
            return;
        }

        try
        {
            File.Delete(disabledTarget);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "覆盖安装后删除旧禁用文件失败: {Path}", disabledTarget);
        }
    }

    private bool MatchesExpectedSha1(string filePath, string? expectedSha1)
    {
        if (string.IsNullOrWhiteSpace(expectedSha1))
        {
            return true;
        }

        if (metadataReader is null)
        {
            return false;
        }

        var info = new FileInfo(filePath);
        var pack = new ContentPack(info.Name, filePath, IsDirectory: false, info.Length, info.LastWriteTimeUtc, IsInLibrary: true);
        var sha1 = metadataReader.ComputeSha1(pack);
        return !string.IsNullOrWhiteSpace(sha1)
               && string.Equals(sha1, expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private string? ArchiveObsoleteModVersions(
        string directory,
        string newTargetPath,
        string gameDirectory,
        IReadOnlySet<string>? protectedFiles)
    {
        if (metadataReader is null || !File.Exists(newTargetPath))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(newTargetPath);
            var pack = new ContentPack(info.Name, newTargetPath, IsDirectory: false, info.Length, info.LastWriteTimeUtc);
            var metadata = metadataReader.Read(ContentKind.Mods, pack, computeHash: false);
            var siblings = ModIdentityMatcher.FindSameModFilesInDirectory(
                directory, metadataReader, metadata.ModId, newTargetPath);

            var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
            foreach (var sibling in siblings)
            {
                try
                {
                    var baseName = ModProfileService.NormalizeBaseFileName(sibling.Name);
                    if (protectedFiles is not null && protectedFiles.Contains(baseName))
                    {
                        Directory.CreateDirectory(libraryDir);
                        var libraryPath = Path.Combine(libraryDir, baseName);
                        if (!File.Exists(libraryPath))
                        {
                            File.Move(sibling.FullPath, libraryPath);
                            logger.LogInformation("已保护其他 Mod 集引用的文件，移入仓库: {Old} → modslibrary/{Name}", sibling.Name, baseName);
                        }

                        continue;
                    }

                    if (ContentBackupHelper.ArchiveToBackup(directory, sibling.FullPath) is { } backupPath)
                    {
                        logger.LogInformation("已静默备份旧版 Mod: {Old} → {Backup}", sibling.Name, Path.GetFileName(backupPath));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogWarning(ex, "静默备份旧版 Mod 失败: {Path}", sibling.FullPath);
                }
            }

            return metadata.ModId;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(ex, "扫描旧版 Mod 失败: {Path}", newTargetPath);
            return null;
        }
    }
}
