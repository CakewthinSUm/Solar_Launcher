using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Solar.App.Formatting;
using Solar.App.Services;
using Solar.Core.Content;
using Solar.Core.Mods;
using Solar.Core.Versions;

namespace Solar.App.ViewModels;

/// <summary>导航到内容详情页的参数。</summary>
public sealed record ContentDetailRequest(
    ContentSectionInfo Section,
    GameVersion? GameVersion,
    string GameDirectory,
    ContentPack Pack,
    ContentMetadata Metadata,
    ContentOnlineMatch? OnlineMatch,
    ContentUpdateCheckResult? UpdateCheck = null);

public sealed partial class ContentBackupItemViewModel(ContentPack pack, ContentMetadata metadata) : ObservableObject
{
    public ContentPack Pack { get; } = pack;

    public ContentMetadata Metadata { get; } = metadata;

    public string FileName => Pack.Name;

    public string VersionText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Metadata.Version))
            {
                return "";
            }

            var trimmed = Metadata.Version.Trim();
            return trimmed.StartsWith('v') || trimmed.StartsWith('V') || trimmed.StartsWith("mc", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : $"v{trimmed}";
        }
    }

    public bool HasVersion => !string.IsNullOrWhiteSpace(VersionText);

    public string MetaText => $"{Pack.SizeText} · {Pack.ModifiedAt.LocalDateTime:yyyy-MM-dd HH:mm}";
}

public sealed partial class ContentSearchHitViewModel(ModProject project) : ObservableObject
{
    private bool _iconFailed;

    public ModProject Project { get; } = project;

    public string Title => ModDisplay.CombinedTitle(Project.ChineseName, Project.Title);

    public string Summary => Project.Summary;

    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);

    public string? IconUrl => Project.IconUrl;

    public bool HasIcon => !_iconFailed && !string.IsNullOrWhiteSpace(IconUrl);

    public bool ShowFallback => !HasIcon;

    public string Initial => ModDisplay.Initial(Title);

    public string SourceBadge => ModDisplay.SourceBadge(Project);

    public string MetaText
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Project.Author))
            {
                parts.Add(Project.Author!);
            }

            if (Project.ProjectType.UsesLoader() && Project.Loaders.Count > 0)
            {
                parts.Add(ModDisplay.Loaders(Project.Loaders));
            }

            parts.Add($"{ModDisplay.Downloads(Project.Downloads)} 次下载");
            if (Project.UpdatedAt is { } updated)
            {
                parts.Add(ModDisplay.RelativeTime(updated));
            }

            if (!string.IsNullOrWhiteSpace(SourceBadge))
            {
                parts.Add(SourceBadge);
            }

            return string.Join(" · ", parts);
        }
    }

    public string? WebsiteUrl => ContentMetadata.SanitizeHttpUrl(Project.WebsiteUrl);

    public Uri? WebsiteUri => WebsiteUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;

    public void MarkIconFailed()
    {
        if (_iconFailed)
        {
            return;
        }

        _iconFailed = true;
        OnPropertyChanged(nameof(HasIcon));
        OnPropertyChanged(nameof(ShowFallback));
    }
}

/// <summary>
/// 本地内容条目详情页视图模型：
/// 展示资源自身名称、完整文件名/路径/大小/SHA-1、本地清单或存档元数据、
/// Modrinth 哈希匹配结果，并提供内联在线搜索与外部站点快捷检索入口。
/// </summary>
public sealed partial class ContentDetailViewModel : ViewModelBase
{
    private readonly IContentManager _content;
    private readonly IContentMetadataReader _metadataReader;
    private readonly IContentOnlineLookupService _onlineLookup;
    private readonly IContentUpdateService _updates;
    private readonly IModCatalogService _catalog;
    private readonly IModTranslationService _translations;
    private readonly IDialogService _dialogs;
    private readonly ILogger<ContentDetailViewModel> _logger;
    private readonly IModProfileService? _modProfiles;

    private ContentSectionInfo _section = ContentSectionInfo.All[0];
    private string _gameDirectory = "";
    private ContentPack? _pack;
    private ContentMetadata _metadata = ContentMetadata.Empty;
    private ContentOnlineMatch? _onlineMatch;
    private ContentUpdateCheckResult? _updateCheck;
    private int? _matchedMcModId;
    private bool _onlineIconFailed;
    private bool _searchQueryInitialized;
    private int _searchGeneration;

    [ObservableProperty]
    private string _breadcrumbText = "";

