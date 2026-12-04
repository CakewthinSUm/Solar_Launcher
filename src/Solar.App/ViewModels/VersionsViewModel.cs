using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Solar.App.Services;
using Solar.Core.Content;
using Solar.Core.Paths;
using Solar.Core.Versions;

namespace Solar.App.ViewModels;

public sealed class MinecraftFolderItem(MinecraftFolder folder, string resolvedPath)
{
    public MinecraftFolder Folder { get; } = folder;

    public string Id => Folder.Id;

    public string Name => Folder.Name;

    public string ResolvedPath { get; } = resolvedPath;

    public string DisplayText => $"{Name} · {ResolvedPath}";
}

/// <summary>
/// 版本列表页（对应 PCL 的「选择版本 / 多文件夹」面板）。
/// 支持管理与切换多个 MC 文件夹、搜索与显示隐藏版本、点击设为启动版本，
/// 并进入单版本的专属管理页。
/// </summary>
public sealed partial class VersionsViewModel : ViewModelBase
{
    private readonly IVersionRepository _repository;
    private readonly IMinecraftFolderService _folders;
    private readonly MinecraftPaths _paths;
    private readonly IContentManager _content;
    private readonly IDialogService _dialogs;
    private readonly ILogger<VersionsViewModel> _logger;

    /// <summary>扫描、收藏与删除串行执行，避免写设置和重新扫描互相穿插。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>扫描结果的扁平列表；重新分组、搜索与收藏都基于它，避免重复扫描磁盘。</summary>
    private readonly List<GameVersion> _allVersions = new();

