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

    /// <summary>在资源管理器里定位该条目。</summary>
    void RevealInExplorer(ContentPack pack);

    /// <summary>在资源管理器里打开指定目录（需要时自动创建）。</summary>
    void OpenDirectory(string directoryPath, bool createIfMissing = true);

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
        var directory = GetContentDirectory(kind, gameDirectory);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var result = new List<ContentPack>();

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
            error = "存档必须是解压后的世界文件夹。";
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
        // 只删内容目录里的条目：pack 来自列表，但仍做一次包含性检查，
        // 避免误传外部路径把别处的文件删掉。
        var directory = GetContentDirectory(kind, gameDirectory);
        if (!IsInside(directory, pack.FullPath))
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

    public ContentPack SetEnabled(ContentKind kind, string gameDirectory, ContentPack pack, bool enabled)
    {
        if (pack.IsDirectory || kind == ContentKind.Saves)
        {
            return pack;
        }

        var directory = GetContentDirectory(kind, gameDirectory);
        if (!IsInside(directory, pack.FullPath))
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
            GetModified(targetPath));
    }

    public void RevealInExplorer(ContentPack pack)
    {
        if (!File.Exists(pack.FullPath) && !Directory.Exists(pack.FullPath))
        {
            return;
        }

        // /select, 让资源管理器打开父目录并选中该项
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{pack.FullPath}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // 资源管理器启动失败不影响主流程
        }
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
