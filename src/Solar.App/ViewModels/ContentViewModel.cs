using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Solar.App.Services;
using Solar.Core.Content;
using Solar.Core.Paths;
using Solar.Core.Versions;

namespace Solar.App.ViewModels;

/// <summary>「管理」下四个外部资源分区的展示信息与导航键。</summary>
public sealed record ContentSectionInfo(ContentKind Kind, string Key, string Title, string Description)
{
    public static IReadOnlyList<ContentSectionInfo> All { get; } =
    [
        new(ContentKind.Mods, "mods", "Mods", "管理当前版本游戏目录里的 .jar 模组，支持启用/禁用、导入与定位"),
        new(ContentKind.ResourcePacks, "resourcepacks", "资源包", "管理当前版本游戏目录里的资源包（zip 或解压后的文件夹）"),
        new(ContentKind.ShaderPacks, "shaderpacks", "光影", "管理当前版本游戏目录里的光影包（需要配合 Iris / OptiFine）"),
        new(ContentKind.Saves, "saves", "存档", "查看、导入或管理当前版本游戏目录里的世界存档"),
    ];

    public static ContentSectionInfo FromKey(string? key) =>
        All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}

public sealed partial class ContentListItemViewModel(ContentPack pack, bool canToggle) : ObservableObject
{
    private readonly bool _canToggle = canToggle;

    public ContentPack Pack { get; private set; } = pack;

    public string DisplayName => Pack.DisplayName;

    public string MetaText => Pack.MetaText;

    public bool IsEnabled => Pack.IsEnabled;

    public bool IsDisabled => Pack.IsDisabled;

    public bool CanToggle => _canToggle && !Pack.IsDirectory;

    public string ToggleButtonText => Pack.IsEnabled ? "禁用" : "启用";

    public void Update(ContentPack updated)
    {
        Pack = updated;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(IsDisabled));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(ToggleButtonText));
    }
}

/// <summary>
/// 外部资源管理页视图模型：
/// 与「版本」平级，读写当前「已激活版本」实际游戏目录下的 mods / resourcepacks / shaderpacks / saves。
/// 顶部支持直接切换激活版本，与主页及版本列表同步。
/// </summary>
public sealed partial class ContentViewModel : ViewModelBase
{
    private readonly IContentManager _content;
    private readonly IVersionRepository _versions;
    private readonly IMinecraftFolderService _folders;
    private readonly MinecraftPaths _paths;
    private readonly IDialogService _dialogs;
    private readonly ILogger<ContentViewModel> _logger;

