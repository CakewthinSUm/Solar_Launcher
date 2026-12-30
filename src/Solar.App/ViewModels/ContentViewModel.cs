using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Solar.App.Formatting;
using Solar.App.Services;
using Solar.Core.Content;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;

namespace Solar.App.ViewModels;

/// <summary>内容管理页筛选选项。</summary>
public enum ContentStatusFilter
{
    All,
    Enabled,
    Disabled,
    Updatable,
    Duplicates,
}

/// <summary>「管理」下四个外部资源分区的展示信息与导航键。</summary>
public sealed record ContentSectionInfo(ContentKind Kind, string Key, string Title, string Description)
{
    public static IReadOnlyList<ContentSectionInfo> All { get; } =
    [
        new(ContentKind.Mods, "mods", "Mods", "管理当前版本游戏目录里的模组，支持本地名称识别、详情搜索与按版本/加载器匹配更新"),
        new(ContentKind.ResourcePacks, "resourcepacks", "资源包", "管理当前版本游戏目录里的资源包（zip 或解压后的文件夹）"),
        new(ContentKind.ShaderPacks, "shaderpacks", "光影", "管理当前版本游戏目录里的光影包（需要配合 Iris / OptiFine）"),
        new(ContentKind.Saves, "saves", "存档", "查看、导入（支持文件夹或 ZIP 压缩包直接拖入）或管理当前版本游戏目录里的世界存档"),
    ];

    public static ContentSectionInfo FromKey(string? key) =>
        All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}

public sealed partial class ContentListItemViewModel(
    ContentKind kind,
    ContentPack pack,
    bool canToggle,
    ContentMetadata? metadata = null,
    ContentOnlineMatch? onlineMatch = null,
    IModTranslationService? translations = null) : ObservableObject
{
    private readonly bool _canToggle = canToggle;
    private readonly IModTranslationService? _translations = translations;
    private bool _onlineIconFailed;
    private bool _isUpdating;

    public ContentKind Kind { get; } = kind;

    public ContentPack Pack { get; private set; } = pack;

    public ContentMetadata Metadata { get; private set; } = metadata ?? ContentMetadata.Empty;

    public ContentOnlineMatch? OnlineMatch { get; private set; } = onlineMatch;

    public ContentUpdateCheckResult? UpdateCheck { get; private set; }

    public ModDuplicateKind DuplicateKind { get; private set; }

    public bool IsObsoleteDuplicate { get; private set; }

    public bool HasDuplicateBadge => DuplicateKind != ModDuplicateKind.None;

    public bool IsEnabledConflict => DuplicateKind == ModDuplicateKind.EnabledConflict;

    public bool IsSoftDuplicate => DuplicateKind == ModDuplicateKind.MultipleVersions;

    public string DuplicateBadgeText => DuplicateKind == ModDuplicateKind.EnabledConflict
        ? "版本冲突"
        : IsObsoleteDuplicate ? "历史版本" : "多版本";

    /// <summary>
    /// 未叠加中文译名前的原始名称（Mod 清单名 / 在线标题 / 存档名 / 文件名）。
    /// </summary>
    public string OriginalDisplayName => Kind switch
    {
        ContentKind.Saves =>
            FirstNonEmpty(Metadata.Name, Pack.Name) ?? Pack.Name,
        ContentKind.ResourcePacks or ContentKind.ShaderPacks =>
            FirstNonEmpty(OnlineMatch?.Project.Title, Metadata.Name, ContentMetadata.CleanFileNameTitle(Pack.Name, Pack.IsDirectory))
            ?? Pack.DisplayName,
        _ =>
            FirstNonEmpty(Metadata.Name, OnlineMatch?.Project.Title, ContentMetadata.CleanFileNameTitle(Pack.Name, Pack.IsDirectory))
            ?? Pack.DisplayName,
    };

    private ModTranslationEntry? Translation => Kind == ContentKind.Saves
        ? null
        : _translations?.FindForLocal(Kind, Metadata.ModId, OriginalDisplayName, OnlineMatch?.Project.Slug);

    private string? ResolvedChineseName => Kind == ContentKind.Saves
        ? null
        : FirstNonEmpty(OnlineMatch?.Project.ChineseName, Translation?.ChineseName);

    /// <summary>
    /// 列表主标题：非存档且匹配到中文译名时优先展示中文译名，否则展示真实名称。
    /// 完整文件名始终在详情页里显示。
    /// </summary>
    public string DisplayName => Kind == ContentKind.Saves
        ? OriginalDisplayName
        : ModDisplay.PrimaryTitle(ResolvedChineseName, OriginalDisplayName);

    public string OriginalTitle => Kind == ContentKind.Saves
        ? ""
        : ModDisplay.SecondaryOriginalTitle(ResolvedChineseName, OriginalDisplayName);

    public bool HasOriginalTitle => !string.IsNullOrEmpty(OriginalTitle);

    public string VersionText
    {
        get
        {
            if (Kind == ContentKind.Saves)
            {
                return "";
            }

            return FormatVersion(FirstNonEmpty(Metadata.Version, OnlineMatch?.VersionNumber));
        }
    }

    public bool HasVersion => !string.IsNullOrWhiteSpace(VersionText);

    public bool HasUpdate => UpdateCheck is { Status: ContentUpdateStatus.UpdateAvailable, Candidate: not null };

    public ModVersion? UpdateCandidate => UpdateCheck?.Candidate;

    public string UpdateBadgeText =>
        UpdateCandidate is { } candidate
            ? $"可更新 → {FormatVersion(FirstNonEmpty(candidate.VersionNumber, candidate.Name))}"
            : "";

    public bool IsUpdating
    {
        get => _isUpdating;
        set
        {
            if (SetProperty(ref _isUpdating, value))
            {
                OnPropertyChanged(nameof(CanUpdateItem));
            }
        }
    }

    public bool CanUpdateItem => HasUpdate && !IsUpdating;

    public string Description
    {
        get
        {
            var raw = FirstNonEmpty(Metadata.Description, OnlineMatch?.Project.Summary);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "";
            }

            return raw.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        }
    }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public string MetaLine
    {
        get
        {
            var parts = new List<string>();
            if (HasDuplicateBadge)
            {
                parts.Add(Pack.Name);
            }

            if (Kind == ContentKind.Saves)
            {
                if (!string.IsNullOrWhiteSpace(Metadata.FormatInfo))
                {
                    parts.Add(Metadata.FormatInfo);
                }

                if (!string.IsNullOrWhiteSpace(Metadata.GameInfo))
                {
                    parts.Add(Metadata.GameInfo);
                }

                if (Metadata.DatapackCount is > 0 and var count)
                {
                    parts.Add($"{count} 个数据包");
                }

                var time = Metadata.LastPlayedAt ?? (Pack.ModifiedAt > DateTimeOffset.MinValue ? Pack.ModifiedAt : null);
                if (time is { } t)
                {
                    parts.Add(t.LocalDateTime.ToString("yyyy-MM-dd HH:mm"));
                }

                return string.Join(" · ", parts);
            }

            if (Kind == ContentKind.Mods && !string.IsNullOrWhiteSpace(Metadata.Loader))
            {
                parts.Add(Metadata.Loader);
            }
            else if (!string.IsNullOrWhiteSpace(Metadata.FormatInfo))
            {
                parts.Add(Metadata.FormatInfo);
            }

            var authorText = FirstNonEmpty(
                Metadata.Authors.Count > 0 ? string.Join(", ", Metadata.Authors.Take(2)) : null,
                OnlineMatch?.Project.Author);
            if (!string.IsNullOrWhiteSpace(authorText))
            {
                parts.Add(authorText);
            }

            parts.Add(Pack.SizeText);
            if (Pack.ModifiedAt > DateTimeOffset.MinValue)
            {
                parts.Add(Pack.ModifiedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm"));
            }

            return string.Join(" · ", parts);
        }
    }

    public bool IsEnabled => Pack.IsEnabled;

    public bool IsDisabled => Pack.IsDisabled;

    public Windows.UI.Text.TextDecorations DisplayNameDecorations =>
        IsDisabled ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None;

    public bool CanToggle => _canToggle && !Pack.IsDirectory;

    public string ToggleButtonText => Pack.IsEnabled ? "禁用" : "启用";

    public string ToggleButtonGlyph => Pack.IsEnabled ? "\uF140" : "\uE930";

    public double RowOpacity => Pack.IsDisabled ? 0.55 : 1.0;

    public bool HasLocalIcon => Metadata.HasIcon;

    public string? IconPath => Metadata.IconPath;

    public bool HasOnlineIcon => !HasLocalIcon && !_onlineIconFailed && !string.IsNullOrWhiteSpace(OnlineMatch?.Project.IconUrl);

    public string? OnlineIconUrl => OnlineMatch?.Project.IconUrl;

    public bool ShowFallbackIcon => !HasLocalIcon && !HasOnlineIcon;

    public bool ShowSaveGlyph => ShowFallbackIcon && Kind == ContentKind.Saves;

    public bool ShowInitial => ShowFallbackIcon && Kind != ContentKind.Saves;

    public string Initial => ContentMetadata.PickInitial(DisplayName);

    public bool IsMatchedOnline => OnlineMatch is not null;

    public void Update(ContentPack updated)
    {
        Pack = updated;
        NotifyAll();
    }

    public void SetMetadata(ContentMetadata metadata)
    {
        Metadata = metadata;
        NotifyAll();
    }

    public void SetSha1(string sha1)
    {
        if (string.IsNullOrWhiteSpace(sha1) || string.Equals(Metadata.Sha1, sha1, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Metadata = Metadata with { Sha1 = sha1 };
    }

    public void SetOnlineMatch(ContentOnlineMatch? match)
    {
        OnlineMatch = match;
        _onlineIconFailed = false;
        NotifyAll();
    }

    public void SetUpdateCheck(ContentUpdateCheckResult? result)
    {
        UpdateCheck = result;
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(UpdateCandidate));
        OnPropertyChanged(nameof(UpdateBadgeText));
        OnPropertyChanged(nameof(CanUpdateItem));
    }

    public void SetDuplicateState(ModDuplicateKind kind, bool isObsolete)
    {
        if (DuplicateKind == kind && IsObsoleteDuplicate == isObsolete)
        {
            return;
        }

        DuplicateKind = kind;
        IsObsoleteDuplicate = isObsolete;
        OnPropertyChanged(nameof(DuplicateKind));
        OnPropertyChanged(nameof(IsObsoleteDuplicate));
        OnPropertyChanged(nameof(HasDuplicateBadge));
        OnPropertyChanged(nameof(IsEnabledConflict));
        OnPropertyChanged(nameof(IsSoftDuplicate));
        OnPropertyChanged(nameof(DuplicateBadgeText));
        OnPropertyChanged(nameof(MetaLine));
    }

    public void ApplyUpdated(ContentUpdateApplyResult result)
    {
        Pack = result.Pack;
        Metadata = result.Metadata;
        OnlineMatch = result.OnlineMatch;
        _onlineIconFailed = false;
        UpdateCheck = new ContentUpdateCheckResult(ContentUpdateStatus.UpToDate);
        NotifyAll();
    }

    public void MarkOnlineIconFailed()
    {
        if (_onlineIconFailed)
        {
            return;
        }

        _onlineIconFailed = true;
        OnPropertyChanged(nameof(HasOnlineIcon));
        OnPropertyChanged(nameof(ShowFallbackIcon));
        OnPropertyChanged(nameof(ShowSaveGlyph));
        OnPropertyChanged(nameof(ShowInitial));
    }

    public bool MatchesQuery(string query) =>
        DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
        || OriginalDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (ResolvedChineseName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (Translation?.Aliases.Any(a => a.Contains(query, StringComparison.OrdinalIgnoreCase)) ?? false)
        || Pack.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Pack.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (Metadata.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (Metadata.ModId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (Metadata.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || Metadata.Authors.Any(a => a.Contains(query, StringComparison.OrdinalIgnoreCase))
        || (OnlineMatch?.Project.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (OnlineMatch?.Project.Slug?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(OriginalDisplayName));
        OnPropertyChanged(nameof(OriginalTitle));
        OnPropertyChanged(nameof(HasOriginalTitle));
        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(HasVersion));
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(UpdateCandidate));
        OnPropertyChanged(nameof(UpdateBadgeText));
        OnPropertyChanged(nameof(CanUpdateItem));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(MetaLine));
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(IsDisabled));
        OnPropertyChanged(nameof(DisplayNameDecorations));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(ToggleButtonText));
        OnPropertyChanged(nameof(ToggleButtonGlyph));
        OnPropertyChanged(nameof(RowOpacity));
        OnPropertyChanged(nameof(HasLocalIcon));
        OnPropertyChanged(nameof(IconPath));
        OnPropertyChanged(nameof(HasOnlineIcon));
        OnPropertyChanged(nameof(OnlineIconUrl));
        OnPropertyChanged(nameof(ShowFallbackIcon));
        OnPropertyChanged(nameof(ShowSaveGlyph));
        OnPropertyChanged(nameof(ShowInitial));
        OnPropertyChanged(nameof(Initial));
        OnPropertyChanged(nameof(IsMatchedOnline));
    }

    private static string FormatVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        var trimmed = raw.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V') || trimmed.StartsWith("mc", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"v{trimmed}";
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }
}

