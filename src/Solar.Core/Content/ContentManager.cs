using System.IO.Compression;
using Solar.Core.Paths;

namespace Solar.Core.Content;

public interface IContentManager
{
    /// <summary>列出共享游戏目录里某一类内容的全部条目。</summary>
    IReadOnlyList<ContentPack> List(ContentKind kind);

    /// <summary>列出指定游戏目录里某一类内容的全部条目。</summary>
    IReadOnlyList<ContentPack> List(ContentKind kind, string gameDirectory);

    /// <summary>共享游戏目录下内容文件夹的实际路径。</summary>
    string GetContentDirectory(ContentKind kind);

    /// <summary>指定游戏目录下内容文件夹的实际路径；目录不存在时也会返回路径。</summary>
    string GetContentDirectory(ContentKind kind, string gameDirectory);

    /// <summary>
    /// 把文件或文件夹放进共享内容目录。同名条目已存在时直接报错，
    /// 由调用方先问过用户是否覆盖，再走 <paramref name="overwrite"/> 重试。
    /// </summary>
    Task ImportAsync(ContentKind kind, string sourcePath, bool overwrite, CancellationToken ct = default);

    /// <summary>把文件或文件夹放进指定游戏目录的内容目录。</summary>
    Task ImportAsync(ContentKind kind, string gameDirectory, string sourcePath, bool overwrite, CancellationToken ct = default);

    /// <summary>删除共享内容目录里的条目。文件夹整体删除。</summary>
    void Delete(ContentKind kind, ContentPack pack);

    /// <summary>删除指定游戏目录内容目录里的条目。文件夹整体删除。</summary>
    void Delete(ContentKind kind, string gameDirectory, ContentPack pack);

    /// <summary>启用或禁用文件条目（通过增删 <c>.disabled</c> 后缀），返回更新后的条目。</summary>
    ContentPack SetEnabled(ContentKind kind, string gameDirectory, ContentPack pack, bool enabled);

    /// <summary>
    /// 启用或禁用文件条目；当 <paramref name="moveToLibraryWhenDisabling"/> 为 true 且为 Mod 时，
    /// 禁用会移入 <c>modslibrary/</c>，启用会从 <c>modslibrary/</c> 移回 <c>mods/</c>。
    /// </summary>
    ContentPack SetEnabled(ContentKind kind, string gameDirectory, ContentPack pack, bool enabled, bool moveToLibraryWhenDisabling) =>
        SetEnabled(kind, gameDirectory, pack, enabled);

    /// <summary>列出当前内容目录中的原地 <c>.bak</c> 旧版备份。</summary>
    IReadOnlyList<ContentPack> ListBackups(ContentKind kind, string gameDirectory);

    /// <summary>将条目原地归档为 <c>.bak</c> 备份，返回备份文件完整路径。</summary>
    string? ArchiveToBackup(ContentKind kind, string gameDirectory, ContentPack pack);

    /// <summary>将旧版 <c>.bak</c> 备份还原为当前版本（原当前版本会被归档为 <c>.bak</c>）。</summary>
    ContentPack RestoreBackup(ContentKind kind, string gameDirectory, ContentPack currentPack, ContentPack backupPack);

    /// <summary>删除当前内容目录中的全部 <c>.bak</c> 旧版备份，返回删除数量。</summary>
    int DeleteAllBackups(ContentKind kind, string gameDirectory);

    /// <summary>导入文件，并在导入 Mod 时静默将同 ModId 的旧版文件归档为同目录 <c>.bak</c>。</summary>
    Task<IReadOnlyList<string>> ImportWithBackupAsync(
        ContentKind kind,
        string gameDirectory,
        string sourcePath,
        bool overwrite,
        IContentMetadataReader metadataReader,
        CancellationToken ct = default);

