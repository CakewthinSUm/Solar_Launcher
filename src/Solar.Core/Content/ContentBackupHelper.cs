using System.Text.RegularExpressions;

namespace Solar.Core.Content;

/// <summary>
/// 原地 <c>.bak</c> 备份管理：始终将备份保留在原内容目录（例如 <c>mods/</c>）中，不创建子目录。
/// </summary>
public static partial class ContentBackupHelper
{
    public static bool IsBackupFile(ContentKind kind, string path)
    {
        if (kind == ContentKind.Saves || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName)
            || fileName.StartsWith('.')
            || fileName.StartsWith('_')
            || !fileName.EndsWith(ContentPack.BackupSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var originalName = GetOriginalFileNameFromBackup(fileName);
        if (string.IsNullOrEmpty(originalName) || string.Equals(originalName, fileName, StringComparison.Ordinal))
        {
            return false;
        }

        var extension = Path.GetExtension(originalName).ToLowerInvariant();
        return kind switch
        {
            ContentKind.Mods => extension is ".jar" or ".zip",
            ContentKind.ResourcePacks or ContentKind.ShaderPacks => extension is ".zip",
            _ => false,
        };
    }

    public static string GetOriginalFileNameFromBackup(string backupFileName)
    {
        if (string.IsNullOrWhiteSpace(backupFileName))
        {
            return backupFileName;
        }

        var match = TimestampedBackupRegex().Match(backupFileName);
        if (match.Success)
        {
            return match.Groups["orig"].Value;
        }

        if (backupFileName.EndsWith(ContentPack.BackupSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return backupFileName[..^ContentPack.BackupSuffix.Length];
        }

        return backupFileName;
    }

    /// <summary>
    /// 为目标文件生成同目录 <c>.bak</c> 路径：先剥掉 <c>.disabled</c>，避免产生 <c>.jar.disabled.bak</c>；
    /// 若同名备份已存在，则在 <c>.bak</c> 前追加时间戳及递增序号。
    /// </summary>
    public static string BuildBackupPath(string sourcePath)
    {
        var basePath = sourcePath.EndsWith(ContentPack.DisabledSuffix, StringComparison.OrdinalIgnoreCase)
            ? sourcePath[..^ContentPack.DisabledSuffix.Length]
            : sourcePath;

        var candidate = basePath + ContentPack.BackupSuffix;
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var stamped = $"{basePath}.{stamp}{ContentPack.BackupSuffix}";
        if (!File.Exists(stamped) && !Directory.Exists(stamped))
        {
            return stamped;
        }

        for (var i = 1; i <= 999; i++)
        {
            var numbered = $"{basePath}.{stamp}-{i}{ContentPack.BackupSuffix}";
            if (!File.Exists(numbered) && !Directory.Exists(numbered))
            {
                return numbered;
            }
        }

        return $"{basePath}.{stamp}-{Guid.NewGuid():N}{ContentPack.BackupSuffix}";
    }

    public static string? ArchiveToBackup(string directory, string filePath)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullSource = Path.GetFullPath(filePath);
        if (!fullSource.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{filePath} 不在 {directory} 内，已拒绝备份。");
        }

        if (!File.Exists(fullSource))
        {
            return null;
        }

        var backupPath = BuildBackupPath(fullSource);
        File.Move(fullSource, backupPath);
        return backupPath;
    }

    public static IReadOnlyList<ContentPack> ListBackups(ContentKind kind, string gameDirectory)
    {
        if (kind == ContentKind.Saves || string.IsNullOrWhiteSpace(gameDirectory))
        {
            return [];
        }

        var result = new List<ContentPack>();
        var directories = new List<string> { Path.Combine(gameDirectory, ContentFolders.GetFolderName(kind)) };
        if (kind == ContentKind.Mods)
        {
            var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
            if (Directory.Exists(libraryDir))
            {
                directories.Add(libraryDir);
            }
        }

        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(directory))
            {
                if (!IsBackupFile(kind, path))
                {
                    continue;
                }

                var name = Path.GetFileName(path);
                long size = 0;
                var modified = DateTimeOffset.MinValue;
                try
                {
                    var info = new FileInfo(path);
                    size = info.Exists ? info.Length : 0;
                    modified = info.Exists ? info.LastWriteTimeUtc : DateTimeOffset.MinValue;
                }
                catch (IOException)
                {
                }

                var inLibrary = kind == ContentKind.Mods
                                && string.Equals(
                                    Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar),
                                    Path.GetFullPath(ContentFolders.GetModsLibraryDirectory(gameDirectory)).TrimEnd(Path.DirectorySeparatorChar),
                                    StringComparison.OrdinalIgnoreCase);
                result.Add(new ContentPack(name, path, IsDirectory: false, size, modified, IsInLibrary: inLibrary));
            }
        }

        return result
            .OrderByDescending(p => p.ModifiedAt)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static (ContentPack RestoredPack, string? ArchivedCurrentBackupPath) RestoreBackup(
        ContentKind kind,
        string gameDirectory,
        ContentPack currentPack,
        ContentPack backupPack)
    {
        if (kind == ContentKind.Saves || currentPack.IsDirectory || backupPack.IsDirectory)
        {
            throw new InvalidOperationException("当前条目不支持还原备份。");
        }

        var contentDir = Path.Combine(gameDirectory, ContentFolders.GetFolderName(kind));
        var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);
        var currentDir = kind == ContentKind.Mods && currentPack.IsInLibrary ? libraryDir : contentDir;

        var contentRoot = Path.GetFullPath(contentDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var libraryRoot = Path.GetFullPath(libraryDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var targetRoot = Path.GetFullPath(currentDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var currentPath = Path.GetFullPath(currentPack.FullPath);
        var backupPath = Path.GetFullPath(backupPack.FullPath);

        if (!currentPath.StartsWith(contentRoot, StringComparison.OrdinalIgnoreCase)
            && !(kind == ContentKind.Mods && currentPath.StartsWith(libraryRoot, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"{currentPack.FullPath} 不在 {contentDir} 内，已拒绝还原。");
        }

        if (!backupPath.StartsWith(contentRoot, StringComparison.OrdinalIgnoreCase)
            && !(kind == ContentKind.Mods && backupPath.StartsWith(libraryRoot, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"{backupPack.FullPath} 不在 {contentDir} 内，已拒绝还原。");
        }

        if (!File.Exists(currentPath))
        {
            throw new FileNotFoundException($"找不到当前文件：{currentPath}", currentPath);
        }

        if (!File.Exists(backupPath))
        {
            throw new FileNotFoundException($"找不到备份文件：{backupPath}", backupPath);
        }

        var originalBackupName = GetOriginalFileNameFromBackup(backupPack.Name);
        var restoredName = originalBackupName + (!currentPack.IsInLibrary && currentPack.IsDisabled ? ContentPack.DisabledSuffix : "");
        var restoredPath = Path.GetFullPath(Path.Combine(currentDir, restoredName));
        if (!restoredPath.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"还原目标路径超出内容目录：{restoredName}");
        }

        var tempCurrent = Path.Combine(currentDir, $".{currentPack.Name}.{Guid.NewGuid():N}.swapping");
        string? tempConflict = null;
        var movedCurrent = false;
        var movedConflict = false;
        var movedBackup = false;
        string? archivedCurrentPath = null;

        try
        {
            File.Move(currentPath, tempCurrent);
            movedCurrent = true;

            if (File.Exists(restoredPath) && !string.Equals(restoredPath, currentPath, StringComparison.OrdinalIgnoreCase))
            {
                tempConflict = Path.Combine(contentDir, $".{restoredName}.{Guid.NewGuid():N}.conflict");
                File.Move(restoredPath, tempConflict);
                movedConflict = true;
            }

            File.Move(backupPath, restoredPath);
            movedBackup = true;

            archivedCurrentPath = BuildBackupPath(currentPath);
            File.Move(tempCurrent, archivedCurrentPath);
            movedCurrent = false;

            if (movedConflict && tempConflict is not null)
            {
                try
                {
                    var conflictBackup = BuildBackupPath(restoredPath);
                    File.Move(tempConflict, conflictBackup);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TryDelete(tempConflict);
                }
            }
        }
        catch
        {
            if (movedBackup && File.Exists(restoredPath) && !File.Exists(backupPath))
            {
                TryMoveBack(restoredPath, backupPath);
            }

            if (movedConflict && tempConflict is not null && !File.Exists(restoredPath))
            {
                TryMoveBack(tempConflict, restoredPath);
            }

            if (movedCurrent && !File.Exists(currentPath))
            {
                TryMoveBack(tempCurrent, currentPath);
            }

            throw;
        }

        var info = new FileInfo(restoredPath);
        var restoredPack = new ContentPack(
            info.Name,
            restoredPath,
            IsDirectory: false,
            info.Exists ? info.Length : 0,
            info.Exists ? info.LastWriteTimeUtc : DateTimeOffset.UtcNow,
            IsInLibrary: currentPack.IsInLibrary);

        return (restoredPack, archivedCurrentPath);
    }

    private static void TryMoveBack(string source, string target)
    {
        try
        {
            if (File.Exists(source))
            {
                File.Move(source, target, overwrite: true);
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

    [GeneratedRegex(@"^(?<orig>.+?\.(?:jar|zip))\.\d{8}-\d{6}(?:-\d+)?\.bak$", RegexOptions.IgnoreCase)]
    private static partial Regex TimestampedBackupRegex();
}
