using Solar.Core.Paths;

namespace Solar.Core.Content;

public interface IContentManager
{
    /// <summary>列出共享游戏目录里某一类内容的全部条目。</summary>
    IReadOnlyList<ContentPack> List(ContentKind kind);

    /// <summary>内容文件夹的实际路径；目录不存在时也会返回路径，调用方自行决定是否创建。</summary>
    string GetContentDirectory(ContentKind kind);

    /// <summary>
    /// 把文件或文件夹放进内容目录。同名条目已存在时直接报错，
    /// 由调用方先问过用户是否覆盖，再走 <paramref name="overwrite"/> 重试。
    /// </summary>
    Task ImportAsync(ContentKind kind, string sourcePath, bool overwrite, CancellationToken ct = default);

    /// <summary>删除条目。文件夹整体删除。</summary>
    void Delete(ContentKind kind, ContentPack pack);

    /// <summary>在资源管理器里定位该条目。</summary>
    void RevealInExplorer(ContentPack pack);

    /// <summary>
    /// 检查来源能否放进该类内容目录；不能时给出可直接展示给用户的原因。
    /// 页面在弹“是否覆盖”之前先问一次，避免为一个注定失败的导入询问用户。
    /// </summary>
    bool CanImport(ContentKind kind, string sourcePath, out string error);
}

/// <summary>
/// 内容管理：直接读写 MC 文件夹根下的 mods / resourcepacks / shaderpacks。
/// <para>
/// 暂不按版本管理：页面始终管理共享的那一份（未开启隔离的版本使用它）。
/// 不维护额外索引，文件系统就是唯一事实来源，用户手动往里放东西也能看到。
/// </para>
/// </summary>
public sealed class ContentManager(MinecraftPaths paths) : IContentManager
{
    public string GetContentDirectory(ContentKind kind) =>
        Path.Combine(paths.MinecraftRoot, ContentFolders.GetFolderName(kind));

    public IReadOnlyList<ContentPack> List(ContentKind kind)
    {
        var directory = GetContentDirectory(kind);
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

            // 资源包与光影包可以是解压后的文件夹，mods 则只认文件（加载器不会读子目录）
            var isDirectory = Directory.Exists(path);
            if (isDirectory ? kind == ContentKind.Mods : !IsPackFile(kind, path))
            {
                continue;
            }

            result.Add(new ContentPack(name, path, isDirectory, GetSize(path, isDirectory), GetModified(path)));
        }

        return result
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task ImportAsync(
        ContentKind kind,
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
        var directory = GetContentDirectory(kind);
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

    public void Delete(ContentKind kind, ContentPack pack)
    {
        // 只删内容目录里的条目：pack 来自列表，但仍做一次包含性检查，
        // 避免误传外部路径把别处的文件删掉。
        var directory = GetContentDirectory(kind);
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

    /// <summary>
    /// 各类型认的文件后缀。mods 里放的是 jar；资源包与光影包是 zip。
    /// 允许列表之外的文件（例如 Forge 的 .txt 说明）不显示，避免列表被杂物塞满。
    /// </summary>
    private static bool IsPackFile(ContentKind kind, string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return kind switch
        {
            ContentKind.Mods => extension is ".jar" or ".zip" or ".disabled",
            _ => extension is ".zip" or ".disabled",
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