    private bool _suppressFolderChange;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveFolderPath))]
    private MinecraftFolderItem? _activeFolder;

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private bool _showHidden;

    [ObservableProperty]
    private string? _selectedVersionId;

    [ObservableProperty]
    private bool _hasNoVersions;

    public VersionsViewModel(
        IVersionRepository repository,
        IMinecraftFolderService folders,
        MinecraftPaths paths,
        IContentManager content,
        IDialogService dialogs,
        ILogger<VersionsViewModel> logger)
    {
        _repository = repository;
        _folders = folders;
        _paths = paths;
        _content = content;
        _dialogs = dialogs;
        _logger = logger;
    }

    public ObservableCollection<MinecraftFolderItem> Folders { get; } = new();

    public string ActiveFolderPath => ActiveFolder?.ResolvedPath ?? _paths.MinecraftRoot;

    public bool CanRemoveActiveFolder => Folders.Count > 1;

    /// <summary>
    /// 四个分组对象在页面生命周期内保持不变，只更新内容。
    /// 这样收藏或选中一个版本时，展开状态和滚动位置都不会丢。
    /// </summary>
    public IReadOnlyList<VersionGroupViewModel> Groups { get; } =
    [
        new VersionGroupViewModel(VersionGroupKind.Favorites),
        new VersionGroupViewModel(VersionGroupKind.Modable),
        new VersionGroupViewModel(VersionGroupKind.Regular),
        new VersionGroupViewModel(VersionGroupKind.Hidden),
    ];

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        ReloadFolders();
        await ScanAsync();
    }

    partial void OnActiveFolderChanged(MinecraftFolderItem? value)
    {
        if (_suppressFolderChange || value is null)
        {
            return;
        }

        _ = SwitchFolderAsync(value);
    }

    partial void OnSearchTextChanged(string value) => RebuildGroups();

    partial void OnShowHiddenChanged(bool value) => RebuildGroups();

    private void ReloadFolders()
    {
        _suppressFolderChange = true;
        try
        {
            var active = _folders.GetActiveFolder();
            var list = _folders.GetFolders();

            Folders.Clear();
            foreach (var folder in list)
            {
                Folders.Add(new MinecraftFolderItem(folder, _folders.ResolvePath(folder)));
            }

            ActiveFolder = Folders.FirstOrDefault(f => string.Equals(f.Id, active.Id, StringComparison.OrdinalIgnoreCase))
                           ?? Folders.FirstOrDefault();
            SelectedVersionId = _folders.GetSelectedVersionId();
            OnPropertyChanged(nameof(CanRemoveActiveFolder));
        }
        finally
        {
            _suppressFolderChange = false;
        }
    }

    private async Task SwitchFolderAsync(MinecraftFolderItem item)
    {
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            await _folders.SetActiveFolderAsync(item.Id);
            SelectedVersionId = _folders.GetSelectedVersionId();
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换 MC 文件夹失败");
            ErrorMessage = ex.Message;
            ReloadFolders();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task AddFolderAsync(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var defaultName = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(defaultName))
        {
            defaultName = "游戏文件夹";
        }

        var name = await _dialogs.ShowInputAsync(
            "添加 MC 文件夹",
            $"路径：{path}\n\n为这个 MC 文件夹起一个名称：",
            defaultName);
        if (name is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = defaultName;
        }

        try
        {
            IsBusy = true;
            ErrorMessage = null;
            await _folders.AddFolderAsync(name, path, activate: true);
            ReloadFolders();
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "添加 MC 文件夹失败");
            await _dialogs.ShowMessageAsync("添加失败", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RenameActiveFolderAsync()
    {
        if (ActiveFolder is not { } current)
        {
            return;
        }

        var name = await _dialogs.ShowInputAsync(
            "重命名文件夹",
            "输入新的显示名称：",
            current.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        try
        {
            await _folders.RenameFolderAsync(current.Id, name);
            ReloadFolders();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "重命名 MC 文件夹失败");
            await _dialogs.ShowMessageAsync("重命名失败", ex.Message);
        }
    }

    [RelayCommand]
    private async Task RemoveActiveFolderAsync()
    {
        if (ActiveFolder is not { } current || Folders.Count <= 1)
        {
            return;
        }

        if (!await _dialogs.ShowConfirmAsync(
                "移除 MC 文件夹",
                $"确定要从列表移除“{current.Name}”吗？\n路径：{current.ResolvedPath}\n\n这只会移除启动器里的记录，不会删除磁盘上的任何文件。",
                "移除",
                "取消"))
        {
            return;
        }

        try
        {
            IsBusy = true;
            await _folders.RemoveFolderAsync(current.Id);
            ReloadFolders();
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "移除 MC 文件夹失败");
            await _dialogs.ShowMessageAsync("移除失败", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenActiveFolder() =>
        _content.OpenDirectory(ActiveFolderPath, createIfMissing: true);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            IsBusy = true;
            ErrorMessage = null;

            await ReloadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载版本失败");
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 重新扫描当前 MC 文件夹里的版本。版本列表本身就是扫描结果，没有导入这一步。
    /// </summary>
    [RelayCommand]
    private async Task ScanAsync()
    {
        try
        {
            IsBusy = true;
            ErrorMessage = null;

            await ReloadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "扫描 MC 文件夹失败");
            await _dialogs.ShowMessageAsync("扫描失败", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await ReloadCoreAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReloadCoreAsync()
    {
        var items = await _repository.GetAllAsync();

        _allVersions.Clear();
        _allVersions.AddRange(items);
        HasNoVersions = _allVersions.Count == 0;

        // 当前文件夹选中的版本不存在时回落到第一项，并同步保存
        var storedId = _folders.GetSelectedVersionId();
        var effectiveId = items.FirstOrDefault(v => string.Equals(v.Id, storedId, StringComparison.Ordinal))?.Id
                          ?? items.FirstOrDefault(v => !v.IsHidden)?.Id
                          ?? items.FirstOrDefault()?.Id;
        SelectedVersionId = effectiveId;
        if (!string.Equals(storedId, effectiveId, StringComparison.Ordinal))
        {
            await _folders.SetSelectedVersionAsync(effectiveId);
        }

        RebuildGroups();
    }

    /// <summary>把最新的扫描结果分配到固定分组里；空组由分组自己收起。</summary>
    private void RebuildGroups()
    {
        var groups = VersionGrouping.Group(_allVersions, ShowHidden, SearchText);

        foreach (var group in Groups)
        {
            var versions = groups.FirstOrDefault(g => g.Kind == group.Kind)?.Versions
                           ?? Array.Empty<GameVersion>();
            group.Apply(versions, SelectedVersionId);
        }
    }

    [RelayCommand]
    private async Task SelectVersionAsync(VersionListItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            SelectedVersionId = item.Id;
            foreach (var group in Groups)
            {
                group.UpdateSelection(SelectedVersionId);
            }

            await _folders.SetSelectedVersionAsync(item.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存选中版本失败");
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>
    /// 列表里的心形按钮：切换收藏并立即写盘。
    /// 先移动条目再保存，保存失败就移回去并弹窗提示。
    /// </summary>
    [RelayCommand]
    private async Task ToggleFavoriteAsync(VersionListItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var instance = item.Version;
        await _gate.WaitAsync();
        try
        {
            var original = instance.IsFavorite;
            instance.IsFavorite = !original;

            RebuildGroups();

            try
            {
                await _repository.SaveSettingsAsync(instance);
            }
            catch (Exception ex)
            {
                instance.IsFavorite = original;
                RebuildGroups();

                _logger.LogError(ex, "保存版本收藏状态失败");
                await _dialogs.ShowMessageAsync("收藏失败", ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    [RelayCommand]
    private async Task ToggleHiddenAsync(VersionListItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var instance = item.Version;
        await _gate.WaitAsync();
        try
        {
            var original = instance.IsHidden;
            instance.IsHidden = !original;

            RebuildGroups();

            try
            {
                await _repository.SaveSettingsAsync(instance);
            }
            catch (Exception ex)
            {
                instance.IsHidden = original;
                RebuildGroups();

                _logger.LogError(ex, "保存版本隐藏状态失败");
                await _dialogs.ShowMessageAsync("操作失败", ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    [RelayCommand]
    private void OpenVersionFolder(VersionListItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var directory = _paths.ResolveGameDirectory(item.Id, item.Version.VersionIsolation);
        _content.OpenDirectory(directory, createIfMissing: true);
    }

    [RelayCommand]
    private async Task DeleteAsync(VersionListItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var instance = item.Version;

        // 与 PCL 一致：删除版本就是删除整个版本文件夹。
        // 关闭隔离的版本，存档与模组在共享 MC 文件夹里，不受影响。
        var detail = instance.VersionIsolation
            ? "会删除整个版本文件夹，其中的存档、模组与配置都会一起消失。"
            : "会删除版本文件夹；存档与模组在共享的 MC 文件夹里，不会被删除。";

        if (!await _dialogs.ShowConfirmAsync("删除版本", $"确定要删除“{instance.Name}”吗？\n{detail}", "删除", "取消"))
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            await _repository.DeleteAsync(instance.Id);
            await ReloadCoreAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除版本失败");
            await _dialogs.ShowMessageAsync("删除失败", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }
}
