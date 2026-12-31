using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Solar.App.Formatting;
using Solar.App.Services;
using Solar.Core.Accounts;
using Solar.Core.Content;
using Solar.Core.Download;
using Solar.Core.Java;
using Solar.Core.Launch;
using Solar.Core.Memory;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;
using Windows.ApplicationModel.DataTransfer;

namespace Solar.App.ViewModels;

/// <summary>主页最近/收藏快捷卡片的数据项。</summary>
public sealed partial class HomeVersionCardItem : ObservableObject
{
    public HomeVersionCardItem(GameVersion version, bool isSelected, string lastPlayedText)
    {
        Version = version;
        _isSelected = isSelected;
        _isFavorite = version.IsFavorite;
        LastPlayedText = lastPlayedText;
    }

    public GameVersion Version { get; }

    public string Id => Version.Id;

    public string Name => Version.Name;

    public ModLoader Loader => Version.Loader;

    public string Subtitle => $"{Version.MinecraftVersion} · {Version.DisplayLoader}{Version.IsolationBadge}";

    public string MetaLine => $"{Version.MinecraftVersion} · {Version.DisplayLoader}{Version.IsolationBadge} · {LastPlayedText}";

    public string? IconPath => Version.IconPath;

    public bool HasIcon => Version.HasIcon;

    public string LastPlayedText { get; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isFavorite;
}

/// <summary>主页账户快捷切换列表的数据项。</summary>
public sealed partial class HomeAccountItem : ObservableObject
{
    public HomeAccountItem(GameAccount account, bool isActive, string? avatarPath)
    {
        Account = account;
        IsActive = isActive;
        _avatarPath = avatarPath;
    }

    public GameAccount Account { get; }

    public string Id => Account.Id;

    public string Username => Account.Username;

    public string Subtitle => HomeViewModel.FormatAccountSubtitle(Account.MicrosoftAccount, "微软正版账户");

    public bool IsActive { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvatar))]
    private string? _avatarPath;

    public bool HasAvatar => !string.IsNullOrEmpty(AvatarPath);
}

public sealed partial class HomeViewModel : ViewModelBase
{
    /// <summary>下载与加载器会上报得很频繁，界面最多每 80ms 刷新一次。</summary>
    private const int UiSyncIntervalMs = 80;

    private const int MaxQuickCards = 8;

    private static readonly TimeSpan LaunchStatusAutoDismissDelay = TimeSpan.FromSeconds(5);

    private readonly IVersionRepository _versions;
    private readonly IMinecraftFolderService _folders;
    private readonly IContentManager _content;
    private readonly IJavaDetector _javaDetector;
    private readonly IGameLaunchService _launchService;
    private readonly IAccountStore _accounts;
    private readonly IAvatarCacheService _avatars;
    private readonly ISettingsService _settings;
    private readonly IMemoryAllocationService _memory;
    private readonly MinecraftPaths _paths;
    private readonly IDialogService _dialogs;
    private readonly TaskbarProgressService _taskbar;
    private readonly GameProcessCoordinator _processCoordinator;
    private readonly IModProfileService _modProfiles;
    private readonly ILogger<HomeViewModel> _logger;

