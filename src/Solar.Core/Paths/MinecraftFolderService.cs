using Solar.Core.Settings;

namespace Solar.Core.Paths;

/// <summary>
/// 管理多个 MC 文件夹（<c>.minecraft</c>）以及每个文件夹各自选中的启动版本，
/// 对齐 PCL 的 <c>McFolderList</c> 逻辑。
/// </summary>
public interface IMinecraftFolderService
{
    event EventHandler? ActiveFolderChanged;

    IReadOnlyList<MinecraftFolder> GetFolders();

    MinecraftFolder GetActiveFolder();

    string ResolvePath(MinecraftFolder folder);

    Task<MinecraftFolder> SetActiveFolderAsync(string folderId, CancellationToken ct = default);

    Task<MinecraftFolder> AddFolderAsync(string name, string path, bool activate = true, CancellationToken ct = default);

    Task RenameFolderAsync(string folderId, string newName, CancellationToken ct = default);

    Task UpdateActiveFolderPathAsync(string? path, CancellationToken ct = default);

    Task RemoveFolderAsync(string folderId, CancellationToken ct = default);

    string? GetSelectedVersionId();

    Task SetSelectedVersionAsync(string? versionId, CancellationToken ct = default);
}

public sealed class MinecraftFolderService(
    AppPaths appPaths,
    ISettingsService settings,
    MinecraftPaths minecraftPaths) : IMinecraftFolderService
{
    public event EventHandler? ActiveFolderChanged;

    public IReadOnlyList<MinecraftFolder> GetFolders()
    {
        EnsureInitialized();
        return settings.Current.MinecraftFolders.AsReadOnly();
    }

    public MinecraftFolder GetActiveFolder()
    {
        var folders = GetFolders();
        return folders.FirstOrDefault(f =>
                   string.Equals(f.Id, settings.Current.ActiveFolderId, StringComparison.OrdinalIgnoreCase))
               ?? folders[0];
    }

    public string ResolvePath(MinecraftFolder folder) =>
        appPaths.ResolveMinecraftDirectory(folder.Path);

    public async Task<MinecraftFolder> SetActiveFolderAsync(string folderId, CancellationToken ct = default)
    {
        var folders = GetFolders();
        var target = folders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase))
                     ?? throw new InvalidOperationException($"找不到 MC 文件夹：{folderId}");

        var changed = !string.Equals(settings.Current.ActiveFolderId, target.Id, StringComparison.OrdinalIgnoreCase);

        settings.Current.ActiveFolderId = target.Id;
        settings.Current.MinecraftDirectory = string.IsNullOrEmpty(target.Path) ? null : target.Path;
        await settings.SaveAsync(ct).ConfigureAwait(false);

        TryEnsureMinecraftCreated();

        if (changed)
        {
            ActiveFolderChanged?.Invoke(this, EventArgs.Empty);
        }

        return target;
    }

    public async Task<MinecraftFolder> AddFolderAsync(
        string name,
        string path,
        bool activate = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("文件夹名称不能为空。");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("文件夹路径不能为空。");
        }

        var folders = GetFolders();
        var resolvedNew = appPaths.ResolveMinecraftDirectory(path);
        var canonicalNew = CanonicalPath(resolvedNew);

        if (folders.Any(f => string.Equals(CanonicalPath(ResolvePath(f)), canonicalNew, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("该 MC 文件夹已在列表中。");
        }

        var storedPath = IsDefaultMinecraftPath(canonicalNew) ? "" : resolvedNew;
        var folder = new MinecraftFolder
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = name.Trim(),
            Path = storedPath,
        };

        settings.Current.MinecraftFolders.Add(folder);

        if (activate)
        {
            return await SetActiveFolderAsync(folder.Id, ct).ConfigureAwait(false);
        }

        await settings.SaveAsync(ct).ConfigureAwait(false);
        return folder;
    }

    public async Task RenameFolderAsync(string folderId, string newName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new InvalidOperationException("文件夹名称不能为空。");
        }

        var folders = GetFolders();
        var target = folders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase))
                     ?? throw new InvalidOperationException($"找不到 MC 文件夹：{folderId}");

        target.Name = newName.Trim();
        await settings.SaveAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateActiveFolderPathAsync(string? path, CancellationToken ct = default)
    {
        var active = GetActiveFolder();
        string normalized;
        if (string.IsNullOrWhiteSpace(path))
        {
            normalized = "";
        }
        else
        {
            var resolved = appPaths.ResolveMinecraftDirectory(path);
            normalized = IsDefaultMinecraftPath(CanonicalPath(resolved)) ? "" : resolved;
        }

        var changed = !string.Equals(active.Path, normalized, StringComparison.OrdinalIgnoreCase);
        active.Path = normalized;
        settings.Current.ActiveFolderId = active.Id;
        settings.Current.MinecraftDirectory = string.IsNullOrEmpty(normalized) ? null : normalized;

        await settings.SaveAsync(ct).ConfigureAwait(false);
        TryEnsureMinecraftCreated();

        if (changed)
        {
            ActiveFolderChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task RemoveFolderAsync(string folderId, CancellationToken ct = default)
    {
        var folders = GetFolders();
        if (folders.Count <= 1)
        {
            throw new InvalidOperationException("至少需要保留一个 MC 文件夹。");
        }

        var index = settings.Current.MinecraftFolders.FindIndex(f =>
            string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return;
        }

        var wasActive = string.Equals(settings.Current.ActiveFolderId, folderId, StringComparison.OrdinalIgnoreCase);
        settings.Current.MinecraftFolders.RemoveAt(index);

        if (wasActive)
        {
            var next = settings.Current.MinecraftFolders[0];
            settings.Current.ActiveFolderId = next.Id;
            settings.Current.MinecraftDirectory = string.IsNullOrEmpty(next.Path) ? null : next.Path;
            await settings.SaveAsync(ct).ConfigureAwait(false);
            TryEnsureMinecraftCreated();
            ActiveFolderChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            await settings.SaveAsync(ct).ConfigureAwait(false);
        }
    }

    public string? GetSelectedVersionId() => GetActiveFolder().SelectedVersionId;

    public async Task SetSelectedVersionAsync(string? versionId, CancellationToken ct = default)
    {
        var active = GetActiveFolder();
        var normalized = string.IsNullOrWhiteSpace(versionId) ? null : versionId;
        if (string.Equals(active.SelectedVersionId, normalized, StringComparison.Ordinal))
        {
            return;
        }

        active.SelectedVersionId = normalized;
        await settings.SaveAsync(ct).ConfigureAwait(false);
    }

    private void EnsureInitialized()
    {
        var current = settings.Current;
        current.MinecraftFolders ??= [];

        if (current.MinecraftFolders.Count == 0)
        {
            var configured = string.IsNullOrWhiteSpace(current.MinecraftDirectory)
                ? ""
                : current.MinecraftDirectory.Trim();
            var defaultFolder = new MinecraftFolder
            {
                Id = "default",
                Name = "默认文件夹",
                Path = configured,
            };
            current.MinecraftFolders.Add(defaultFolder);

            if (!appPaths.IsTestMode)
            {
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(appData))
                {
                    var officialPath = Path.Combine(appData, ".minecraft");
                    if (Directory.Exists(officialPath)
                        && !string.Equals(
                            CanonicalPath(officialPath),
                            CanonicalPath(ResolvePath(defaultFolder)),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        current.MinecraftFolders.Add(new MinecraftFolder
                        {
                            Id = "official",
                            Name = "官方启动器",
                            Path = officialPath,
                        });
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(current.ActiveFolderId))
            {
                current.ActiveFolderId = defaultFolder.Id;
            }
        }
        else if (string.IsNullOrWhiteSpace(current.ActiveFolderId))
        {
            current.ActiveFolderId = current.MinecraftFolders[0].Id;
        }
    }

    private void TryEnsureMinecraftCreated()
    {
        try
        {
            minecraftPaths.EnsureCreated();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 切换到一个只读或暂不可写的目录时不阻塞切换流程
        }
    }

    private bool IsDefaultMinecraftPath(string canonicalPath) =>
        string.Equals(canonicalPath, CanonicalPath(appPaths.DefaultMinecraft), StringComparison.OrdinalIgnoreCase);

    private static string CanonicalPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