    /// <summary>
    /// 导入文件，并在导入 Mod 时保护被其他 Mod 集引用的同 ModId 文件
    /// （移入 <c>modslibrary/</c> 而不是归档为 <c>.bak</c>）。
    /// </summary>
    Task<IReadOnlyList<string>> ImportWithBackupAsync(
        ContentKind kind,
        string gameDirectory,
        string sourcePath,
        bool overwrite,
        IContentMetadataReader metadataReader,
        IReadOnlySet<string>? protectedFileNames,
        CancellationToken ct = default) =>
        ImportWithBackupAsync(kind, gameDirectory, sourcePath, overwrite, metadataReader, ct);

    /// <summary>在资源管理器里定位该条目。</summary>
    void RevealInExplorer(ContentPack pack);

    /// <summary>在资源管理器里打开指定目录（需要时自动创建）。</summary>
    void OpenDirectory(string directoryPath, bool createIfMissing = true);

    /// <summary>
    /// 将存档文件夹压缩为 ZIP 压缩包（根路径保留存档文件夹名，解压到 <c>saves/</c> 即可直接游玩）。
    /// 先写入同目录临时文件再原子替换目标路径。
    /// </summary>
    Task<int> ExportSaveZipAsync(
        string gameDirectory,
        ContentPack savePack,
        string destinationZipPath,
        IProgress<(int Completed, int Total)>? progress = null,
        CancellationToken ct = default);

    /// <summary>在资源管理器里定位任意已存在的文件或文件夹。</summary>
    void RevealPath(string path);

    /// <summary>尝试解析存档 ZIP 内将要导入的目标文件夹名；不是有效存档 ZIP 时返回 null。</summary>
    string? TryResolveSaveZipFolderName(string zipPath) => null;

    /// <summary>
    /// 检查来源能否放进该类内容目录；不能时给出可直接展示给用户的原因。
    /// 页面在弹“是否覆盖”之前先问一次，避免为一个注定失败的导入询问用户。
    /// </summary>
    bool CanImport(ContentKind kind, string sourcePath, out string error);
}

/// <summary>
/// 内容管理：按目标游戏目录（版本隔离目录或共享 MC 根目录）读写
/// <c>mods</c> / <c>resourcepacks</c> / <c>shaderpacks</c> / <c>saves</c>。
/// 不维护额外索引，文件系统就是唯一事实来源，用户手动往里放东西也能看到。
/// </summary>
public sealed class ContentManager(MinecraftPaths paths) : IContentManager
{
    public string GetContentDirectory(ContentKind kind) =>
        GetContentDirectory(kind, paths.MinecraftRoot);

    public string GetContentDirectory(ContentKind kind, string gameDirectory) =>
        Path.Combine(gameDirectory, ContentFolders.GetFolderName(kind));

    public IReadOnlyList<ContentPack> List(ContentKind kind) =>
        List(kind, paths.MinecraftRoot);