    private CancellationTokenSource? _launchCts;
    private CancellationTokenSource? _autoCollapseCts;
    private CancellationTokenSource? _statusAutoDismissCts;
    private LaunchProgressTracker? _tracker;
    private long _lastUiSyncTimestamp;
    private long _launchStartedTimestamp;
    private IReadOnlyList<JavaRuntime> _detectedJavas = [];
    private string? _activeAccountEmail;
    private bool _suppressSelectionSave;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedVersion))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionName))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionMcText))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionLoader))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionLoaderText))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionIconPath))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionHasIcon))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionIsFavorite))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionLastPlayedText))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionLastPlayedSummary))]
    [NotifyPropertyChangedFor(nameof(SelectedVersionSummary))]
    [NotifyPropertyChangedFor(nameof(IsolationHint))]
    [NotifyPropertyChangedFor(nameof(IsolationStatus))]
    private GameVersion? _SelectedVersion;

    [ObservableProperty]
    private string _activeFolderName = "";

    [ObservableProperty]
    private string _activeFolderPath = "";

    [ObservableProperty]
    private string _activeFolderSummary = "";

    [ObservableProperty]
    private string _javaStatus = "未检测";

    [ObservableProperty]
    private string _javaCardBadge = "检测中";

    [ObservableProperty]
    private string _javaCardHeadline = "检测中…";

    [ObservableProperty]
    private string _javaCardDetail = "";

    [ObservableProperty]
    private bool _hasJavaWarning;

    [ObservableProperty]
    private string _memoryModeBadge = "自动";

    [ObservableProperty]
    private string _memoryCardHeadline = "—";

    [ObservableProperty]
    private string _memoryCardDetail = "";

    [ObservableProperty]
    private string _selectedVersionModsText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModCount))]
    [NotifyPropertyChangedFor(nameof(ModCountText))]
    [NotifyPropertyChangedFor(nameof(ModsActionLabel))]
    private int _modCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveCount))]
    [NotifyPropertyChangedFor(nameof(SaveCountText))]
    [NotifyPropertyChangedFor(nameof(SavesActionLabel))]
    private int _saveCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResourcePackCount))]
    [NotifyPropertyChangedFor(nameof(ResourcePackCountText))]
    [NotifyPropertyChangedFor(nameof(ResourcePacksActionLabel))]
    private int _resourcePackCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasShaderPackCount))]
    [NotifyPropertyChangedFor(nameof(ShaderPackCountText))]
    [NotifyPropertyChangedFor(nameof(ShaderPacksActionLabel))]
    private int _shaderPackCount;

    public bool HasModCount => ModCount > 0;
    public string ModCountText => ModCount > 0 ? ModCount.ToString() : "";
    public string ModsActionLabel => ModCount > 0 ? $"Mods ({ModCount})" : "Mods";

    public bool HasSaveCount => SaveCount > 0;
    public string SaveCountText => SaveCount > 0 ? SaveCount.ToString() : "";
    public string SavesActionLabel => SaveCount > 0 ? $"存档 ({SaveCount})" : "存档";

    public bool HasResourcePackCount => ResourcePackCount > 0;
    public string ResourcePackCountText => ResourcePackCount > 0 ? ResourcePackCount.ToString() : "";
    public string ResourcePacksActionLabel => ResourcePackCount > 0 ? $"资源包 ({ResourcePackCount})" : "资源包";

    public bool HasShaderPackCount => ShaderPackCount > 0;
    public string ShaderPackCountText => ShaderPackCount > 0 ? ShaderPackCount.ToString() : "";
    public string ShaderPacksActionLabel => ShaderPackCount > 0 ? $"光影 ({ShaderPackCount})" : "光影";

    [ObservableProperty]
    private string _activeModProfileBadgeText = "";

    [ObservableProperty]
    private bool _showModProfileBadge;

    public ObservableCollection<ModProfileChoiceItem> HomeModProfiles { get; } = new();

    [ObservableProperty]
    private bool _isFavoritesFilter;

    [ObservableProperty]
    private string _versionSearchQuery = "";

    [ObservableProperty]
    private bool _isLaunching;

    /// <summary>底部进度卡片的开合状态；真正的形变动画由 LaunchDock 监听它触发。</summary>
    [ObservableProperty]
    private bool _isLaunchCardOpen;

    [ObservableProperty]
    private double _launchProgress;

    [ObservableProperty]
    private string _launchPercentText = "";

    [ObservableProperty]
    private bool _isProgressIndeterminate = true;

    [ObservableProperty]
    private double _progressBarValue = 1;

    [ObservableProperty]
    private string _launchMetricText = "";

    [ObservableProperty]
    private string _launchHeadline = "";

    /// <summary>启动时快照的版本描述，避免导航回来时 RefreshAsync 改了选择导致卡片标题变化。</summary>
    [ObservableProperty]
    private string _LaunchingVersionName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LaunchingVersionHasIcon))]
    private string? _launchingVersionIconPath;

    public bool LaunchingVersionHasIcon => !string.IsNullOrEmpty(LaunchingVersionIconPath);

    [ObservableProperty]
    private string _launchStageMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLaunchStats))]
    private string _launchStats = "";

    [ObservableProperty]
    private string _launchDetail = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLaunchError))]
    private string _launchErrorMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastCrashAnalysis))]
    private CrashAnalysisResult? _lastCrashAnalysis;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLaunchErrorDetails))]
    private string _launchErrorDetails = "";

    public bool HasLaunchErrorDetails => !string.IsNullOrWhiteSpace(LaunchErrorDetails);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLaunchErrorLogPath))]
    private string _launchErrorLogPath = "";

    public bool HasLaunchErrorLogPath => !string.IsNullOrWhiteSpace(LaunchErrorLogPath) && File.Exists(LaunchErrorLogPath);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleErrorDetailsText))]
    private bool _isErrorDetailsExpanded;

    public string ToggleErrorDetailsText => IsErrorDetailsExpanded ? "收起详情" : "查看详情";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyErrorButtonText))]
    private bool _isErrorCopied;

    public string CopyErrorButtonText => IsErrorCopied ? "已复制" : "复制错误";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLaunchRunning))]
    [NotifyPropertyChangedFor(nameof(IsLaunchSucceeded))]
    [NotifyPropertyChangedFor(nameof(IsLaunchFailed))]
    [NotifyPropertyChangedFor(nameof(IsLaunchCanceled))]
    private LaunchOutcome _launchResult = LaunchOutcome.Running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedIn))]
    [NotifyPropertyChangedFor(nameof(AccountSubtitle))]
    private string _accountSummary = "未登录";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveAccountAvatar))]
    private string? _activeAccountAvatarPath;

    public bool HasActiveAccountAvatar => !string.IsNullOrEmpty(ActiveAccountAvatarPath);

    public HomeViewModel(
        IVersionRepository versions,
        IMinecraftFolderService folders,
        IContentManager content,
        IJavaDetector javaDetector,
        IGameLaunchService launchService,
        IAccountStore accounts,
        IAvatarCacheService avatars,
        ISettingsService settings,
        IMemoryAllocationService memory,
        MinecraftPaths paths,
        IDialogService dialogs,
        TaskbarProgressService taskbar,
        GameProcessCoordinator processCoordinator,
        IModProfileService modProfiles,
        ILogger<HomeViewModel> logger)
    {
        _versions = versions;
        _folders = folders;
        _content = content;
        _javaDetector = javaDetector;
        _launchService = launchService;
        _accounts = accounts;
        _avatars = avatars;
        _settings = settings;
        _memory = memory;
        _paths = paths;
        _dialogs = dialogs;
        _taskbar = taskbar;
        _processCoordinator = processCoordinator;
        _modProfiles = modProfiles;
        _logger = logger;
    }

    /// <summary>没有登录账户时启动必定失败，提前在界面上标出来。</summary>
    public bool IsSignedIn => !string.IsNullOrEmpty(_accounts.ActiveAccountId);

    public string AccountSubtitle => IsSignedIn
        ? FormatAccountSubtitle(_activeAccountEmail, "微软正版")
        : "点击登录";

    internal static string FormatAccountSubtitle(string? microsoftAccount, string fallback) =>
        !string.IsNullOrWhiteSpace(microsoftAccount) && microsoftAccount.Contains('@', StringComparison.Ordinal)
            ? microsoftAccount.Trim()
            : fallback;

    /// <summary>点了启动但一个版本都没有时，在卡片里给出警告。</summary>
    [ObservableProperty]
    private bool _IsNoVersionWarningOpen;

    public ObservableCollection<GameVersion> Versions { get; } = new();

    public ObservableCollection<HomeVersionCardItem> QuickVersions { get; } = new();

    public ObservableCollection<GameVersion> FilteredVersions { get; } = new();

    public ObservableCollection<HomeAccountItem> Accounts { get; } = new();

    /// <summary>步骤条数据源；每次启动重建一次，进度事件只改条目的状态。</summary>
    public ObservableCollection<LaunchStageItem> LaunchStages { get; } = new();

    public bool HasSelectedVersion => SelectedVersion is not null;

    public bool HasVersions => Versions.Count > 0;

    public bool HasQuickVersions => QuickVersions.Count > 0;

    public bool IsQuickFavoritesEmpty => IsFavoritesFilter && QuickVersions.Count == 0 && Versions.Count > 0;

    public bool HasFilteredVersions => FilteredVersions.Count > 0;

    public bool HasAccounts => Accounts.Count > 0;

    public string VersionCountBadge => $"{Versions.Count} 个版本";

    public string SelectedVersionName => SelectedVersion?.Name ?? "未选择版本";

    public string SelectedVersionMcText => SelectedVersion is { } instance
        ? $"MC {instance.MinecraftVersion}"
        : "";

    public ModLoader SelectedVersionLoader => SelectedVersion?.Loader ?? ModLoader.Vanilla;

    public string SelectedVersionLoaderText => SelectedVersion?.DisplayLoader ?? "";

    public string? SelectedVersionIconPath => SelectedVersion?.IconPath;

    public bool SelectedVersionHasIcon => SelectedVersion?.HasIcon == true;

    public bool SelectedVersionIsFavorite => SelectedVersion?.IsFavorite == true;

    public string SelectedVersionLastPlayedText => FormatLastPlayed(SelectedVersion?.LastPlayedAt);

    public string SelectedVersionLastPlayedSummary => SelectedVersion?.LastPlayedAt is { } playedAt
        ? $"上次运行 · {FormatLastPlayed(playedAt)}"
        : "未运行";

    public bool HasLaunchStats => !string.IsNullOrWhiteSpace(LaunchStats);

    public bool HasLaunchError => !string.IsNullOrWhiteSpace(LaunchErrorMessage);

    public bool HasLastCrashAnalysis => LastCrashAnalysis is not null;

    public bool IsLaunchRunning => LaunchResult == LaunchOutcome.Running;

    public bool IsLaunchSucceeded => LaunchResult == LaunchOutcome.Succeeded;

    public bool IsLaunchFailed => LaunchResult == LaunchOutcome.Failed;

    public bool IsLaunchCanceled => LaunchResult == LaunchOutcome.Canceled;

    public string SelectedVersionSummary => SelectedVersion is { } instance
        ? $"{instance.MinecraftVersion} · {instance.DisplayLoader}"
        : "暂无版本";

    /// <summary>主页只展示隔离状态，修改统一在「管理 → 版本 → 设置」里做。</summary>
    public string IsolationStatus => SelectedVersion is not { } version
        ? "—"
        : version.VersionIsolation ? "版本隔离" : "共享目录";

    /// <summary>当前版本实际使用的游戏目录摘要。</summary>
    public string IsolationHint => SelectedVersion is not { } version
        ? ""
        : version.VersionIsolation ? "独立目录" : "共享目录";

    partial void OnSelectedVersionChanged(GameVersion? value)
    {
        SyncQuickCardSelection();
        UpdateEnvironmentInfo();
        if (!_suppressSelectionSave)
        {
            _ = _folders.SetSelectedVersionAsync(value?.Id);
        }
    }

    partial void OnIsFavoritesFilterChanged(bool value)
    {
        RebuildQuickVersions();
    }

    partial void OnVersionSearchQueryChanged(string value)
    {
        RebuildFilteredVersions();
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            IsBusy = true;
            ErrorMessage = null;

            var activeFolder = _folders.GetActiveFolder();
            ActiveFolderName = activeFolder.Name;
            ActiveFolderPath = _folders.ResolvePath(activeFolder);
            ActiveFolderSummary = $"{activeFolder.Name} · {ActiveFolderPath}";

            var storedId = _folders.GetSelectedVersionId();
            var previousId = SelectedVersion?.Id;
            var versions = await _versions.GetAllAsync();
            Versions.Clear();
            foreach (var instance in versions)
            {
                if (!instance.IsHidden || string.Equals(instance.Id, storedId, StringComparison.Ordinal))
                {
                    Versions.Add(instance);
                }
            }

            OnPropertyChanged(nameof(HasVersions));
            OnPropertyChanged(nameof(VersionCountBadge));

            // 版本列表重载后，之前那次「没有版本」的警告不再适用
            IsNoVersionWarningOpen = false;

            // 优先还原当前 MC 文件夹记忆的版本，其次保留页面先前选中的版本，首次进入选最近游玩或收藏
            _suppressSelectionSave = true;
            try
            {
                if (!IsLaunchCardOpen)
                {
                    SelectedVersion = Versions.FirstOrDefault(item => string.Equals(item.Id, storedId, StringComparison.Ordinal))
                                      ?? Versions.FirstOrDefault(item => string.Equals(item.Id, previousId, StringComparison.Ordinal))
                                      ?? Versions
                                          .OrderByDescending(item => item.LastPlayedAt ?? DateTimeOffset.MinValue)
                                          .ThenByDescending(item => item.IsFavorite)
                                          .FirstOrDefault();
                }
                else if (SelectedVersion is { } selected)
                {
                    SelectedVersion = Versions.FirstOrDefault(item => item.Id == selected.Id) ?? selected;
                }
            }
            finally
            {
                _suppressSelectionSave = false;
            }

            if (!string.Equals(storedId, SelectedVersion?.Id, StringComparison.Ordinal))
            {
                await _folders.SetSelectedVersionAsync(SelectedVersion?.Id);
            }

            _detectedJavas = await _javaDetector.DetectAsync();
            JavaStatus = _detectedJavas.Count == 0
                ? (_settings.Current.AutoDownloadJava ? "未检测到 Java（启动时自动下载）" : "未找到 Java")
                : $"已检测 {_detectedJavas.Count} 个 Java · 最高 Java {_detectedJavas[0].MajorVersion}";

            UpdateEnvironmentInfo();
            RebuildQuickVersions();
            RebuildFilteredVersions();

            await RefreshAccountAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "刷新主页失败");
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshAccountAsync()
    {
        var accounts = await _accounts.GetAllAsync();
        var active = accounts.FirstOrDefault(a => a.Id == _accounts.ActiveAccountId);

        Accounts.Clear();
        var items = new List<HomeAccountItem>(accounts.Count);
        foreach (var account in accounts)
        {
            var cached = _avatars.TryGetCachedPath(account.Id);
            var item = new HomeAccountItem(account, account.Id == _accounts.ActiveAccountId, cached);
            Accounts.Add(item);
            items.Add(item);
        }

        _activeAccountEmail = active?.MicrosoftAccount;
        AccountSummary = active is null ? "未登录" : active.Username;
        ActiveAccountAvatarPath = active is null ? null : _avatars.TryGetCachedPath(active.Id);
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(AccountSubtitle));
        OnPropertyChanged(nameof(HasAccounts));

        if (items.Count > 0)
        {
            _ = LoadAccountAvatarsAsync(items);
        }
    }

    private async Task LoadAccountAvatarsAsync(IReadOnlyList<HomeAccountItem> items)
    {
        try
        {
            foreach (var item in items)
            {
                var path = await _avatars.GetAvatarPathAsync(item.Id);
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                item.AvatarPath = path;
                if (item.Id == _accounts.ActiveAccountId)
                {
                    ActiveAccountAvatarPath = path;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "后台加载账户头像失败");
        }
    }

    [RelayCommand]
    private async Task SwitchAccountAsync(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId) || accountId == _accounts.ActiveAccountId)
        {
            return;
        }

        try
        {
            await _accounts.SetActiveAsync(accountId);
            await RefreshAccountAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换账户失败");
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void SelectVersion(GameVersion? version)
    {
        if (version is null || IsLaunchCardOpen)
        {
            return;
        }

        SelectedVersion = version;
    }

    [RelayCommand]
    private async Task QuickLaunchVersionAsync(GameVersion? version)
    {
        if (version is null || IsLaunching)
        {
            return;
        }

        SelectedVersion = version;
        await LaunchAsync();
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(GameVersion? version)
    {
        if (version is null)
        {
            return;
        }

        var next = !version.IsFavorite;
        version.IsFavorite = next;

        try
        {
            await _versions.SaveSettingsAsync(version);
            OnPropertyChanged(nameof(SelectedVersionIsFavorite));
            RebuildQuickVersions();
            RebuildFilteredVersions();
        }
        catch (Exception ex)
        {
            version.IsFavorite = !next;
            _logger.LogError(ex, "更新收藏状态失败: {VersionId}", version.Id);
            ErrorMessage = ex.Message;
        }
    }

    public Task CommitSelectedVersionAsync() =>
        _folders.SetSelectedVersionAsync(SelectedVersion?.Id);

    [RelayCommand]
    private async Task ToggleSelectedFavoriteAsync()
    {
        if (SelectedVersion is { } version)
        {
            await ToggleFavoriteAsync(version);
        }
    }

    [RelayCommand]
    private void OpenSelectedGameDirectory()
    {
        if (SelectedVersion is not { } version)
        {
            return;
        }

        try
        {
            var gameDir = _paths.ResolveGameDirectory(version.Id, version.VersionIsolation);
            var target = Directory.Exists(gameDir) ? gameDir : _paths.MinecraftRoot;
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "打开游戏目录失败: {VersionId}", version.Id);
            ErrorMessage = $"无法打开游戏目录：{ex.Message}";
        }
    }

    private void RebuildQuickVersions()
    {
        QuickVersions.Clear();

        IEnumerable<GameVersion> query = Versions;
        if (IsFavoritesFilter)
        {
            query = query.Where(v => v.IsFavorite);
        }

        var ordered = query
            .OrderByDescending(v => v.LastPlayedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(v => v.IsFavorite)
            .ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(MaxQuickCards);

        foreach (var version in ordered)
        {
            QuickVersions.Add(new HomeVersionCardItem(
                version,
                version.Id == SelectedVersion?.Id,
                FormatLastPlayed(version.LastPlayedAt)));
        }

        OnPropertyChanged(nameof(HasQuickVersions));
        OnPropertyChanged(nameof(IsQuickFavoritesEmpty));
    }

    private void SyncQuickCardSelection()
    {
        var selectedId = SelectedVersion?.Id;
        foreach (var item in QuickVersions)
        {
            item.IsSelected = item.Id == selectedId;
        }
    }

    private void RebuildFilteredVersions()
    {
        FilteredVersions.Clear();

        var keyword = VersionSearchQuery?.Trim() ?? "";
        var ordered = Versions
            .Where(v => string.IsNullOrEmpty(keyword)
                        || v.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || v.MinecraftVersion.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || v.DisplayLoader.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || v.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(v => v.IsFavorite)
            .ThenByDescending(v => v.LastPlayedAt ?? DateTimeOffset.MinValue)
            .ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase);

        foreach (var version in ordered)
        {
            FilteredVersions.Add(version);
        }

        OnPropertyChanged(nameof(HasFilteredVersions));
    }

    private void UpdateEnvironmentInfo()
    {
        var version = SelectedVersion;
        var gameDir = version is null
            ? null
            : _paths.ResolveGameDirectory(version.Id, version.VersionIsolation);
        var modCount = gameDir is null
            ? 0
            : MemoryAllocationService.CountMods(gameDir);

        if (gameDir is not null)
        {
            ModCount = _content.List(ContentKind.Mods, gameDir).Count;
            SaveCount = _content.List(ContentKind.Saves, gameDir).Count;
            ResourcePackCount = _content.List(ContentKind.ResourcePacks, gameDir).Count;
            ShaderPackCount = _content.List(ContentKind.ShaderPacks, gameDir).Count;
        }
        else
        {
            ModCount = 0;
            SaveCount = 0;
            ResourcePackCount = 0;
            ShaderPackCount = 0;
        }

        SelectedVersionModsText = ModCount > 0 ? $"{ModCount} Mods" : "";
        RefreshHomeModProfiles(version, gameDir, modCount);

        UpdateJavaCard(version);
        UpdateMemoryCard(version, modCount);
    }

    private void RefreshHomeModProfiles(GameVersion? version, string? gameDir, int modCount)
    {
        HomeModProfiles.Clear();
        if (version is null || string.IsNullOrWhiteSpace(gameDir))
        {
            ActiveModProfileBadgeText = "";
            ShowModProfileBadge = false;
            return;
        }

        var config = _modProfiles.Load(gameDir);
        var activeProfile = string.IsNullOrWhiteSpace(config.ActiveProfileId)
            ? null
            : config.Profiles.FirstOrDefault(p => string.Equals(p.Id, config.ActiveProfileId, StringComparison.OrdinalIgnoreCase));

        HomeModProfiles.Add(ModProfileChoiceItem.FreeMode());
        HomeModProfiles[0].IsActive = activeProfile is null;

        foreach (var profile in config.Profiles
                     .OrderByDescending(p => p.IsEnvironmentCompatible(version))
                     .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            HomeModProfiles.Add(ModProfileChoiceItem.FromProfile(profile, version, config.ActiveProfileId));
        }

        if (activeProfile is not null)
        {
            ActiveModProfileBadgeText = activeProfile.Name;
        }
        else if (config.Profiles.Count > 0)
        {
            ActiveModProfileBadgeText = "Mod 集（自由）";
        }
        else
        {
            ActiveModProfileBadgeText = "Mod 集";
        }

        ShowModProfileBadge = version is not null && (modCount > 0 || config.Profiles.Count > 0);
    }

    [RelayCommand]
    private async Task SwitchHomeModProfileAsync(ModProfileChoiceItem? choice)
    {
        if (choice is null || SelectedVersion is not { } version)
        {
            return;
        }

        var gameDir = _paths.ResolveGameDirectory(version.Id, version.VersionIsolation);
        if (choice.IsRealProfile)
        {
            var config = _modProfiles.Load(gameDir);
            var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Id, choice.Id, StringComparison.OrdinalIgnoreCase));
            if (profile is null)
            {
                UpdateEnvironmentInfo();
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
                    return;
                }
            }
        }

        try
        {
            var result = _modProfiles.SwitchProfile(gameDir, choice.Id);
            if (result.ActiveProfileId is not null && !string.IsNullOrWhiteSpace(version.DefaultModProfileId))
            {
                version.DefaultModProfileId = result.ActiveProfileId;
                await _versions.SaveSettingsAsync(version);
            }

            UpdateEnvironmentInfo();
            StatusMessage = result.ActiveProfileId is null
                ? "已切换至自由模式（不限集）。"
                : $"已切换至 Mod 集「{result.ActiveProfileName}」（启用 {result.EnabledCount}，移入仓库 {result.DisabledCount}）。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "主页切换 Mod 集失败: {ProfileId}", choice.Id);
            ErrorMessage = ex.Message;
        }
    }

    private void UpdateJavaCard(GameVersion? version)
    {
        var requirement = version is not null ? JavaRequirements.For(version) : null;
        var isForcedAuto = string.Equals(version?.JavaPath, JavaSelectionValues.Auto, StringComparison.OrdinalIgnoreCase);

        if (!isForcedAuto && !string.IsNullOrWhiteSpace(version?.JavaPath))
        {
            var path = version.JavaPath!;
            var exists = File.Exists(path) || Directory.Exists(path);
            var matched = _detectedJavas.FirstOrDefault(r =>
                string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            var incompatible = exists && matched is not null && requirement is not null && !requirement.IsSatisfiedBy(matched);

            HasJavaWarning = !exists || incompatible;
            JavaCardBadge = !exists ? "路径无效" : incompatible ? "不兼容" : "独立";
            JavaCardHeadline = matched is not null ? $"Java {matched.MajorVersion}" : Path.GetFileName(path);
            JavaCardDetail = !exists
                ? $"路径不存在：{path}"
                : incompatible
                    ? $"需要 {requirement!.Describe()} · {path}"
                    : matched is not null
                        ? $"Java {matched.Version} ({matched.ArchitectureLabel}) · {path}"
                        : path;
            return;
        }

        if (!isForcedAuto && !string.IsNullOrWhiteSpace(_settings.Current.JavaPath))
        {
            var path = _settings.Current.JavaPath!;
            var exists = File.Exists(path) || Directory.Exists(path);
            var matched = _detectedJavas.FirstOrDefault(r =>
                string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            var incompatible = exists && matched is not null && requirement is not null && !requirement.IsSatisfiedBy(matched);

            HasJavaWarning = !exists || incompatible;
            JavaCardBadge = !exists ? "路径无效" : incompatible ? "不兼容" : "手动";
            JavaCardHeadline = matched is not null ? $"Java {matched.MajorVersion}" : Path.GetFileName(path);
            JavaCardDetail = !exists
                ? $"路径不存在：{path}"
                : incompatible
                    ? $"需要 {requirement!.Describe()} · {path}"
                    : matched is not null
                        ? $"Java {matched.Version} ({matched.ArchitectureLabel}) · {path}"
                        : path;
            return;
        }

        if (version is not null && requirement is not null)
        {
            var matched = _detectedJavas.Count > 0 ? _javaDetector.Select(_detectedJavas, requirement) : null;
            if (matched is not null)
            {
                HasJavaWarning = false;
                JavaCardBadge = isForcedAuto ? "独立" : "自动";
                JavaCardHeadline = $"Java {matched.MajorVersion}";
                JavaCardDetail = $"Java {matched.Version} ({matched.ArchitectureLabel}) · 满足 {requirement.Describe()}";
                return;
            }

            if (_settings.Current.AutoDownloadJava)
            {
                HasJavaWarning = false;
                JavaCardBadge = "自动下载";
                JavaCardHeadline = requirement.Describe();
                JavaCardDetail = $"未检测到兼容运行时，启动时自动下载 {requirement.Describe()}";
                return;
            }

            HasJavaWarning = true;
            JavaCardBadge = "缺失";
            JavaCardHeadline = $"缺少 {requirement.Describe()}";
            JavaCardDetail = "前往设置开启自动下载或指定 Java 路径";
            return;
        }

        if (_detectedJavas.Count > 0)
        {
            var primary = _detectedJavas[0];
            HasJavaWarning = false;
            JavaCardBadge = "自动";
            JavaCardHeadline = $"Java {primary.MajorVersion}";
            JavaCardDetail = $"Java {primary.Version} ({primary.ArchitectureLabel}) · 共 {_detectedJavas.Count} 个运行时";
            return;
        }

        if (_settings.Current.AutoDownloadJava)
        {
            HasJavaWarning = false;
            JavaCardBadge = "自动下载";
            JavaCardHeadline = "自动获取";
            JavaCardDetail = "启动时自动下载所需 Java 运行时";
            return;
        }

        HasJavaWarning = true;
        JavaCardBadge = "缺失";
        JavaCardHeadline = "无可用 Java";
        JavaCardDetail = "前往设置开启自动下载或指定 Java 路径";
    }

    private void UpdateMemoryCard(GameVersion? version, int modCount)
    {
        var systemMemory = _memory.GetSystemMemory();

        int effectiveMb;
        if (version?.MaxMemoryMb is { } versionOverride)
        {
            MemoryModeBadge = "独立";
            effectiveMb = MemoryAllocator.Clamp(versionOverride);
        }
        else if (_settings.Current.MemoryAllocationMode == MemoryAllocationMode.Manual)
        {
            MemoryModeBadge = "手动";
            effectiveMb = MemoryAllocator.Clamp(_settings.Current.MaxMemoryMb);
        }
        else
        {
            MemoryModeBadge = "自动";
            effectiveMb = MemoryAllocator.Recommend(systemMemory.TotalMb, systemMemory.AvailableMb, modCount);
        }

        MemoryCardHeadline = FormatMemoryGb(effectiveMb);

        if (systemMemory.TotalMb > 0)
        {
            var parts = new List<string>(3)
            {
                $"上限 {effectiveMb} MB",
                $"物理 {FormatMemoryGb(systemMemory.TotalMb)}",
                $"可用 {FormatMemoryGb(systemMemory.AvailableMb)}",
            };
            if (MemoryModeBadge == "自动" && modCount > 0)
            {
                parts.Add($"{modCount} Mods");
            }

            MemoryCardDetail = string.Join(" · ", parts);
        }
        else
        {
            MemoryCardDetail = $"上限 {effectiveMb} MB";
        }
    }

    private static string FormatMemoryDisplay(int mb) => mb >= 1024
        ? $"{mb / 1024.0:0.#} GB ({mb} MB)"
        : $"{mb} MB";

    private static string FormatMemoryGb(int mb) => mb >= 1024
        ? $"{mb / 1024.0:0.#} GB"
        : $"{mb} MB";

    private static string FormatLastPlayed(DateTimeOffset? lastPlayed)
    {
        if (lastPlayed is not { } time)
        {
            return "未运行";
        }

        var elapsed = DateTimeOffset.Now - time;
        if (elapsed.TotalMinutes < 1)
        {
            return "刚刚";
        }

        if (elapsed.TotalHours < 1)
        {
            return $"{Math.Max(1, (int)elapsed.TotalMinutes)} 分钟前";
        }

        if (elapsed.TotalDays < 1)
        {
            return $"{Math.Max(1, (int)elapsed.TotalHours)} 小时前";
        }

        if (elapsed.TotalDays < 2)
        {
            return "昨天";
        }

        if (elapsed.TotalDays < 14)
        {
            return $"{(int)elapsed.TotalDays} 天前";
        }

        return time.ToLocalTime().ToString("yyyy/MM/dd");
    }

    [RelayCommand]
    private async Task LaunchAsync()
    {
        if (SelectedVersion is not { } instance)
        {
            IsNoVersionWarningOpen = true;
            return;
        }

        if (!IsSignedIn)
        {
            ErrorMessage = "未登录微软账户，请先登录。";
            return;
        }

        if (IsLaunching)
        {
            return;
        }

        _autoCollapseCts?.Cancel();
        CancelStatusAutoDismiss();

        var tracker = new LaunchProgressTracker(instance);
        _tracker = tracker;
        PrepareLaunchUi(instance, tracker);

        _launchCts = new CancellationTokenSource();
        var token = _launchCts.Token;

        ErrorMessage = null;
        StatusMessage = null;

        // IsLaunching 先置位，卡片里的「取消」在第一帧就是可见的
        IsLaunching = true;
        IsLaunchCardOpen = true;

        var downloadProgress = new Progress<DownloadProgress>(p =>
        {
            if (!IsLaunching || !ReferenceEquals(_tracker, tracker))
            {
                return;
            }

            tracker.Report(p);

            var ratio = p.TotalBytes > 0
                ? p.Ratio
                : p.TotalFiles > 0 ? (double)p.CompletedFiles / p.TotalFiles : (double?)null;

            // 界面和任务栏一起节流；阶段切换和终止事件会强制刷新
            if (SyncLaunchState(force: false))
            {
                _taskbar.Report(ratio);
            }
        });

        // 只有本次真的装过加载器时，才需要在后续阶段把任务栏从安装进度切回待定状态
        var loaderStageSeen = false;

        var stageProgress = new Progress<LaunchStageChanged>(s =>
        {
            if (!IsLaunching || !ReferenceEquals(_tracker, tracker))
            {
                return;
            }

            tracker.Report(s);
            SyncLaunchState(force: true);

            switch (s.Stage)
            {
                case LaunchStage.InstallingLoader:
                    loaderStageSeen = true;
                    // 加载器安装不走 DownloadProgress，用阶段自带的比例喂任务栏。
                    // 比例为 0 表示这一步没有可细分的进度，显示滚动的待定状态。
                    _taskbar.Report(s.Ratio > 0 ? s.Ratio : null);
                    break;

                case LaunchStage.ResolvingVersion when loaderStageSeen:
                    // 装完还要解析版本、补齐文件；先切回待定状态，
                    // 否则进度条会停在安装阶段的旧比例上
                    _taskbar.Report(null);
                    break;

                case LaunchStage.Starting:
                    // 补齐文件结束、转入启动游戏时闪一下任务栏，提示下载已完成
                    _taskbar.Flash();
                    break;

                case LaunchStage.WaitingForWindow:
                    // 已经在等游戏窗口，下载进度不再有意义，切回不确定状态
                    _taskbar.Report(null);
                    break;
            }
        });

        using var elapsedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var elapsedTask = RunLaunchElapsedTimerAsync(tracker, elapsedCts.Token);

        try
        {
            var session = await _launchService.LaunchSessionAsync(
                instance, downloadProgress, stageProgress, token);

            tracker.Complete();
            SyncLaunchState(force: true);
            var statusMessage = $"已启动“{instance.Name}”";
            StatusMessage = statusMessage;
            ScheduleStatusAutoDismiss(statusMessage, LaunchStatusAutoDismissDelay);

            // 成功态停留一会儿再缩回按钮
            ScheduleAutoCollapse(tracker, TimeSpan.FromSeconds(2.5));

            // 窗口出现判定已在 LaunchSessionAsync 内完成，直接按设置处理启动器窗口
            var afterLaunch = _settings.Current.AfterLaunchAction;
            if (afterLaunch != AfterLaunchAction.Nothing)
            {
                ApplyAfterLaunchAction(afterLaunch);
            }
        }
        catch (OperationCanceledException)
        {
            tracker.Cancel();
            SyncLaunchState(force: true);
            ScheduleAutoCollapse(tracker, TimeSpan.FromSeconds(1.5));
        }
        catch (GameLaunchException ex)
        {
            _logger.LogError(ex, "启动版本 {Name} 失败", instance.Name);
            LastCrashAnalysis = ex.CrashAnalysis;
            var headline = ex.CrashAnalysis is { } analysis
                ? $"{analysis.Title}：{analysis.Summary}"
                : ex.Summary;
            var details = !string.IsNullOrWhiteSpace(ex.Details)
                ? ex.Details
                : ex.CrashAnalysis?.KeyLogExcerpt;
            tracker.Fail(headline, details, ex.LogPath);
            SyncLaunchState(force: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启动版本 {Name} 失败", instance.Name);
            LastCrashAnalysis = null;
            if (ex is LaunchException launchEx)
            {
                tracker.Fail(launchEx.Summary, launchEx.Details, launchEx.LogPath);
            }
            else
            {
                tracker.Fail(ex.Message);
            }

            SyncLaunchState(force: true);
            // 错误直接显示在卡片里，不再弹模态框挡住进度详情
        }
        finally
        {
            elapsedCts.Cancel();
            try
            {
                await elapsedTask;
            }
            catch (OperationCanceledException)
            {
            }

            IsLaunching = false;
            _taskbar.Reset();
            _launchCts?.Dispose();
            _launchCts = null;
        }
    }

    [RelayCommand]
    private async Task ShowLastCrashAnalysisAsync()
    {
        if (LastCrashAnalysis is not { } analysis)
        {
            return;
        }

        await _processCoordinator.ShowCrashReportAsync(analysis);
    }

    [RelayCommand]
    private async Task ExportLastCrashLogsAsync()
    {
        if (LastCrashAnalysis is not { } analysis)
        {
            return;
        }

        try
        {
            var path = await _processCoordinator.ExportCrashReportInteractiveAsync(analysis);
            if (!string.IsNullOrWhiteSpace(path))
            {
                CancelStatusAutoDismiss();
                StatusMessage = $"已导出崩溃日志包：{path}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导出崩溃日志包失败");
            ErrorMessage = $"导出日志包失败：{ex.Message}";
        }
    }

    private void ApplyAfterLaunchAction(AfterLaunchAction action)
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        window.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                switch (action)
                {
                    case AfterLaunchAction.Minimize:
                        if (window.AppWindow?.Presenter is OverlappedPresenter presenter)
                        {
                            presenter.Minimize();
                        }

                        break;

                    case AfterLaunchAction.Close:
                        window.Close();
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "游戏启动后处理启动器窗口失败");
            }
        });
    }

    [RelayCommand]
    private void CancelLaunch()
    {
        try
        {
            _launchCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 启动已经结束，CTS 在 finally 里释放过了
        }
    }

    [RelayCommand]
    private void DismissLaunchCard()
    {
        if (IsLaunching)
        {
            return;
        }

        _autoCollapseCts?.Cancel();
        IsLaunchCardOpen = false;
    }

    public void DismissStatusMessage()
    {
        CancelStatusAutoDismiss();
        StatusMessage = null;
    }

    [RelayCommand]
    private void ToggleErrorDetails()
    {
        IsErrorDetailsExpanded = !IsErrorDetailsExpanded;
    }

    [RelayCommand]
    private void OpenLaunchLog()
    {
        if (!HasLaunchErrorLogPath)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(LaunchErrorLogPath)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "无法打开游戏日志: {Path}", LaunchErrorLogPath);
        }
    }

    [RelayCommand]
    private async Task CopyLaunchErrorAsync()
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(LaunchErrorMessage))
        {
            parts.Add(LaunchErrorMessage);
        }

        if (!string.IsNullOrWhiteSpace(LaunchErrorDetails))
        {
            parts.Add(LaunchErrorDetails);
        }

        if (!string.IsNullOrWhiteSpace(LaunchErrorLogPath))
        {
            parts.Add($"完整日志：{LaunchErrorLogPath}");
        }

        if (parts.Count == 0)
        {
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(string.Join(Environment.NewLine + Environment.NewLine, parts));
            Clipboard.SetContent(package);

            IsErrorCopied = true;
            await Task.Delay(1500);
            IsErrorCopied = false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "复制启动错误失败");
        }
    }

    private async Task RunLaunchElapsedTimerAsync(LaunchProgressTracker tracker, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!IsLaunching || !ReferenceEquals(_tracker, tracker))
            {
                break;
            }

            if (IsProgressIndeterminate)
            {
                LaunchMetricText = FormatLaunchMetric(tracker);
            }
        }
    }

    private void PrepareLaunchUi(GameVersion instance, LaunchProgressTracker tracker)
    {
        LaunchStages.Clear();
        for (var i = 0; i < tracker.Plan.Count; i++)
        {
            LaunchStages.Add(new LaunchStageItem(tracker.Plan[i], i == tracker.Plan.Count - 1));
        }

        _launchStartedTimestamp = Stopwatch.GetTimestamp();
        LaunchResult = LaunchOutcome.Running;
        LaunchProgress = 0;
        LaunchPercentText = "0%";
        IsProgressIndeterminate = true;
        ProgressBarValue = 0;
        LaunchMetricText = $"步骤 1/{tracker.TotalSteps}";
        LaunchHeadline = "正在启动";
        LaunchingVersionName = $"{instance.Name} · {instance.MinecraftVersion} · {instance.DisplayLoader}";
        LaunchingVersionIconPath = instance.IconPath;
        LaunchStageMessage = "准备启动…";
        LaunchDetail = "";
        LaunchStats = "";
        LaunchErrorMessage = "";
        LastCrashAnalysis = null;
        LaunchErrorDetails = "";
        LaunchErrorLogPath = "";
        IsErrorDetailsExpanded = false;
        IsErrorCopied = false;
        _lastUiSyncTimestamp = 0;
    }

    /// <summary>
    /// 把状态机的快照同步到可绑定属性。返回 false 表示被节流跳过，调用方可据此跳过任务栏更新。
    /// </summary>
    private bool SyncLaunchState(bool force)
    {
        if (_tracker is not { } tracker)
        {
            return false;
        }

        var now = Stopwatch.GetTimestamp();
        if (!force
            && Stopwatch.GetElapsedTime(_lastUiSyncTimestamp, now).TotalMilliseconds < UiSyncIntervalMs)
        {
            return false;
        }

        _lastUiSyncTimestamp = now;

        for (var i = 0; i < LaunchStages.Count && i < tracker.States.Count; i++)
        {
            LaunchStages[i].State = tracker.States[i];
        }

        LaunchProgress = Math.Max(LaunchProgress, tracker.OverallRatio);
        LaunchPercentText = $"{LaunchProgress:P0}";
        LaunchResult = tracker.Outcome;

        IsProgressIndeterminate = tracker.Outcome == LaunchOutcome.Running && !tracker.IsActiveStageDeterminate;
        ProgressBarValue = tracker.Outcome == LaunchOutcome.Running
            ? tracker.IsActiveStageDeterminate ? tracker.ActiveStageRatio : 0
            : 1;
        LaunchMetricText = FormatLaunchMetric(tracker);

        LaunchStageMessage = tracker.Outcome switch
        {
            LaunchOutcome.Succeeded => "游戏窗口已出现",
            LaunchOutcome.Canceled => "已取消",
            _ => tracker.ActiveMessage,
        };

        // 文件名只在下载阶段展示，进入启动阶段后不再留着上一条
        LaunchDetail = tracker.ActiveStage == LaunchStage.Downloading
            ? tracker.CurrentFile
            : "";

        LaunchStats = FormatLaunchStats(tracker);
        LaunchErrorMessage = tracker.ErrorMessage ?? "";
        LaunchErrorDetails = tracker.ErrorDetails ?? "";
        LaunchErrorLogPath = tracker.ErrorLogPath ?? "";
        LaunchHeadline = tracker.Outcome switch
        {
            LaunchOutcome.Succeeded => "游戏已启动",
            LaunchOutcome.Failed => "启动失败",
            LaunchOutcome.Canceled => "已取消",
            _ => "正在启动",
        };

        return true;
    }

    private string FormatLaunchMetric(LaunchProgressTracker tracker) => tracker.Outcome switch
    {
        LaunchOutcome.Succeeded => "已完成",
        LaunchOutcome.Failed => "启动失败",
        LaunchOutcome.Canceled => "已取消",
        _ when tracker.IsActiveStageDeterminate => $"{tracker.ActiveStageRatio:P0}",
        _ => FormatIndeterminateMetric(tracker),
    };

    private string FormatIndeterminateMetric(LaunchProgressTracker tracker)
    {
        var stepText = $"步骤 {tracker.ActiveStepNumber}/{tracker.TotalSteps}";
        var elapsed = _launchStartedTimestamp > 0
            ? Stopwatch.GetElapsedTime(_launchStartedTimestamp)
            : TimeSpan.Zero;

        return elapsed.TotalSeconds >= 2
            ? $"{stepText} · {elapsed:mm\\:ss}"
            : stepText;
    }

    private static string FormatLaunchStats(LaunchProgressTracker tracker)
    {
        if (tracker.TotalFiles <= 0 && tracker.TotalBytes <= 0)
        {
            return "";
        }

        var parts = new List<string>(2);
        if (tracker.TotalFiles > 0)
        {
            parts.Add($"{tracker.CompletedFiles}/{tracker.TotalFiles} 文件");
        }

        if (tracker.TotalBytes > 0)
        {
            parts.Add(
                $"{ModDisplay.FileSize(tracker.DownloadedBytes)} / {ModDisplay.FileSize(tracker.TotalBytes)}");
        }

        return string.Join(" · ", parts);
    }

    private void ScheduleAutoCollapse(LaunchProgressTracker tracker, TimeSpan delay)
    {
        _autoCollapseCts?.Cancel();

        var cts = new CancellationTokenSource();
        _autoCollapseCts = cts;
        _ = CollapseAfterDelayAsync(tracker, delay, cts);
    }

    private async Task CollapseAfterDelayAsync(
        LaunchProgressTracker tracker,
        TimeSpan delay,
        CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(delay, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_autoCollapseCts, cts))
            {
                _autoCollapseCts = null;
            }

            cts.Dispose();
        }

        // 期间可能已经开始了新一轮启动或手动收起
        if (!ReferenceEquals(_tracker, tracker) || !IsLaunchCardOpen)
        {
            return;
        }

        if (tracker.Outcome is LaunchOutcome.Succeeded or LaunchOutcome.Canceled)
        {
            IsLaunchCardOpen = false;
        }
    }

    private void ScheduleStatusAutoDismiss(string expectedMessage, TimeSpan delay)
    {
        CancelStatusAutoDismiss();

        var cts = new CancellationTokenSource();
        _statusAutoDismissCts = cts;
        _ = DismissStatusAfterDelayAsync(expectedMessage, delay, cts);
    }

    private void CancelStatusAutoDismiss()
    {
        var cts = _statusAutoDismissCts;
        _statusAutoDismissCts = null;
        cts?.Cancel();
    }

    private async Task DismissStatusAfterDelayAsync(
        string expectedMessage,
        TimeSpan delay,
        CancellationTokenSource cts)
    {
        var shouldDismiss = false;
        try
        {
            await Task.Delay(delay, cts.Token);
            shouldDismiss = ReferenceEquals(_statusAutoDismissCts, cts)
                            && !cts.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_statusAutoDismissCts, cts))
            {
                _statusAutoDismissCts = null;
            }

            cts.Dispose();
        }

        if (shouldDismiss && string.Equals(StatusMessage, expectedMessage, StringComparison.Ordinal))
        {
            StatusMessage = null;
        }
    }
}