    [ObservableProperty]
    private string _displayName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOriginalTitle))]
    private string _originalTitle = "";

    [ObservableProperty]
    private string _fileNameLabel = "完整文件名";

    [ObservableProperty]
    private string _fullFileName = "";

    [ObservableProperty]
    private string _fullPath = "";

    [ObservableProperty]
    private string _sizeDetailText = "";

    [ObservableProperty]
    private string _modifiedTimeText = "";

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private bool _isDisabled;

    [ObservableProperty]
    private bool _canToggle;

    [ObservableProperty]
    private string _toggleButtonText = "禁用";

    [ObservableProperty]
    private string _revealButtonText = "定位文件";

    [ObservableProperty]
    private string _versionText = "";

    [ObservableProperty]
    private string _typeBadgeText = "";

    [ObservableProperty]
    private string _subtitleText = "";

    [ObservableProperty]
    private string _description = "";

    [ObservableProperty]
    private string _sha1 = "";

    [ObservableProperty]
    private bool _isComputingSha1;

    [ObservableProperty]
    private bool _isLookingUpHash;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHashLookupMessage))]
    private string _hashLookupMessage = "";

    [ObservableProperty]
    private bool _hasLocalMetadata;

    [ObservableProperty]
    private string _metadataSectionTitle = "本地元数据";

    [ObservableProperty]
    private string _metadataSource = "";

    [ObservableProperty]
    private string _modId = "";

    [ObservableProperty]
    private string _loaderText = "";

    [ObservableProperty]
    private string _authorsText = "";

    [ObservableProperty]
    private string _licenseText = "";

    [ObservableProperty]
    private string _formatInfo = "";

    [ObservableProperty]
    private string _gameInfo = "";

    [ObservableProperty]
    private string _worldSeed = "";

    [ObservableProperty]
    private string _datapackCountText = "";

    [ObservableProperty]
    private string _lastPlayedText = "";

    [ObservableProperty]
    private string _dependenciesText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HomepageUri))]
    private string _homepageUrl = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceUri))]
    private string _sourceUrl = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IssuesUri))]
    private string _issuesUrl = "";

    [ObservableProperty]
    private bool _hasLocalLinks;

    [ObservableProperty]
    private bool _isSave;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExportSave))]
    private bool _isExportingSave;

    [ObservableProperty]
    private string _exportProgressText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastExportedZipPath))]
    private string? _lastExportedZipPath;

    [ObservableProperty]
    private bool _canSearchOnline;

    [ObservableProperty]
    private bool _canMatchByHash;

    [ObservableProperty]
    private bool _hasOnlineMatch;

    [ObservableProperty]
    private string _onlineTitle = "";

    [ObservableProperty]
    private string _onlineSummary = "";

    [ObservableProperty]
    private string _onlineMetaText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnlineWebsiteUri))]
    private string _onlineWebsiteUrl = "";

    [ObservableProperty]
    private string _onlineDifferentTitleHint = "";

    [ObservableProperty]
    private string _targetEnvironmentText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateStatusText))]
    private bool _isCheckingUpdate;

    [ObservableProperty]
    private bool _isApplyingUpdate;

    [ObservableProperty]
    private bool _hasUpdateAvailable;

    [ObservableProperty]
    private string _updateBannerMessage = "";

    [ObservableProperty]
    private string _updateCandidateFileName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateStatusMessage))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateStatusText))]
    private string _updateStatusMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModrinthSearchUri))]
    [NotifyPropertyChangedFor(nameof(CurseForgeSearchUri))]
    [NotifyPropertyChangedFor(nameof(McModSearchUri))]
    [NotifyPropertyChangedFor(nameof(HasSearchQuery))]
    private string _searchQuery = "";

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private bool _hasSearched;

    [ObservableProperty]
    private string _searchError = "";

    [ObservableProperty]
    private string _searchResultHint = "";

    [ObservableProperty]
    private bool _hasSearchResults;

    [ObservableProperty]
    private bool _hasLocalIcon;

    [ObservableProperty]
    private string? _localIconPath;

    [ObservableProperty]
    private bool _hasOnlineIcon;

    [ObservableProperty]
    private string? _onlineIconUrl;

    [ObservableProperty]
    private bool _showFallbackIcon;

    [ObservableProperty]
    private bool _showSaveGlyph;

    [ObservableProperty]
    private bool _showInitial;

    [ObservableProperty]
    private string _initial = "?";

    public ObservableCollection<ContentSearchHitViewModel> SearchResults { get; } = new();

    public ObservableCollection<ContentBackupItemViewModel> Backups { get; } = new();

    public bool HasBackups => Backups.Count > 0;

    public GameVersion? ActiveGameVersion { get; private set; }

    public Uri? HomepageUri => ParseHttpUri(HomepageUrl);

    public Uri? SourceUri => ParseHttpUri(SourceUrl);

    public Uri? IssuesUri => ParseHttpUri(IssuesUrl);

    public Uri? OnlineWebsiteUri => ParseHttpUri(OnlineWebsiteUrl);

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public Uri? ModrinthSearchUri => BuildModrinthSearchUri();

    public Uri? CurseForgeSearchUri => BuildCurseForgeSearchUri();

    public Uri? McModSearchUri =>
        ModDisplay.BuildMcModClassUri(_matchedMcModId)
        ?? (HasSearchQuery
            ? ParseHttpUri($"https://search.mcmod.cn/s?key={Uri.EscapeDataString(SearchQuery.Trim())}")
            : null);

    public bool HasOriginalTitle => !string.IsNullOrWhiteSpace(OriginalTitle);

    public bool HasSearchError => !string.IsNullOrWhiteSpace(SearchError);

    public bool HasVersion => !string.IsNullOrWhiteSpace(VersionText);

    public bool HasTypeBadge => !string.IsNullOrWhiteSpace(TypeBadgeText);

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(SubtitleText);

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool HasSha1 => !string.IsNullOrWhiteSpace(Sha1);

    public bool HasHashLookupMessage => !string.IsNullOrWhiteSpace(HashLookupMessage);

    public bool HasModId => !string.IsNullOrWhiteSpace(ModId);

    public bool HasLoader => !string.IsNullOrWhiteSpace(LoaderText);

    public bool HasAuthors => !string.IsNullOrWhiteSpace(AuthorsText);

    public bool HasLicense => !string.IsNullOrWhiteSpace(LicenseText);

    public bool HasFormatInfo => !string.IsNullOrWhiteSpace(FormatInfo);

    public bool HasGameInfo => !string.IsNullOrWhiteSpace(GameInfo);

    public bool HasWorldSeed => !string.IsNullOrWhiteSpace(WorldSeed);

    public bool HasDatapackCount => !string.IsNullOrWhiteSpace(DatapackCountText);

    public bool HasLastPlayed => !string.IsNullOrWhiteSpace(LastPlayedText);

    public bool HasDependencies => !string.IsNullOrWhiteSpace(DependenciesText);

    public bool HasMetadataSource => !string.IsNullOrWhiteSpace(MetadataSource);

    public bool HasOnlineDifferentTitle => !string.IsNullOrWhiteSpace(OnlineDifferentTitleHint);

    public bool HasOnlineSummary => !string.IsNullOrWhiteSpace(OnlineSummary);

    public bool HasOnlineWebsite => !string.IsNullOrWhiteSpace(OnlineWebsiteUrl);

    public bool CanExportSave => IsSave && !IsExportingSave;

    public bool HasLastExportedZipPath => !string.IsNullOrWhiteSpace(LastExportedZipPath);

    public bool HasUpdateStatusMessage => !string.IsNullOrWhiteSpace(UpdateStatusMessage);

    public bool ShowUpdateStatusText => !IsCheckingUpdate && HasUpdateStatusMessage;

    public bool CanCheckDetailUpdate => CanMatchByHash && HasOnlineMatch && !IsCheckingUpdate && !IsApplyingUpdate;

    public bool CanApplyDetailUpdate => HasUpdateAvailable && !IsApplyingUpdate && !IsCheckingUpdate;

    public bool HasHomepageUrl => !string.IsNullOrWhiteSpace(HomepageUrl);

    public bool HasSourceUrl => !string.IsNullOrWhiteSpace(SourceUrl);

    public bool HasIssuesUrl => !string.IsNullOrWhiteSpace(IssuesUrl);

    public ContentDetailViewModel(
        IContentManager content,
        IContentMetadataReader metadataReader,
        IContentOnlineLookupService onlineLookup,
        IContentUpdateService updates,
        IModCatalogService catalog,
        IModTranslationService translations,
        IDialogService dialogs,
        ILogger<ContentDetailViewModel> logger,
        IModProfileService? modProfiles = null)
    {
        _content = content;
        _metadataReader = metadataReader;
        _onlineLookup = onlineLookup;
        _updates = updates;
        _catalog = catalog;
        _translations = translations;
        _dialogs = dialogs;
        _logger = logger;
        _modProfiles = modProfiles;
    }

    public override Task OnNavigatedToAsync(object? parameter)
    {
        if (parameter is not ContentDetailRequest request)
        {
            ErrorMessage = "没有要显示的资源信息。";
            return Task.CompletedTask;
        }

        _section = request.Section;
        ActiveGameVersion = request.GameVersion;
        _gameDirectory = request.GameDirectory;
        _pack = request.Pack;
        _metadata = request.Metadata;
        _onlineMatch = request.OnlineMatch;
        _updateCheck = request.UpdateCheck;
        _onlineIconFailed = false;
        _searchQueryInitialized = false;
        ErrorMessage = null;
        StatusMessage = null;
        HashLookupMessage = "";
        UpdateStatusMessage = "";
        ExportProgressText = "";
        LastExportedZipPath = null;
        IsExportingSave = false;
        SearchError = "";
        SearchResultHint = "";
        HasSearched = false;
        SearchResults.Clear();
        HasSearchResults = false;

        ApplyState();

        // 若还没有 SHA-1 或在线匹配，在后台补算 SHA-1（并在首次进入时尝试静默走缓存/在线匹配一次）
        if (_pack is { IsDirectory: false })
        {
            _ = EnsureHashAndLookupAsync();
            if (_section.Kind != ContentKind.Saves)
            {
                _ = LoadBackupsAsync();
            }
        }
        else
        {
            Backups.Clear();
            OnPropertyChanged(nameof(HasBackups));
        }

        return Task.CompletedTask;
    }

    public AddonProjectRequest? GetMatchedProjectRequest() =>
        _onlineMatch is { } match ? new AddonProjectRequest(match.Project, ActiveGameVersion) : null;

    public AddonProjectRequest BuildSearchHitRequest(ContentSearchHitViewModel hit) =>
        new(hit.Project, ActiveGameVersion);

    public void MarkOnlineIconFailed()
    {
        if (_onlineIconFailed)
        {
            return;
        }

        _onlineIconFailed = true;
        UpdateIconState();
    }

    [RelayCommand]
    private void ToggleEnabled()
    {
        if (_pack is null || !CanToggle)
        {
            return;
        }

        try
        {
            ErrorMessage = null;
            var updated = _content.SetEnabled(_section.Kind, _gameDirectory, _pack, !_pack.IsEnabled);
            _pack = updated;
            ApplyState();
            StatusMessage = updated.IsDisabled
                ? $"已禁用 {DisplayName}（文件名已更新）"
                : $"已启用 {DisplayName}（文件名已更新）";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "详情页切换启用状态失败: {Path}", _pack.FullPath);
            ErrorMessage = ex.Message;
        }
    }

    public string GetSuggestedSaveArchiveName() =>
        ContentManager.BuildSaveArchiveFileName(DisplayName, _pack?.Name ?? "world");

    public async Task ExportSaveAsync(string destinationZipPath)
    {
        if (_pack is null || !IsSave || IsExportingSave || string.IsNullOrWhiteSpace(destinationZipPath))
        {
            return;
        }

        try
        {
            IsExportingSave = true;
            ErrorMessage = null;
            StatusMessage = null;
            LastExportedZipPath = null;
            ExportProgressText = "正在统计存档文件…";

            var progress = new Progress<(int Completed, int Total)>(p =>
            {
                ExportProgressText = p.Total > 0
                    ? $"正在打包存档 ({p.Completed}/{p.Total})…"
                    : "正在打包存档…";
            });

            var count = await _content.ExportSaveZipAsync(_gameDirectory, _pack, destinationZipPath, progress);
            LastExportedZipPath = destinationZipPath;
            StatusMessage = $"已将 {count} 个文件打包保存至：{destinationZipPath}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "打包存档失败: {Path}", _pack.FullPath);
            ErrorMessage = "打包存档失败：" + ex.Message;
        }
        finally
        {
            IsExportingSave = false;
            ExportProgressText = "";
        }
    }

    [RelayCommand]
    private void RevealExportedZip()
    {
        if (!string.IsNullOrWhiteSpace(LastExportedZipPath))
        {
            _content.RevealPath(LastExportedZipPath);
        }
    }

    [RelayCommand]
    private void Reveal()
    {
        if (_pack is not null)
        {
            _content.RevealInExplorer(_pack);
        }
    }

    public async Task<bool> DeleteAsync()
    {
        if (_pack is null)
        {
            return false;
        }

        var warning = _section.Kind == ContentKind.Saves
            ? $"确定要删除存档“{DisplayName}”吗？\n文件夹：{_pack.Name}\n删除后无法恢复（将从磁盘永久删除）。"
            : $"确定要删除“{DisplayName}”吗？\n文件：{_pack.Name}";

        if (!await _dialogs.ShowConfirmAsync("确认删除", warning, "删除", "取消"))
        {
            return false;
        }

        try
        {
            _content.Delete(_section.Kind, _gameDirectory, _pack);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "详情页删除内容失败: {Path}", _pack.FullPath);
            ErrorMessage = ex.Message;
            return false;
        }
    }

    [RelayCommand]
    private async Task RestoreBackupAsync(ContentBackupItemViewModel? backup)
    {
        if (_pack is null || backup is null || _section.Kind == ContentKind.Saves)
        {
            return;
        }

        try
        {
            ErrorMessage = null;
            var oldName = _pack.Name;
            var restored = _content.RestoreBackup(_section.Kind, _gameDirectory, _pack, backup.Pack);
            _pack = restored;
            _metadata = await Task.Run(() => _metadataReader.Read(_section.Kind, restored, computeHash: true));
            if (_section.Kind == ContentKind.Mods)
            {
                _modProfiles?.OnFileReplaced(
                    _gameDirectory,
                    oldName,
                    restored.Name,
                    _metadata.ModId,
                    DisplayName,
                    ModProfileUpdateMode.SyncAllReferencingProfiles);
            }

            _onlineMatch = null;
            _updateCheck = null;
            _onlineIconFailed = false;
            ApplyState();
            await LoadBackupsAsync();
            if (!string.IsNullOrWhiteSpace(_metadata.Sha1))
            {
                _ = RunHashLookupAsync(forceRefresh: false, showResultHint: false);
            }

            var label = !string.IsNullOrWhiteSpace(_metadata.Version) ? _metadata.Version : restored.Name;
            StatusMessage = $"已还原至 {label}（原版本已备份为 .bak）。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "还原备份失败: {Path}", backup.Pack.FullPath);
            ErrorMessage = "还原备份失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeleteBackupAsync(ContentBackupItemViewModel? backup)
    {
        if (backup is null)
        {
            return;
        }

        var confirmed = await _dialogs.ShowConfirmAsync(
            "确认删除备份",
            $"确定要删除备份文件“{backup.FileName}”吗？",
            "删除",
            "取消");
        if (!confirmed)
        {
            return;
        }

        try
        {
            _content.Delete(_section.Kind, _gameDirectory, backup.Pack);
            Backups.Remove(backup);
            OnPropertyChanged(nameof(HasBackups));
            StatusMessage = $"已删除备份 {backup.FileName}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除备份失败: {Path}", backup.Pack.FullPath);
            ErrorMessage = ex.Message;
        }
    }

    private async Task LoadBackupsAsync()
    {
        if (_pack is null || _pack.IsDirectory || _section.Kind == ContentKind.Saves || string.IsNullOrWhiteSpace(_gameDirectory))
        {
            Backups.Clear();
            OnPropertyChanged(nameof(HasBackups));
            return;
        }

        var kind = _section.Kind;
        var gameDir = _gameDirectory;
        var currentModId = ModIdentityMatcher.NormalizeModId(_metadata.ModId);
        var currentBaseQuery = ContentMetadata.SuggestSearchQuery(FirstNonEmpty(_metadata.Name, _onlineMatch?.Project.Title), _pack.Name, _pack.IsDirectory);

        var matched = await Task.Run(() =>
        {
            var allBackups = _content.ListBackups(kind, gameDir);
            var list = new List<ContentBackupItemViewModel>();
            foreach (var backup in allBackups)
            {
                var origName = ContentBackupHelper.GetOriginalFileNameFromBackup(backup.Name);
                var proxyPack = backup with { Name = origName };
                var meta = _metadataReader.Read(kind, proxyPack, computeHash: false);
                var backupModId = ModIdentityMatcher.NormalizeModId(meta.ModId);

                var isMatch = (currentModId is not null && backupModId is not null
                               && string.Equals(currentModId, backupModId, StringComparison.Ordinal))
                              || (currentModId is null && !string.IsNullOrWhiteSpace(currentBaseQuery)
                                  && string.Equals(
                                      ContentMetadata.SuggestSearchQuery(meta.Name, origName, isDirectory: false),
                                      currentBaseQuery,
                                      StringComparison.OrdinalIgnoreCase));

                if (isMatch)
                {
                    list.Add(new ContentBackupItemViewModel(backup, meta));
                }
            }

            return list;
        });

        Backups.Clear();
        foreach (var item in matched)
        {
            Backups.Add(item);
        }

        OnPropertyChanged(nameof(HasBackups));
    }

    [RelayCommand]
    private async Task MatchByHashAsync()
    {
        if (_pack is null || _pack.IsDirectory)
        {
            return;
        }

        await RunHashLookupAsync(forceRefresh: true, showResultHint: true);
    }

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        if (_pack is null || _pack.IsDirectory || !CanMatchByHash || IsCheckingUpdate || IsApplyingUpdate)
        {
            return;
        }

        try
        {
            IsCheckingUpdate = true;
            OnPropertyChanged(nameof(CanCheckDetailUpdate));
            OnPropertyChanged(nameof(CanApplyDetailUpdate));
            UpdateStatusMessage = $"正在按 {TargetEnvironmentText} 检查兼容更新…";
            ErrorMessage = null;

            var result = await _updates.CheckUpdateAsync(
                _section.Kind,
                ActiveGameVersion,
                _pack,
                _metadata,
                _onlineMatch);

            _updateCheck = result;
            ApplyUpdateState();
            UpdateStatusMessage = result.Status == ContentUpdateStatus.UpdateAvailable
                ? ""
                : result.Message ?? "";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "详情页检查更新失败");
            UpdateStatusMessage = "检查更新失败：" + ex.Message;
        }
        finally
        {
            IsCheckingUpdate = false;
            OnPropertyChanged(nameof(CanCheckDetailUpdate));
            OnPropertyChanged(nameof(CanApplyDetailUpdate));
        }
    }

    [RelayCommand]
    private async Task ApplyUpdateAsync()
    {
        if (_pack is null || _onlineMatch is not { } match || _updateCheck?.Candidate is not { } candidate || IsApplyingUpdate)
        {
            return;
        }

        try
        {
            var oldName = _pack.Name;
            var updateMode = ModProfileUpdateMode.SyncAllReferencingProfiles;
            var keepOldInLibrary = false;

            if (_section.Kind == ContentKind.Mods && _modProfiles is not null)
            {
                var otherProfiles = _modProfiles.GetOtherProfilesForFile(_gameDirectory, oldName);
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

            IsApplyingUpdate = true;
            OnPropertyChanged(nameof(CanCheckDetailUpdate));
            OnPropertyChanged(nameof(CanApplyDetailUpdate));
            ErrorMessage = null;
            StatusMessage = null;

            var applied = await _updates.ApplyUpdateAsync(
                _section.Kind,
                _gameDirectory,
                _pack,
                match,
                candidate,
                extraObsoletePacks: null,
                targetGameVersion: ActiveGameVersion,
                keepOldInLibrary: keepOldInLibrary);

            if (_section.Kind == ContentKind.Mods)
            {
                _modProfiles?.OnFileReplaced(
                    _gameDirectory,
                    oldName,
                    applied.Pack.Name,
                    applied.Metadata.ModId,
                    applied.OnlineMatch.Project.Title,
                    updateMode);
            }

            _pack = applied.Pack;
            _metadata = applied.Metadata;
            _onlineMatch = applied.OnlineMatch;
            _updateCheck = new ContentUpdateCheckResult(
                ContentUpdateStatus.UpToDate,
                Message: $"当前已是适配 {TargetEnvironmentText} 的最新版本。");
            _onlineIconFailed = false;
            ApplyState();
            UpdateStatusMessage = $"当前已是适配 {TargetEnvironmentText} 的最新版本。";
            StatusMessage = $"已更新至 {applied.OnlineMatch.VersionNumber ?? candidate.Name}（旧版已备份为 .bak）。";
            _ = LoadBackupsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "详情页更新失败: {Path}", _pack.FullPath);
            ErrorMessage = "更新失败：" + ex.Message;
        }
        finally
        {
            IsApplyingUpdate = false;
            OnPropertyChanged(nameof(CanCheckDetailUpdate));
            OnPropertyChanged(nameof(CanApplyDetailUpdate));
        }
    }

    [RelayCommand]
    private async Task SearchOnlineAsync()
    {
        if (!CanSearchOnline)
        {
            return;
        }

        var query = SearchQuery.Trim();
        if (string.IsNullOrEmpty(query))
        {
            SearchError = "请先输入要搜索的名称或关键词。";
            return;
        }

        var generation = ++_searchGeneration;
        try
        {
            IsSearching = true;
            HasSearched = true;
            SearchError = "";
            SearchResultHint = "";
            SearchResults.Clear();
            HasSearchResults = false;

            var page = await _catalog.SearchAsync(new ModSearchQuery
            {
                Text = query,
                Type = ToProjectType(_section.Kind),
                Sort = ModSort.Relevance,
                Limit = 10,
            });

            if (generation != _searchGeneration)
            {
                return;
            }

            foreach (var project in page.Items)
            {
                SearchResults.Add(new ContentSearchHitViewModel(project));
            }

            HasSearchResults = SearchResults.Count > 0;
            if (SearchResults.Count == 0)
            {
                SearchResultHint = "没有找到匹配的项目，可以尝试缩短关键词或点上方链接去浏览器搜索。";
            }
            else if (page.FailedSources.Count > 0)
            {
                var failed = string.Join("、", page.FailedSources.Select(s => s == ModSource.Modrinth ? "Modrinth" : "CurseForge"));
                SearchResultHint = $"已找到 {SearchResults.Count} 项（{failed} 暂不可用）。";
            }
            else
            {
                SearchResultHint = $"找到 {SearchResults.Count} 项相关资源，点击「查看项目」查看完整说明与版本。";
            }
        }
        catch (Exception ex)
        {
            if (generation == _searchGeneration)
            {
                _logger.LogWarning(ex, "详情页在线搜索失败: {Query}", query);
                SearchError = ex.Message;
            }
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                IsSearching = false;
            }
        }
    }

    partial void OnSearchErrorChanged(string value) => OnPropertyChanged(nameof(HasSearchError));

    private async Task EnsureHashAndLookupAsync()
    {
        if (_pack is null || _pack.IsDirectory)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_metadata.Sha1))
        {
            try
            {
                IsComputingSha1 = true;
                var pack = _pack;
                var computed = await Task.Run(() => _metadataReader.ComputeSha1(pack));
                if (!string.IsNullOrWhiteSpace(computed))
                {
                    _metadata = _metadata with { Sha1 = computed };
                    Sha1 = computed;
                    OnPropertyChanged(nameof(HasSha1));
                }
            }
            finally
            {
                IsComputingSha1 = false;
            }
        }

        if (_onlineMatch is null && !string.IsNullOrWhiteSpace(_metadata.Sha1))
        {
            await RunHashLookupAsync(forceRefresh: false, showResultHint: false);
        }
    }

    private async Task RunHashLookupAsync(bool forceRefresh, bool showResultHint)
    {
        if (_pack is null || _pack.IsDirectory)
        {
            return;
        }

        try
        {
            IsLookingUpHash = true;
            if (showResultHint)
            {
                HashLookupMessage = "正在按文件 SHA-1 查询 Modrinth…";
            }

            if (string.IsNullOrWhiteSpace(_metadata.Sha1))
            {
                var pack = _pack;
                var computed = await Task.Run(() => _metadataReader.ComputeSha1(pack));
                if (string.IsNullOrWhiteSpace(computed))
                {
                    if (showResultHint)
                    {
                        HashLookupMessage = "无法计算文件 SHA-1。";
                    }

                    return;
                }

                _metadata = _metadata with { Sha1 = computed };
                Sha1 = computed;
                OnPropertyChanged(nameof(HasSha1));
            }

            var sha1 = _metadata.Sha1!;
            var matches = await _onlineLookup.LookupBySha1Async([sha1], forceRefresh: forceRefresh);
            if (matches.TryGetValue(sha1, out var match))
            {
                _onlineMatch = match;
                _onlineIconFailed = false;
                ApplyState();
                HashLookupMessage = $"已通过 SHA-1 匹配到 Modrinth 项目：{match.Project.Title}";
            }
            else if (showResultHint)
            {
                HashLookupMessage = "Modrinth 暂未收录此文件指纹，可以改用下方关键词搜索（同时检索 Modrinth 与 CurseForge）。";
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "详情页 SHA-1 匹配失败");
            if (showResultHint)
            {
                HashLookupMessage = "查询失败：" + ex.Message;
            }
        }
        finally
        {
            IsLookingUpHash = false;
            OnPropertyChanged(nameof(HasHashLookupMessage));
        }
    }

    private void ApplyState()
    {
        if (_pack is null)
        {
            return;
        }

        var kind = _section.Kind;
        IsSave = kind == ContentKind.Saves;
        OnPropertyChanged(nameof(CanExportSave));
        CanSearchOnline = !IsSave;
        CanMatchByHash = !IsSave && !_pack.IsDirectory;
        CanToggle = !IsSave && !_pack.IsDirectory;

        BreadcrumbText = ActiveGameVersion is { } v
            ? $"管理  /  {_section.Title}  /  {v.Name}"
            : $"管理  /  {_section.Title}";

        var originalDisplayName = kind switch
        {
            ContentKind.Saves => FirstNonEmpty(_metadata.Name, _pack.Name) ?? _pack.Name,
            ContentKind.ResourcePacks or ContentKind.ShaderPacks =>
                FirstNonEmpty(_onlineMatch?.Project.Title, _metadata.Name, ContentMetadata.CleanFileNameTitle(_pack.Name, _pack.IsDirectory))
                ?? _pack.DisplayName,
            _ => FirstNonEmpty(_metadata.Name, _onlineMatch?.Project.Title, ContentMetadata.CleanFileNameTitle(_pack.Name, _pack.IsDirectory))
                 ?? _pack.DisplayName,
        };

        var translation = kind == ContentKind.Saves
            ? null
            : _translations.FindForLocal(kind, _metadata.ModId, originalDisplayName, _onlineMatch?.Project.Slug);
        var chineseName = FirstNonEmpty(_onlineMatch?.Project.ChineseName, translation?.ChineseName);
        _matchedMcModId = _onlineMatch?.Project.McModId ?? translation?.McModId;

        DisplayName = kind == ContentKind.Saves
            ? originalDisplayName
            : ModDisplay.PrimaryTitle(chineseName, originalDisplayName);
        OriginalTitle = kind == ContentKind.Saves
            ? ""
            : ModDisplay.SecondaryOriginalTitle(chineseName, originalDisplayName);

        FileNameLabel = _pack.IsDirectory ? "完整文件夹名" : "完整文件名";
        FullFileName = _pack.Name;
        FullPath = _pack.FullPath;
        SizeDetailText = _pack.IsDirectory
            ? "文件夹"
            : $"{ContentPack.FormatSize(_pack.SizeBytes)} ({_pack.SizeBytes:N0} 字节)";
        ModifiedTimeText = _pack.ModifiedAt > DateTimeOffset.MinValue
            ? _pack.ModifiedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss")
            : "—";
        IsDisabled = _pack.IsDisabled;
        StatusText = _pack.IsDirectory ? "文件夹" : _pack.IsDisabled ? "已禁用" : "已启用";
        ToggleButtonText = _pack.IsEnabled ? "禁用" : "启用";
        RevealButtonText = _pack.IsDirectory ? "定位文件夹" : "定位文件";

        var rawVersion = kind == ContentKind.Saves
            ? _metadata.FormatInfo
            : FirstNonEmpty(_metadata.Version, _onlineMatch?.VersionNumber);
        VersionText = FormatVersionBadge(rawVersion);

        TypeBadgeText = kind switch
        {
            ContentKind.Mods => _metadata.Loader ?? "Mod",
            ContentKind.ResourcePacks => "资源包",
            ContentKind.ShaderPacks => "光影",
            ContentKind.Saves => "存档",
            _ => "",
        };

        var subtitleParts = new List<string>();
        var authors = _metadata.Authors.Count > 0
            ? string.Join(", ", _metadata.Authors)
            : _onlineMatch?.Project.Author;
        if (!string.IsNullOrWhiteSpace(authors))
        {
            subtitleParts.Add(authors);
        }

        if (!string.IsNullOrWhiteSpace(_metadata.ModId))
        {
            subtitleParts.Add(_metadata.ModId);
        }
        else if (IsSave && !string.IsNullOrWhiteSpace(_metadata.GameInfo))
        {
            subtitleParts.Add(_metadata.GameInfo);
        }

        if (_onlineMatch is not null)
        {
            subtitleParts.Add("Modrinth 已匹配");
        }

        SubtitleText = string.Join(" · ", subtitleParts);
        Description = FirstNonEmpty(_metadata.Description, _onlineMatch?.Project.Summary) ?? "";
        Sha1 = _metadata.Sha1 ?? "";

        MetadataSectionTitle = IsSave ? "存档信息" : "本地元数据";
        MetadataSource = _metadata.MetadataSource ?? "";
        ModId = _metadata.ModId ?? "";
        LoaderText = _metadata.Loader ?? "";
        AuthorsText = _metadata.Authors.Count > 0 ? string.Join(", ", _metadata.Authors) : "";
        LicenseText = _metadata.License ?? "";
        FormatInfo = _metadata.FormatInfo ?? "";
        GameInfo = _metadata.GameInfo ?? "";
        WorldSeed = _metadata.WorldSeed ?? "";
        DatapackCountText = _metadata.DatapackCount is { } count ? $"{count} 个" : "";
        LastPlayedText = _metadata.LastPlayedAt is { } played
            ? played.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss")
            : "";
        DependenciesText = _metadata.Dependencies.Count > 0
            ? string.Join(", ", _metadata.Dependencies)
            : "";

        HomepageUrl = ContentMetadata.SanitizeHttpUrl(_metadata.HomepageUrl) ?? "";
        SourceUrl = ContentMetadata.SanitizeHttpUrl(_metadata.SourceUrl) ?? "";
        IssuesUrl = ContentMetadata.SanitizeHttpUrl(_metadata.IssuesUrl) ?? "";
        HasLocalLinks = HasHomepageUrl || HasSourceUrl || HasIssuesUrl;

        HasLocalMetadata = HasModId || HasLoader || HasAuthors || HasLicense || HasFormatInfo
                           || HasGameInfo || HasWorldSeed || HasDatapackCount || HasLastPlayed
                           || HasDependencies || HasMetadataSource || !string.IsNullOrWhiteSpace(_metadata.Description);

        // 在线匹配卡片
        HasOnlineMatch = _onlineMatch is not null;
        if (_onlineMatch is { } match)
        {
            OnlineTitle = ModDisplay.CombinedTitle(match.Project.ChineseName, match.Project.Title);
            OnlineSummary = match.Project.Summary;
            OnlineWebsiteUrl = ContentMetadata.SanitizeHttpUrl(match.Project.WebsiteUrl) ?? "";

            var metaParts = new List<string> { "Modrinth" };
            if (!string.IsNullOrWhiteSpace(match.VersionNumber))
            {
                metaParts.Add($"匹配版本 {match.VersionNumber}");
            }

            if (match.Project.Downloads > 0)
            {
                metaParts.Add($"{ModDisplay.Downloads(match.Project.Downloads)} 次下载");
            }

            if (match.Project.UpdatedAt is { } updated)
            {
                metaParts.Add($"更新于 {ModDisplay.RelativeTime(updated)}");
            }

            if (match.Project.ProjectType.UsesLoader() && match.Project.Loaders.Count > 0)
            {
                metaParts.Add(ModDisplay.Loaders(match.Project.Loaders));
            }

            OnlineMetaText = string.Join(" · ", metaParts);
            OnlineDifferentTitleHint = !string.Equals(match.Project.Title, originalDisplayName, StringComparison.OrdinalIgnoreCase)
                ? $"在线项目名：{match.Project.Title}"
                : "";
        }
        else
        {
            OnlineTitle = "";
            OnlineSummary = "";
            OnlineMetaText = "";
            OnlineWebsiteUrl = "";
            OnlineDifferentTitleHint = "";
        }

        if (!_searchQueryInitialized)
        {
            var preferred = FirstNonEmpty(_onlineMatch?.Project.Title, _metadata.Name);
            SearchQuery = ContentMetadata.SuggestSearchQuery(preferred, _pack.Name, _pack.IsDirectory);
            _searchQueryInitialized = true;
        }

        TargetEnvironmentText = ActiveGameVersion is { } envVersion
            ? ContentUpdateService.FormatEnvironment(envVersion.MinecraftVersion, kind == ContentKind.Mods ? envVersion.Loader : null)
            : "未选择版本";

        UpdateIconState();
        ApplyUpdateState();
        NotifyVisibilityProperties();
    }

    private void ApplyUpdateState()
    {
        if (_updateCheck is { Status: ContentUpdateStatus.UpdateAvailable, Candidate: { } candidate })
        {
            HasUpdateAvailable = true;
            var published = candidate.PublishedAt is { } dt ? $" · {dt.LocalDateTime:yyyy-MM-dd}" : "";
            UpdateBannerMessage = $"发现适配 {TargetEnvironmentText} 的新版本：{FormatVersionBadge(FirstNonEmpty(candidate.VersionNumber, candidate.Name))}{published}";
            UpdateCandidateFileName = candidate.File.FileName;
        }
        else
        {
            HasUpdateAvailable = false;
            UpdateBannerMessage = "";
            UpdateCandidateFileName = "";
        }

        OnPropertyChanged(nameof(CanCheckDetailUpdate));
        OnPropertyChanged(nameof(CanApplyDetailUpdate));
    }

    private void UpdateIconState()
    {
        HasLocalIcon = _metadata.HasIcon;
        LocalIconPath = _metadata.IconPath;
        HasOnlineIcon = !HasLocalIcon && !_onlineIconFailed && !string.IsNullOrWhiteSpace(_onlineMatch?.Project.IconUrl);
        OnlineIconUrl = _onlineMatch?.Project.IconUrl;
        ShowFallbackIcon = !HasLocalIcon && !HasOnlineIcon;
        ShowSaveGlyph = ShowFallbackIcon && IsSave;
        ShowInitial = ShowFallbackIcon && !IsSave;
        Initial = ContentMetadata.PickInitial(DisplayName);
    }

    private void NotifyVisibilityProperties()
    {
        OnPropertyChanged(nameof(HasVersion));
        OnPropertyChanged(nameof(HasTypeBadge));
        OnPropertyChanged(nameof(HasSubtitle));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(HasSha1));
        OnPropertyChanged(nameof(HasHashLookupMessage));
        OnPropertyChanged(nameof(HasModId));
        OnPropertyChanged(nameof(HasLoader));
        OnPropertyChanged(nameof(HasAuthors));
        OnPropertyChanged(nameof(HasLicense));
        OnPropertyChanged(nameof(HasFormatInfo));
        OnPropertyChanged(nameof(HasGameInfo));
        OnPropertyChanged(nameof(HasWorldSeed));
        OnPropertyChanged(nameof(HasDatapackCount));
        OnPropertyChanged(nameof(HasLastPlayed));
        OnPropertyChanged(nameof(HasDependencies));
        OnPropertyChanged(nameof(HasMetadataSource));
        OnPropertyChanged(nameof(HasOnlineDifferentTitle));
        OnPropertyChanged(nameof(HasOnlineSummary));
        OnPropertyChanged(nameof(HasOnlineWebsite));
        OnPropertyChanged(nameof(HasHomepageUrl));
        OnPropertyChanged(nameof(HasSourceUrl));
        OnPropertyChanged(nameof(HasIssuesUrl));
        OnPropertyChanged(nameof(HasOriginalTitle));
        OnPropertyChanged(nameof(McModSearchUri));
    }

    private Uri? BuildModrinthSearchUri()
    {
        if (!HasSearchQuery || IsSave)
        {
            return null;
        }

        var path = _section.Kind switch
        {
            ContentKind.ResourcePacks => "resourcepacks",
            ContentKind.ShaderPacks => "shaders",
            _ => "mods",
        };
        return ParseHttpUri($"https://modrinth.com/{path}?q={Uri.EscapeDataString(SearchQuery.Trim())}");
    }

    private Uri? BuildCurseForgeSearchUri()
    {
        if (!HasSearchQuery || IsSave)
        {
            return null;
        }

        var classSlug = _section.Kind switch
        {
            ContentKind.ResourcePacks => "texture-packs",
            ContentKind.ShaderPacks => "shaders",
            _ => "mc-mods",
        };
        return ParseHttpUri($"https://www.curseforge.com/minecraft/search?class={classSlug}&search={Uri.EscapeDataString(SearchQuery.Trim())}");
    }

    private static ModProjectType ToProjectType(ContentKind kind) => kind switch
    {
        ContentKind.ResourcePacks => ModProjectType.ResourcePack,
        ContentKind.ShaderPacks => ModProjectType.Shader,
        _ => ModProjectType.Mod,
    };

    private static string FormatVersionBadge(string? raw)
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

    private static Uri? ParseHttpUri(string? url) =>
        ContentMetadata.SanitizeHttpUrl(url) is { } safe && Uri.TryCreate(safe, UriKind.Absolute, out var uri)
            ? uri
            : null;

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