/// <summary>
/// 外部资源管理页视图模型：
/// 与「版本」平级，读写当前「已激活版本」实际游戏目录下的 mods / resourcepacks / shaderpacks / saves。
/// 顶部支持直接切换激活版本，与主页及版本列表同步；列表先读取本地元数据展示真实名称与图标，
/// 再在后台静默通过 Modrinth SHA-1 补全信息，并支持严格匹配当前 MC 版本与 ModLoader 的更新检查与一键更新。
/// </summary>
public sealed partial class ContentViewModel : ViewModelBase
{
    private readonly IContentManager _content;
    private readonly IContentMetadataReader _metadataReader;
    private readonly IContentOnlineLookupService _onlineLookup;
    private readonly IContentUpdateService _updates;
    private readonly IModTranslationService _translations;
    private readonly IVersionRepository _versions;
    private readonly IMinecraftFolderService _folders;
    private readonly MinecraftPaths _paths;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly ILogger<ContentViewModel> _logger;

    private readonly List<ContentListItemViewModel> _allItems = [];
    private readonly List<ContentListItemViewModel> _selectedItems = [];
    private CancellationTokenSource? _enrichCts;
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _watcherDebounceCts;
    private string? _watchedDirectory;
    private int _suppressWatcherCount;
    private long _suppressWatcherUntilTicks;
    private int _loadGeneration;
    private int _totalCount;
    private int _enabledCount;
    private int _disabledCount;
    private int _updatableCount;
    private int _duplicateCount;
    private int _enabledConflictGroupCount;
    private int _backupCount;
    private long _backupTotalBytes;
    private bool _hasCheckedUpdates;
    private bool _suppressVersionChange;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SectionTitle))]
    [NotifyPropertyChangedFor(nameof(SectionDescription))]
    [NotifyPropertyChangedFor(nameof(SearchPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ContentDirectory))]
    [NotifyPropertyChangedFor(nameof(CanImportFiles))]
    [NotifyPropertyChangedFor(nameof(ImportFilesButtonText))]
    [NotifyPropertyChangedFor(nameof(DropOverlayTitle))]
    [NotifyPropertyChangedFor(nameof(DropOverlayHint))]
    [NotifyPropertyChangedFor(nameof(CanImportFolder))]
    [NotifyPropertyChangedFor(nameof(CanToggleEnabled))]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    [NotifyPropertyChangedFor(nameof(CheckUpdatesTooltip))]
    [NotifyPropertyChangedFor(nameof(CanEnableSelected))]
    [NotifyPropertyChangedFor(nameof(CanDisableSelected))]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    private ContentSectionInfo _section = ContentSectionInfo.All[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveVersion))]
    [NotifyPropertyChangedFor(nameof(IsolationBadgeText))]
    [NotifyPropertyChangedFor(nameof(ShowSharedContentNotice))]
    [NotifyPropertyChangedFor(nameof(ContentDirectory))]
    [NotifyPropertyChangedFor(nameof(CanImportFiles))]
    [NotifyPropertyChangedFor(nameof(ImportFilesButtonText))]
    [NotifyPropertyChangedFor(nameof(DropOverlayTitle))]
    [NotifyPropertyChangedFor(nameof(DropOverlayHint))]
    [NotifyPropertyChangedFor(nameof(CanImportFolder))]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    [NotifyPropertyChangedFor(nameof(CheckUpdatesTooltip))]
    [NotifyPropertyChangedFor(nameof(CanEnableSelected))]
    [NotifyPropertyChangedFor(nameof(CanDisableSelected))]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    private GameVersion? _activeVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    private ContentStatusFilter _statusFilter = ContentStatusFilter.All;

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

    [ObservableProperty]
    private bool _isEnriching;

    [ObservableProperty]
    private string _enrichHint = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    [NotifyPropertyChangedFor(nameof(CanChangeUpdateScope))]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    [NotifyPropertyChangedFor(nameof(CanChangeUpdateScope))]
    private bool _isUpdatingAny;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckUpdatesTooltip))]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    private bool _onlyUpdateEnabled = true;

    public ContentViewModel(
        IContentManager content,
        IContentMetadataReader metadataReader,
        IContentOnlineLookupService onlineLookup,
        IContentUpdateService updates,
        IModTranslationService translations,
        IVersionRepository versions,
        IMinecraftFolderService folders,
        MinecraftPaths paths,
        ISettingsService settings,
        IDialogService dialogs,
        ILogger<ContentViewModel> logger)
    {
        _content = content;
        _metadataReader = metadataReader;
        _onlineLookup = onlineLookup;
        _updates = updates;
        _translations = translations;
        _versions = versions;
        _folders = folders;
        _paths = paths;
        _settings = settings;
        _dialogs = dialogs;
        _logger = logger;
    }

    public ObservableCollection<GameVersion> Versions { get; } = new();

    public ObservableCollection<ContentListItemViewModel> Items { get; } = new();

    public string SectionTitle => Section.Title;

    public string SectionDescription => Section.Description;

    public string SearchPlaceholder => Section.Kind switch
    {
        ContentKind.Saves => "筛选存档名称或文件夹名…",
        ContentKind.Mods => "筛选名称、作者、Mod ID 或文件名…",
        _ => "筛选名称、描述或文件名…",
    };

    public bool HasActiveVersion => ActiveVersion is not null;

    public string IsolationBadgeText => ActiveVersion is null
        ? ""
        : ActiveVersion.VersionIsolation ? "已隔离" : "共享目录";

    public bool ShowSharedContentNotice => ActiveVersion is { VersionIsolation: false };

    public bool CanImportFiles => HasActiveVersion;

    public string ImportFilesButtonText => Section.Kind == ContentKind.Saves ? "导入 ZIP…" : "导入文件…";

    public string DropOverlayTitle => Section.Kind switch
    {
        ContentKind.Saves => "松开以导入存档",
        ContentKind.ResourcePacks => "松开以导入资源包",
        ContentKind.ShaderPacks => "松开以导入光影包",
        _ => "松开以导入模组",
    };

    public string DropOverlayHint => Section.Kind switch
    {
        ContentKind.Saves => "支持包含 level.dat 的 .zip 压缩包或世界文件夹",
        ContentKind.ResourcePacks => "支持 .zip 压缩包或解压后的文件夹",
        ContentKind.ShaderPacks => "支持 .zip 压缩包或解压后的文件夹",
        _ => "支持 .jar / .zip 模组文件",
    };

    public bool CanImportFolder => HasActiveVersion
                                   && Section.Kind is ContentKind.ResourcePacks or ContentKind.ShaderPacks or ContentKind.Saves;

    public bool CanToggleEnabled => Section.Kind is ContentKind.Mods or ContentKind.ResourcePacks or ContentKind.ShaderPacks;

    public bool CanCheckUpdates => CanToggleEnabled
                                   && HasActiveVersion
                                   && !IsCheckingUpdates
                                   && !IsUpdatingAny
                                   && _allItems.Any(i => !i.Pack.IsDirectory);

    public bool CanChangeUpdateScope => !IsCheckingUpdates && !IsUpdatingAny;

    public string TargetEnvironmentLabel => ActiveVersion is { } v
        ? ContentUpdateService.FormatEnvironment(v.MinecraftVersion, Section.Kind == ContentKind.Mods ? v.Loader : null)
        : "";

    public string CheckUpdatesTooltip => ActiveVersion is null
        ? "请先选择目标版本"
        : OnlyUpdateEnabled
            ? $"按当前版本匹配检查更新（仅已启用项）：{TargetEnvironmentLabel}"
            : $"按当前版本匹配检查更新（包含已禁用项）：{TargetEnvironmentLabel}";

    public string AllFilterText => $"全部 ({_totalCount})";

    public string EnabledFilterText => $"已启用 ({_enabledCount})";

    public string DisabledFilterText => $"已禁用 ({_disabledCount})";

    public string UpdatableFilterText => $"可更新 ({_updatableCount})";

    public string DuplicatesFilterText => $"重复 ({_duplicateCount})";

    public bool HasDuplicateItems => _duplicateCount > 0;

    public bool HasEnabledDuplicateConflicts => _enabledConflictGroupCount > 0;

    public string DuplicateConflictWarningText =>
        $"检测到 {_enabledConflictGroupCount} 个模组存在多个已启用版本，启动游戏可能会崩溃。";

    public bool HasBackups => _backupCount > 0;

    public string BackupButtonText =>
        $"清理备份 ({_backupCount} · {ContentPack.FormatSize(_backupTotalBytes)})";

    public bool HasAvailableUpdates => _updatableCount > 0;

    public string UpdateAllButtonText => $"全部更新 ({_updatableCount})";

    public int SelectedCount => _selectedItems.Count;

    public bool HasSelection => _selectedItems.Count > 0;

    public bool CanEnableSelected => CanToggleEnabled && HasActiveVersion && _selectedItems.Any(i => i.CanToggle && i.IsDisabled);

    public bool CanDisableSelected => CanToggleEnabled && HasActiveVersion && _selectedItems.Any(i => i.CanToggle && i.IsEnabled);

    public int SelectedEnableCount => _selectedItems.Count(i => i.CanToggle && i.IsDisabled);

    public int SelectedDisableCount => _selectedItems.Count(i => i.CanToggle && i.IsEnabled);

    public int SelectedUpdatableCount => _selectedItems.Count(i => i.HasUpdate && i.OnlineMatch is not null && i.UpdateCandidate is not null);

    public bool CanUpdateSelected => !IsUpdatingAny && !IsCheckingUpdates && SelectedUpdatableCount > 0;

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

            if (CanToggleEnabled && StatusFilter == ContentStatusFilter.Updatable)
            {
                if (!_hasCheckedUpdates)
                {
                    return OnlyUpdateEnabled
                        ? $"还没有检查更新。点上方「检查更新」即可按 {TargetEnvironmentLabel} 匹配已启用项的兼容新版本。"
                        : $"还没有检查更新。点上方「检查更新」即可按 {TargetEnvironmentLabel} 匹配兼容的新版本。";
                }

                if (OnlyUpdateEnabled && _allItems.Any(i => i.HasUpdate && i.IsDisabled))
                {
                    return $"当前没有适配 {TargetEnvironmentLabel} 的已启用可更新资源（取消勾选「仅更新已启用」可查看已禁用项的更新）。";
                }

                return OnlyUpdateEnabled
                    ? $"当前没有适配 {TargetEnvironmentLabel} 的已启用可更新资源。"
                    : $"当前没有适配 {TargetEnvironmentLabel} 的可更新资源。";
            }

            if (CanToggleEnabled && StatusFilter == ContentStatusFilter.Duplicates)
            {
                return "当前没有检测到多版本重复内容。";
            }

            if (_allItems.Count > 0 && CanToggleEnabled && StatusFilter != ContentStatusFilter.All)
            {
                return "当前筛选条件下没有内容。";
            }

            return Section.Kind switch
            {
                ContentKind.Mods => "mods 文件夹还是空的，点上方「导入文件」或去「下载 → Mod」安装。",
                ContentKind.Saves => "saves 文件夹还是空的，进游戏创建世界，点上方「导入 ZIP / 导入文件夹」，或直接拖入存档 ZIP。",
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

        StatusFilter = ContentStatusFilter.All;
        await InitializeAsync();
    }

    public ContentDetailRequest BuildDetailRequest(ContentListItemViewModel item) =>
        new(Section, ActiveVersion, EffectiveGameDirectory, item.Pack, item.Metadata, item.OnlineMatch, item.UpdateCheck);

    public void CancelBackgroundWork(bool stopWatcher = false)
    {
        _enrichCts?.Cancel();
        _enrichCts?.Dispose();
        _enrichCts = null;
        IsEnriching = false;
        EnrichHint = "";

        if (stopWatcher)
        {
            StopWatcher();
        }
    }

    private void EnsureWatcher()
    {
        var dir = ContentDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            StopWatcher();
            return;
        }

        if (_watcher is not null && string.Equals(_watchedDirectory, dir, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        StopWatcher();

        try
        {
            var watcher = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            watcher.Created += OnDirectoryEntryChanged;
            watcher.Deleted += OnDirectoryEntryChanged;
            watcher.Renamed += OnDirectoryEntryChanged;
            watcher.Changed += OnDirectoryEntryChanged;
            _watcher = watcher;
            _watchedDirectory = dir;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "监听目录变动失败: {Dir}", dir);
        }
    }

    private void StopWatcher()
    {
        _watcherDebounceCts?.Cancel();
        _watcherDebounceCts?.Dispose();
        _watcherDebounceCts = null;

        if (_watcher is { } watcher)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnDirectoryEntryChanged;
            watcher.Deleted -= OnDirectoryEntryChanged;
            watcher.Renamed -= OnDirectoryEntryChanged;
            watcher.Changed -= OnDirectoryEntryChanged;
            watcher.Dispose();
            _watcher = null;
        }

        _watchedDirectory = null;
    }

    private void OnDirectoryEntryChanged(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _suppressWatcherCount) > 0
            || Environment.TickCount64 < Volatile.Read(ref _suppressWatcherUntilTicks)
            || IsCheckingUpdates
            || IsUpdatingAny)
        {
            return;
        }

        if (IsTransientTempFile(e.Name))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _watcherDebounceCts, cts);
        previous?.Cancel();
        previous?.Dispose();

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
            {
                if (!token.IsCancellationRequested
                    && Volatile.Read(ref _suppressWatcherCount) == 0
                    && Environment.TickCount64 >= Volatile.Read(ref _suppressWatcherUntilTicks)
                    && !IsCheckingUpdates
                    && !IsUpdatingAny)
                {
                    ReloadPacks();
                }
            });
        }, token);
    }

    private static bool IsTransientTempFile(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (name.EndsWith(".updating", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".conflict", StringComparison.OrdinalIgnoreCase));

    private IDisposable SuppressFileWatcher()
    {
        Interlocked.Increment(ref _suppressWatcherCount);
        return new WatcherSuppressionScope(this);
    }

    private sealed class WatcherSuppressionScope(ContentViewModel owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Volatile.Write(ref owner._suppressWatcherUntilTicks, Environment.TickCount64 + 600);
                Interlocked.Decrement(ref owner._suppressWatcherCount);
            }
        }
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

    partial void OnStatusFilterChanged(ContentStatusFilter value) => ApplyFilter();

    partial void OnOnlyUpdateEnabledChanged(bool value)
    {
        RefreshSummaryCounts();
        if (StatusFilter == ContentStatusFilter.Updatable)
        {
            ApplyFilter();
        }

        if (!value
            && _hasCheckedUpdates
            && !IsCheckingUpdates
            && _allItems.Any(i => !i.Pack.IsDirectory && i.IsDisabled && i.UpdateCheck is null))
        {
            StatusMessage = "已包含已禁用项；之前跳过的已禁用项可点击「检查更新」进行检查。";
        }
    }

    public void UpdateSelection(IReadOnlyList<ContentListItemViewModel> selected)
    {
        _selectedItems.Clear();
        _selectedItems.AddRange(selected);
        NotifySelectionChanged();
    }

    /// <summary>刷新当前激活版本的该类内容列表。</summary>
    [RelayCommand]
    private void Load() => ReloadPacks();

    private void ReloadPacks()
    {
        CancelBackgroundWork();
        var generation = ++_loadGeneration;
        _allItems.Clear();
        _hasCheckedUpdates = false;
        ErrorMessage = null;

        if (ActiveVersion is null)
        {
            StopWatcher();
            RefreshSummaryCounts();
            ApplyFilter();
            return;
        }

        var kind = Section.Kind;
        var canToggle = CanToggleEnabled;

        try
        {
            var packs = _content.List(kind, EffectiveGameDirectory);
            foreach (var pack in packs)
            {
                _allItems.Add(new ContentListItemViewModel(kind, pack, canToggle, translations: _translations));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取 {Kind} 目录失败", kind);
            ErrorMessage = $"读取 {ContentFolders.GetFolderName(kind)} 失败：{ex.Message}";
        }

        EnsureWatcher();
        RefreshBackupSummary();
        RefreshDuplicateStates();
        RefreshSummaryCounts();
        ApplyFilter();

        if (_allItems.Count > 0)
        {
            _enrichCts = new CancellationTokenSource();
            _ = EnrichItemsAsync(generation, kind, _allItems.ToList(), _enrichCts.Token);
        }
    }

    private async Task EnrichItemsAsync(
        int generation,
        ContentKind kind,
        List<ContentListItemViewModel> snapshot,
        CancellationToken ct)
    {
        try
        {
            IsEnriching = true;
            EnrichHint = "正在读取本地信息…";

            var localResults = await Task.Run(() =>
            {
                var results = new (ContentListItemViewModel Item, ContentMetadata Metadata)[snapshot.Count];
                Parallel.For(
                    0,
                    snapshot.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                    i =>
                    {
                        var item = snapshot[i];
                        var metadata = _metadataReader.Read(kind, item.Pack, computeHash: false);
                        results[i] = (item, metadata);
                    });
                return results;
            }, ct);

            if (generation != _loadGeneration || ct.IsCancellationRequested)
            {
                return;
            }

            foreach (var (item, metadata) in localResults)
            {
                item.SetMetadata(metadata);
            }

            RefreshDuplicateStates();
            SortAllItems();
            if (_selectedItems.Count == 0)
            {
                ApplyFilter();
            }

            if (kind == ContentKind.Saves)
            {
                return;
            }

            var fileItems = snapshot.Where(i => !i.Pack.IsDirectory).ToList();
            if (fileItems.Count == 0)
            {
                return;
            }

            EnrichHint = "正在匹配在线信息…";
            await EnsureOnlineMatchesAsync(generation, fileItems, forceRefresh: false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "补充内容元数据时出错");
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsEnriching = false;
                EnrichHint = "";
                OnPropertyChanged(nameof(CanCheckUpdates));
            }
        }
    }

    private async Task EnsureOnlineMatchesAsync(
        int generation,
        IReadOnlyList<ContentListItemViewModel> fileItems,
        bool forceRefresh,
        CancellationToken ct)
    {
        var hashed = await Task.Run(() =>
        {
            var list = new List<(ContentListItemViewModel Item, string Sha1)>(fileItems.Count);
            foreach (var item in fileItems)
            {
                ct.ThrowIfCancellationRequested();
                var sha1 = !string.IsNullOrWhiteSpace(item.Metadata.Sha1)
                    ? item.Metadata.Sha1
                    : _metadataReader.ComputeSha1(item.Pack);
                if (!string.IsNullOrWhiteSpace(sha1))
                {
                    list.Add((item, sha1));
                }
            }

            return list;
        }, ct);

        if (generation != _loadGeneration || ct.IsCancellationRequested || hashed.Count == 0)
        {
            return;
        }

        foreach (var (item, sha1) in hashed)
        {
            item.SetSha1(sha1);
        }

        var hashesToLookup = forceRefresh
            ? hashed.Select(h => h.Sha1).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : hashed.Where(h => h.Item.OnlineMatch is null).Select(h => h.Sha1).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (hashesToLookup.Count == 0)
        {
            return;
        }

        var matches = await _onlineLookup.LookupBySha1Async(hashesToLookup, forceRefresh: forceRefresh, ct);
        if (generation != _loadGeneration || ct.IsCancellationRequested || matches.Count == 0)
        {
            return;
        }

        var titleChanged = false;
        foreach (var (item, sha1) in hashed)
        {
            if (matches.TryGetValue(sha1, out var match))
            {
                var oldName = item.DisplayName;
                item.SetOnlineMatch(match);
                if (!string.Equals(oldName, item.DisplayName, StringComparison.Ordinal))
                {
                    titleChanged = true;
                }
            }
        }

        if (titleChanged)
        {
            RefreshDuplicateStates();
            SortAllItems();
            if (_selectedItems.Count == 0)
            {
                ApplyFilter();
            }
        }
        else
        {
            RefreshDuplicateStates();
        }
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (ActiveVersion is not { } targetVersion || !CanToggleEnabled || IsCheckingUpdates || IsUpdatingAny)
        {
            return;
        }

        var kind = Section.Kind;
        if (kind == ContentKind.Mods && targetVersion.Loader == ModLoader.Vanilla)
        {
            ErrorMessage = "当前版本是原版（未安装 ModLoader），不会自动匹配 Mod 更新。";
            return;
        }

        var allFileItems = _allItems.Where(i => !i.Pack.IsDirectory).ToList();
        if (allFileItems.Count == 0)
        {
            return;
        }

        var onlyEnabled = OnlyUpdateEnabled;
        var fileItems = allFileItems
            .Where(i => ContentUpdateService.ShouldIncludeInUpdate(i.Pack, onlyEnabled))
            .ToList();
        var skippedDisabledCount = allFileItems.Count - fileItems.Count;

        if (fileItems.Count == 0)
        {
            _hasCheckedUpdates = true;
            RefreshSummaryCounts();
            if (StatusFilter == ContentStatusFilter.Updatable)
            {
                ApplyFilter();
            }

            StatusMessage = onlyEnabled && skippedDisabledCount > 0
                ? $"当前没有已启用的可检查项（已跳过 {skippedDisabledCount} 个已禁用项，取消勾选「仅更新已启用」可包含已禁用项）。"
                : "当前没有可检查更新的条目。";
            return;
        }

        var generation = _loadGeneration;
        var envLabel = ContentUpdateService.FormatEnvironment(
            targetVersion.MinecraftVersion,
            kind == ContentKind.Mods ? targetVersion.Loader : null);

        try
        {
            IsCheckingUpdates = true;
            ErrorMessage = null;
            StatusMessage = null;
            EnrichHint = $"正在按 {envLabel} 匹配更新…";
            IsEnriching = true;

            using var cts = new CancellationTokenSource();
            await EnsureOnlineMatchesAsync(generation, fileItems, forceRefresh: false, cts.Token);
            if (generation != _loadGeneration)
            {
                return;
            }

            var matched = fileItems.Where(i => i.OnlineMatch is not null).ToList();
            var unmatchedCount = fileItems.Count - matched.Count;

            if (matched.Count == 0)
            {
                _hasCheckedUpdates = true;
                foreach (var item in fileItems)
                {
                    item.SetUpdateCheck(new ContentUpdateCheckResult(ContentUpdateStatus.NotMatched));
                }

                RefreshSummaryCounts();
                if (StatusFilter == ContentStatusFilter.Updatable)
                {
                    ApplyFilter();
                }

                StatusMessage = skippedDisabledCount > 0
                    ? $"没有匹配到可用于自动更新的在线项目（已跳过 {skippedDisabledCount} 个已禁用项，可在各资源详情页中手动搜索）。"
                    : "没有匹配到可用于自动更新的在线项目（可在各资源详情页中手动搜索）。";
                return;
            }

            // 同一 Mod 存在多版本时，仅用最新代表项检查一次更新，避免旧副本误标为“可更新”
            var duplicateGroups = ModIdentityMatcher.GroupDuplicates(
                matched,
                i => i.Pack,
                i => i.Metadata,
                i => i.OnlineMatch);
            var siblingToRepresentative = new Dictionary<ContentListItemViewModel, ContentListItemViewModel>();
            var checkTargets = new List<ContentListItemViewModel>();

            foreach (var group in duplicateGroups)
            {
                var rep = group.Items
                    .Where(i => i.IsEnabled)
                    .OrderByDescending(i => i.OnlineMatch?.PublishedAt ?? DateTimeOffset.MinValue)
                    .FirstOrDefault() ?? group.NewestItem;
                foreach (var member in group.Items)
                {
                    if (!ReferenceEquals(member, rep))
                    {
                        siblingToRepresentative[member] = rep;
                    }
                }
            }

            foreach (var item in matched)
            {
                if (!siblingToRepresentative.ContainsKey(item))
                {
                    checkTargets.Add(item);
                }
            }

            using var throttle = new SemaphoreSlim(4);
            var tasks = checkTargets.Select(async item =>
            {
                await throttle.WaitAsync(cts.Token);
                try
                {
                    var result = await _updates.CheckUpdateAsync(
                        kind,
                        targetVersion,
                        item.Pack,
                        item.Metadata,
                        item.OnlineMatch,
                        cts.Token);
                    return (item, result);
                }
                finally
                {
                    throttle.Release();
                }
            }).ToList();

            var results = await Task.WhenAll(tasks);
            if (generation != _loadGeneration)
            {
                return;
            }

            var availableCount = 0;
            var upToDateCount = 0;
            var noCompatibleCount = 0;
            var errorCount = 0;

            foreach (var (item, result) in results)
            {
                item.SetUpdateCheck(result);
                switch (result.Status)
                {
                    case ContentUpdateStatus.UpdateAvailable:
                        availableCount++;
                        break;
                    case ContentUpdateStatus.UpToDate:
                        upToDateCount++;
                        break;
                    case ContentUpdateStatus.NoCompatibleVersion:
                        noCompatibleCount++;
                        break;
                    case ContentUpdateStatus.Error:
                        errorCount++;
                        break;
                }
            }

            foreach (var (member, rep) in siblingToRepresentative)
            {
                member.SetUpdateCheck(new ContentUpdateCheckResult(
                    ContentUpdateStatus.UpToDate,
                    Message: rep.HasUpdate
                        ? "请更新同模组的最新版本（旧版将自动备份为 .bak）。"
                        : "目录中已存在更新版本。"));
            }

            foreach (var item in fileItems.Where(i => i.OnlineMatch is null))
            {
                item.SetUpdateCheck(new ContentUpdateCheckResult(ContentUpdateStatus.NotMatched));
            }

            _hasCheckedUpdates = true;
            RefreshSummaryCounts();
            if (StatusFilter == ContentStatusFilter.Updatable)
            {
                ApplyFilter();
            }

            var summaryParts = new List<string>();
            if (availableCount > 0)
            {
                summaryParts.Add($"发现 {availableCount} 个可更新项");
            }
            else
            {
                summaryParts.Add("未发现新版本");
            }

            if (upToDateCount > 0)
            {
                summaryParts.Add($"{upToDateCount} 个已是最新");
            }

            if (noCompatibleCount > 0)
            {
                summaryParts.Add($"{noCompatibleCount} 个无匹配版本");
            }

            if (unmatchedCount > 0)
            {
                summaryParts.Add($"{unmatchedCount} 个未在线匹配");
            }

            if (errorCount > 0)
            {
                summaryParts.Add($"{errorCount} 个检查失败");
            }

            if (skippedDisabledCount > 0)
            {
                summaryParts.Add($"已跳过 {skippedDisabledCount} 个已禁用项");
            }

            StatusMessage = $"已按 {envLabel} 检查：{string.Join("，", summaryParts)}。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "检查内容更新失败");
            ErrorMessage = "检查更新失败：" + ex.Message;
        }
        finally
        {
            IsCheckingUpdates = false;
            IsEnriching = false;
            EnrichHint = "";
            OnPropertyChanged(nameof(EmptyHint));
        }
    }

    [RelayCommand]
    private async Task UpdateItemAsync(ContentListItemViewModel? item)
    {
        if (ActiveVersion is null || item is null || !item.CanUpdateItem || item.OnlineMatch is not { } match || item.UpdateCandidate is not { } candidate)
        {
            return;
        }

        try
        {
            using var _ = SuppressFileWatcher();
            IsUpdatingAny = true;
            item.IsUpdating = true;
            ErrorMessage = null;

            var siblings = FindSameIdentitySiblings(item);
            var extraPacks = siblings.Select(s => s.Pack).ToList();

            var result = await _updates.ApplyUpdateAsync(
                Section.Kind,
                EffectiveGameDirectory,
                item.Pack,
                match,
                candidate,
                extraPacks,
                ActiveVersion);

            item.ApplyUpdated(result);
            foreach (var sibling in siblings)
            {
                _allItems.Remove(sibling);
                Items.Remove(sibling);
                _selectedItems.Remove(sibling);
            }

            RefreshDuplicateStates();
            RefreshBackupSummary();
            RefreshSummaryCounts();

            if (StatusFilter == ContentStatusFilter.Updatable)
            {
                Items.Remove(item);
                _selectedItems.Remove(item);
                HasItems = Items.Count > 0;
                NotifySelectionChanged();
            }

            StatusMessage = $"已将 {item.DisplayName} 更新至 {result.OnlineMatch.VersionNumber ?? candidate.Name}（旧版已备份为 .bak）。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "更新内容失败: {Path}", item.Pack.FullPath);
            ErrorMessage = $"更新 {item.DisplayName} 失败：{ex.Message}";
        }
        finally
        {
            item.IsUpdating = false;
            IsUpdatingAny = false;
        }
    }

    [RelayCommand]
    private async Task UpdateAllAsync()
    {
        if (ActiveVersion is null || IsUpdatingAny || IsCheckingUpdates)
        {
            return;
        }

        var targets = _allItems
            .Where(i => i.HasUpdate
                        && ContentUpdateService.ShouldIncludeInUpdate(i.Pack, OnlyUpdateEnabled)
                        && i.OnlineMatch is not null
                        && i.UpdateCandidate is not null)
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var skippedDisabledUpdatable = OnlyUpdateEnabled
            ? _allItems.Count(i => i.HasUpdate && i.IsDisabled)
            : 0;
        var scopePrefix = OnlyUpdateEnabled ? "已启用" : "";
        await UpdateTargetsAsync(targets, "确认批量更新", "全部更新", scopePrefix, skippedDisabledUpdatable);
    }

    [RelayCommand]
    private async Task UpdateSelectedAsync()
    {
        if (ActiveVersion is null || IsUpdatingAny || IsCheckingUpdates)
        {
            return;
        }

        var targets = _selectedItems
            .Where(i => i.HasUpdate && i.OnlineMatch is not null && i.UpdateCandidate is not null)
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        await UpdateTargetsAsync(targets, "确认更新所选", "更新所选", "所选", skippedDisabledUpdatable: 0);
    }

    private async Task UpdateTargetsAsync(
        List<ContentListItemViewModel> targets,
        string confirmTitle,
        string confirmPrimaryText,
        string scopePrefix,
        int skippedDisabledUpdatable)
    {
        var previewLines = targets.Take(8)
            .Select(i => $"• {i.DisplayName} → {i.UpdateCandidate!.VersionNumber}")
            .ToList();
        if (targets.Count > 8)
        {
            previewLines.Add($"• 另有 {targets.Count - 8} 项…");
        }

        var body = $"将以下 {targets.Count} 个{scopePrefix}资源更新至适配 {TargetEnvironmentLabel} 的版本：\n{string.Join("\n", previewLines)}";
        if (skippedDisabledUpdatable > 0)
        {
            body += $"\n\n（已按「仅更新已启用」跳过 {skippedDisabledUpdatable} 个已禁用项）";
        }

        if (!await _dialogs.ShowConfirmAsync(confirmTitle, body, confirmPrimaryText, "取消"))
        {
            return;
        }

        IsUpdatingAny = true;
        ErrorMessage = null;
        var updated = 0;
        var errors = new List<string>();
        var gameDirectory = EffectiveGameDirectory;

        try
        {
            using var _ = SuppressFileWatcher();
            var concurrency = Math.Clamp(_settings.Current.DownloadThreads, 1, 8);
            using var throttle = new SemaphoreSlim(concurrency);

            var tasks = targets.Select(async item =>
            {
                if (item.OnlineMatch is not { } match || item.UpdateCandidate is not { } candidate)
                {
                    return;
                }

                await throttle.WaitAsync();
                item.IsUpdating = true;
                StatusMessage = $"正在更新 ({updated + errors.Count + 1}/{targets.Count})：{item.DisplayName}…";

                try
                {
                    var siblings = FindSameIdentitySiblings(item);
                    var extraPacks = siblings.Select(s => s.Pack).ToList();
                    var result = await _updates.ApplyUpdateAsync(
                        Section.Kind, gameDirectory, item.Pack, match, candidate, extraPacks, ActiveVersion);
                    item.ApplyUpdated(result);
                    foreach (var sibling in siblings)
                    {
                        _allItems.Remove(sibling);
                        Items.Remove(sibling);
                        _selectedItems.Remove(sibling);
                    }

                    updated++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "批量更新失败: {Path}", item.Pack.FullPath);
                    errors.Add($"{item.DisplayName}：{ex.Message}");
                }
                finally
                {
                    item.IsUpdating = false;
                    throttle.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);
        }
        finally
        {
            IsUpdatingAny = false;
        }

        RefreshDuplicateStates();
        RefreshBackupSummary();
        RefreshSummaryCounts();
        if (StatusFilter == ContentStatusFilter.Updatable)
        {
            ApplyFilter();
        }

        if (updated > 0)
        {
            StatusMessage = $"已按 {TargetEnvironmentLabel} 更新 {updated} 项（旧版已备份为 .bak）。";
        }
        else
        {
            StatusMessage = null;
        }

        if (errors.Count > 0)
        {
            var preview = string.Join("\n", errors.Take(3));
            ErrorMessage = errors.Count > 3
                ? $"{preview}\n另有 {errors.Count - 3} 项失败。"
                : preview;
        }
    }

    private void SortAllItems()
    {
        _allItems.Sort((a, b) =>
        {
            var byName = StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
            return byName != 0
                ? byName
                : StringComparer.CurrentCultureIgnoreCase.Compare(a.Pack.Name, b.Pack.Name);
        });
    }

    private void RefreshSummaryCounts()
    {
        _totalCount = _allItems.Count;
        _enabledCount = _allItems.Count(i => i.IsEnabled);
        _disabledCount = _allItems.Count(i => i.IsDisabled);
        _updatableCount = _allItems.Count(i => i.HasUpdate && ContentUpdateService.ShouldIncludeInUpdate(i.Pack, OnlyUpdateEnabled));

        OnPropertyChanged(nameof(AllFilterText));
        OnPropertyChanged(nameof(EnabledFilterText));
        OnPropertyChanged(nameof(DisabledFilterText));
        OnPropertyChanged(nameof(UpdatableFilterText));
        OnPropertyChanged(nameof(HasAvailableUpdates));
        OnPropertyChanged(nameof(UpdateAllButtonText));
        OnPropertyChanged(nameof(CanCheckUpdates));
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanEnableSelected));
        OnPropertyChanged(nameof(CanDisableSelected));
        OnPropertyChanged(nameof(SelectedEnableCount));
        OnPropertyChanged(nameof(SelectedDisableCount));
        OnPropertyChanged(nameof(SelectedUpdatableCount));
        OnPropertyChanged(nameof(CanUpdateSelected));
    }

    private void ApplyFilter()
    {
        Items.Clear();
        _selectedItems.Clear();
        NotifySelectionChanged();

        var query = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        var canToggle = CanToggleEnabled;

        foreach (var item in _allItems)
        {
            if (canToggle)
            {
                if (StatusFilter == ContentStatusFilter.Enabled && !item.IsEnabled)
                {
                    continue;
                }

                if (StatusFilter == ContentStatusFilter.Disabled && !item.IsDisabled)
                {
                    continue;
                }

                if (StatusFilter == ContentStatusFilter.Updatable
                    && (!item.HasUpdate || !ContentUpdateService.ShouldIncludeInUpdate(item.Pack, OnlyUpdateEnabled)))
                {
                    continue;
                }

                if (StatusFilter == ContentStatusFilter.Duplicates && !item.HasDuplicateBadge)
                {
                    continue;
                }
            }

            if (query is not null && !item.MatchesQuery(query))
            {
                continue;
            }

            Items.Add(item);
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
        var archivedOldCount = 0;
        var overwriteAll = false;

        using (SuppressFileWatcher())
        {
            foreach (var source in accepted)
            {
                try
                {
                    var archived = await _content.ImportWithBackupAsync(Section.Kind, gameDirectory, source, overwriteAll, _metadataReader);
                    archivedOldCount += archived.Count;
                    imported++;
                }
                catch (IOException) when (!overwriteAll)
                {
                    var name = (Section.Kind == ContentKind.Saves ? _content.TryResolveSaveZipFolderName(source) : null)
                               ?? Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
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
                        var archived = await _content.ImportWithBackupAsync(Section.Kind, gameDirectory, source, overwrite: true, _metadataReader);
                        archivedOldCount += archived.Count;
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
        }

        ReloadPacks();

        if (imported > 0 || skipped > 0)
        {
            var backupHint = archivedOldCount > 0 ? $"（已将 {archivedOldCount} 个旧版备份为 .bak）" : "";
            StatusMessage = skipped > 0
                ? $"已导入 {imported} 项，跳过 {skipped} 项{backupHint}。"
                : $"已导入 {imported} 项{backupHint}。";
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
            using var _ = SuppressFileWatcher();
            ErrorMessage = null;
            var updated = _content.SetEnabled(Section.Kind, EffectiveGameDirectory, item.Pack, !item.IsEnabled);
            item.Update(updated);
            StatusMessage = updated.IsDisabled
                ? $"已禁用 {item.DisplayName}"
                : $"已启用 {item.DisplayName}";

            if ((StatusFilter == ContentStatusFilter.Enabled && updated.IsDisabled)
                || (StatusFilter == ContentStatusFilter.Disabled && updated.IsEnabled)
                || (StatusFilter == ContentStatusFilter.Updatable && OnlyUpdateEnabled && updated.IsDisabled))
            {
                Items.Remove(item);
                _selectedItems.Remove(item);
                HasItems = Items.Count > 0;
            }

            RefreshDuplicateStates();
            RefreshSummaryCounts();
            NotifySelectionChanged();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换启用状态失败: {Path}", item.Pack.FullPath);
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void EnableSelected() =>
        SetEnabledBatch(_selectedItems.Where(i => i.CanToggle).ToList(), enabled: true);

    [RelayCommand]
    private void DisableSelected() =>
        SetEnabledBatch(_selectedItems.Where(i => i.CanToggle).ToList(), enabled: false);

    private void SetEnabledBatch(IReadOnlyList<ContentListItemViewModel> targets, bool enabled)
    {
        if (ActiveVersion is null || !CanToggleEnabled || targets.Count == 0)
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;

        var gameDirectory = EffectiveGameDirectory;
        var changed = 0;
        var errors = new List<string>();

        using (SuppressFileWatcher())
        {
            foreach (var item in targets)
            {
                if (!item.CanToggle || item.IsEnabled == enabled)
                {
                    continue;
                }

                try
                {
                    var updated = _content.SetEnabled(Section.Kind, gameDirectory, item.Pack, enabled);
                    item.Update(updated);
                    changed++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "批量切换启用状态失败: {Path}", item.Pack.FullPath);
                    errors.Add($"{item.DisplayName}：{ex.Message}");
                }
            }
        }

        RefreshDuplicateStates();
        RefreshSummaryCounts();
        ApplyFilter();

        if (changed > 0)
        {
            StatusMessage = $"已{(enabled ? "启用" : "禁用")} {changed} 项。";
        }

        if (errors.Count > 0)
        {
            var preview = string.Join("\n", errors.Take(3));
            ErrorMessage = errors.Count > 3
                ? $"{preview}\n另有 {errors.Count - 3} 项失败。"
                : preview;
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
            EnsureWatcher();
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (ActiveVersion is null || _selectedItems.Count == 0)
        {
            return;
        }

        var targets = _selectedItems.ToList();
        var previewLines = targets.Take(8)
            .Select(i => $"• {i.DisplayName}")
            .ToList();
        if (targets.Count > 8)
        {
            previewLines.Add($"• 另有 {targets.Count - 8} 项…");
        }

        var body = Section.Kind == ContentKind.Saves
            ? $"确定要永久删除以下 {targets.Count} 个存档吗？删除后无法恢复：\n{string.Join("\n", previewLines)}"
            : $"确定要删除以下 {targets.Count} 项吗？\n{string.Join("\n", previewLines)}";

        if (!await _dialogs.ShowConfirmAsync("确认批量删除", body, "删除", "取消"))
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;

        var gameDirectory = EffectiveGameDirectory;
        var deleted = 0;
        var errors = new List<string>();

        using (SuppressFileWatcher())
        {
            foreach (var item in targets)
            {
                try
                {
                    _content.Delete(Section.Kind, gameDirectory, item.Pack);
                    _allItems.Remove(item);
                    Items.Remove(item);
                    _selectedItems.Remove(item);
                    deleted++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "批量删除内容失败: {Path}", item.Pack.FullPath);
                    errors.Add($"{item.DisplayName}：{ex.Message}");
                }
            }
        }

        HasItems = Items.Count > 0;
        RefreshDuplicateStates();
        RefreshSummaryCounts();
        NotifySelectionChanged();

        if (deleted > 0)
        {
            StatusMessage = $"已删除 {deleted} 项。";
        }

        if (errors.Count > 0)
        {
            var preview = string.Join("\n", errors.Take(3));
            ErrorMessage = errors.Count > 3
                ? $"{preview}\n另有 {errors.Count - 3} 项失败。"
                : preview;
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
            ? $"确定要删除存档“{item.DisplayName}”吗？\n文件夹：{item.Pack.Name}\n删除后无法恢复（将从磁盘永久删除）。"
            : $"确定要删除“{item.DisplayName}”吗？\n文件：{item.Pack.Name}";

        if (!await _dialogs.ShowConfirmAsync("确认删除", warning, "删除", "取消"))
        {
            return;
        }

        try
        {
            using var _ = SuppressFileWatcher();
            _content.Delete(Section.Kind, EffectiveGameDirectory, item.Pack);
            _allItems.Remove(item);
            Items.Remove(item);
            _selectedItems.Remove(item);
            HasItems = Items.Count > 0;
            RefreshDuplicateStates();
            RefreshSummaryCounts();
            NotifySelectionChanged();
            StatusMessage = $"已删除 {item.DisplayName}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除内容失败: {Path}", item.Pack.FullPath);
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ResolveDuplicateConflictsAsync()
    {
        if (ActiveVersion is null || !CanToggleEnabled)
        {
            return;
        }

        var groups = ModIdentityMatcher.GroupDuplicates(
                _allItems,
                i => i.Pack,
                i => i.Metadata,
                i => i.OnlineMatch)
            .Where(g => g.HasEnabledConflict)
            .ToList();

        if (groups.Count == 0)
        {
            return;
        }

        var toArchive = new List<ContentListItemViewModel>();
        foreach (var group in groups)
        {
            foreach (var member in group.Items)
            {
                if (!ReferenceEquals(member, group.NewestItem))
                {
                    toArchive.Add(member);
                }
            }
        }

        if (toArchive.Count == 0)
        {
            return;
        }

        var confirmed = await _dialogs.ShowConfirmAsync(
            "保留最新版本",
            $"将为 {groups.Count} 个冲突模组保留最新版本，并将另外 {toArchive.Count} 个旧版文件备份为 .bak（仍保留在原目录中）。",
            "保留最新版",
            "取消");

        if (!confirmed)
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var archived = 0;
        var errors = new List<string>();

        using (SuppressFileWatcher())
        {
            foreach (var item in toArchive)
            {
                try
                {
                    if (_content.ArchiveToBackup(Section.Kind, gameDirectory, item.Pack) is not null)
                    {
                        _allItems.Remove(item);
                        Items.Remove(item);
                        _selectedItems.Remove(item);
                        archived++;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "归档旧版模组失败: {Path}", item.Pack.FullPath);
                    errors.Add($"{item.DisplayName}：{ex.Message}");
                }
            }
        }

        RefreshDuplicateStates();
        RefreshBackupSummary();
        RefreshSummaryCounts();
        ApplyFilter();

        if (archived > 0)
        {
            StatusMessage = $"已保留最新版本，并将 {archived} 个旧版备份为 .bak。";
        }

        if (errors.Count > 0)
        {
            ErrorMessage = string.Join("\n", errors.Take(3));
        }
    }

    [RelayCommand]
    private async Task CleanBackupsAsync()
    {
        if (ActiveVersion is null || !CanToggleEnabled || _backupCount <= 0)
        {
            return;
        }

        var confirmed = await _dialogs.ShowConfirmAsync(
            "清理旧版备份",
            $"将永久删除当前目录中的 {_backupCount} 个 .bak 备份文件（共 {ContentPack.FormatSize(_backupTotalBytes)}），不影响正在使用的文件。",
            "清理",
            "取消");

        if (!confirmed)
        {
            return;
        }

        using var _ = SuppressFileWatcher();
        var deleted = _content.DeleteAllBackups(Section.Kind, EffectiveGameDirectory);
        RefreshBackupSummary();
        StatusMessage = deleted > 0 ? $"已清理 {deleted} 个 .bak 备份文件。" : "没有可清理的备份文件。";
    }

    private IReadOnlyList<ContentListItemViewModel> FindSameIdentitySiblings(ContentListItemViewModel target)
    {
        var groups = ModIdentityMatcher.GroupDuplicates(
            _allItems,
            i => i.Pack,
            i => i.Metadata,
            i => i.OnlineMatch);

        foreach (var group in groups)
        {
            if (group.Items.Contains(target))
            {
                return group.Items.Where(i => !ReferenceEquals(i, target)).ToList();
            }
        }

        return [];
    }

    private void RefreshDuplicateStates()
    {
        foreach (var item in _allItems)
        {
            item.SetDuplicateState(ModDuplicateKind.None, isObsolete: false);
        }

        if (!CanToggleEnabled || _allItems.Count < 2)
        {
            _duplicateCount = 0;
            _enabledConflictGroupCount = 0;
            NotifyDuplicateSummary();
            return;
        }

        var groups = ModIdentityMatcher.GroupDuplicates(
            _allItems,
            i => i.Pack,
            i => i.Metadata,
            i => i.OnlineMatch);

        var dupItems = 0;
        var conflictGroups = 0;

        foreach (var group in groups)
        {
            var kind = group.HasEnabledConflict ? ModDuplicateKind.EnabledConflict : ModDuplicateKind.MultipleVersions;
            if (group.HasEnabledConflict)
            {
                conflictGroups++;
            }

            foreach (var member in group.Items)
            {
                member.SetDuplicateState(kind, isObsolete: !ReferenceEquals(member, group.NewestItem));
                dupItems++;
            }
        }

        _duplicateCount = dupItems;
        _enabledConflictGroupCount = conflictGroups;
        NotifyDuplicateSummary();

        if (StatusFilter == ContentStatusFilter.Duplicates && _duplicateCount == 0)
        {
            StatusFilter = ContentStatusFilter.All;
        }
    }

    private void NotifyDuplicateSummary()
    {
        OnPropertyChanged(nameof(DuplicatesFilterText));
        OnPropertyChanged(nameof(HasDuplicateItems));
        OnPropertyChanged(nameof(HasEnabledDuplicateConflicts));
        OnPropertyChanged(nameof(DuplicateConflictWarningText));
    }

    private void RefreshBackupSummary()
    {
        if (ActiveVersion is null || !CanToggleEnabled)
        {
            _backupCount = 0;
            _backupTotalBytes = 0;
        }
        else
        {
            var backups = _content.ListBackups(Section.Kind, EffectiveGameDirectory);
            _backupCount = backups.Count;
            _backupTotalBytes = backups.Sum(b => b.SizeBytes);
        }

        OnPropertyChanged(nameof(HasBackups));
        OnPropertyChanged(nameof(BackupButtonText));
    }
}