    private readonly List<ContentPack> _allPacks = [];
    private bool _suppressVersionChange;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SectionTitle))]
    [NotifyPropertyChangedFor(nameof(SectionDescription))]
    [NotifyPropertyChangedFor(nameof(ContentDirectory))]
    [NotifyPropertyChangedFor(nameof(CanImportFiles))]
    [NotifyPropertyChangedFor(nameof(CanImportFolder))]
    [NotifyPropertyChangedFor(nameof(CanToggleEnabled))]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    private ContentSectionInfo _section = ContentSectionInfo.All[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveVersion))]
    [NotifyPropertyChangedFor(nameof(IsolationBadgeText))]
    [NotifyPropertyChangedFor(nameof(ShowSharedContentNotice))]
    [NotifyPropertyChangedFor(nameof(ContentDirectory))]
    [NotifyPropertyChangedFor(nameof(CanImportFiles))]
    [NotifyPropertyChangedFor(nameof(CanImportFolder))]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    private GameVersion? _activeVersion;

    [ObservableProperty]
    private string _activeFolderName = "";

    [ObservableProperty]
    private bool _hasNoVersions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    private string _searchText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _hasItems;

    public ContentViewModel(
        IContentManager content,
        IVersionRepository versions,
        IMinecraftFolderService folders,
        MinecraftPaths paths,
        IDialogService dialogs,
        ILogger<ContentViewModel> logger)
    {
        _content = content;
        _versions = versions;
        _folders = folders;
        _paths = paths;
        _dialogs = dialogs;
        _logger = logger;
    }

    public ObservableCollection<GameVersion> Versions { get; } = new();

    public ObservableCollection<ContentListItemViewModel> Items { get; } = new();

    public string SectionTitle => Section.Title;

    public string SectionDescription => Section.Description;

    public bool HasActiveVersion => ActiveVersion is not null;

    public string IsolationBadgeText => ActiveVersion is null
        ? ""
        : ActiveVersion.VersionIsolation ? "已隔离" : "共享目录";

    public bool ShowSharedContentNotice => ActiveVersion is { VersionIsolation: false };

    public bool CanImportFiles => HasActiveVersion
                                  && Section.Kind is ContentKind.Mods or ContentKind.ResourcePacks or ContentKind.ShaderPacks;

    public bool CanImportFolder => HasActiveVersion
                                   && Section.Kind is ContentKind.ResourcePacks or ContentKind.ShaderPacks or ContentKind.Saves;

    public bool CanToggleEnabled => Section.Kind is ContentKind.Mods or ContentKind.ResourcePacks or ContentKind.ShaderPacks;

    public string EffectiveGameDirectory => ActiveVersion is { } version
        ? _paths.ResolveGameDirectory(version.Id, version.VersionIsolation)
        : "";

    /// <summary>当前激活版本对应内容文件夹的实际路径。</summary>
    public string ContentDirectory => ActiveVersion is { } version
        ? _content.GetContentDirectory(Section.Kind, _paths.ResolveGameDirectory(version.Id, version.VersionIsolation))
        : "";

    public bool IsEmpty => !HasItems;

    public string EmptyHint
    {
        get
        {
            if (!HasActiveVersion)
            {
                return "还没有可管理的版本，先到「版本」创建一个。";
            }

            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                return "没有匹配当前搜索条件的内容。";
            }

            return Section.Kind switch
            {
                ContentKind.Mods => "mods 文件夹还是空的，点上方「导入文件」或去「下载 → Mod」安装。",
                ContentKind.Saves => "saves 文件夹还是空的，进游戏创建世界或点上方「导入文件夹」。",
                _ => "这个文件夹是空的，点上方按钮导入内容。",
            };
        }
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        if (parameter is string key)
        {
            Section = ContentSectionInfo.FromKey(key);
        }

        await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            StatusMessage = null;

            var folder = _folders.GetActiveFolder();
            ActiveFolderName = folder.Name;

            var storedId = _folders.GetSelectedVersionId();
            var all = await _versions.GetAllAsync();

            _suppressVersionChange = true;
            try
            {
                Versions.Clear();
                foreach (var version in all)
                {
                    if (!version.IsHidden || string.Equals(version.Id, storedId, StringComparison.Ordinal))
                    {
                        Versions.Add(version);
                    }
                }

                HasNoVersions = Versions.Count == 0;
                ActiveVersion = Versions.FirstOrDefault(v => string.Equals(v.Id, storedId, StringComparison.Ordinal))
                                ?? Versions.FirstOrDefault();
            }
            finally
            {
                _suppressVersionChange = false;
            }

            if (ActiveVersion is not null && !string.Equals(storedId, ActiveVersion.Id, StringComparison.Ordinal))
            {
                await _folders.SetSelectedVersionAsync(ActiveVersion.Id);
            }

            ReloadPacks();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "初始化内容管理页失败");
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnActiveVersionChanged(GameVersion? value)
    {
        if (_suppressVersionChange)
        {
            return;
        }

        if (value is not null)
        {
            _ = _folders.SetSelectedVersionAsync(value.Id);
        }

        StatusMessage = null;
        ReloadPacks();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    /// <summary>刷新当前激活版本的该类内容列表。</summary>
    [RelayCommand]
    private void Load() => ReloadPacks();

    private void ReloadPacks()
    {
        _allPacks.Clear();
        ErrorMessage = null;

        if (ActiveVersion is null)
        {
            ApplyFilter();
            return;
        }

        try
        {
            _allPacks.AddRange(_content.List(Section.Kind, EffectiveGameDirectory));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取 {Kind} 目录失败", Section.Kind);
            ErrorMessage = $"读取 {ContentFolders.GetFolderName(Section.Kind)} 失败：{ex.Message}";
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        Items.Clear();

        var query = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        var canToggle = CanToggleEnabled;

        foreach (var pack in _allPacks)
        {
            if (query is not null
                && !pack.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !pack.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Items.Add(new ContentListItemViewModel(pack, canToggle));
        }

        HasItems = Items.Count > 0;
    }

    public async Task ImportAsync(IReadOnlyList<string> sourcePaths)
    {
        if (ActiveVersion is null || sourcePaths.Count == 0)
        {
            return;
        }

        var accepted = new List<string>();
        var rejected = new List<string>();
        foreach (var source in sourcePaths)
        {
            if (_content.CanImport(Section.Kind, source, out var reason))
            {
                accepted.Add(source);
            }
            else
            {
                rejected.Add(reason);
            }
        }

        if (rejected.Count > 0)
        {
            await _dialogs.ShowMessageAsync("有文件不能导入", string.Join("\n", rejected.Distinct()));
        }

        if (accepted.Count == 0)
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var imported = 0;
        var skipped = 0;
        var overwriteAll = false;

        foreach (var source in accepted)
        {
            try
            {
                await _content.ImportAsync(Section.Kind, gameDirectory, source, overwriteAll);
                imported++;
            }
            catch (IOException) when (!overwriteAll)
            {
                var name = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var (confirmed, applyAll) = await _dialogs.ShowConfirmWithCheckBoxAsync(
                    "目标已存在",
                    $"“{name}”已经存在，要覆盖吗？",
                    "对之后同名条目都执行覆盖",
                    "覆盖",
                    "跳过");

                if (!confirmed)
                {
                    skipped++;
                    continue;
                }

                overwriteAll = applyAll;
                try
                {
                    await _content.ImportAsync(Section.Kind, gameDirectory, source, overwrite: true);
                    imported++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "覆盖导入失败: {Path}", source);
                    ErrorMessage = ex.Message;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "导入内容失败: {Path}", source);
                ErrorMessage = ex.Message;
            }
        }

        ReloadPacks();

        if (imported > 0 || skipped > 0)
        {
            StatusMessage = skipped > 0
                ? $"已导入 {imported} 项，跳过 {skipped} 项。"
                : $"已导入 {imported} 项。";
        }
    }

    [RelayCommand]
    private void TogglePackEnabled(ContentListItemViewModel? item)
    {
        if (ActiveVersion is null || item is null || !CanToggleEnabled)
        {
            return;
        }

        try
        {
            ErrorMessage = null;
            var updated = _content.SetEnabled(Section.Kind, EffectiveGameDirectory, item.Pack, !item.IsEnabled);
            var index = _allPacks.IndexOf(item.Pack);
            if (index >= 0)
            {
                _allPacks[index] = updated;
            }

            item.Update(updated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换启用状态失败: {Path}", item.Pack.FullPath);
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void Reveal(ContentListItemViewModel? item)
    {
        if (item is not null)
        {
            _content.RevealInExplorer(item.Pack);
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (!string.IsNullOrEmpty(ContentDirectory))
        {
            _content.OpenDirectory(ContentDirectory, createIfMissing: true);
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(ContentListItemViewModel? item)
    {
        if (ActiveVersion is null || item is null)
        {
            return;
        }

        var warning = Section.Kind == ContentKind.Saves
            ? $"确定要删除存档“{item.DisplayName}”吗？\n删除后无法恢复（将从磁盘永久删除）。"
            : $"确定要删除“{item.DisplayName}”吗？";

        if (!await _dialogs.ShowConfirmAsync("确认删除", warning, "删除", "取消"))
        {
            return;
        }

        try
        {
            _content.Delete(Section.Kind, EffectiveGameDirectory, item.Pack);
            _allPacks.Remove(item.Pack);
            Items.Remove(item);
            HasItems = Items.Count > 0;
            StatusMessage = $"已删除 {item.DisplayName}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除内容失败: {Path}", item.Pack.FullPath);
            ErrorMessage = ex.Message;
        }
    }
}