    public IReadOnlyList<ContentPack> List(ContentKind kind, string gameDirectory)
    {
        var result = new List<ContentPack>();
        var directory = GetContentDirectory(kind, gameDirectory);
        if (Directory.Exists(directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name) || IsHidden(name))
                {
                    continue;
                }

                var isDirectory = Directory.Exists(path);
                if (kind == ContentKind.Saves)
                {
                    // 存档只认解压后的世界文件夹
                    if (!isDirectory)
                    {
                        continue;
                    }
                }
                else if (isDirectory ? kind == ContentKind.Mods : !IsPackFile(kind, path))
                {
                    // 资源包与光影包可以是解压后的文件夹，mods 则只认文件（加载器不会读子目录）
                    continue;
                }

                result.Add(new ContentPack(name, path, isDirectory, GetSize(path, isDirectory), GetModified(path)));
            }
        }

        if (kind == ContentKind.Mods)
        {
            var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
            if (Directory.Exists(libraryDir))
            {
                foreach (var path in Directory.EnumerateFiles(libraryDir))
                {
                    var name = Path.GetFileName(path);
                    if (string.IsNullOrEmpty(name)
                        || IsHidden(name)
                        || name.EndsWith(ContentPack.BackupSuffix, StringComparison.OrdinalIgnoreCase)
                        || !IsPackFile(kind, path))
                    {
                        continue;
                    }

                    result.Add(new ContentPack(
                        name,
                        path,
                        IsDirectory: false,
                        GetSize(path, isDirectory: false),
                        GetModified(path),
                        IsInLibrary: true));
                }
            }
        }

        return result
            .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public Task ImportAsync(
        ContentKind kind,
        string sourcePath,
        bool overwrite,
        CancellationToken ct = default) =>
        ImportAsync(kind, paths.MinecraftRoot, sourcePath, overwrite, ct);

    public async Task ImportAsync(
        ContentKind kind,
        string gameDirectory,
        string sourcePath,
        bool overwrite,
        CancellationToken ct = default)
    {
        // 选错类型时当场报错，而不是复制进去后从列表里“消失”，让用户以为导入成功了
        if (!CanImport(kind, sourcePath, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var normalizedSource = sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var entryName = Path.GetFileName(normalizedSource);
        if (string.IsNullOrEmpty(entryName) || entryName is "." or "..")
        {
            throw new InvalidOperationException($"无效的导入路径：{sourcePath}");
        }

        var isSourceDirectory = Directory.Exists(normalizedSource);
        if (kind == ContentKind.Saves && !isSourceDirectory)
        {
            await ImportSaveZipAsync(gameDirectory, normalizedSource, overwrite, ct).ConfigureAwait(false);
            return;
        }

        var directory = GetContentDirectory(kind, gameDirectory);
        Directory.CreateDirectory(directory);

        var target = Path.Combine(directory, entryName);
        if (!IsInside(directory, target))
        {
            throw new InvalidOperationException($"目标路径超出内容目录：{entryName}");
        }

        var fullSource = Path.GetFullPath(normalizedSource);
        var fullTarget = Path.GetFullPath(target);

        if (isSourceDirectory && IsInside(fullSource, fullTarget))
        {
            throw new InvalidOperationException("不能将父目录导入到其自身子目录中。");
        }

        // 同名条目可能是文件也可能是文件夹（资源包两种形式都合法）
        var targetIsDirectory = Directory.Exists(fullTarget);
        var targetIsFile = File.Exists(fullTarget);

        if (targetIsDirectory || targetIsFile)
        {
            if (!overwrite)
            {
                throw new IOException($"已存在同名条目：{entryName}");
            }

            // 来源就是目标本身：保留原文件，绝不能先删再拷导致数据丢失
            if (string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        // 先复制到临时位置，成功后再替换目标，避免中途取消或失败同时丢掉新旧两份文件
        var staging = Path.Combine(directory, $".{entryName}.{Guid.NewGuid():N}.importing");
        try
        {
            if (isSourceDirectory)
            {
                await Task.Run(() => CopyDirectory(fullSource, staging, ct), ct).ConfigureAwait(false);
            }
            else
            {
                await Task.Run(() => File.Copy(fullSource, staging, overwrite: true), ct).ConfigureAwait(false);
            }

            if (Directory.Exists(fullTarget))
            {
                Directory.Delete(fullTarget, recursive: true);
            }
            else if (File.Exists(fullTarget))
            {
                File.Delete(fullTarget);
            }

            if (isSourceDirectory)
            {
                Directory.Move(staging, fullTarget);
            }
            else
            {
                File.Move(staging, fullTarget, overwrite: true);
            }
        }
        catch
        {
            TryCleanupStaging(staging);
            throw;
        }
    }

    public bool CanImport(ContentKind kind, string sourcePath, out string error)
    {
        error = "";

        if (Directory.Exists(sourcePath))
        {
            // mods 目录只放 jar，加载器不会读子目录
            if (kind == ContentKind.Mods)
            {
                error = "Mods 只接受 .jar 文件。请打开文件夹，把里面的 jar 逐个导入。";
                return false;
            }

            return true;
        }

        if (kind == ContentKind.Saves)
        {
            if (File.Exists(sourcePath) && Path.GetExtension(sourcePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                if (TryInspectSaveZip(sourcePath, out _, out _, out var zipError))
                {
                    return true;
                }

                error = zipError;
                return false;
            }

            error = "存档必须是解压后的世界文件夹，或包含 level.dat 的 .zip 压缩包。";
            return false;
        }

        if (!File.Exists(sourcePath))
        {
            error = "找不到该文件。";
            return false;
        }

        if (!IsPackFile(kind, sourcePath))
        {
            error = $"“{Path.GetFileName(sourcePath)}”不是 {ContentFolders.GetFolderName(kind)} 能识别的类型。";
            return false;
        }

        return true;
    }

    public void Delete(ContentKind kind, ContentPack pack) =>
        Delete(kind, paths.MinecraftRoot, pack);

    public void Delete(ContentKind kind, string gameDirectory, ContentPack pack)
    {
        // 只删内容目录（或 Mod 仓库目录）里的条目，避免误传外部路径把别处的文件删掉。
        var directory = GetContentDirectory(kind, gameDirectory);
        var insideContent = IsInside(directory, pack.FullPath);
        var insideLibrary = kind == ContentKind.Mods
                            && IsInside(ContentFolders.GetModsLibraryDirectory(gameDirectory), pack.FullPath);

        if (!insideContent && !insideLibrary)
        {
            throw new InvalidOperationException($"{pack.FullPath} 不在 {directory} 内，已拒绝删除。");
        }

        if (pack.IsDirectory)
        {
            Directory.Delete(pack.FullPath, recursive: true);
        }
        else
        {
            File.Delete(pack.FullPath);
        }
    }

    public ContentPack SetEnabled(ContentKind kind, string gameDirectory, ContentPack pack, bool enabled) =>
        SetEnabled(kind, gameDirectory, pack, enabled, moveToLibraryWhenDisabling: false);

    public ContentPack SetEnabled(
        ContentKind kind,
        string gameDirectory,
        ContentPack pack,
        bool enabled,
        bool moveToLibraryWhenDisabling)
    {
        if (pack.IsDirectory || kind == ContentKind.Saves)
        {
            return pack;
        }

        var directory = GetContentDirectory(kind, gameDirectory);
        var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
        var insideContent = IsInside(directory, pack.FullPath);
        var insideLibrary = kind == ContentKind.Mods && IsInside(libraryDir, pack.FullPath);

        if (!insideContent && !insideLibrary)
        {
            throw new InvalidOperationException($"{pack.FullPath} 不在 {directory} 内，已拒绝修改。");
        }

        if (pack.IsEnabled == enabled)
        {
            return pack;
        }

        if (!File.Exists(pack.FullPath))
        {
            throw new FileNotFoundException($"找不到文件：{pack.FullPath}", pack.FullPath);
        }

        var baseName = ModProfileService.NormalizeBaseFileName(pack.Name);

        // 从 modslibrary/ 启用 → 移回 mods/
        if (pack.IsInLibrary && enabled)
        {
            Directory.CreateDirectory(directory);
            var enabledPath = Path.Combine(directory, baseName);
            if (File.Exists(enabledPath) || Directory.Exists(enabledPath))
            {
                throw new IOException($"mods 目录已存在同名文件：{baseName}");
            }

            File.Move(pack.FullPath, enabledPath);
            return new ContentPack(
                baseName,
                enabledPath,
                IsDirectory: false,
                GetSize(enabledPath, isDirectory: false),
                GetModified(enabledPath),
                IsInLibrary: false);
        }

        // 从 mods/ 禁用并启用仓库模式 → 移入 modslibrary/
        if (!enabled && kind == ContentKind.Mods && moveToLibraryWhenDisabling)
        {
            Directory.CreateDirectory(libraryDir);
            var libraryPath = Path.Combine(libraryDir, baseName);
            if (File.Exists(libraryPath) || Directory.Exists(libraryPath))
            {
                throw new IOException($"modslibrary 目录已存在同名文件：{baseName}");
            }

            File.Move(pack.FullPath, libraryPath);
            return new ContentPack(
                baseName,
                libraryPath,
                IsDirectory: false,
                GetSize(libraryPath, isDirectory: false),
                GetModified(libraryPath),
                IsInLibrary: true);
        }

        var targetPath = enabled
            ? pack.FullPath[..^ContentPack.DisabledSuffix.Length]
            : pack.FullPath + ContentPack.DisabledSuffix;

        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            throw new IOException($"已存在同名文件：{Path.GetFileName(targetPath)}");
        }

        File.Move(pack.FullPath, targetPath);

        return new ContentPack(
            Path.GetFileName(targetPath),
            targetPath,
            IsDirectory: false,
            GetSize(targetPath, isDirectory: false),
            GetModified(targetPath),
            IsInLibrary: pack.IsInLibrary);
    }

    public IReadOnlyList<ContentPack> ListBackups(ContentKind kind, string gameDirectory) =>
        ContentBackupHelper.ListBackups(kind, gameDirectory);

    public string? ArchiveToBackup(ContentKind kind, string gameDirectory, ContentPack pack)
    {
        if (pack.IsDirectory || kind == ContentKind.Saves)
        {
            return null;
        }

        var directory = kind == ContentKind.Mods && pack.IsInLibrary
            ? ContentFolders.GetModsLibraryDirectory(gameDirectory)
            : GetContentDirectory(kind, gameDirectory);
        return ContentBackupHelper.ArchiveToBackup(directory, pack.FullPath);
    }

    public ContentPack RestoreBackup(ContentKind kind, string gameDirectory, ContentPack currentPack, ContentPack backupPack) =>
        ContentBackupHelper.RestoreBackup(kind, gameDirectory, currentPack, backupPack).RestoredPack;

    public int DeleteAllBackups(ContentKind kind, string gameDirectory)
    {
        var directory = GetContentDirectory(kind, gameDirectory);
        var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
        var backups = ContentBackupHelper.ListBackups(kind, gameDirectory);
        var deleted = 0;

        foreach (var backup in backups)
        {
            if (!IsInside(directory, backup.FullPath)
                && !(kind == ContentKind.Mods && IsInside(libraryDir, backup.FullPath)))
            {
                continue;
            }

            try
            {
                File.Delete(backup.FullPath);
                deleted++;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return deleted;
    }

    public Task<IReadOnlyList<string>> ImportWithBackupAsync(
        ContentKind kind,
        string gameDirectory,
        string sourcePath,
        bool overwrite,
        IContentMetadataReader metadataReader,
        CancellationToken ct = default) =>
        ImportWithBackupAsync(kind, gameDirectory, sourcePath, overwrite, metadataReader, protectedFileNames: null, ct);

    public async Task<IReadOnlyList<string>> ImportWithBackupAsync(
        ContentKind kind,
        string gameDirectory,
        string sourcePath,
        bool overwrite,
        IContentMetadataReader metadataReader,
        IReadOnlySet<string>? protectedFileNames,
        CancellationToken ct = default)
    {
        await ImportAsync(kind, gameDirectory, sourcePath, overwrite, ct).ConfigureAwait(false);

        var normalizedSource = sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (kind != ContentKind.Mods || Directory.Exists(normalizedSource))
        {
            return [];
        }

        var entryName = Path.GetFileName(normalizedSource);
        if (string.IsNullOrEmpty(entryName))
        {
            return [];
        }

        var directory = GetContentDirectory(kind, gameDirectory);
        var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
        var fullTarget = Path.GetFullPath(Path.Combine(directory, entryName));
        if (!File.Exists(fullTarget))
        {
            return [];
        }

        var targetPack = new ContentPack(
            entryName,
            fullTarget,
            IsDirectory: false,
            GetSize(fullTarget, isDirectory: false),
            GetModified(fullTarget));

        var metadata = metadataReader.Read(ContentKind.Mods, targetPack, computeHash: false);
        var siblings = ModIdentityMatcher.FindSameModFilesInDirectory(directory, metadataReader, metadata.ModId, fullTarget);
        if (siblings.Count == 0)
        {
            return [];
        }

        var archived = new List<string>(siblings.Count);
        foreach (var sibling in siblings)
        {
            try
            {
                var baseName = ModProfileService.NormalizeBaseFileName(sibling.Name);
                if (protectedFileNames is not null && protectedFileNames.Contains(baseName))
                {
                    // 受其他 Mod 集保护的文件绝不归档为 .bak：移入 modslibrary/ 保留原文件
                    Directory.CreateDirectory(libraryDir);
                    var libTarget = Path.Combine(libraryDir, baseName);
                    if (!File.Exists(libTarget))
                    {
                        File.Move(sibling.FullPath, libTarget);
                    }

                    continue;
                }

                if (ContentBackupHelper.ArchiveToBackup(directory, sibling.FullPath) is { } backupPath)
                {
                    archived.Add(Path.GetFileName(backupPath));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return archived;
    }

    public void RevealInExplorer(ContentPack pack) => RevealPath(pack.FullPath);

    public void RevealPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return;
        }

        // /select, 让资源管理器打开父目录并选中该项
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // 资源管理器启动失败不影响主流程
        }
    }

    public async Task<int> ExportSaveZipAsync(
        string gameDirectory,
        ContentPack savePack,
        string destinationZipPath,
        IProgress<(int Completed, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (!savePack.IsDirectory)
        {
            throw new InvalidOperationException("只能打包存档文件夹。");
        }

        if (string.IsNullOrWhiteSpace(destinationZipPath))
        {
            throw new ArgumentException("保存路径不能为空。", nameof(destinationZipPath));
        }

        var savesDir = GetContentDirectory(ContentKind.Saves, gameDirectory);
        var fullSource = Path.GetFullPath(savePack.FullPath);
        if (!IsInside(savesDir, fullSource))
        {
            throw new InvalidOperationException($"{fullSource} 不在 {savesDir} 内，已拒绝打包。");
        }

        if (!Directory.Exists(fullSource))
        {
            throw new DirectoryNotFoundException($"找不到存档文件夹：{fullSource}");
        }

        var fullTarget = Path.GetFullPath(destinationZipPath);
        if (IsInside(fullSource, fullTarget))
        {
            throw new InvalidOperationException("不能将压缩包保存到存档文件夹自身内部。");
        }

        var targetDir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        var rootFolderName = Path.GetFileName(fullSource.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(rootFolderName))
        {
            rootFolderName = "world";
        }

        var tempPath = $"{fullTarget}.{Guid.NewGuid():N}.tmp";
        try
        {
            var packedCount = await Task.Run(() =>
            {
                var files = Directory.EnumerateFiles(fullSource, "*", SearchOption.AllDirectories).ToList();
                var emptyDirs = Directory.EnumerateDirectories(fullSource, "*", SearchOption.AllDirectories)
                    .Where(d => !Directory.EnumerateFileSystemEntries(d).Any())
                    .ToList();

                var total = files.Count;
                var completed = 0;

                using (var archiveStream = File.Create(tempPath))
                using (var zip = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    foreach (var emptyDir in emptyDirs)
                    {
                        ct.ThrowIfCancellationRequested();
                        var relDir = Path.GetRelativePath(fullSource, emptyDir).Replace('\\', '/').TrimEnd('/');
                        if (!string.IsNullOrEmpty(relDir))
                        {
                            zip.CreateEntry($"{rootFolderName}/{relDir}/");
                        }
                    }

                    foreach (var file in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        var relPath = Path.GetRelativePath(fullSource, file).Replace('\\', '/');
                        var entryName = $"{rootFolderName}/{relPath}";

                        try
                        {
                            using var source = new FileStream(
                                file,
                                FileMode.Open,
                                FileAccess.Read,
                                FileShare.ReadWrite | FileShare.Delete);
                            // 区块文件本身已压缩，Fastest 可大幅提升打包速度且体积相近
                            var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                            entry.LastWriteTime = File.GetLastWriteTime(file);
                            using var destination = entry.Open();
                            source.CopyTo(destination);
                            completed++;
                        }
                        catch (IOException) when (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                        {
                            // 游戏正在运行存档时 session.lock 会被独占锁定，跳过它（MC 启动时会自动重建）
                        }
                        catch (IOException ex)
                        {
                            throw new IOException($"无法读取存档文件「{relPath}」（可能正在被游戏占用），请先退出该存档或关闭游戏后再打包。", ex);
                        }

                        progress?.Report((completed, total));
                    }
                }

                return completed;
            }, ct).ConfigureAwait(false);

            File.Move(tempPath, fullTarget, overwrite: true);
            return packedCount;
        }
        catch
        {
            TryCleanupStaging(tempPath);
            throw;
        }
    }

    public string? TryResolveSaveZipFolderName(string zipPath) =>
        TryInspectSaveZip(zipPath, out _, out var folderName, out _) ? folderName : null;

    private async Task ImportSaveZipAsync(
        string gameDirectory,
        string zipPath,
        bool overwrite,
        CancellationToken ct)
    {
        if (!TryInspectSaveZip(zipPath, out var sourcePrefix, out var folderName, out var zipError))
        {
            throw new InvalidOperationException(zipError);
        }

        var savesDir = GetContentDirectory(ContentKind.Saves, gameDirectory);
        Directory.CreateDirectory(savesDir);

        var targetDir = Path.Combine(savesDir, folderName);
        if (!IsInside(savesDir, targetDir))
        {
            throw new InvalidOperationException($"目标路径超出存档目录：{folderName}");
        }

        var fullTarget = Path.GetFullPath(targetDir);
        if (Directory.Exists(fullTarget) || File.Exists(fullTarget))
        {
            if (!overwrite)
            {
                throw new IOException($"已存在同名存档：{folderName}");
            }
        }

        var staging = Path.Combine(savesDir, $".{folderName}.{Guid.NewGuid():N}.importing");
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(staging);
                var stagingRoot = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var totalBytes = 0L;
                var entryCount = 0;

                using var zip = ZipFile.OpenRead(zipPath);
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();

                    var normalized = entry.FullName.Replace('\\', '/');
                    if (normalized.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(sourcePrefix))
                    {
                        if (!normalized.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        normalized = normalized[sourcePrefix.Length..];
                    }

                    normalized = normalized.TrimStart('/');
                    if (string.IsNullOrEmpty(normalized))
                    {
                        continue;
                    }

                    if (++entryCount > 200_000)
                    {
                        throw new InvalidDataException("存档压缩包文件数量超出安全上限。");
                    }

                    var relativeOs = normalized.Replace('/', Path.DirectorySeparatorChar);
                    var destination = Path.GetFullPath(Path.Combine(staging, relativeOs));
                    if (!destination.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");
                    }

                    if (normalized.EndsWith('/'))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    var parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    using var input = entry.Open();
                    using var output = File.Create(destination);
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        totalBytes += read;
                        if (totalBytes > 10L * 1024 * 1024 * 1024)
                        {
                            throw new InvalidDataException("存档压缩包解压后体积超出安全上限（10 GB）。");
                        }

                        output.Write(buffer, 0, read);
                    }
                }
            }, ct).ConfigureAwait(false);

            if (Directory.Exists(fullTarget))
            {
                Directory.Delete(fullTarget, recursive: true);
            }
            else if (File.Exists(fullTarget))
            {
                File.Delete(fullTarget);
            }

            Directory.Move(staging, fullTarget);
        }
        catch
        {
            TryCleanupStaging(staging);
            throw;
        }
    }

    private static bool TryInspectSaveZip(
        string zipPath,
        out string sourcePrefix,
        out string folderName,
        out string error)
    {
        sourcePrefix = "";
        folderName = "";
        error = "";

        if (!File.Exists(zipPath))
        {
            error = "找不到该压缩包文件。";
            return false;
        }

        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            string? bestPrefix = null;
            var bestDepth = int.MaxValue;

            foreach (var entry in zip.Entries)
            {
                var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (normalized.EndsWith('/') || normalized.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isRootLevelDat = normalized.Equals("level.dat", StringComparison.OrdinalIgnoreCase);
                var isNestedLevelDat = normalized.EndsWith("/level.dat", StringComparison.OrdinalIgnoreCase);
                if (!isRootLevelDat && !isNestedLevelDat)
                {
                    continue;
                }

                var prefix = isRootLevelDat ? "" : normalized[..^"level.dat".Length];
                var depth = prefix.Count(c => c == '/');
                if (depth < bestDepth)
                {
                    bestDepth = depth;
                    bestPrefix = prefix;
                }
            }

            if (bestPrefix is null)
            {
                error = $"“{Path.GetFileName(zipPath)}”里没有找到 level.dat，不是有效的 Minecraft 存档。";
                return false;
            }

            sourcePrefix = bestPrefix;
            var candidateName = string.IsNullOrEmpty(bestPrefix)
                ? Path.GetFileNameWithoutExtension(zipPath)
                : bestPrefix.TrimEnd('/').Split('/').LastOrDefault();

            var invalid = Path.GetInvalidFileNameChars();
            var sanitized = new string((candidateName ?? "")
                .Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c)
                .ToArray()).Trim();

            if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
            {
                sanitized = "ImportedWorld";
            }

            folderName = sanitized;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = $"无法读取压缩包“{Path.GetFileName(zipPath)}”：{ex.Message}";
            return false;
        }
    }

    /// <summary>生成打包存档时的建议 ZIP 文件名（清理非法字符并附带时间戳）。</summary>
    public static string BuildSaveArchiveFileName(string? displayName, string folderName)
    {
        var baseName = string.IsNullOrWhiteSpace(displayName) ? folderName : displayName.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(baseName.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = "world";
        }

        return $"{sanitized}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip";
    }

    public void OpenDirectory(string directoryPath, bool createIfMissing = true)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return;
        }

        if (createIfMissing)
        {
            Directory.CreateDirectory(directoryPath);
        }
        else if (!Directory.Exists(directoryPath))
        {
            return;
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{directoryPath}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // 资源管理器启动失败不影响主流程
        }
    }

    /// <summary>
    /// 各类型认的文件后缀。mods 里放的是 jar；资源包与光影包是 zip。
    /// 若带 <c>.disabled</c> 后缀，会剥掉后校验真实扩展名，避免把无关的 <c>.txt.disabled</c> 混进列表。
    /// 允许列表之外的文件（例如 Forge 的 .txt 说明）不显示，避免列表被杂物塞满。
    /// </summary>
    private static bool IsPackFile(ContentKind kind, string path)
    {
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        if (fileName.EndsWith(ContentPack.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            fileName = fileName[..^ContentPack.DisabledSuffix.Length];
            if (string.IsNullOrEmpty(fileName))
            {
                return false;
            }
        }

        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        return kind switch
        {
            ContentKind.Mods => extension is ".jar" or ".zip",
            ContentKind.Saves => false,
            _ => extension is ".zip",
        };
    }

    private static bool IsHidden(string name) => name.StartsWith('.') || name.StartsWith('_');

    private static long GetSize(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            return 0;
        }

        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static DateTimeOffset GetModified(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (IOException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static bool IsInside(string directory, string path)
    {
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyDirectory(string source, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(target);

        foreach (var subDirectory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, subDirectory);
            Directory.CreateDirectory(Path.Combine(target, relative));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();

            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static void TryCleanupStaging(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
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
