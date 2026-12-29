using System.Text;

namespace Solar.Mcp.Runtime;

public sealed record GameConfigFileInfo(
    string RelativePath,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc);

public sealed record GameConfigBackupInfo(
    string BackupId,
    string RelativePath,
    DateTimeOffset CreatedAtUtc,
    long SizeBytes);

/// <summary>
/// 严格沙箱化的游戏/模组配置文件读写器：
/// 仅允许访问目标游戏目录下的 <c>options.txt</c>、<c>optionsof.txt</c>、<c>optionsshaders.txt</c>、
/// <c>config/</c> 与 <c>defaultconfigs/</c> 中的文本配置文件；写入前自动落盘备份到
/// <c>&lt;versionSettingsDir&gt;/config-backups/</c> 以支持一键回滚。
/// </summary>
public sealed class GameConfigEditor
{
    private const int MaxConfigBytes = 512 * 1024;
    private const int MaxListFiles = 500;

    private static readonly HashSet<string> AllowedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "options.txt",
        "optionsof.txt",
        "optionsshaders.txt",
        "servers.dat_old",
    };

    private static readonly string[] AllowedRoots = ["config", "defaultconfigs"];

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".toml", ".json", ".json5", ".cfg", ".conf", ".properties", ".ini", ".yaml", ".yml", ".snbt", ".zs",
    };

    public IReadOnlyList<GameConfigFileInfo> ListConfigs(string gameDirectory, string? subdir = null)
    {
        var results = new List<GameConfigFileInfo>();
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return results;
        }

        if (string.IsNullOrWhiteSpace(subdir))
        {
            foreach (var rootFile in AllowedRootFiles)
            {
                var full = Path.Combine(gameDirectory, rootFile);
                if (File.Exists(full))
                {
                    var info = new FileInfo(full);
                    results.Add(new GameConfigFileInfo(rootFile, info.Length, info.LastWriteTimeUtc));
                }
            }

            foreach (var root in AllowedRoots)
            {
                CollectDirectory(gameDirectory, Path.Combine(gameDirectory, root), results);
            }
        }
        else
        {
            var normalizedSub = subdir.Trim().Replace('\\', '/').Trim('/');
            if (!AllowedRoots.Any(r =>
                    normalizedSub.Equals(r, StringComparison.OrdinalIgnoreCase)
                    || normalizedSub.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"只允许浏览 config/ 或 defaultconfigs/ 子目录，已拒绝：{subdir}");
            }

            var targetDir = ResolveInside(gameDirectory, normalizedSub);
            CollectDirectory(gameDirectory, targetDir, results);
        }

        return results
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(MaxListFiles)
            .ToArray();
    }

    public async Task<(string Content, long SizeBytes)> ReadConfigAsync(
        string gameDirectory,
        string relativePath,
        CancellationToken ct = default)
    {
        var (fullPath, _) = ResolveSafeConfigPath(gameDirectory, relativePath, mustExist: true);
        var info = new FileInfo(fullPath);
        if (info.Length > MaxConfigBytes)
        {
            throw new InvalidOperationException(
                $"配置文件过大（{info.Length} 字节，上限 {MaxConfigBytes} 字节），已拒绝整文件读取。");
        }

        var content = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, ct).ConfigureAwait(false);
        return (content, info.Length);
    }

    public async Task<(string BackupId, string RelativePath, long NewSizeBytes)> WriteConfigAsync(
        string gameDirectory,
        string backupRootDirectory,
        string relativePath,
        string? newContent,
        string? findText,
        string? replaceText,
        bool replaceAll,
        CancellationToken ct = default)
    {
        var (fullPath, normalizedRel) = ResolveSafeConfigPath(gameDirectory, relativePath, mustExist: false);

        string finalContent;
        if (newContent is not null)
        {
            finalContent = newContent;
        }
        else if (!string.IsNullOrEmpty(findText))
        {
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"找不到要局部替换的配置文件：{normalizedRel}", fullPath);
            }

            var existing = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, ct).ConfigureAwait(false);
            if (!existing.Contains(findText, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"配置文件 {normalizedRel} 中未找到要替换的目标片段。");
            }

            finalContent = replaceAll
                ? existing.Replace(findText, replaceText ?? "", StringComparison.Ordinal)
                : ReplaceFirst(existing, findText, replaceText ?? "");
        }
        else
        {
            throw new InvalidOperationException("必须提供 content（整文件写入）或 find_text（局部替换）。");
        }

        var byteCount = Encoding.UTF8.GetByteCount(finalContent);
        if (byteCount > MaxConfigBytes)
        {
            throw new InvalidOperationException($"写入内容过大（{byteCount} 字节，上限 {MaxConfigBytes} 字节）。");
        }

        var backupId = "";
        if (File.Exists(fullPath))
        {
            backupId = await CreateBackupAsync(fullPath, normalizedRel, backupRootDirectory, ct).ConfigureAwait(false);
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, finalContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct)
                .ConfigureAwait(false);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }

        return (backupId, normalizedRel, byteCount);
    }

    public IReadOnlyList<GameConfigBackupInfo> ListBackups(string backupRootDirectory)
    {
        if (!Directory.Exists(backupRootDirectory))
        {
            return [];
        }

        var result = new List<GameConfigBackupInfo>();
        foreach (var dir in Directory.EnumerateDirectories(backupRootDirectory))
        {
            var backupId = Path.GetFileName(dir);
            var metaFile = Path.Combine(dir, ".meta");
            var dataFile = Path.Combine(dir, "backup.dat");
            if (!File.Exists(metaFile) || !File.Exists(dataFile))
            {
                continue;
            }

            try
            {
                var relPath = File.ReadAllText(metaFile, Encoding.UTF8).Trim();
                var info = new FileInfo(dataFile);
                result.Add(new GameConfigBackupInfo(backupId, relPath, info.LastWriteTimeUtc, info.Length));
            }
            catch (IOException)
            {
            }
        }

        return result.OrderByDescending(b => b.CreatedAtUtc).Take(50).ToArray();
    }

    public async Task<string> RestoreBackupAsync(
        string gameDirectory,
        string backupRootDirectory,
        string backupId,
        CancellationToken ct = default)
    {
        var safeId = Path.GetFileName(backupId.Trim());
        if (string.IsNullOrWhiteSpace(safeId) || safeId != backupId.Trim() || safeId is "." or "..")
        {
            throw new InvalidOperationException($"无效的备份 ID：{backupId}");
        }

        var backupDir = ResolveInside(backupRootDirectory, safeId);
        var metaFile = Path.Combine(backupDir, ".meta");
        var dataFile = Path.Combine(backupDir, "backup.dat");
        if (!File.Exists(metaFile) || !File.Exists(dataFile))
        {
            throw new FileNotFoundException($"找不到备份：{backupId}");
        }

        var relativePath = (await File.ReadAllTextAsync(metaFile, Encoding.UTF8, ct).ConfigureAwait(false)).Trim();
        var (targetPath, normalizedRel) = ResolveSafeConfigPath(gameDirectory, relativePath, mustExist: false);

        var parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(dataFile, tempPath, overwrite: true);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }

        return normalizedRel;
    }

    internal static (string FullPath, string NormalizedRelativePath) ResolveSafeConfigPath(
        string gameDirectory,
        string relativePath,
        bool mustExist)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidOperationException("配置文件路径不能为空。");
        }

        var normalized = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        if (Path.IsPathRooted(normalized) || normalized.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"禁止路径穿越或绝对路径：{relativePath}");
        }

        var isAllowedRootFile = AllowedRootFiles.Contains(normalized);
        var isInsideAllowedDir = AllowedRoots.Any(r =>
            normalized.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase));

        if (!isAllowedRootFile && !isInsideAllowedDir)
        {
            throw new InvalidOperationException(
                $"仅允许访问 options.txt / optionsof.txt / optionsshaders.txt 以及 config/、defaultconfigs/ 目录内的配置文件，已拒绝：{relativePath}");
        }

        var ext = Path.GetExtension(normalized);
        if (!isAllowedRootFile && !AllowedExtensions.Contains(ext))
        {
            throw new InvalidOperationException($"不支持读写该扩展名的配置文件：{ext}");
        }

        var fullPath = ResolveInside(gameDirectory, normalized);
        if (mustExist && !File.Exists(fullPath))
        {
            throw new FileNotFoundException($"找不到配置文件：{normalized}", fullPath);
        }

        return (fullPath, normalized);
    }

    private static string ResolveInside(string rootDirectory, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(rootDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"目标路径超出允许范围：{relativePath}");
        }

        return combined;
    }

    private static void CollectDirectory(string gameDirectory, string directory, List<GameConfigFileInfo> results)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (results.Count >= MaxListFiles)
                {
                    break;
                }

                var ext = Path.GetExtension(file);
                if (!AllowedExtensions.Contains(ext))
                {
                    continue;
                }

                var rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
                var info = new FileInfo(file);
                results.Add(new GameConfigFileInfo(rel, info.Length, info.LastWriteTimeUtc));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<string> CreateBackupAsync(
        string sourceFullPath,
        string normalizedRel,
        string backupRootDirectory,
        CancellationToken ct)
    {
        var backupId = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var backupDir = Path.Combine(backupRootDirectory, backupId);
        Directory.CreateDirectory(backupDir);

        await File.WriteAllTextAsync(Path.Combine(backupDir, ".meta"), normalizedRel, Encoding.UTF8, ct)
            .ConfigureAwait(false);
        File.Copy(sourceFullPath, Path.Combine(backupDir, "backup.dat"), overwrite: true);
        return backupId;
    }

    private static string ReplaceFirst(string text, string search, string replace)
    {
        var index = text.IndexOf(search, StringComparison.Ordinal);
        if (index < 0)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, index), replace, text.AsSpan(index + search.Length));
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
        catch
        {
        }
    }
}
