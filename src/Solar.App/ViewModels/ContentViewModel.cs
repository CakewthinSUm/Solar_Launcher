using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    IModTranslationService? translations = null,
    ContentTableColumnsState? columns = null) : ObservableObject
{
    private readonly bool _canToggle = canToggle;
    private readonly IModTranslationService? _translations = translations;
    private bool _localIconFailed;
    private bool _onlineIconFailed;
    private bool _isUpdating;

    public ContentKind Kind { get; } = kind;

    public ContentTableColumnsState Columns { get; } = columns ?? new ContentTableColumnsState();

    public ContentPack Pack { get; private set; } = pack;

    public ContentMetadata Metadata { get; private set; } = metadata ?? ContentMetadata.Empty;

    public ContentOnlineMatch? OnlineMatch { get; private set; } = onlineMatch;

    public ContentUpdateCheckResult? UpdateCheck { get; private set; }

    public ModDuplicateKind DuplicateKind { get; private set; }

    public bool IsObsoleteDuplicate { get; private set; }

    public bool HasDuplicateBadge => DuplicateKind != ModDuplicateKind.None;

    public bool IsEnabledConflict => DuplicateKind == ModDuplicateKind.EnabledConflict;

    public bool IsSoftDuplicate => DuplicateKind == ModDuplicateKind.MultipleVersions;

    public bool IsMultiVersionCoexistence { get; private set; }

    public IReadOnlyList<string> ProfileNames { get; private set; } = [];

    public string ProfileBadgesText => ProfileNames.Count == 0
        ? ""
        : ProfileNames.Count <= 2
            ? string.Join(" · ", ProfileNames)
            : $"{ProfileNames[0]} · {ProfileNames[1]} +{ProfileNames.Count - 2}";

    public bool HasProfileBadges => ProfileNames.Count > 0;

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

    public string VersionCellText => HasVersion ? VersionText : "—";

    public string McVersionText
    {
        get
        {
            if (Kind == ContentKind.Saves)
            {
                var saveVer = FirstNonEmpty(Metadata.Version, StripMcPrefix(Metadata.FormatInfo));
                return string.IsNullOrWhiteSpace(saveVer) ? "—" : saveVer;
            }

            if (Kind is ContentKind.ResourcePacks or ContentKind.ShaderPacks)
            {
                if (OnlineMatch?.GameVersions is { Count: > 0 } packGv)
                {
                    var formatted = ContentMetadata.FormatMcVersions(packGv);
                    if (!string.IsNullOrWhiteSpace(formatted))
                    {
                        return formatted;
                    }
                }

                return FirstNonEmpty(Metadata.FormatInfo, ContentMetadata.TryExtractMcVersionFromText(Pack.Name)) ?? "—";
            }

            if (OnlineMatch?.GameVersions is { Count: > 0 } gv)
            {
                var formatted = ContentMetadata.FormatMcVersions(gv);
                if (!string.IsNullOrWhiteSpace(formatted))
                {
                    return formatted;
                }
            }

            return FirstNonEmpty(
                       Metadata.MinecraftVersion,
                       ContentMetadata.TryExtractMcVersionFromText(Metadata.Version),
                       ContentMetadata.TryExtractMcVersionFromText(Pack.Name))
                   ?? "—";
        }
    }

    public bool HasMcVersion => McVersionText != "—";

    public string McVersionTooltip
    {
        get
        {
            if (OnlineMatch?.GameVersions is { Count: > 0 } gv)
            {
                return string.Join(", ", gv);
            }

            return FirstNonEmpty(Metadata.MinecraftVersion, Metadata.FormatInfo, McVersionText) ?? "—";
        }
    }

    public string LoaderCellText =>
        Kind == ContentKind.Mods
            ? FirstNonEmpty(Metadata.Loader, FormatOnlineLoader(OnlineMatch?.Loaders)) ?? "—"
            : "—";

    public bool HasLoader => LoaderCellText != "—";

    public string ProfilesCellText => HasProfileBadges ? ProfileBadgesText : "—";

    public string ProfilesTooltip => ProfileNames.Count > 0 ? string.Join("、", ProfileNames) : "未归属任何 Mod 集";

    public string GameModeCellText => Kind == ContentKind.Saves ? FirstNonEmpty(Metadata.GameInfo) ?? "—" : "—";

    public string DatapackCellText => Kind == ContentKind.Saves && Metadata.DatapackCount is { } c ? $"{c} 个" : "—";

    public string SeedCellText => Kind == ContentKind.Saves ? FirstNonEmpty(Metadata.WorldSeed) ?? "—" : "—";

    public string StatusCellText =>
        IsEnabledConflict
            ? "冲突"
            : HasUpdate
                ? "可更新"
                : Pack.IsInLibrary
                    ? "仓库中"
                    : Pack.IsDisabled
                        ? "已禁用"
                        : "已启用";

    public string AuthorCellText =>
        FirstNonEmpty(
            Metadata.Authors.Count > 0 ? string.Join(", ", Metadata.Authors.Take(2)) : null,
            OnlineMatch?.Project.Author)
        ?? "—";

    public string SizeCellText => Pack.SizeText;

    public DateTimeOffset? EffectiveTimestamp =>
        Kind == ContentKind.Saves
            ? Metadata.LastPlayedAt ?? (Pack.ModifiedAt > DateTimeOffset.MinValue ? Pack.ModifiedAt : null)
            : Pack.ModifiedAt > DateTimeOffset.MinValue ? Pack.ModifiedAt : null;

    public string ModifiedAtCellText =>
        EffectiveTimestamp is { } t ? t.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "—";

    public string FileNameCellText => Pack.Name;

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
            if (HasDuplicateBadge || IsMultiVersionCoexistence)
            {
                parts.Add(Pack.Name);
            }
            if (Pack.IsInLibrary)
            {
                parts.Add("仓库中");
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

    public bool HasLocalIcon => !_localIconFailed && Metadata.HasIcon;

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
        _localIconFailed = false;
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
        OnPropertyChanged(nameof(StatusCellText));
    }

    public void SetProfileNames(IReadOnlyList<string> names)
    {
        if (ProfileNames.SequenceEqual(names, StringComparer.Ordinal))
        {
            return;
        }

        ProfileNames = names;
        OnPropertyChanged(nameof(ProfileNames));
        OnPropertyChanged(nameof(ProfileBadgesText));
        OnPropertyChanged(nameof(HasProfileBadges));
        OnPropertyChanged(nameof(ProfilesCellText));
        OnPropertyChanged(nameof(ProfilesTooltip));
    }

    public void SetCoexistenceState(bool isCoexistence)
    {
        if (IsMultiVersionCoexistence == isCoexistence)
        {
            return;
        }

        IsMultiVersionCoexistence = isCoexistence;
        OnPropertyChanged(nameof(IsMultiVersionCoexistence));
        OnPropertyChanged(nameof(MetaLine));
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
        OnPropertyChanged(nameof(StatusCellText));
        OnPropertyChanged(nameof(MetaLine));
    }

    public void ApplyUpdated(ContentUpdateApplyResult result)
    {
        Pack = result.Pack;
        Metadata = result.Metadata;
        OnlineMatch = result.OnlineMatch;
        _localIconFailed = false;
        _onlineIconFailed = false;
        UpdateCheck = new ContentUpdateCheckResult(ContentUpdateStatus.UpToDate);
        NotifyAll();
    }

    public void MarkLocalIconFailed()
    {
        if (_localIconFailed)
        {
            return;
        }

        _localIconFailed = true;
        OnPropertyChanged(nameof(HasLocalIcon));
        OnPropertyChanged(nameof(HasOnlineIcon));
        OnPropertyChanged(nameof(ShowFallbackIcon));
        OnPropertyChanged(nameof(ShowSaveGlyph));
        OnPropertyChanged(nameof(ShowInitial));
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

    public IReadOnlyList<string> GetFilterMcVersionTags()
    {
        if (OnlineMatch?.GameVersions is { Count: > 0 } gv)
        {
            var releases = gv
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .SelectMany(ContentMetadata.ExtractMcVersionTokens)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (releases.Count > 0)
            {
                return releases;
            }
        }

        if (!HasMcVersion)
        {
            return [];
        }

        var tokens = ContentMetadata.ExtractMcVersionTokens(McVersionText);
        return tokens.Count > 0 ? tokens : [McVersionText];
    }

    public IReadOnlyList<string> GetFilterGameModeTags()
    {
        if (Kind != ContentKind.Saves || string.IsNullOrWhiteSpace(Metadata.GameInfo))
        {
            return [];
        }

        return Metadata.GameInfo
            .Split('·', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool MatchesMcVersionFilter(string filter)
    {
        if (string.Equals(filter, ContentViewModel.FilterUnknownOption, StringComparison.Ordinal))
        {
            return !HasMcVersion;
        }

        if (!HasMcVersion)
        {
            return false;
        }

        var tags = GetFilterMcVersionTags();
        if (tags.Any(t => string.Equals(t, filter, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // 支持 "1.21.x" 等通配筛选匹配
        if (filter.EndsWith(".x", StringComparison.OrdinalIgnoreCase))
        {
            var prefix = filter[..^1];
            return tags.Any(t => t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        return McVersionText.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    public bool MatchesLoaderFilter(string filter)
    {
        if (string.Equals(filter, ContentViewModel.FilterUnknownOption, StringComparison.Ordinal))
        {
            return !HasLoader;
        }

        if (!HasLoader)
        {
            return false;
        }

        if (string.Equals(LoaderCellText, filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return OnlineMatch?.Loaders?.Any(l => string.Equals(FormatLoaderEnum(l), filter, StringComparison.OrdinalIgnoreCase)) == true;
    }

    public bool MatchesProfileFilter(string filter)
    {
        if (string.Equals(filter, ContentViewModel.FilterUnassignedProfileOption, StringComparison.Ordinal))
        {
            return ProfileNames.Count == 0;
        }

        return ProfileNames.Any(p => string.Equals(p, filter, StringComparison.OrdinalIgnoreCase));
    }

    public bool MatchesGameModeFilter(string filter)
    {
        if (string.Equals(filter, ContentViewModel.FilterUnknownOption, StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(Metadata.GameInfo);
        }

        return GetFilterGameModeTags().Any(t => string.Equals(t, filter, StringComparison.OrdinalIgnoreCase));
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(OriginalDisplayName));
        OnPropertyChanged(nameof(OriginalTitle));
        OnPropertyChanged(nameof(HasOriginalTitle));
        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(HasVersion));
        OnPropertyChanged(nameof(VersionCellText));
        OnPropertyChanged(nameof(McVersionText));
        OnPropertyChanged(nameof(HasMcVersion));
        OnPropertyChanged(nameof(McVersionTooltip));
        OnPropertyChanged(nameof(LoaderCellText));
        OnPropertyChanged(nameof(HasLoader));
        OnPropertyChanged(nameof(ProfilesCellText));
        OnPropertyChanged(nameof(ProfilesTooltip));
        OnPropertyChanged(nameof(GameModeCellText));
        OnPropertyChanged(nameof(DatapackCellText));
        OnPropertyChanged(nameof(SeedCellText));
        OnPropertyChanged(nameof(StatusCellText));
        OnPropertyChanged(nameof(AuthorCellText));
        OnPropertyChanged(nameof(SizeCellText));
        OnPropertyChanged(nameof(EffectiveTimestamp));
        OnPropertyChanged(nameof(ModifiedAtCellText));
        OnPropertyChanged(nameof(FileNameCellText));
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

    private static string? StripMcPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        return trimmed.StartsWith("MC ", StringComparison.OrdinalIgnoreCase)
            ? trimmed[3..].Trim()
            : trimmed;
    }

    private static string? FormatOnlineLoader(IReadOnlyList<ModLoader>? loaders)
    {
        if (loaders is null || loaders.Count == 0)
        {
            return null;
        }

        var preferred = loaders.FirstOrDefault(l => l != ModLoader.Vanilla);
        return FormatLoaderEnum(preferred);
    }

    private static string? FormatLoaderEnum(ModLoader loader) => loader switch
    {
        ModLoader.Fabric => "Fabric",
        ModLoader.NeoForge => "NeoForge",
        ModLoader.Forge => "Forge",
        ModLoader.Quilt => "Quilt",
        _ => null,
    };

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
    public const string FilterAllOption = "全部";
    public const string FilterUnknownOption = "未知";
    public const string FilterUnassignedProfileOption = "未归属任何集";

    private bool _suppressTableFilterChange;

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
    private readonly IModProfileService _modProfiles;

    private readonly List<ContentListItemViewModel> _allItems = [];
    private readonly List<ContentListItemViewModel> _selectedItems = [];
    private CancellationTokenSource? _enrichCts;
    private FileSystemWatcher? _watcher;
    private FileSystemWatcher? _libraryWatcher;
    private CancellationTokenSource? _watcherDebounceCts;
    private string? _watchedDirectory;
    private string? _watchedLibraryDirectory;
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
    private bool _suppressProfileChange;
    private string? _activeProfileId;
    private string? _viewingProfileId;
    private bool _isViewingAllProfilesOverview;
    private bool _initialViewSelected;
    private HashSet<string> _activeProfileFileNames = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _viewingProfileFileNames = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _missingProfileFiles = [];
    private List<ModProfile> _cachedProfiles = [];

    /// <summary>单行紧凑提示条点击「去创建版本」时通知页面跳转。</summary>
    public event EventHandler? GoToVersionsRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModsSection))]
    [NotifyPropertyChangedFor(nameof(ShowInlineStatusFilterBar))]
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
    [NotifyPropertyChangedFor(nameof(IsModsSection))]
    [NotifyPropertyChangedFor(nameof(ShowInlineStatusFilterBar))]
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveProfile))]
    private ModProfileChoiceItem? _selectedProfileChoice;

    [ObservableProperty]
    private bool _onlyShowCurrentProfile;

    [ObservableProperty]
    private string _filterMcVersion = FilterAllOption;

    [ObservableProperty]
    private string _filterLoader = FilterAllOption;

    [ObservableProperty]
    private string _filterState = FilterAllOption;

    [ObservableProperty]
    private string _filterProfile = FilterAllOption;

    [ObservableProperty]
    private string _filterGameMode = FilterAllOption;

    [ObservableProperty]
    private ContentSortColumn _sortColumn = ContentSortColumn.Name;

    [ObservableProperty]
    private bool _sortDescending;

    public ContentTableColumnsState Columns { get; } = new();

    public ObservableCollection<string> AvailableMcVersionFilters { get; } = [FilterAllOption];

    public ObservableCollection<string> AvailableLoaderFilters { get; } = [FilterAllOption];

    public ObservableCollection<string> AvailableProfileFilters { get; } = [FilterAllOption];

    public ObservableCollection<string> AvailableGameModeFilters { get; } = [FilterAllOption];

    public ObservableCollection<string> AvailableStateFilters { get; } = [FilterAllOption, "仅已启用", "仅仓库 / 已禁用"];

    public bool HasActiveTableFilters => ActiveTableFilterCount > 0;

    public int ActiveTableFilterCount
    {
        get
        {
            var count = 0;
            if (IsActiveFilter(FilterMcVersion)) count++;
            if (Columns.SupportsLoader && IsActiveFilter(FilterLoader)) count++;
            if (Columns.SupportsStatus && IsActiveFilter(FilterState)) count++;
            if (Columns.SupportsProfiles && IsActiveFilter(FilterProfile)) count++;
            if (Columns.SupportsSaveColumns && IsActiveFilter(FilterGameMode)) count++;
            return count;
        }
    }

    public string ActiveTableFilterSummary
    {
        get
        {
            var parts = new List<string>(5);
            if (IsActiveFilter(FilterMcVersion)) parts.Add($"MC {FilterMcVersion}");
            if (Columns.SupportsLoader && IsActiveFilter(FilterLoader)) parts.Add(FilterLoader);
            if (Columns.SupportsStatus && IsActiveFilter(FilterState)) parts.Add(FilterState);
            if (Columns.SupportsProfiles && IsActiveFilter(FilterProfile)) parts.Add(FilterProfile);
            if (Columns.SupportsSaveColumns && IsActiveFilter(FilterGameMode)) parts.Add(FilterGameMode);
            return string.Join(" · ", parts);
        }
    }

    public string ActiveTableFilterCountText => ActiveTableFilterCount.ToString();

    public string FunnelButtonTooltip => HasActiveTableFilters
        ? $"筛选与显示列（已启用 {ActiveTableFilterCount} 项：{ActiveTableFilterSummary}）"
        : "筛选与显示信息列";

    private static bool IsActiveFilter(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !string.Equals(value, FilterAllOption, StringComparison.Ordinal);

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
        ILogger<ContentViewModel> logger,
        IModProfileService modProfiles)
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
        _modProfiles = modProfiles;

        LibraryNavItems.Add(new ContentLibraryNavItem(ContentStatusFilter.All, "全部 Mod", "\uE71D"));
        LibraryNavItems.Add(new ContentLibraryNavItem(ContentStatusFilter.Enabled, "已启用", "\uE930"));
        LibraryNavItems.Add(new ContentLibraryNavItem(ContentStatusFilter.Disabled, "仓库 / 已禁用", "\uE8F1"));
        LibraryNavItems.Add(new ContentLibraryNavItem(ContentStatusFilter.Updatable, "可更新", "\uE896"));
        LibraryNavItems.Add(new ContentLibraryNavItem(ContentStatusFilter.Duplicates, "重复冲突", "\uE7BA", isWarning: true, isVisible: false));

        Columns.Configure(Section.Kind, GetSavedColumnsForKind(Section.Kind));
        Columns.Changed += (_, _) => _ = SaveTableColumnsAsync();

        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(StatusMessage)
                or nameof(ErrorMessage)
                or nameof(HasNoVersions)
                or nameof(HasEnabledDuplicateConflicts)
                or nameof(HasMissingProfileEntries))
            {
                NotifyBannerNotice();
            }
        };
    }

    public ObservableCollection<GameVersion> Versions { get; } = new();

    public ObservableCollection<ContentListItemViewModel> Items { get; } = new();

    public ObservableCollection<ModProfileChoiceItem> ProfileChoices { get; } = new();

    public ObservableCollection<ContentLibraryNavItem> LibraryNavItems { get; } = new();

    public ObservableCollection<ModProfileChoiceItem> SidebarProfiles { get; } = new();

    public bool IsModsSection => Section.Kind == ContentKind.Mods && HasActiveVersion;

    public bool ShowInlineStatusFilterBar => CanToggleEnabled && !IsModsSection;

    public bool HasActiveProfile => SelectedProfileChoice is { IsRealProfile: true };

    public bool HasAnyProfiles => SidebarProfiles.Count > 0;

    public string? ActiveProfileId => _activeProfileId;

    public string? ViewingProfileId => _viewingProfileId;

    public bool IsViewingProfile => IsModsSection && !IsViewingAllProfilesOverview && !string.IsNullOrWhiteSpace(_viewingProfileId);

    public bool IsViewingActiveProfile => IsViewingProfile && string.Equals(_viewingProfileId, _activeProfileId, StringComparison.OrdinalIgnoreCase);

    public bool CanActivateViewingProfile => IsViewingProfile && !IsViewingActiveProfile;

    public bool IsViewingAllProfilesOverview
    {
        get => IsModsSection && _isViewingAllProfilesOverview;
        private set
        {
            if (_isViewingAllProfilesOverview == value)
            {
                return;
            }

            _isViewingAllProfilesOverview = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowModListPane));
            OnPropertyChanged(nameof(IsAllProfilesNavSelected));
            OnPropertyChanged(nameof(IsViewingProfile));
            OnPropertyChanged(nameof(IsViewingActiveProfile));
            OnPropertyChanged(nameof(CanActivateViewingProfile));
        }
    }

    public bool IsAllProfilesNavSelected => IsViewingAllProfilesOverview;

    public bool ShowModListPane => !IsViewingAllProfilesOverview;

    public string SidebarProfilesCountText => SidebarProfiles.Count.ToString();

    public string WorkspaceTitle
    {
        get
        {
            if (IsViewingAllProfilesOverview)
            {
                return "所有 Mod 集";
            }

            if (IsViewingProfile)
            {
                var p = _cachedProfiles.FirstOrDefault(x => string.Equals(x.Id, _viewingProfileId, StringComparison.OrdinalIgnoreCase));
                return p?.Name ?? "Mod 集";
            }

            if (IsModsSection)
            {
                return StatusFilter switch
                {
                    ContentStatusFilter.Enabled => "已启用",
                    ContentStatusFilter.Disabled => "仓库 / 已禁用",
                    ContentStatusFilter.Updatable => "可更新",
                    ContentStatusFilter.Duplicates => "重复冲突",
                    _ => "全部 Mod",
                };
            }

            return Section.Title;
        }
    }

    public string WorkspaceSubtitle
    {
        get
        {
            if (IsViewingAllProfilesOverview)
            {
                return $"{SidebarProfiles.Count} 个 Mod 集";
            }

            if (IsViewingProfile)
            {
                var p = _cachedProfiles.FirstOrDefault(x => string.Equals(x.Id, _viewingProfileId, StringComparison.OrdinalIgnoreCase));
                if (p is not null)
                {
                    return $"{p.EnvironmentLabel} · {p.Entries.Count} 个";
                }
            }

            if (IsModsSection)
            {
                return $"{_enabledCount} 已启用 · {_disabledCount} 仓库中";
            }

            return $"{_totalCount} 项";
        }
    }

    public string SharedNoticeTooltip =>
        "当前版本未开启「版本隔离」，这里读写的是 MC 文件夹根下的共享目录，修改会影响所有未隔离版本。";

    public bool HasMissingProfileEntries => IsModsSection && HasActiveProfile && _missingProfileFiles.Count > 0;

    public string MissingProfileEntriesText => _missingProfileFiles.Count == 0
        ? ""
        : $"当前 Mod 集记录的 {_missingProfileFiles.Count} 个文件在磁盘中不存在：{string.Join("、", _missingProfileFiles.Take(3))}{(_missingProfileFiles.Count > 3 ? "…" : "")}";

    // ── 单行紧凑通知条（优先级：错误 > 无版本 > 重复冲突 > 缺失记录 > 成功提示）──
    private enum BannerKind { None, Error, NoVersions, Conflict, Missing, Success }

    private BannerKind CurrentBannerKind
    {
        get
        {
            if (HasErrorMessage) return BannerKind.Error;
            if (HasNoVersions) return BannerKind.NoVersions;
            if (HasEnabledDuplicateConflicts) return BannerKind.Conflict;
            if (HasMissingProfileEntries) return BannerKind.Missing;
            if (HasStatusMessage) return BannerKind.Success;
            return BannerKind.None;
        }
    }

    public bool HasBannerNotice => CurrentBannerKind != BannerKind.None;

    public bool IsBannerError => CurrentBannerKind == BannerKind.Error;

    public bool IsBannerWarning => CurrentBannerKind is BannerKind.NoVersions or BannerKind.Conflict;

    public bool IsBannerInfo => CurrentBannerKind == BannerKind.Missing;

    public bool IsBannerSuccess => CurrentBannerKind == BannerKind.Success;

    public string BannerNoticeGlyph => CurrentBannerKind switch
    {
        BannerKind.Error => "\uEA39",
        BannerKind.NoVersions or BannerKind.Conflict => "\uE7BA",
        BannerKind.Missing => "\uE946",
        BannerKind.Success => "\uE73E",
        _ => "",
    };

    public string BannerNoticeMessage => CurrentBannerKind switch
    {
        BannerKind.Error => (ErrorMessage ?? "").Replace("\r\n", " ").Replace('\n', ' '),
        BannerKind.NoVersions => "当前 MC 文件夹还没有版本，请先创建版本。",
        BannerKind.Conflict => DuplicateConflictWarningText,
        BannerKind.Missing => MissingProfileEntriesText,
        BannerKind.Success => StatusMessage ?? "",
        _ => "",
    };

    public string BannerActionText => CurrentBannerKind switch
    {
        BannerKind.NoVersions => "去创建版本",
        BannerKind.Conflict => "保留最新版",
        BannerKind.Missing => "清理记录",
        _ => "",
    };

    public bool HasBannerAction => !string.IsNullOrEmpty(BannerActionText);

    public bool CanDismissBanner => CurrentBannerKind is BannerKind.Error or BannerKind.Success;

    private void NotifyBannerNotice()
    {
        OnPropertyChanged(nameof(HasBannerNotice));
        OnPropertyChanged(nameof(IsBannerError));
        OnPropertyChanged(nameof(IsBannerWarning));
        OnPropertyChanged(nameof(IsBannerInfo));
        OnPropertyChanged(nameof(IsBannerSuccess));
        OnPropertyChanged(nameof(BannerNoticeGlyph));
        OnPropertyChanged(nameof(BannerNoticeMessage));
        OnPropertyChanged(nameof(BannerActionText));
        OnPropertyChanged(nameof(HasBannerAction));
        OnPropertyChanged(nameof(CanDismissBanner));
    }

    [RelayCommand]
    private async Task InvokeBannerActionAsync()
    {
        switch (CurrentBannerKind)
        {
            case BannerKind.NoVersions:
                GoToVersionsRequested?.Invoke(this, EventArgs.Empty);
                break;
            case BannerKind.Conflict:
                await ResolveDuplicateConflictsAsync();
                break;
            case BannerKind.Missing:
                CleanMissingProfileEntries();
                break;
        }
    }

    [RelayCommand]
    private void DismissBanner()
    {
        if (CurrentBannerKind == BannerKind.Error)
        {
            ErrorMessage = null;
        }
        else if (CurrentBannerKind == BannerKind.Success)
        {
            StatusMessage = null;
        }
    }

    private void NotifyWorkspaceHeader()
    {
        OnPropertyChanged(nameof(IsViewingAllProfilesOverview));
        OnPropertyChanged(nameof(IsAllProfilesNavSelected));
        OnPropertyChanged(nameof(ShowModListPane));
        OnPropertyChanged(nameof(SidebarProfilesCountText));
        OnPropertyChanged(nameof(IsViewingProfile));
        OnPropertyChanged(nameof(IsViewingActiveProfile));
        OnPropertyChanged(nameof(CanActivateViewingProfile));
        OnPropertyChanged(nameof(WorkspaceTitle));
        OnPropertyChanged(nameof(WorkspaceSubtitle));
    }

    private void SyncSidebarSelectionVisuals()
    {
        foreach (var nav in LibraryNavItems)
        {
            nav.IsSelected = !IsViewingAllProfilesOverview && !IsViewingProfile && nav.Filter == StatusFilter;
        }

        foreach (var profile in SidebarProfiles)
        {
            profile.IsSelected = !IsViewingAllProfilesOverview && IsViewingProfile && string.Equals(profile.Id, _viewingProfileId, StringComparison.OrdinalIgnoreCase);
            profile.IsActive = string.Equals(profile.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase);
        }

        OnPropertyChanged(nameof(IsAllProfilesNavSelected));
    }

    public void SelectAllProfilesOverview()
    {
        _viewingProfileId = null;
        _viewingProfileFileNames.Clear();
        IsViewingAllProfilesOverview = true;
        SyncSidebarSelectionVisuals();
        NotifyWorkspaceHeader();
    }

    public void SelectLibraryFilter(ContentStatusFilter filter)
    {
        IsViewingAllProfilesOverview = false;
        _viewingProfileId = null;
        _viewingProfileFileNames.Clear();
        StatusFilter = filter;
        SyncSidebarSelectionVisuals();
        NotifyWorkspaceHeader();
        ApplyFilter();
    }

    public void SelectSidebarProfile(ModProfileChoiceItem? choice)
    {
        if (choice is null || !choice.IsRealProfile)
        {
            return;
        }

        IsViewingAllProfilesOverview = false;
        _viewingProfileId = choice.Id;
        RebuildViewingProfileFileNames();
        StatusFilter = ContentStatusFilter.All;
        SyncSidebarSelectionVisuals();
        NotifyWorkspaceHeader();
        ApplyFilter();
    }

    private void RebuildViewingProfileFileNames()
    {
        _viewingProfileFileNames.Clear();
        if (string.IsNullOrWhiteSpace(_viewingProfileId))
        {
            return;
        }

        var profile = _cachedProfiles.FirstOrDefault(p => string.Equals(p.Id, _viewingProfileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        foreach (var entry in profile.Entries)
        {
            var baseName = ModProfileService.NormalizeBaseFileName(entry.FileName);
            if (baseName.Length > 0)
            {
                _viewingProfileFileNames.Add(baseName);
            }
        }
    }

    [RelayCommand]
    private async Task ActivateViewingProfileAsync()
    {
        if (!IsViewingProfile || _viewingProfileId is null)
        {
            return;
        }

        await ActivateProfileAsync(_viewingProfileId);
    }

    public async Task ActivateProfileAsync(string? profileId)
    {
        if (ActiveVersion is null || string.IsNullOrWhiteSpace(profileId))
        {
            return;
        }

        var choice = SidebarProfiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
                     ?? ProfileChoices.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (choice is not null)
        {
            await SwitchProfileInteractiveAsync(choice);
        }
    }

    [RelayCommand]
    private async Task EditProfileAsync(string? profileId = null)
    {
        var targetId = profileId ?? _viewingProfileId ?? _activeProfileId;
        if (!IsModsSection || string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        var config = _modProfiles.Load(EffectiveGameDirectory);
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (profile is not null)
        {
            await EditProfileMetadataInteractiveAsync(EffectiveGameDirectory, profile);
        }
    }

    [RelayCommand]
    private async Task DuplicateProfileByIdAsync(string? profileId = null)
    {
        var targetId = profileId ?? _viewingProfileId ?? _activeProfileId;
        if (!IsModsSection || string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        var config = _modProfiles.Load(EffectiveGameDirectory);
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        var newName = await _dialogs.ShowInputAsync("复制 Mod 集", $"请输入「{profile.Name}」副本的名称：", $"{profile.Name} 副本");
        if (!string.IsNullOrWhiteSpace(newName))
        {
            var copy = _modProfiles.DuplicateProfile(EffectiveGameDirectory, profile.Id, newName);
            _viewingProfileId = copy.Id;
            RefreshProfileState();
            ApplyFilter();
            StatusMessage = $"已复制生成「{copy.Name}」。";
        }
    }

    [RelayCommand]
    private async Task DeleteProfileByIdAsync(string? profileId = null)
    {
        var targetId = profileId ?? _viewingProfileId ?? _activeProfileId;
        if (!IsModsSection || string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        var config = _modProfiles.Load(EffectiveGameDirectory);
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        var confirmed = await _dialogs.ShowConfirmAsync(
            "删除 Mod 集",
            $"确定要删除 Mod 集「{profile.Name}」吗？\n磁盘上的 .jar 文件不会被删除。",
            "删除",
            "取消");
        if (!confirmed)
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var wasActive = string.Equals(profile.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase);

        try
        {
            using var _ = SuppressFileWatcher();
            ErrorMessage = null;
            _modProfiles.DeleteProfile(gameDirectory, profile.Id);

            var afterConfig = _modProfiles.Load(gameDirectory);
            var nextActive = string.IsNullOrWhiteSpace(afterConfig.ActiveProfileId)
                ? null
                : afterConfig.Profiles.FirstOrDefault(p => string.Equals(p.Id, afterConfig.ActiveProfileId, StringComparison.OrdinalIgnoreCase));

            if (string.Equals(_viewingProfileId, profile.Id, StringComparison.OrdinalIgnoreCase))
            {
                _viewingProfileId = nextActive?.Id;
            }

            if (wasActive)
            {
                ReloadPacks(reconcileActiveProfile: false);
            }
            else
            {
                RefreshProfileState();
                RefreshDuplicateStates();
                ApplyFilter();
            }

            StatusMessage = wasActive && nextActive is not null
                ? $"已删除 Mod 集「{profile.Name}」，并已切换至「{nextActive.Name}」。"
                : $"已删除 Mod 集「{profile.Name}」。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除 Mod 集失败: {ProfileId}", profile.Id);
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task EditProfileMembersAsync(string? profileId = null)
    {
        var targetId = profileId ?? _viewingProfileId ?? _activeProfileId;
        if (!IsModsSection || string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var config = _modProfiles.Load(gameDirectory);
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        var selectedSet = new HashSet<string>(
            profile.Entries.Select(e => ModProfileService.NormalizeBaseFileName(e.FileName)).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var candidates = _allItems
            .Where(i => !i.Pack.IsDirectory)
            .OrderBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(i =>
            {
                var baseName = ModProfileService.NormalizeBaseFileName(i.Pack.Name);
                return new MemberPickerRow(
                    baseName,
                    i.DisplayName,
                    i.VersionText,
                    i.Metadata.ModId,
                    i.Pack.Name,
                    selectedSet.Contains(baseName));
            })
            .ToList();

        var searchBox = new TextBox
        {
            PlaceholderText = "搜索要加入或移出的 Mod…",
        };
        var onlyChecked = new CheckBox
        {
            Content = "仅看已勾选",
            MinWidth = 0,
        };
        var countText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Text = $"已选 {selectedSet.Count} 个 Mod",
        };

        var listView = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            Height = 360,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var checkBoxMap = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in candidates)
        {
            var baseName = row.BaseFileName;
            var cb = new CheckBox
            {
                IsChecked = selectedSet.Contains(baseName),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinWidth = 0,
                Padding = new Thickness(8, 2, 0, 2),
                Content = new StackPanel
                {
                    Spacing = 0,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = string.IsNullOrWhiteSpace(row.VersionText) ? row.DisplayName : $"{row.DisplayName}  {row.VersionText}",
                            FontSize = 13,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        },
                        new TextBlock
                        {
                            Text = baseName,
                            FontSize = 11,
                            Opacity = 0.65,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        },
                    },
                },
            };
            cb.Checked += (_, _) =>
            {
                selectedSet.Add(baseName);
                countText.Text = $"已选 {selectedSet.Count} 个 Mod";
            };
            cb.Unchecked += (_, _) =>
            {
                selectedSet.Remove(baseName);
                countText.Text = $"已选 {selectedSet.Count} 个 Mod";
            };
            checkBoxMap[baseName] = cb;
        }

        void RebuildPicker()
        {
            var q = string.IsNullOrWhiteSpace(searchBox.Text) ? null : searchBox.Text.Trim();
            listView.Items.Clear();
            foreach (var row in candidates)
            {
                if (onlyChecked.IsChecked == true && !selectedSet.Contains(row.BaseFileName))
                {
                    continue;
                }

                if (q is not null
                    && !row.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.RawFileName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !(row.ModId?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    continue;
                }

                listView.Items.Add(checkBoxMap[row.BaseFileName]);
            }

            countText.Text = $"已选 {selectedSet.Count} 个 Mod";
        }

        searchBox.TextChanged += (_, _) => RebuildPicker();
        onlyChecked.Checked += (_, _) => RebuildPicker();
        onlyChecked.Unchecked += (_, _) => RebuildPicker();
        RebuildPicker();

        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(searchBox, 0);
        Grid.SetColumn(onlyChecked, 1);
        Grid.SetColumn(countText, 2);
        topRow.Children.Add(searchBox);
        topRow.Children.Add(onlyChecked);
        topRow.Children.Add(countText);

        var dialogContent = new StackPanel { Spacing = 10, MinWidth = 480 };
        dialogContent.Children.Add(topRow);
        dialogContent.Children.Add(listView);

        var dialog = new ContentDialog
        {
            Title = $"编辑成员 · {profile.Name}",
            Content = dialogContent,
            PrimaryButtonText = "保存成员",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow?.Content?.XamlRoot,
        };

        if (await _dialogs.ShowCustomAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            using var _ = SuppressFileWatcher();
            var latestConfig = _modProfiles.Load(gameDirectory);
            var targetProfile = latestConfig.Profiles.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (targetProfile is null)
            {
                return;
            }

            var metaByFile = candidates.ToDictionary(c => c.BaseFileName, StringComparer.OrdinalIgnoreCase);
            targetProfile.Entries = selectedSet
                .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
                .Select(f =>
                {
                    metaByFile.TryGetValue(f, out var m);
                    return new ModProfileEntry
                    {
                        FileName = f,
                        ModId = m?.ModId,
                        DisplayName = m?.DisplayName,
                    };
                })
                .ToList();
            targetProfile.UpdatedAt = DateTimeOffset.UtcNow;
            _modProfiles.Save(gameDirectory, latestConfig);

            if (string.Equals(latestConfig.ActiveProfileId, targetId, StringComparison.OrdinalIgnoreCase))
            {
                _modProfiles.SwitchProfile(gameDirectory, targetId);
                ReloadPacks(reconcileActiveProfile: false);
            }
            else
            {
                RefreshProfileState();
                RefreshDuplicateStates();
                ApplyFilter();
            }

            StatusMessage = $"已更新「{targetProfile.Name}」成员：共 {targetProfile.Entries.Count} 个 Mod。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "编辑 Mod 集成员失败");
            ErrorMessage = ex.Message;
        }
    }

    public async Task ImportProfileFromFolderAsync(string folderPath)
    {
        if (!IsModsSection || ActiveVersion is not { } version || string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        var files = Directory.EnumerateFiles(folderPath)
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name)
                    || name.StartsWith('.')
                    || name.StartsWith('_')
                    || name.EndsWith(ContentPack.BackupSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var baseName = ModProfileService.NormalizeBaseFileName(name);
                var ext = Path.GetExtension(baseName).ToLowerInvariant();
                return ext is ".jar" or ".zip";
            })
            .ToList();

        if (files.Count == 0)
        {
            ErrorMessage = "该文件夹中没有可导入的 .jar / .zip 模组文件。";
            return;
        }

        var folderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var mcMatch = System.Text.RegularExpressions.Regex.Match(folderName, @"1\.\d+(?:\.\d+)?");
        var guessedMc = mcMatch.Success ? mcMatch.Value : version.MinecraftVersion;

        var nameBox = new TextBox { Header = "新 Mod 集名称", Text = folderName };
        var mcBox = new TextBox { Header = "MC 版本（可选，留空不限）", Text = guessedMc };
        var loaderItems = new[] { "不限", "Fabric", "NeoForge", "Forge", "Quilt" };
        var loaderCombo = new ComboBox
        {
            Header = "加载器（可选）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = loaderItems,
            SelectedIndex = version.Loader switch
            {
                ModLoader.Fabric => 1,
                ModLoader.NeoForge => 2,
                ModLoader.Forge => 3,
                ModLoader.Quilt => 4,
                _ => 0,
            },
        };
        var isFirstProfile = !HasAnyProfiles;
        var activateCheck = new CheckBox
        {
            Content = "导入后立即切换为当前 Mod 集",
            IsChecked = isFirstProfile,
            IsEnabled = !isFirstProfile,
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = $"将在该文件夹中导入 {files.Count} 个 Mod 到 modslibrary 仓库（不会修改或删除源文件夹）。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(nameBox);
        panel.Children.Add(mcBox);
        panel.Children.Add(loaderCombo);
        panel.Children.Add(activateCheck);

        var dialog = new ContentDialog
        {
            Title = "从文件夹导入 Mod 集",
            Content = panel,
            PrimaryButtonText = "导入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow?.Content?.XamlRoot,
        };

        if (await _dialogs.ShowCustomAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var profileName = nameBox.Text?.Trim() ?? "";
        if (profileName.Length == 0)
        {
            ErrorMessage = "Mod 集名称不能为空。";
            return;
        }

        ModLoader? loader = loaderCombo.SelectedIndex switch
        {
            1 => ModLoader.Fabric,
            2 => ModLoader.NeoForge,
            3 => ModLoader.Forge,
            4 => ModLoader.Quilt,
            _ => null,
        };
        var mcVersion = string.IsNullOrWhiteSpace(mcBox.Text) ? null : mcBox.Text.Trim();
        var activate = isFirstProfile || activateCheck.IsChecked == true;

        var gameDirectory = EffectiveGameDirectory;
        var modsDir = Path.Combine(gameDirectory, ContentFolders.GetFolderName(ContentKind.Mods));
        var libDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);

        try
        {
            using var _ = SuppressFileWatcher();
            Directory.CreateDirectory(libDir);

            var entries = await Task.Run(() =>
            {
                var list = new List<ModProfileEntry>(files.Count);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var src in files)
                {
                    var baseName = ModProfileService.NormalizeBaseFileName(src);
                    if (!seen.Add(baseName))
                    {
                        continue;
                    }

                    var inMods = Path.Combine(modsDir, baseName);
                    var inLib = Path.Combine(libDir, baseName);
                    if (!File.Exists(inMods) && !File.Exists(inLib))
                    {
                        File.Copy(src, inLib, overwrite: false);
                    }

                    list.Add(new ModProfileEntry { FileName = baseName });
                }

                return list;
            });

            var created = _modProfiles.CreateProfile(gameDirectory, profileName, mcVersion, loader, entries, activate: false);
            if (activate)
            {
                _modProfiles.SwitchProfile(gameDirectory, created.Id);
            }

            IsViewingAllProfilesOverview = false;
            _viewingProfileId = created.Id;
            _initialViewSelected = true;
            ReloadPacks(reconcileActiveProfile: !activate);
            StatusMessage = activate
                ? $"已从文件夹导入并切换至「{created.Name}」（{created.Entries.Count} 个 Mod）。"
                : $"已从文件夹导入 Mod 集「{created.Name}」（{created.Entries.Count} 个 Mod）。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "从文件夹导入 Mod 集失败: {Dir}", folderPath);
            ErrorMessage = ex.Message;
        }
    }

    private sealed record MemberPickerRow(
        string BaseFileName,
        string DisplayName,
        string VersionText,
        string? ModId,
        string RawFileName,
        bool InitiallyChecked);

    [RelayCommand]
    private void OpenModsLibrary()
    {
        if (string.IsNullOrWhiteSpace(EffectiveGameDirectory))
        {
            return;
        }

        var libDir = ContentFolders.GetModsLibraryDirectory(EffectiveGameDirectory);
        _content.OpenDirectory(libDir, createIfMissing: true);
        EnsureWatcher();
    }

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
        var previousKind = Section.Kind;
        if (parameter is string key)
        {
            Section = ContentSectionInfo.FromKey(key);
        }

        Columns.Configure(Section.Kind, GetSavedColumnsForKind(Section.Kind));
        UpdateAvailableStateFilters();
        if (Section.Kind != previousKind)
        {
            ClearTableFiltersInternal(apply: false);
            SortColumn = ContentSortColumn.Name;
            SortDescending = false;
        }

        _initialViewSelected = false;
        _viewingProfileId = null;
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
            StopContentWatcher();
        }
        else if (_watcher is null || !string.Equals(_watchedDirectory, dir, StringComparison.OrdinalIgnoreCase))
        {
            StopContentWatcher();
            _watcher = CreateWatcher(dir);
            _watchedDirectory = _watcher is not null ? dir : null;
        }

        if (Section.Kind == ContentKind.Mods && !string.IsNullOrWhiteSpace(EffectiveGameDirectory))
        {
            var libDir = ContentFolders.GetModsLibraryDirectory(EffectiveGameDirectory);
            if (!Directory.Exists(libDir))
            {
                StopLibraryWatcher();
            }
            else if (_libraryWatcher is null || !string.Equals(_watchedLibraryDirectory, libDir, StringComparison.OrdinalIgnoreCase))
            {
                StopLibraryWatcher();
                _libraryWatcher = CreateWatcher(libDir);
                _watchedLibraryDirectory = _libraryWatcher is not null ? libDir : null;
            }
        }
        else
        {
            StopLibraryWatcher();
        }
    }

    private FileSystemWatcher? CreateWatcher(string dir)
    {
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
            return watcher;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "监听目录变动失败: {Dir}", dir);
            return null;
        }
    }

    private void StopWatcher()
    {
        _watcherDebounceCts?.Cancel();
        _watcherDebounceCts?.Dispose();
        _watcherDebounceCts = null;

        StopContentWatcher();
        StopLibraryWatcher();
    }

    private void StopContentWatcher()
    {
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

    private void StopLibraryWatcher()
    {
        if (_libraryWatcher is { } watcher)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnDirectoryEntryChanged;
            watcher.Deleted -= OnDirectoryEntryChanged;
            watcher.Renamed -= OnDirectoryEntryChanged;
            watcher.Changed -= OnDirectoryEntryChanged;
            watcher.Dispose();
            _libraryWatcher = null;
        }

        _watchedLibraryDirectory = null;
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

    partial void OnOnlyShowCurrentProfileChanged(bool value) => ApplyFilter();

    partial void OnSelectedProfileChoiceChanged(ModProfileChoiceItem? value)
    {
        if (_suppressProfileChange || value is null || !IsModsSection)
        {
            return;
        }

        if (string.Equals(value.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = SwitchProfileInteractiveAsync(value);
    }

    private async Task SwitchProfileInteractiveAsync(ModProfileChoiceItem? target)
    {
        if (target is null || !target.IsRealProfile || ActiveVersion is not { } version)
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var previousId = _activeProfileId;

        var config = _modProfiles.Load(gameDirectory);
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Id, target.Id, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            RefreshProfileState();
            return;
        }

        var compat = _modProfiles.CheckCompatibility(profile, version);
        if (!compat.IsCompatible)
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Mod 集环境不匹配",
                compat.WarningMessage ?? "当前 Mod 集与目标版本环境不匹配，仍要切换吗？",
                "仍要切换",
                "取消");
            if (!confirmed)
            {
                RestoreSelectedProfileChoice(previousId);
                return;
            }
        }

        try
        {
            using var _ = SuppressFileWatcher();
            ErrorMessage = null;
            var result = _modProfiles.SwitchProfile(gameDirectory, target.Id!);

            // 若当前版本已显式绑定过默认 Mod 集，手动切换后同步更新绑定，避免立即启动时又被切回去
            if (result.ActiveProfileId is not null && !string.IsNullOrWhiteSpace(version.DefaultModProfileId))
            {
                version.DefaultModProfileId = result.ActiveProfileId;
                await _versions.SaveSettingsAsync(version);
            }

            if (result.ActiveProfileId is not null)
            {
                _viewingProfileId = result.ActiveProfileId;
                _initialViewSelected = true;
            }

            ReloadPacks(reconcileActiveProfile: false);
            var missingNote = result.MissingFiles.Count > 0 ? $"，缺失 {result.MissingFiles.Count} 项" : "";
            StatusMessage = $"已切换至「{result.ActiveProfileName}」：启用 {result.EnabledCount}，移入仓库 {result.DisabledCount}{missingNote}。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换 Mod 集失败: {ProfileId}", target.Id);
            ErrorMessage = ex.Message;
            RestoreSelectedProfileChoice(previousId);
        }
    }

    private void RestoreSelectedProfileChoice(string? profileId)
    {
        _suppressProfileChange = true;
        try
        {
            SelectedProfileChoice = ProfileChoices.FirstOrDefault(p =>
                                        string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
                                    ?? ProfileChoices.FirstOrDefault();
        }
        finally
        {
            _suppressProfileChange = false;
        }
    }

    private void RefreshProfileState()
    {
        _missingProfileFiles.Clear();
        _activeProfileFileNames.Clear();
        _cachedProfiles.Clear();

        if (!IsModsSection || ActiveVersion is not { } version || string.IsNullOrWhiteSpace(EffectiveGameDirectory))
        {
            _activeProfileId = null;
            _viewingProfileId = null;
            _viewingProfileFileNames.Clear();
            _suppressProfileChange = true;
            try
            {
                ProfileChoices.Clear();
                SidebarProfiles.Clear();
                SelectedProfileChoice = null;
            }
            finally
            {
                _suppressProfileChange = false;
            }

            OnlyShowCurrentProfile = false;
            OnPropertyChanged(nameof(HasAnyProfiles));
            OnPropertyChanged(nameof(HasMissingProfileEntries));
            OnPropertyChanged(nameof(MissingProfileEntriesText));
            NotifyWorkspaceHeader();
            NotifyBannerNotice();
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var config = _modProfiles.Load(gameDirectory);
        _activeProfileId = config.ActiveProfileId;

        var sortedProfiles = config.Profiles
            .OrderByDescending(p => string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => p.IsEnvironmentCompatible(version))
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _cachedProfiles = sortedProfiles;

        if (!_initialViewSelected)
        {
            _initialViewSelected = true;
            _viewingProfileId = !string.IsNullOrWhiteSpace(_activeProfileId)
                                && sortedProfiles.Any(p => string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase))
                ? _activeProfileId
                : null;
        }
        else if (_viewingProfileId is not null
                 && !sortedProfiles.Any(p => string.Equals(p.Id, _viewingProfileId, StringComparison.OrdinalIgnoreCase)))
        {
            _viewingProfileId = null;
        }

        _suppressProfileChange = true;
        try
        {
            ProfileChoices.Clear();
            SidebarProfiles.Clear();
            foreach (var profile in sortedProfiles)
            {
                var item = ModProfileChoiceItem.FromProfile(profile, version, _activeProfileId);
                ProfileChoices.Add(item);
                SidebarProfiles.Add(item);
            }

            SelectedProfileChoice = ProfileChoices.FirstOrDefault(p =>
                                        string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _suppressProfileChange = false;
        }

        RebuildViewingProfileFileNames();
        SyncSidebarSelectionVisuals();

        if (_activeProfileId is null)
        {
            OnlyShowCurrentProfile = false;
        }

        // 建立文件名 -> 所属 Mod 集名称列表映射
        var membershipMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in sortedProfiles)
        {
            var isCurrent = string.Equals(profile.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase);
            foreach (var entry in profile.Entries)
            {
                var baseName = ModProfileService.NormalizeBaseFileName(entry.FileName);
                if (baseName.Length == 0)
                {
                    continue;
                }

                if (isCurrent)
                {
                    _activeProfileFileNames.Add(baseName);
                }

                if (!membershipMap.TryGetValue(baseName, out var list))
                {
                    list = [];
                    membershipMap[baseName] = list;
                }

                list.Add(profile.Name);
            }
        }

        var diskFiles = new HashSet<string>(
            _allItems.Where(i => !i.Pack.IsDirectory).Select(i => ModProfileService.NormalizeBaseFileName(i.Pack.Name)),
            StringComparer.OrdinalIgnoreCase);

        if (_activeProfileId is not null)
        {
            var activeProfile = sortedProfiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase));
            if (activeProfile is not null)
            {
                foreach (var entry in activeProfile.Entries)
                {
                    var baseName = ModProfileService.NormalizeBaseFileName(entry.FileName);
                    if (baseName.Length > 0 && !diskFiles.Contains(baseName))
                    {
                        _missingProfileFiles.Add(baseName);
                    }
                }
            }
        }

        foreach (var item in _allItems)
        {
            var baseName = ModProfileService.NormalizeBaseFileName(item.Pack.Name);
            item.SetProfileNames(membershipMap.TryGetValue(baseName, out var names) ? names : []);
        }

        OnPropertyChanged(nameof(HasAnyProfiles));
        OnPropertyChanged(nameof(HasMissingProfileEntries));
        OnPropertyChanged(nameof(MissingProfileEntriesText));
        RefreshAvailableTableFilters();
        NotifyWorkspaceHeader();
        NotifyBannerNotice();
    }

    public bool IsFileInProfile(ContentListItemViewModel item, string profileId)
    {
        if (!IsModsSection || string.IsNullOrWhiteSpace(profileId))
        {
            return false;
        }

        var profiles = _modProfiles.GetProfilesForFile(EffectiveGameDirectory, item.Pack.Name);
        return profiles.Any(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
    }

    public void ToggleItemProfileMembership(ContentListItemViewModel item, string profileId, bool included)
    {
        if (!IsModsSection || ActiveVersion is null)
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        if (string.Equals(profileId, _activeProfileId, StringComparison.OrdinalIgnoreCase))
        {
            if (item.IsEnabled != included)
            {
                TogglePackEnabled(item);
            }

            return;
        }

        try
        {
            _modProfiles.SetFileMembership(gameDirectory, profileId, item.Pack.Name, item.Metadata.ModId, item.DisplayName, included);
            RefreshProfileState();
            RefreshDuplicateStates();
            StatusMessage = included
                ? $"已将 {item.DisplayName} 加入目标 Mod 集。"
                : $"已将 {item.DisplayName} 移出目标 Mod 集。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "修改 Mod 集归属失败");
            ErrorMessage = ex.Message;
        }
    }

    public void AddSelectedToProfile(string profileId)
    {
        if (!IsModsSection || _selectedItems.Count == 0)
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var isCurrent = string.Equals(profileId, _activeProfileId, StringComparison.OrdinalIgnoreCase);

        if (isCurrent)
        {
            SetEnabledBatch(_selectedItems.Where(i => i.CanToggle).ToList(), enabled: true);
            return;
        }

        var count = 0;
        foreach (var item in _selectedItems)
        {
            if (item.Pack.IsDirectory)
            {
                continue;
            }

            if (_modProfiles.SetFileMembership(gameDirectory, profileId, item.Pack.Name, item.Metadata.ModId, item.DisplayName, included: true))
            {
                count++;
            }
        }

        RefreshProfileState();
        RefreshDuplicateStates();
        StatusMessage = count > 0 ? $"已将 {count} 个模组加入目标 Mod 集。" : "所选模组已在该 Mod 集中。";
    }

    [RelayCommand]
    private void CleanMissingProfileEntries()
    {
        if (!IsModsSection || _activeProfileId is null)
        {
            return;
        }

        var removed = _modProfiles.RemoveMissingEntries(EffectiveGameDirectory, _activeProfileId);
        RefreshProfileState();
        StatusMessage = removed > 0 ? $"已清理 {removed} 条缺失的文件记录。" : "没有需要清理的缺失记录。";
    }

    [RelayCommand]
    private async Task CreateProfileAsync()
    {
        if (!IsModsSection || ActiveVersion is not { } version)
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var config = _modProfiles.Load(gameDirectory);

        var nameBox = new TextBox { Header = "Mod 集名称", PlaceholderText = "例如：生电、RPG · 机械动力" };
        var mcBox = new TextBox { Header = "MC 版本（可选，留空表示不限）", Text = version.MinecraftVersion };
        var loaderItems = new[] { "不限", "Fabric", "NeoForge", "Forge", "Quilt" };
        var loaderCombo = new ComboBox
        {
            Header = "加载器（可选）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = loaderItems,
            SelectedIndex = version.Loader switch
            {
                ModLoader.Fabric => 1,
                ModLoader.NeoForge => 2,
                ModLoader.Forge => 3,
                ModLoader.Quilt => 4,
                _ => 0,
            },
        };

        var sourceOptions = new[]
        {
            "从当前已启用的 Mod 保存",
            "复制现有 Mod 集",
            "新建空白 Mod 集",
        };
        var sourceRadios = new RadioButtons
        {
            Header = "创建方式",
            ItemsSource = sourceOptions,
            SelectedIndex = 0,
        };

        var existingCombo = new ComboBox
        {
            Header = "要复制的 Mod 集",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = config.Profiles,
            DisplayMemberPath = "Name",
            SelectedIndex = config.Profiles.Count > 0 ? 0 : -1,
            Visibility = Visibility.Collapsed,
        };
        sourceRadios.SelectionChanged += (_, _) =>
        {
            existingCombo.Visibility = sourceRadios.SelectedIndex == 1 && config.Profiles.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        };

        var isFirstProfile = config.Profiles.Count == 0;
        var activateCheck = new CheckBox
        {
            Content = "创建后立即切换为当前 Mod 集",
            IsChecked = true,
            IsEnabled = !isFirstProfile,
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(nameBox);
        panel.Children.Add(mcBox);
        panel.Children.Add(loaderCombo);
        panel.Children.Add(sourceRadios);
        panel.Children.Add(existingCombo);
        panel.Children.Add(activateCheck);

        var dialog = new ContentDialog
        {
            Title = "新建 Mod 集",
            Content = panel,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow?.Content?.XamlRoot,
        };

        if (await _dialogs.ShowCustomAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var name = nameBox.Text?.Trim() ?? "";
        if (name.Length == 0)
        {
            ErrorMessage = "Mod 集名称不能为空。";
            return;
        }

        ModLoader? loader = loaderCombo.SelectedIndex switch
        {
            1 => ModLoader.Fabric,
            2 => ModLoader.NeoForge,
            3 => ModLoader.Forge,
            4 => ModLoader.Quilt,
            _ => null,
        };
        var mcVersion = string.IsNullOrWhiteSpace(mcBox.Text) ? null : mcBox.Text.Trim();
        var activate = isFirstProfile || activateCheck.IsChecked == true;

        try
        {
            using var _ = SuppressFileWatcher();
            ModProfile created;
            if (sourceRadios.SelectedIndex == 1 && existingCombo.SelectedItem is ModProfile sourceProfile)
            {
                created = _modProfiles.DuplicateProfile(gameDirectory, sourceProfile.Id, name);
                created = _modProfiles.UpdateProfileMetadata(gameDirectory, created.Id, name, mcVersion, loader);
            }
            else if (sourceRadios.SelectedIndex == 2)
            {
                created = _modProfiles.CreateProfile(gameDirectory, name, mcVersion, loader, [], activate: false);
            }
            else
            {
                created = _modProfiles.CreateFromCurrentEnabled(gameDirectory, name, version, _metadataReader, activate: false);
                created = _modProfiles.UpdateProfileMetadata(gameDirectory, created.Id, name, mcVersion, loader);
            }

            if (activate)
            {
                _modProfiles.SwitchProfile(gameDirectory, created.Id);
                _viewingProfileId = created.Id;
                _initialViewSelected = true;
                IsViewingAllProfilesOverview = false;
            }

            ReloadPacks(reconcileActiveProfile: !activate);
            StatusMessage = activate
                ? $"已创建并切换至 Mod 集「{created.Name}」。"
                : $"已创建 Mod 集「{created.Name}」。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建 Mod 集失败");
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ManageProfilesAsync()
    {
        if (!IsModsSection)
        {
            return;
        }

        var gameDirectory = EffectiveGameDirectory;
        var config = _modProfiles.Load(gameDirectory);
        if (config.Profiles.Count == 0)
        {
            StatusMessage = "当前目录还没有 Mod 集，先点「新建」创建一个吧。";
            return;
        }

        var items = new ObservableCollection<ModProfileChoiceItem>(
            config.Profiles.Select(p => ModProfileChoiceItem.FromProfile(p, ActiveVersion, config.ActiveProfileId)));

        var listView = new ListView
        {
            ItemsSource = items,
            DisplayMemberPath = "DisplayText",
            SelectedIndex = 0,
            MaxHeight = 260,
            SelectionMode = ListViewSelectionMode.Single,
        };

        var actionButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var editBtn = new Button { Content = "重命名 / 改环境" };
        var dupBtn = new Button { Content = "复制" };
        var delBtn = new Button { Content = "删除" };
        actionButtons.Children.Add(editBtn);
        actionButtons.Children.Add(dupBtn);
        actionButtons.Children.Add(delBtn);

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = "选择一个 Mod 集进行管理（删除 Mod 集不会删除磁盘上的 Mod 文件）。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(listView);
        panel.Children.Add(actionButtons);

        var dialog = new ContentDialog
        {
            Title = "管理 Mod 集",
            Content = panel,
            CloseButtonText = "完成",
            XamlRoot = App.MainWindow?.Content?.XamlRoot,
        };

        string? pendingAction = null;
        ModProfileChoiceItem? targetChoice = null;
        editBtn.Click += (_, _) =>
        {
            if (listView.SelectedItem is ModProfileChoiceItem c)
            {
                pendingAction = "edit";
                targetChoice = c;
                dialog.Hide();
            }
        };
        dupBtn.Click += (_, _) =>
        {
            if (listView.SelectedItem is ModProfileChoiceItem c)
            {
                pendingAction = "dup";
                targetChoice = c;
                dialog.Hide();
            }
        };
        delBtn.Click += (_, _) =>
        {
            if (listView.SelectedItem is ModProfileChoiceItem c)
            {
                pendingAction = "del";
                targetChoice = c;
                dialog.Hide();
            }
        };

        await _dialogs.ShowCustomAsync(dialog);

        if (pendingAction is null || targetChoice?.Id is not { } targetId)
        {
            return;
        }

        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        if (pendingAction == "edit")
        {
            await EditProfileMetadataInteractiveAsync(gameDirectory, profile);
        }
        else if (pendingAction == "dup")
        {
            var newName = await _dialogs.ShowInputAsync("复制 Mod 集", $"请输入「{profile.Name}」副本的名称：", $"{profile.Name} 副本");
            if (!string.IsNullOrWhiteSpace(newName))
            {
                _modProfiles.DuplicateProfile(gameDirectory, profile.Id, newName);
                RefreshProfileState();
                StatusMessage = $"已复制生成「{newName.Trim()}」。";
            }
        }
        else if (pendingAction == "del")
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "删除 Mod 集",
                $"确定要删除 Mod 集「{profile.Name}」吗？\n磁盘上的 .jar 文件不会被删除。",
                "删除",
                "取消");
            if (confirmed)
            {
                var wasActive = string.Equals(profile.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase);
                try
                {
                    using var _ = SuppressFileWatcher();
                    ErrorMessage = null;
                    _modProfiles.DeleteProfile(gameDirectory, profile.Id);

                    var afterConfig = _modProfiles.Load(gameDirectory);
                    var nextActive = string.IsNullOrWhiteSpace(afterConfig.ActiveProfileId)
                        ? null
                        : afterConfig.Profiles.FirstOrDefault(p => string.Equals(p.Id, afterConfig.ActiveProfileId, StringComparison.OrdinalIgnoreCase));

                    if (string.Equals(_viewingProfileId, profile.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        _viewingProfileId = nextActive?.Id;
                    }

                    if (wasActive)
                    {
                        ReloadPacks(reconcileActiveProfile: false);
                    }
                    else
                    {
                        RefreshProfileState();
                        RefreshDuplicateStates();
                        ApplyFilter();
                    }

                    StatusMessage = wasActive && nextActive is not null
                        ? $"已删除 Mod 集「{profile.Name}」，并已切换至「{nextActive.Name}」。"
                        : $"已删除 Mod 集「{profile.Name}」。";
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "删除 Mod 集失败: {ProfileId}", profile.Id);
                    ErrorMessage = ex.Message;
                }
            }
        }
    }

    private async Task EditProfileMetadataInteractiveAsync(string gameDirectory, ModProfile profile)
    {
        var nameBox = new TextBox { Header = "Mod 集名称", Text = profile.Name };
        var mcBox = new TextBox { Header = "MC 版本（可选，留空表示不限）", Text = profile.MinecraftVersion ?? "" };
        var loaderItems = new[] { "不限", "Fabric", "NeoForge", "Forge", "Quilt" };
        var loaderCombo = new ComboBox
        {
            Header = "加载器（可选）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = loaderItems,
            SelectedIndex = profile.Loader switch
            {
                ModLoader.Fabric => 1,
                ModLoader.NeoForge => 2,
                ModLoader.Forge => 3,
                ModLoader.Quilt => 4,
                _ => 0,
            },
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(nameBox);
        panel.Children.Add(mcBox);
        panel.Children.Add(loaderCombo);

        var dialog = new ContentDialog
        {
            Title = "编辑 Mod 集",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow?.Content?.XamlRoot,
        };

        if (await _dialogs.ShowCustomAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var newName = nameBox.Text?.Trim() ?? "";
        if (newName.Length == 0)
        {
            ErrorMessage = "Mod 集名称不能为空。";
            return;
        }

        ModLoader? loader = loaderCombo.SelectedIndex switch
        {
            1 => ModLoader.Fabric,
            2 => ModLoader.NeoForge,
            3 => ModLoader.Forge,
            4 => ModLoader.Quilt,
            _ => null,
        };

        _modProfiles.UpdateProfileMetadata(
            gameDirectory,
            profile.Id,
            newName,
            string.IsNullOrWhiteSpace(mcBox.Text) ? null : mcBox.Text.Trim(),
            loader);

        RefreshProfileState();
        StatusMessage = $"已更新 Mod 集「{newName}」。";
    }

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

    private void ReloadPacks(bool reconcileActiveProfile = true)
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

        if (kind == ContentKind.Mods && reconcileActiveProfile && !string.IsNullOrWhiteSpace(EffectiveGameDirectory))
        {
            try
            {
                _modProfiles.ReconcileActiveProfile(EffectiveGameDirectory, _metadataReader);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "同步当前 Mod 集与 mods 目录失败");
            }
        }

        try
        {
            var packs = _content.List(kind, EffectiveGameDirectory);
            foreach (var pack in packs)
            {
                _allItems.Add(new ContentListItemViewModel(kind, pack, canToggle, translations: _translations, columns: Columns));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取 {Kind} 目录失败", kind);
            ErrorMessage = $"读取 {ContentFolders.GetFolderName(kind)} 失败：{ex.Message}";
        }

        EnsureWatcher();
        RefreshProfileState();
        RefreshBackupSummary();
        RefreshDuplicateStates();
        RefreshAvailableTableFilters();
        RefreshSummaryCounts();
        SortAllItems();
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
            RefreshAvailableTableFilters();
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
            RefreshAvailableTableFilters();
            SortAllItems();
            if (_selectedItems.Count == 0)
            {
                ApplyFilter();
            }
        }
        else
        {
            RefreshDuplicateStates();
            RefreshAvailableTableFilters();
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
            var gameDirectory = EffectiveGameDirectory;
            var oldName = item.Pack.Name;
            var updateMode = ModProfileUpdateMode.SyncAllReferencingProfiles;
            var keepOldInLibrary = false;
            var protectedFiles = Section.Kind == ContentKind.Mods
                ? _modProfiles.GetProtectedFileNames(gameDirectory)
                : null;

            if (Section.Kind == ContentKind.Mods)
            {
                var otherProfiles = _modProfiles.GetOtherProfilesForFile(gameDirectory, oldName);
                if (otherProfiles.Count > 0)
                {
                    var names = string.Join("、", otherProfiles.Select(p => p.Name));
                    var (confirmed, syncAll) = await _dialogs.ShowConfirmWithCheckBoxAsync(
                        "更新共享 Mod 文件",
                        $"此文件同时被其他 Mod 集引用：{names}。\n是否将所有引用集同步更新至新版本？",
                        "同步更新上述 Mod 集（取消勾选则将旧文件保留在 modslibrary 供其他集继续使用）",
                        "更新",
                        "取消",
                        defaultChecked: true);
                    if (!confirmed)
                    {
                        return;
                    }

                    updateMode = syncAll
                        ? ModProfileUpdateMode.SyncAllReferencingProfiles
                        : ModProfileUpdateMode.ForkCurrentProfileOnly;
                    keepOldInLibrary = !syncAll;
                }
            }

            using var _ = SuppressFileWatcher();
            IsUpdatingAny = true;
            item.IsUpdating = true;
            ErrorMessage = null;

            var siblings = FindSameIdentitySiblings(item, protectedFiles);
            var extraPacks = siblings.Select(s => s.Pack).ToList();

            var result = await _updates.ApplyUpdateAsync(
                Section.Kind,
                gameDirectory,
                item.Pack,
                match,
                candidate,
                extraPacks,
                ActiveVersion,
                keepOldInLibrary);

            if (Section.Kind == ContentKind.Mods)
            {
                _modProfiles.OnFileReplaced(
                    gameDirectory,
                    oldName,
                    result.Pack.Name,
                    result.Metadata.ModId,
                    result.OnlineMatch.Project.Title,
                    updateMode);
                RefreshProfileState();
            }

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

            StatusMessage = keepOldInLibrary
                ? $"已仅在当前集将 {item.DisplayName} 更新至 {result.OnlineMatch.VersionNumber ?? candidate.Name}（旧版已保留至 modslibrary）。"
                : $"已将 {item.DisplayName} 更新至 {result.OnlineMatch.VersionNumber ?? candidate.Name}（旧版已备份为 .bak）。";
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

        var gameDirectory = EffectiveGameDirectory;
        var updateMode = ModProfileUpdateMode.SyncAllReferencingProfiles;
        var keepOldInLibrary = false;
        var protectedFiles = Section.Kind == ContentKind.Mods
            ? _modProfiles.GetProtectedFileNames(gameDirectory)
            : null;

        var sharedOtherNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Section.Kind == ContentKind.Mods)
        {
            foreach (var target in targets)
            {
                foreach (var other in _modProfiles.GetOtherProfilesForFile(gameDirectory, target.Pack.Name))
                {
                    sharedOtherNames.Add(other.Name);
                }
            }
        }

        if (sharedOtherNames.Count > 0)
        {
            body += $"\n\n其中部分文件同时被其他 Mod 集引用：{string.Join("、", sharedOtherNames)}。";
            var (confirmed, syncAll) = await _dialogs.ShowConfirmWithCheckBoxAsync(
                confirmTitle,
                body,
                "同步更新上述 Mod 集（取消勾选则将旧文件保留在 modslibrary 供其他集继续使用）",
                confirmPrimaryText,
                "取消",
                defaultChecked: true);
            if (!confirmed)
            {
                return;
            }

            updateMode = syncAll
                ? ModProfileUpdateMode.SyncAllReferencingProfiles
                : ModProfileUpdateMode.ForkCurrentProfileOnly;
            keepOldInLibrary = !syncAll;
        }
        else if (!await _dialogs.ShowConfirmAsync(confirmTitle, body, confirmPrimaryText, "取消"))
        {
            return;
        }

        IsUpdatingAny = true;
        ErrorMessage = null;
        var updated = 0;
        var errors = new List<string>();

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
                    var oldName = item.Pack.Name;
                    var siblings = FindSameIdentitySiblings(item, protectedFiles);
                    var extraPacks = siblings.Select(s => s.Pack).ToList();
                    var result = await _updates.ApplyUpdateAsync(
                        Section.Kind, gameDirectory, item.Pack, match, candidate, extraPacks, ActiveVersion, keepOldInLibrary);
                    if (Section.Kind == ContentKind.Mods)
                    {
                        _modProfiles.OnFileReplaced(
                            gameDirectory,
                            oldName,
                            result.Pack.Name,
                            result.Metadata.ModId,
                            result.OnlineMatch.Project.Title,
                            updateMode);
                    }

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

        if (Section.Kind == ContentKind.Mods)
        {
            RefreshProfileState();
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
        var col = SortColumn;
        var desc = SortDescending;

        _allItems.Sort((a, b) =>
        {
            var cmp = col switch
            {
                ContentSortColumn.Version => StringComparer.CurrentCultureIgnoreCase.Compare(a.VersionCellText, b.VersionCellText),
                ContentSortColumn.McVersion => CompareMcVersionCell(a, b),
                ContentSortColumn.Loader => StringComparer.CurrentCultureIgnoreCase.Compare(a.LoaderCellText, b.LoaderCellText),
                ContentSortColumn.Profiles => StringComparer.CurrentCultureIgnoreCase.Compare(a.ProfilesCellText, b.ProfilesCellText),
                ContentSortColumn.GameMode => StringComparer.CurrentCultureIgnoreCase.Compare(a.GameModeCellText, b.GameModeCellText),
                ContentSortColumn.Datapacks => (a.Metadata.DatapackCount ?? -1).CompareTo(b.Metadata.DatapackCount ?? -1),
                ContentSortColumn.Seed => StringComparer.OrdinalIgnoreCase.Compare(a.SeedCellText, b.SeedCellText),
                ContentSortColumn.Status => StringComparer.CurrentCultureIgnoreCase.Compare(a.StatusCellText, b.StatusCellText),
                ContentSortColumn.Author => StringComparer.CurrentCultureIgnoreCase.Compare(a.AuthorCellText, b.AuthorCellText),
                ContentSortColumn.Size => a.Pack.SizeBytes.CompareTo(b.Pack.SizeBytes),
                ContentSortColumn.ModifiedAt => Nullable.Compare(a.EffectiveTimestamp, b.EffectiveTimestamp),
                ContentSortColumn.FileName => StringComparer.CurrentCultureIgnoreCase.Compare(a.FileNameCellText, b.FileNameCellText),
                _ => StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName),
            };

            if (cmp != 0)
            {
                return desc ? -cmp : cmp;
            }

            var byName = StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
            return byName != 0
                ? byName
                : StringComparer.CurrentCultureIgnoreCase.Compare(a.Pack.Name, b.Pack.Name);
        });
    }

    private static int CompareMcVersionCell(ContentListItemViewModel a, ContentListItemViewModel b)
    {
        if (!a.HasMcVersion && !b.HasMcVersion) return 0;
        if (!a.HasMcVersion) return 1;
        if (!b.HasMcVersion) return -1;
        return ContentMetadata.CompareMcVersionStrings(a.McVersionText, b.McVersionText);
    }

    [RelayCommand]
    private void SortByColumn(string? columnName)
    {
        if (!Enum.TryParse<ContentSortColumn>(columnName, ignoreCase: true, out var column))
        {
            return;
        }

        if (SortColumn == column)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            SortDescending = column is ContentSortColumn.Size or ContentSortColumn.ModifiedAt or ContentSortColumn.Datapacks;
        }

        SortAllItems();
        ApplyFilter();
    }

    [RelayCommand]
    private void ClearTableFilters() => ClearTableFiltersInternal(apply: true);

    [RelayCommand]
    private void ResetTableColumns() => Columns.ResetDefaults();

    private void ClearTableFiltersInternal(bool apply)
    {
        _suppressTableFilterChange = true;
        try
        {
            FilterMcVersion = FilterAllOption;
            FilterLoader = FilterAllOption;
            FilterState = FilterAllOption;
            FilterProfile = FilterAllOption;
            FilterGameMode = FilterAllOption;
        }
        finally
        {
            _suppressTableFilterChange = false;
        }

        NotifyTableFiltersChanged();
        if (apply)
        {
            ApplyFilter();
        }
    }

    partial void OnFilterMcVersionChanged(string value)
    {
        if (_suppressTableFilterChange) return;
        if (string.IsNullOrWhiteSpace(value)) { FilterMcVersion = FilterAllOption; return; }
        NotifyTableFiltersChanged();
        ApplyFilter();
    }

    partial void OnFilterLoaderChanged(string value)
    {
        if (_suppressTableFilterChange) return;
        if (string.IsNullOrWhiteSpace(value)) { FilterLoader = FilterAllOption; return; }
        NotifyTableFiltersChanged();
        ApplyFilter();
    }

    partial void OnFilterStateChanged(string value)
    {
        if (_suppressTableFilterChange) return;
        if (string.IsNullOrWhiteSpace(value)) { FilterState = FilterAllOption; return; }
        NotifyTableFiltersChanged();
        ApplyFilter();
    }

    partial void OnFilterProfileChanged(string value)
    {
        if (_suppressTableFilterChange) return;
        if (string.IsNullOrWhiteSpace(value)) { FilterProfile = FilterAllOption; return; }
        NotifyTableFiltersChanged();
        ApplyFilter();
    }

    partial void OnFilterGameModeChanged(string value)
    {
        if (_suppressTableFilterChange) return;
        if (string.IsNullOrWhiteSpace(value)) { FilterGameMode = FilterAllOption; return; }
        NotifyTableFiltersChanged();
        ApplyFilter();
    }

    private void NotifyTableFiltersChanged()
    {
        OnPropertyChanged(nameof(HasActiveTableFilters));
        OnPropertyChanged(nameof(ActiveTableFilterCount));
        OnPropertyChanged(nameof(ActiveTableFilterCountText));
        OnPropertyChanged(nameof(ActiveTableFilterSummary));
        OnPropertyChanged(nameof(FunnelButtonTooltip));
    }

    private void UpdateAvailableStateFilters()
    {
        var disabledLabel = Section.Kind == ContentKind.Mods ? "仅仓库 / 已禁用" : "仅已禁用";
        var desired = new List<string> { FilterAllOption, "仅已启用", disabledLabel };
        SyncObservableStringList(AvailableStateFilters, desired);
        if (!desired.Contains(FilterState, StringComparer.Ordinal))
        {
            _suppressTableFilterChange = true;
            try { FilterState = FilterAllOption; }
            finally { _suppressTableFilterChange = false; }
        }
    }

    private void RefreshAvailableTableFilters()
    {
        _suppressTableFilterChange = true;
        try
        {
            // MC 版本 / 格式
            var mcVersions = _allItems
                .SelectMany(i => i.GetFilterMcVersionTags())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(v => v, Comparer<string>.Create(ContentMetadata.CompareMcVersionStrings))
                .ToList();
            var mcList = new List<string> { FilterAllOption };
            mcList.AddRange(mcVersions);
            if (_allItems.Any(i => !i.HasMcVersion))
            {
                mcList.Add(FilterUnknownOption);
            }
            SyncObservableStringList(AvailableMcVersionFilters, mcList);
            if (!mcList.Contains(FilterMcVersion, StringComparer.OrdinalIgnoreCase))
            {
                FilterMcVersion = FilterAllOption;
            }

            // 加载器（仅 Mods）
            var loaders = _allItems
                .Where(i => i.HasLoader)
                .Select(i => i.LoaderCellText)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var loaderList = new List<string> { FilterAllOption };
            loaderList.AddRange(loaders);
            if (_allItems.Any(i => !i.HasLoader))
            {
                loaderList.Add(FilterUnknownOption);
            }
            SyncObservableStringList(AvailableLoaderFilters, loaderList);
            if (!loaderList.Contains(FilterLoader, StringComparer.OrdinalIgnoreCase))
            {
                FilterLoader = FilterAllOption;
            }

            // 所属 Mod 集（仅 Mods）
            var profileList = new List<string> { FilterAllOption };
            profileList.AddRange(_cachedProfiles.Select(p => p.Name));
            if (_allItems.Any(i => i.ProfileNames.Count == 0))
            {
                profileList.Add(FilterUnassignedProfileOption);
            }
            SyncObservableStringList(AvailableProfileFilters, profileList);
            if (!profileList.Contains(FilterProfile, StringComparer.OrdinalIgnoreCase))
            {
                FilterProfile = FilterAllOption;
            }

            // 游戏模式（仅 Saves）
            var gameModes = _allItems
                .SelectMany(i => i.GetFilterGameModeTags())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            var modeList = new List<string> { FilterAllOption };
            modeList.AddRange(gameModes);
            if (_allItems.Any(i => i.Kind == ContentKind.Saves && string.IsNullOrWhiteSpace(i.Metadata.GameInfo)))
            {
                modeList.Add(FilterUnknownOption);
            }
            SyncObservableStringList(AvailableGameModeFilters, modeList);
            if (!modeList.Contains(FilterGameMode, StringComparer.OrdinalIgnoreCase))
            {
                FilterGameMode = FilterAllOption;
            }
        }
        finally
        {
            _suppressTableFilterChange = false;
        }

        NotifyTableFiltersChanged();
    }

    private static void SyncObservableStringList(ObservableCollection<string> target, IReadOnlyList<string> desired)
    {
        if (target.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return;
        }

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i], StringComparer.Ordinal))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && string.Equals(target[i], desired[i], StringComparison.Ordinal))
            {
                continue;
            }

            var existingIndex = -1;
            for (var j = i + 1; j < target.Count; j++)
            {
                if (string.Equals(target[j], desired[i], StringComparison.Ordinal))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                target.Move(existingIndex, i);
            }
            else
            {
                target.Insert(i, desired[i]);
            }
        }
    }

    private IReadOnlyList<string>? GetSavedColumnsForKind(ContentKind kind) =>
        _settings.Current.ContentTableVisibleColumns is { } map
        && map.TryGetValue(kind.ToString(), out var list)
            ? list
            : null;

    private async Task SaveTableColumnsAsync()
    {
        try
        {
            _settings.Current.ContentTableVisibleColumns ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            _settings.Current.ContentTableVisibleColumns[Columns.Kind.ToString()] = Columns.ToKeys();
            await _settings.SaveAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "保存表格显示列偏好失败");
        }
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

        foreach (var nav in LibraryNavItems)
        {
            switch (nav.Filter)
            {
                case ContentStatusFilter.All:
                    nav.Count = _totalCount;
                    nav.IsVisible = true;
                    break;
                case ContentStatusFilter.Enabled:
                    nav.Count = _enabledCount;
                    nav.IsVisible = true;
                    break;
                case ContentStatusFilter.Disabled:
                    nav.Count = _disabledCount;
                    nav.IsVisible = true;
                    break;
                case ContentStatusFilter.Updatable:
                    nav.Count = _updatableCount;
                    nav.IsVisible = _updatableCount > 0 || _hasCheckedUpdates;
                    break;
                case ContentStatusFilter.Duplicates:
                    nav.Count = _duplicateCount;
                    nav.IsVisible = _duplicateCount > 0;
                    break;
            }
        }

        NotifyWorkspaceHeader();
        NotifyBannerNotice();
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
                if (IsViewingProfile)
                {
                    var baseName = ModProfileService.NormalizeBaseFileName(item.Pack.Name);
                    if (!_viewingProfileFileNames.Contains(baseName))
                    {
                        continue;
                    }
                }
                else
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
            }

            if (query is not null && !item.MatchesQuery(query))
            {
                continue;
            }

            if (IsActiveFilter(FilterMcVersion) && !item.MatchesMcVersionFilter(FilterMcVersion))
            {
                continue;
            }

            if (Columns.SupportsLoader && IsActiveFilter(FilterLoader) && !item.MatchesLoaderFilter(FilterLoader))
            {
                continue;
            }

            if (Columns.SupportsStatus && IsActiveFilter(FilterState))
            {
                if (FilterState == "仅已启用" && !item.IsEnabled)
                {
                    continue;
                }

                if (FilterState is "仅仓库 / 已禁用" or "仅已禁用" && !item.IsDisabled)
                {
                    continue;
                }
            }

            if (Columns.SupportsProfiles && IsActiveFilter(FilterProfile) && !item.MatchesProfileFilter(FilterProfile))
            {
                continue;
            }

            if (Columns.SupportsSaveColumns && IsActiveFilter(FilterGameMode) && !item.MatchesGameModeFilter(FilterGameMode))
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
        var protectedFiles = Section.Kind == ContentKind.Mods
            ? _modProfiles.GetProtectedFileNames(gameDirectory)
            : null;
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
                    var archived = await _content.ImportWithBackupAsync(Section.Kind, gameDirectory, source, overwriteAll, _metadataReader, protectedFiles);
                    if (Section.Kind == ContentKind.Mods)
                    {
                        var importedName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        _modProfiles.SyncActiveProfileEntry(gameDirectory, importedName, modId: null, displayName: null, enabled: true);
                    }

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
                        var archived = await _content.ImportWithBackupAsync(Section.Kind, gameDirectory, source, overwrite: true, _metadataReader, protectedFiles);
                        if (Section.Kind == ContentKind.Mods)
                        {
                            var importedName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                            _modProfiles.SyncActiveProfileEntry(gameDirectory, importedName, modId: null, displayName: null, enabled: true);
                        }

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
            // 若当前正在预览某个未激活 Mod 集，点击行尾按钮直接从该集移出，不改动磁盘启用状态
            if (IsViewingProfile && !IsViewingActiveProfile && _viewingProfileId is not null)
            {
                var profileName = _cachedProfiles.FirstOrDefault(p => string.Equals(p.Id, _viewingProfileId, StringComparison.OrdinalIgnoreCase))?.Name ?? "目标集";
                _modProfiles.SetFileMembership(EffectiveGameDirectory, _viewingProfileId, item.Pack.Name, item.Metadata.ModId, item.DisplayName, included: false);
                RefreshProfileState();
                RefreshDuplicateStates();
                ApplyFilter();
                StatusMessage = $"已从「{profileName}」移出 {item.DisplayName}";
                return;
            }

            using var _ = SuppressFileWatcher();
            ErrorMessage = null;
            var useLibrary = Section.Kind == ContentKind.Mods && HasActiveProfile;
            var updated = _content.SetEnabled(Section.Kind, EffectiveGameDirectory, item.Pack, !item.IsEnabled, useLibrary);
            if (Section.Kind == ContentKind.Mods)
            {
                _modProfiles.SyncActiveProfileEntry(EffectiveGameDirectory, updated.Name, item.Metadata.ModId, item.DisplayName, updated.IsEnabled);
                RefreshProfileState();
            }

            item.Update(updated);
            StatusMessage = updated.IsDisabled
                ? updated.IsInLibrary ? $"已将 {item.DisplayName} 移入 modslibrary 仓库" : $"已禁用 {item.DisplayName}"
                : $"已启用 {item.DisplayName}";

            if (IsViewingActiveProfile && updated.IsDisabled)
            {
                Items.Remove(item);
                _selectedItems.Remove(item);
                HasItems = Items.Count > 0;
            }
            else if (!IsViewingProfile
                     && ((StatusFilter == ContentStatusFilter.Enabled && updated.IsDisabled)
                         || (StatusFilter == ContentStatusFilter.Disabled && updated.IsEnabled)
                         || (StatusFilter == ContentStatusFilter.Updatable && OnlyUpdateEnabled && updated.IsDisabled)))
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

        var useLibrary = Section.Kind == ContentKind.Mods && HasActiveProfile;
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
                    var updated = _content.SetEnabled(Section.Kind, gameDirectory, item.Pack, enabled, useLibrary);
                    if (Section.Kind == ContentKind.Mods)
                    {
                        _modProfiles.SyncActiveProfileEntry(gameDirectory, updated.Name, item.Metadata.ModId, item.DisplayName, updated.IsEnabled);
                    }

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

        if (Section.Kind == ContentKind.Mods)
        {
            RefreshProfileState();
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
                    if (Section.Kind == ContentKind.Mods)
                    {
                        _modProfiles.OnFileDeleted(gameDirectory, item.Pack.Name);
                    }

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

        if (Section.Kind == ContentKind.Mods)
        {
            RefreshProfileState();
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
            if (Section.Kind == ContentKind.Mods)
            {
                _modProfiles.OnFileDeleted(EffectiveGameDirectory, item.Pack.Name);
                RefreshProfileState();
            }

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

        var protectedFiles = Section.Kind == ContentKind.Mods
            ? _modProfiles.GetProtectedFileNames(EffectiveGameDirectory)
            : null;
        var toArchive = new List<ContentListItemViewModel>();
        foreach (var group in groups)
        {
            foreach (var member in group.Items)
            {
                if (ReferenceEquals(member, group.NewestItem) || !member.IsEnabled)
                {
                    continue;
                }

                // 跳过受其他 Mod 集保护的文件（仅处理真正冲突的多份启用副本）
                if (protectedFiles is not null
                    && protectedFiles.Contains(ModProfileService.NormalizeBaseFileName(member.Pack.Name)))
                {
                    continue;
                }

                toArchive.Add(member);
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

    private IReadOnlyList<ContentListItemViewModel> FindSameIdentitySiblings(
        ContentListItemViewModel target,
        IReadOnlySet<string>? protectedFiles = null)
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
                return group.Items
                    .Where(i => !ReferenceEquals(i, target)
                                && (protectedFiles is null
                                    || !protectedFiles.Contains(ModProfileService.NormalizeBaseFileName(i.Pack.Name))))
                    .ToList();
            }
        }

        return [];
    }

    private void RefreshDuplicateStates()
    {
        foreach (var item in _allItems)
        {
            item.SetDuplicateState(ModDuplicateKind.None, isObsolete: false);
            item.SetCoexistenceState(false);
        }

        if (!CanToggleEnabled || _allItems.Count < 2)
        {
            _duplicateCount = 0;
            _enabledConflictGroupCount = 0;
            NotifyDuplicateSummary();
            return;
        }

        var protectedFiles = Section.Kind == ContentKind.Mods && !string.IsNullOrWhiteSpace(EffectiveGameDirectory)
            ? _modProfiles.GetProtectedFileNames(EffectiveGameDirectory)
            : null;

        var groups = ModIdentityMatcher.GroupDuplicates(
            _allItems,
            i => i.Pack,
            i => i.Metadata,
            i => i.OnlineMatch);

        var dupItems = 0;
        var conflictGroups = 0;

        foreach (var group in groups)
        {
            // 若分属不同 Mod 集且未同时启用 2 份以上，视为正常多版本共存，不标为“历史版本”
            var isProfileCoexistence = !group.HasEnabledConflict
                                       && protectedFiles is not null
                                       && group.Items.Any(m => protectedFiles.Contains(ModProfileService.NormalizeBaseFileName(m.Pack.Name)));
            if (isProfileCoexistence)
            {
                foreach (var member in group.Items)
                {
                    member.SetCoexistenceState(true);
                }

                continue;
            }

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
        NotifyBannerNotice();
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
