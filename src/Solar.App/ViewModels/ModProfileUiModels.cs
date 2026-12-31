using CommunityToolkit.Mvvm.ComponentModel;
using Solar.Core.Content;
using Solar.Core.Versions;

namespace Solar.App.ViewModels;

/// <summary>Apple Music 风格左侧栏「资料库」导航项。</summary>
public sealed partial class ContentLibraryNavItem : ObservableObject
{
    public ContentLibraryNavItem(
        ContentStatusFilter filter,
        string title,
        string glyph,
        int count = 0,
        bool isWarning = false,
        bool isVisible = true)
    {
        Filter = filter;
        Title = title;
        Glyph = glyph;
        _count = count;
        _isWarning = isWarning;
        _isVisible = isVisible;
    }

    public ContentStatusFilter Filter { get; }

    public string Title { get; }

    public string Glyph { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private int _count;

    [ObservableProperty]
    private bool _isWarning;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private bool _isSelected;

    public string CountText => Count.ToString();
}

/// <summary>供 Mod 集侧边栏、下拉框、主页 Flyout 和版本设置页共用的展示项。</summary>
public sealed partial class ModProfileChoiceItem : ObservableObject
{
    public ModProfileChoiceItem(
        string? id,
        string name,
        string environmentLabel,
        int modCount,
        bool isEnvironmentMatched,
        bool isFreeMode = false,
        bool isActive = false,
        bool isNoneOption = false)
    {
        Id = id;
        Name = name;
        EnvironmentLabel = environmentLabel;
        ModCount = modCount;
        IsEnvironmentMatched = isEnvironmentMatched;
        IsFreeMode = isFreeMode;
        _isActive = isActive;
        IsNoneOption = isNoneOption;
    }

    public string? Id { get; }

    public string Name { get; }

    public string EnvironmentLabel { get; }

    public int ModCount { get; }

    public string CountText => ModCount.ToString();

    public bool IsEnvironmentMatched { get; }

    public bool IsFreeMode { get; }

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isSelected;

    public bool IsNoneOption { get; }

    public bool IsRealProfile => !string.IsNullOrWhiteSpace(Id);

    public string SubtitleText => IsFreeMode
        ? "不约束启用列表"
        : IsNoneOption
            ? "启动时跟随当前激活的 Mod 集"
            : $"{EnvironmentLabel} · {ModCount} 个 Mod";

    public string DisplayText
    {
        get
        {
            if (IsFreeMode)
            {
                return Name;
            }

            if (IsNoneOption)
            {
                return Name;
            }

            var envSuffix = IsEnvironmentMatched ? "" : $" [{EnvironmentLabel}]";
            return $"{Name} · {ModCount} 个 Mod{envSuffix}";
        }
    }

    public static ModProfileChoiceItem FreeMode() =>
        new(null, "自由模式（不限集）", "", 0, isEnvironmentMatched: true, isFreeMode: true);

    public static ModProfileChoiceItem DoNotAutoSwitch() =>
        new(null, "不自动切换（跟随当前）", "", 0, isEnvironmentMatched: true, isNoneOption: true);

    public static ModProfileChoiceItem FromProfile(ModProfile profile, GameVersion? targetVersion, string? activeProfileId) =>
        new(
            profile.Id,
            profile.Name,
            profile.EnvironmentLabel,
            profile.Entries.Count,
            profile.IsEnvironmentCompatible(targetVersion),
            isActive: string.Equals(profile.Id, activeProfileId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>内容管理页无边框对齐表格的可排序列。</summary>
public enum ContentSortColumn
{
    Name,
    Version,
    McVersion,
    Loader,
    Profiles,
    GameMode,
    Datapacks,
    Seed,
    Status,
    Author,
    Size,
    ModifiedAt,
    FileName,
}

/// <summary>
/// 内容管理页（Mods / 资源包 / 光影 / 存档）表格列显示状态，表头与每一行共享同一个实例，
/// 勾选/取消列时立即刷新整张表格并按分区持久化到启动器设置。
/// </summary>
public sealed partial class ContentTableColumnsState : ObservableObject
{
    private bool _suppressChanged;

    public event EventHandler? Changed;

    public ContentKind Kind { get; private set; } = ContentKind.Mods;

    public bool SupportsVersion => Kind != ContentKind.Saves;

    public bool SupportsLoader => Kind == ContentKind.Mods;

    public bool SupportsProfiles => Kind == ContentKind.Mods;

    public bool SupportsSaveColumns => Kind == ContentKind.Saves;

    public bool SupportsStatus => Kind != ContentKind.Saves;

    public bool SupportsAuthor => Kind != ContentKind.Saves;

    public bool SupportsSize => Kind != ContentKind.Saves;

    public bool SupportsOriginalTitle => Kind != ContentKind.Saves;

    public string McVersionHeader => Kind is ContentKind.ResourcePacks or ContentKind.ShaderPacks
        ? "MC 版本 / 格式"
        : "MC 版本";

    public string ModifiedHeader => Kind == ContentKind.Saves ? "最近游玩" : "修改时间";

    public string FileNameHeader => Kind == ContentKind.Saves ? "文件夹名" : "文件名";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleVersion))]
    private bool _showVersion = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleMcVersion))]
    private bool _showMcVersion = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleLoader))]
    private bool _showLoader = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleProfiles))]
    private bool _showProfiles = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleGameMode))]
    private bool _showGameMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleDatapacks))]
    private bool _showDatapacks;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleSeed))]
    private bool _showSeed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleStatus))]
    private bool _showStatus = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleAuthor))]
    private bool _showAuthor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleSize))]
    private bool _showSize = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleModified))]
    private bool _showModified;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleFileName))]
    private bool _showFileName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleOriginalTitle))]
    private bool _showOriginalTitle = true;

    public bool VisibleVersion => SupportsVersion && ShowVersion;

    public bool VisibleMcVersion => ShowMcVersion;

    public bool VisibleLoader => SupportsLoader && ShowLoader;

    public bool VisibleProfiles => SupportsProfiles && ShowProfiles;

    public bool VisibleGameMode => SupportsSaveColumns && ShowGameMode;

    public bool VisibleDatapacks => SupportsSaveColumns && ShowDatapacks;

    public bool VisibleSeed => SupportsSaveColumns && ShowSeed;

    public bool VisibleStatus => SupportsStatus && ShowStatus;

    public bool VisibleAuthor => SupportsAuthor && ShowAuthor;

    public bool VisibleSize => SupportsSize && ShowSize;

    public bool VisibleModified => ShowModified;

    public bool VisibleFileName => ShowFileName;

    public bool VisibleOriginalTitle => SupportsOriginalTitle && ShowOriginalTitle;

    public void Configure(ContentKind kind, IReadOnlyList<string>? savedKeys)
    {
        _suppressChanged = true;
        try
        {
            Kind = kind;
            if (savedKeys is null)
            {
                ApplyDefaultsForKind(kind);
            }
            else
            {
                var set = new HashSet<string>(savedKeys, StringComparer.OrdinalIgnoreCase);
                ShowVersion = set.Contains("version");
                ShowMcVersion = set.Contains("mcVersion");
                ShowLoader = set.Contains("loader");
                ShowProfiles = set.Contains("profiles");
                ShowGameMode = set.Contains("gameMode");
                ShowDatapacks = set.Contains("datapacks");
                ShowSeed = set.Contains("seed");
                ShowStatus = set.Contains("status");
                ShowAuthor = set.Contains("author");
                ShowSize = set.Contains("size");
                ShowModified = set.Contains("modified");
                ShowFileName = set.Contains("fileName");
                ShowOriginalTitle = set.Contains("originalTitle");
            }
        }
        finally
        {
            _suppressChanged = false;
        }

        NotifyCapabilitiesAndVisibility();
    }

    public void ResetDefaults()
    {
        _suppressChanged = true;
        try
        {
            ApplyDefaultsForKind(Kind);
        }
        finally
        {
            _suppressChanged = false;
        }

        NotifyCapabilitiesAndVisibility();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public List<string> ToKeys()
    {
        var keys = new List<string>(13);
        if (ShowVersion) keys.Add("version");
        if (ShowMcVersion) keys.Add("mcVersion");
        if (ShowLoader) keys.Add("loader");
        if (ShowProfiles) keys.Add("profiles");
        if (ShowGameMode) keys.Add("gameMode");
        if (ShowDatapacks) keys.Add("datapacks");
        if (ShowSeed) keys.Add("seed");
        if (ShowStatus) keys.Add("status");
        if (ShowAuthor) keys.Add("author");
        if (ShowSize) keys.Add("size");
        if (ShowModified) keys.Add("modified");
        if (ShowFileName) keys.Add("fileName");
        if (ShowOriginalTitle) keys.Add("originalTitle");
        return keys;
    }

    private void ApplyDefaultsForKind(ContentKind kind)
    {
        ShowVersion = false;
        ShowMcVersion = false;
        ShowLoader = false;
        ShowProfiles = false;
        ShowGameMode = false;
        ShowDatapacks = false;
        ShowSeed = false;
        ShowStatus = false;
        ShowAuthor = false;
        ShowSize = false;
        ShowModified = false;
        ShowFileName = false;
        ShowOriginalTitle = false;

        switch (kind)
        {
            case ContentKind.Mods:
                ShowVersion = true;
                ShowMcVersion = true;
                ShowLoader = true;
                ShowProfiles = true;
                ShowStatus = true;
                ShowSize = true;
                ShowOriginalTitle = true;
                break;
            case ContentKind.ResourcePacks:
            case ContentKind.ShaderPacks:
                ShowVersion = true;
                ShowMcVersion = true;
                ShowStatus = true;
                ShowSize = true;
                ShowModified = true;
                ShowOriginalTitle = true;
                break;
            case ContentKind.Saves:
                ShowMcVersion = true;
                ShowGameMode = true;
                ShowDatapacks = true;
                ShowModified = true;
                break;
        }
    }

    private void NotifyCapabilitiesAndVisibility()
    {
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(SupportsVersion));
        OnPropertyChanged(nameof(SupportsLoader));
        OnPropertyChanged(nameof(SupportsProfiles));
        OnPropertyChanged(nameof(SupportsSaveColumns));
        OnPropertyChanged(nameof(SupportsStatus));
        OnPropertyChanged(nameof(SupportsAuthor));
        OnPropertyChanged(nameof(SupportsSize));
        OnPropertyChanged(nameof(SupportsOriginalTitle));
        OnPropertyChanged(nameof(McVersionHeader));
        OnPropertyChanged(nameof(ModifiedHeader));
        OnPropertyChanged(nameof(FileNameHeader));
        OnPropertyChanged(nameof(VisibleVersion));
        OnPropertyChanged(nameof(VisibleMcVersion));
        OnPropertyChanged(nameof(VisibleLoader));
        OnPropertyChanged(nameof(VisibleProfiles));
        OnPropertyChanged(nameof(VisibleGameMode));
        OnPropertyChanged(nameof(VisibleDatapacks));
        OnPropertyChanged(nameof(VisibleSeed));
        OnPropertyChanged(nameof(VisibleStatus));
        OnPropertyChanged(nameof(VisibleAuthor));
        OnPropertyChanged(nameof(VisibleSize));
        OnPropertyChanged(nameof(VisibleModified));
        OnPropertyChanged(nameof(VisibleFileName));
        OnPropertyChanged(nameof(VisibleOriginalTitle));
    }

    private void RaiseChanged()
    {
        if (!_suppressChanged)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnShowVersionChanged(bool value) => RaiseChanged();
    partial void OnShowMcVersionChanged(bool value) => RaiseChanged();
    partial void OnShowLoaderChanged(bool value) => RaiseChanged();
    partial void OnShowProfilesChanged(bool value) => RaiseChanged();
    partial void OnShowGameModeChanged(bool value) => RaiseChanged();
    partial void OnShowDatapacksChanged(bool value) => RaiseChanged();
    partial void OnShowSeedChanged(bool value) => RaiseChanged();
    partial void OnShowStatusChanged(bool value) => RaiseChanged();
    partial void OnShowAuthorChanged(bool value) => RaiseChanged();
    partial void OnShowSizeChanged(bool value) => RaiseChanged();
    partial void OnShowModifiedChanged(bool value) => RaiseChanged();
    partial void OnShowFileNameChanged(bool value) => RaiseChanged();
    partial void OnShowOriginalTitleChanged(bool value) => RaiseChanged();
}
