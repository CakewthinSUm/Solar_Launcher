using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Solar.App.Services;
using Solar.Core.Content;
using Solar.Core.Java;
using Solar.Core.Memory;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;

namespace Solar.App.ViewModels;

/// <summary>
/// 单个版本的设置页：版本隔离、Java / 内存覆盖、窗口分辨率与参数、快捷目录、外观与迁移。
/// 改动自动保存；资源（Mods / 资源包 / 光影 / 存档）在外部「管理」同级页签中针对激活版本直接管理。
/// </summary>
public sealed partial class VersionSetupViewModel : ViewModelBase
{
    /// <summary>输入停顿这么久之后才写盘，免得逐字符输入时每敲一下都去改一次文件夹名。</summary>
    private static readonly TimeSpan AutoSaveDelay = TimeSpan.FromMilliseconds(600);

    private static readonly string[] IconExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico"];

    private readonly IVersionRepository _repository;
    private readonly MinecraftPaths _gameDirectories;
    private readonly IMinecraftFolderService _folders;
    private readonly IContentManager _content;
    private readonly IJavaDetector _javaDetector;
    private readonly ISettingsService _settings;
    private readonly IMemoryAllocationService _memory;
    private readonly IDialogService _dialogs;
    private readonly IModProfileService _modProfiles;
    private readonly ILogger<VersionSetupViewModel> _logger;

    /// <summary>保存与载入串行执行，避免改名和写设置互相穿插。</summary>
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <summary>载入或改名后同步界面时不要再触发一次自动保存。</summary>
    private bool _suppressAutoSave;
    private bool _syncingJavaChoice;
    private bool _syncingModProfileChoice;
    private JavaRequirement? _currentRequirement;
    private IReadOnlyList<JavaRuntime> _detectedRuntimes = [];

    /// <summary>防抖中的自动保存；新的改动会取消上一次。</summary>
    private CancellationTokenSource? _autoSaveCts;

    private GameVersion? _instance;

    /// <summary>用户新挑的图标源文件；自动保存时才复制进版本文件夹。</summary>
    private string? _pendingIconSource;

    /// <summary>图标被换过或清掉了；没动过就不去碰磁盘上的图标文件。</summary>
    private bool _iconChanged;

    /// <summary>当前版本已被删除后通知页面返回列表。</summary>
    public event EventHandler? VersionDeleted;

    /// <summary>激活并跳转到外部「管理 → Mods」页。</summary>
    public event EventHandler? OpenResourcesRequested;

    /// <summary>导航参数；每次导航由页面写入目标版本 Id。</summary>
    public string? VersionId { get; set; }

    [ObservableProperty]
    private string _versionName = "";

    [ObservableProperty]
    private string _versionSummary = "";

    [ObservableProperty]
    private bool _isSelectedForLaunch;

    /// <summary>「自定义」里的版本 id：就是版本文件夹名，自动保存时改名。</summary>
    [ObservableProperty]
    private string _versionIdInput = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveGameDirectory))]
    [NotifyPropertyChangedFor(nameof(IsolationHint))]
    private bool _versionIsolation;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    private bool _isHidden;

    [ObservableProperty]
    private string _customJavaPath = "";

    [ObservableProperty]
    private string _detectedJavaHint = "正在检测…";

    [ObservableProperty]
    private string _requiredJavaText = "";

    [ObservableProperty]
    private JavaChoiceItem? _selectedJavaChoice;

    [ObservableProperty]
    private ModProfileChoiceItem? _selectedDefaultModProfile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasJavaCompatibilityWarning))]
    private string _javaCompatibilityWarning = "";

    [ObservableProperty]
    private bool _useCustomMemory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MemoryLimitText))]
    [NotifyPropertyChangedFor(nameof(MemorySliderValue))]
    private int _customMemoryMb = 4096;

    [ObservableProperty]
    private int _memorySliderMinimum = MemoryAllocator.MinimumMb;

    [ObservableProperty]
    private int _memorySliderMaximum = MemoryAllocator.MaximumMb;

    [ObservableProperty]
    private string _systemMemoryText = "";

    [ObservableProperty]
    private string _customWindowTitle = "";

    [ObservableProperty]
    private string _windowWidthInput = "";

    [ObservableProperty]
    private string _windowHeightInput = "";

    [ObservableProperty]
    private bool _fullscreen;

    [ObservableProperty]
    private string _extraJvmArguments = "";

    [ObservableProperty]
    private string _extraGameArguments = "";

    /// <summary>该版本文件夹里是否有可迁移的 PCL 设置。</summary>
    [ObservableProperty]
    private bool _hasPclSettings;

    /// <summary>当前显示的图标路径：可能是已保存的图标，也可能是还没保存的新图片。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private string? _iconPath;

    public VersionSetupViewModel(
        IVersionRepository repository,
        MinecraftPaths gameDirectories,
        IMinecraftFolderService folders,
        IContentManager content,
        IJavaDetector javaDetector,
        ISettingsService settings,
        IMemoryAllocationService memory,
        IDialogService dialogs,
        IModProfileService modProfiles,
        ILogger<VersionSetupViewModel> logger)
    {
        _repository = repository;
        _gameDirectories = gameDirectories;
        _folders = folders;
        _content = content;
        _javaDetector = javaDetector;
        _settings = settings;
        _memory = memory;
        _dialogs = dialogs;
        _modProfiles = modProfiles;
        _logger = logger;

        RebuildJavaChoices();
    }

    public ObservableCollection<JavaChoiceItem> JavaChoices { get; } = [];

    public ObservableCollection<ModProfileChoiceItem> DefaultModProfileChoices { get; } = [];

    public bool HasJavaCompatibilityWarning => !string.IsNullOrWhiteSpace(JavaCompatibilityWarning);

    public bool HasIcon => !string.IsNullOrEmpty(IconPath);

    public string MemoryLimitText => CustomMemoryMb >= 1024
        ? $"{CustomMemoryMb} MB（约 {CustomMemoryMb / 1024.0:0.#} GB）"
        : $"{CustomMemoryMb} MB";

    public double MemorySliderValue
    {
        get => CustomMemoryMb;
        set
        {
            var rounded = (int)Math.Round(value);
            if (rounded != CustomMemoryMb)
            {
                CustomMemoryMb = MemoryAllocator.Clamp(rounded);
            }
        }
    }

    /// <summary>
    /// 该版本实际会用的游戏目录。跟随开关当前的值而不是已保存的值，
    /// 这样拨动开关时下方的路径立刻变化，不会看起来像开关没反应。
    /// </summary>
    public string EffectiveGameDirectory => _instance is null
        ? ""
        : _gameDirectories.ResolveGameDirectory(_instance.Id, VersionIsolation);

    public string IsolationHint => VersionIsolation
        ? "游戏目录就是该版本的文件夹，存档、模组与配置都在里面。"
        : "与其它未开启隔离的版本共用同一份存档、模组与配置，多个带 Mod 的版本可能互相冲突。";

    /// <summary>开关这类一次性改动立刻写盘，不必等防抖。</summary>
    partial void OnVersionIsolationChanged(bool value)
    {
        if (!_suppressAutoSave && _instance is not null)
        {
            RebuildDefaultModProfileChoices(_instance.DefaultModProfileId);
        }

        ScheduleAutoSave(immediate: true);
    }

    partial void OnSelectedDefaultModProfileChanged(ModProfileChoiceItem? value)
    {
        if (_syncingModProfileChoice || _suppressAutoSave || _instance is null)
        {
            return;
        }

        ScheduleAutoSave(immediate: true);
    }

    partial void OnIsFavoriteChanged(bool value) => ScheduleAutoSave(immediate: true);

    partial void OnIsHiddenChanged(bool value) => ScheduleAutoSave(immediate: true);

    partial void OnUseCustomMemoryChanged(bool value) => ScheduleAutoSave(immediate: true);

    partial void OnFullscreenChanged(bool value) => ScheduleAutoSave(immediate: true);

    partial void OnVersionIdInputChanged(string value) => ScheduleAutoSave();

    partial void OnCustomWindowTitleChanged(string value) => ScheduleAutoSave();

    partial void OnCustomJavaPathChanged(string value)
    {
        if (!_syncingJavaChoice)
        {
            _syncingJavaChoice = true;
            try
            {
                SyncSelectedJavaChoice();
            }
            finally
            {
                _syncingJavaChoice = false;
            }
        }

        UpdateJavaCompatibilityWarning();
        ScheduleAutoSave();
    }

    partial void OnSelectedJavaChoiceChanged(JavaChoiceItem? value)
    {
        if (_syncingJavaChoice || value is null)
        {
            return;
        }

        _syncingJavaChoice = true;
        try
        {
            CustomJavaPath = value.Value;
        }
        finally
        {
            _syncingJavaChoice = false;
        }
    }

    partial void OnCustomMemoryMbChanged(int value)
    {
        if (UseCustomMemory)
        {
            ScheduleAutoSave();
        }
    }

    partial void OnWindowWidthInputChanged(string value) => ScheduleAutoSave();

    partial void OnWindowHeightInputChanged(string value) => ScheduleAutoSave();

    partial void OnExtraJvmArgumentsChanged(string value) => ScheduleAutoSave();

    partial void OnExtraGameArgumentsChanged(string value) => ScheduleAutoSave();

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        // 上一个版本的改动可能还在防抖等待里，先写盘再换掉 _instance
        await FlushPendingSaveAsync();

        var versionId = parameter as string ?? VersionId;
        if (string.IsNullOrEmpty(versionId))
        {
            _instance = null;
            ErrorMessage = "没有指定要设置的版本。";
            return;
        }

        await _saveGate.WaitAsync();
        try
        {
            _suppressAutoSave = true;
            _instance = null;

            IsBusy = true;
            ErrorMessage = null;
            StatusMessage = null;
            HasPclSettings = false;

            _instance = await _repository.GetAsync(versionId);
            if (_instance is null)
            {
                ErrorMessage = $"找不到版本 {versionId}，它可能已被删除。";
                return;
            }

            RefreshMemoryBounds(_instance.MaxMemoryMb);

            VersionName = _instance.Name;
            VersionSummary = $"{_instance.MinecraftVersion} · {_instance.DisplayLoader}";
            IsSelectedForLaunch = string.Equals(_folders.GetSelectedVersionId(), _instance.Id, StringComparison.Ordinal);

            VersionIdInput = _instance.Id;
            VersionIsolation = _instance.VersionIsolation;
            IsFavorite = _instance.IsFavorite;
            IsHidden = _instance.IsHidden;

            _currentRequirement = JavaRequirements.For(_instance);
            RequiredJavaText = $"该版本要求：{_currentRequirement.Describe()}";

            _syncingJavaChoice = true;
            try
            {
                CustomJavaPath = _instance.JavaPath ?? "";
            }
            finally
            {
                _syncingJavaChoice = false;
            }
            UseCustomMemory = _instance.MaxMemoryMb is not null;
            CustomMemoryMb = MemoryAllocator.Clamp(_instance.MaxMemoryMb ?? 4096);
            CustomWindowTitle = _instance.CustomWindowTitle ?? "";
            WindowWidthInput = _instance.WindowWidth?.ToString() ?? "";
            WindowHeightInput = _instance.WindowHeight?.ToString() ?? "";
            Fullscreen = _instance.Fullscreen;
            ExtraJvmArguments = _instance.ExtraJvmArguments ?? "";
            ExtraGameArguments = _instance.ExtraGameArguments ?? "";

            IconPath = _instance.IconPath;
            HasPclSettings = PclSettingsMigration.TryRead(_gameDirectories, _instance.Id) is not null;

            RebuildDefaultModProfileChoices(_instance.DefaultModProfileId);

            _pendingIconSource = null;
            _iconChanged = false;

            OnPropertyChanged(nameof(EffectiveGameDirectory));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载版本设置失败");
            ErrorMessage = ex.Message;
        }
        finally
        {
            _suppressAutoSave = false;
            IsBusy = false;
            _saveGate.Release();
        }

        await DetectJavaHintAsync();
    }

    private void RefreshMemoryBounds(int? currentOverrideMb)
    {
        try
        {
            var info = _memory.GetSystemMemory();
            if (info.TotalMb <= 0)
            {
                SystemMemoryText = "未能检测到物理内存";
                return;
            }

            var current = MemoryAllocator.Clamp(currentOverrideMb ?? 4096);
            SystemMemoryText = $"物理内存 {FormatMb(info.TotalMb)}，当前可用 {FormatMb(info.AvailableMb)}";
            MemorySliderMaximum = Math.Clamp(
                Math.Max(info.TotalMb / 512 * 512, current),
                MemoryAllocator.MinimumMb,
                MemoryAllocator.MaximumMb);
        }
        catch
        {
            SystemMemoryText = "";
        }
    }

    private async Task DetectJavaHintAsync()
    {
        try
        {
            _detectedRuntimes = await _javaDetector.DetectAsync();
            RebuildJavaChoices();
            UpdateJavaCompatibilityWarning();

            DetectedJavaHint = _detectedRuntimes.Count == 0
                ? "未检测到全局 Java，可留空并在全局设置配置或手动指定路径"
                : "已检测到 Java：" + string.Join("；", _detectedRuntimes.Select(r => r.ToString()));
        }
        catch
        {
            DetectedJavaHint = "";
        }
    }

    private void RebuildDefaultModProfileChoices(string? selectedProfileId)
    {
        _syncingModProfileChoice = true;
        try
        {
            DefaultModProfileChoices.Clear();
            DefaultModProfileChoices.Add(ModProfileChoiceItem.DoNotAutoSwitch());

            if (_instance is not null)
            {
                var gameDir = _gameDirectories.ResolveGameDirectory(_instance.Id, VersionIsolation);
                var config = _modProfiles.Load(gameDir);
                foreach (var profile in config.Profiles
                             .OrderByDescending(p => p.IsEnvironmentCompatible(_instance))
                             .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    DefaultModProfileChoices.Add(ModProfileChoiceItem.FromProfile(profile, _instance, config.ActiveProfileId));
                }
            }

            SelectedDefaultModProfile = DefaultModProfileChoices.FirstOrDefault(p =>
                                            string.Equals(p.Id, selectedProfileId, StringComparison.OrdinalIgnoreCase))
                                        ?? DefaultModProfileChoices[0];
        }
        finally
        {
            _syncingModProfileChoice = false;
        }
    }

    private void RebuildJavaChoices()
    {
        _syncingJavaChoice = true;
        try
        {
            JavaChoices.Clear();
            JavaChoices.Add(new JavaChoiceItem(
                "",
                "跟随全局设置",
                "使用全局设置页中的 Java 配置"));
            JavaChoices.Add(new JavaChoiceItem(
                JavaSelectionValues.Auto,
                "自动选择合适的 Java",
                "忽略全局固定 Java，按当前版本要求自动匹配"));

            var recommended = _currentRequirement is not null && _detectedRuntimes.Count > 0
                ? _javaDetector.Select(_detectedRuntimes, _currentRequirement)
                : null;

            foreach (var runtime in _detectedRuntimes)
            {
                var compatible = _currentRequirement?.IsSatisfiedBy(runtime) ?? true;
                var suffix = recommended is not null
                             && string.Equals(recommended.Path, runtime.Path, StringComparison.OrdinalIgnoreCase)
                    ? " · 推荐"
                    : compatible
                        ? ""
                        : " · 不兼容";

                JavaChoices.Add(new JavaChoiceItem(
                    runtime.Path,
                    runtime.DisplayName + suffix,
                    runtime.Path));
            }

            SyncSelectedJavaChoice();
        }
        finally
        {
            _syncingJavaChoice = false;
        }
    }

    private void SyncSelectedJavaChoice()
    {
        var current = (CustomJavaPath ?? "").Trim();
        SelectedJavaChoice = JavaChoices.FirstOrDefault(c =>
            string.Equals(c.Value, current, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateJavaCompatibilityWarning()
    {
        if (_currentRequirement is null)
        {
            JavaCompatibilityWarning = "";
            return;
        }

        var path = (CustomJavaPath ?? "").Trim();
        if (string.Equals(path, JavaSelectionValues.Auto, StringComparison.OrdinalIgnoreCase))
        {
            if (_detectedRuntimes.Count > 0
                && _javaDetector.Select(_detectedRuntimes, _currentRequirement) is null
                && !_settings.Current.AutoDownloadJava)
            {
                JavaCompatibilityWarning =
                    $"已检测的 Java 均不满足 {_currentRequirement.Describe()}，且全局设置已关闭自动下载。";
                return;
            }

            JavaCompatibilityWarning = "";
            return;
        }

        if (!string.IsNullOrEmpty(path))
        {
            var match = _detectedRuntimes.FirstOrDefault(r =>
                string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            if (match is not null && !_currentRequirement.IsSatisfiedBy(match))
            {
                JavaCompatibilityWarning =
                    $"当前指定的 Java {match.MajorVersion}（{match.Version}）不满足版本要求（{_currentRequirement.Describe()}），可能导致无法启动。";
                return;
            }

            if (match is null && !File.Exists(path) && !Directory.Exists(path))
            {
                JavaCompatibilityWarning = $"找不到指定的 Java 路径：{path}";
                return;
            }

            JavaCompatibilityWarning = "";
            return;
        }

        var globalPath = _settings.Current.JavaPath;
        if (!string.IsNullOrWhiteSpace(globalPath))
        {
            var globalMatch = _detectedRuntimes.FirstOrDefault(r =>
                string.Equals(r.Path, globalPath, StringComparison.OrdinalIgnoreCase));
            if (globalMatch is not null && !_currentRequirement.IsSatisfiedBy(globalMatch))
            {
                JavaCompatibilityWarning =
                    $"全局固定的 Java {globalMatch.MajorVersion} 不满足当前版本要求（{_currentRequirement.Describe()}），建议选择“自动选择合适的 Java”。";
                return;
            }
        }

        JavaCompatibilityWarning = "";
    }

    private static string FormatMb(int mb) => mb >= 1024 ? $"{mb / 1024.0:0.#} GB" : $"{mb} MB";

    /// <summary>离开页面时把还在防抖等待里的改动立刻写掉。</summary>
    public async Task FlushPendingSaveAsync()
    {
        if (_autoSaveCts is null)
        {
            return;
        }

        _autoSaveCts.Cancel();
        _autoSaveCts = null;
        await SaveAsync();
    }

    [RelayCommand]
    private async Task SelectForLaunchAsync()
    {
        if (_instance is null)
        {
            return;
        }

        try
        {
            await _folders.SetSelectedVersionAsync(_instance.Id);
            IsSelectedForLaunch = true;
            StatusMessage = $"已将“{_instance.Name}”设为当前版本";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "激活版本失败");
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ActivateAndOpenResourcesAsync()
    {
        if (_instance is null)
        {
            return;
        }

        try
        {
            await FlushPendingSaveAsync();
            await _folders.SetSelectedVersionAsync(_instance.Id);
            IsSelectedForLaunch = true;
            OpenResourcesRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "激活并打开资源管理失败");
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenSubdirectory(string? key)
    {
        if (_instance is null || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var path = key switch
        {
            "version" => _gameDirectories.GetVersionDirectory(_instance.Id),
            "game" => EffectiveGameDirectory,
            _ => Path.Combine(EffectiveGameDirectory, key),
        };

        _content.OpenDirectory(path, createIfMissing: true);
    }

    [RelayCommand]
    private async Task BrowseJavaAsync()
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id)
            {
                CommitButtonText = "选择 java.exe",
            };
            picker.FileTypeFilter.Add(".exe");

            var file = await picker.PickSingleFileAsync();
            if (!string.IsNullOrEmpty(file?.Path))
            {
                var probed = await _javaDetector.ProbeAsync(file.Path);
                if (probed is not null)
                {
                    var customList = _settings.Current.CustomJavaPaths;
                    if (!customList.Any(p => string.Equals(p, probed.Path, StringComparison.OrdinalIgnoreCase)))
                    {
                        customList.Add(probed.Path);
                        await _settings.SaveAsync();
                        _javaDetector.InvalidateCache();
                    }

                    await DetectJavaHintAsync();
                    CustomJavaPath = probed.Path;
                }
                else
                {
                    CustomJavaPath = file.Path;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "选择 java.exe 失败");
            await _dialogs.ShowMessageAsync("无法打开文件选择器", "请直接在输入框里填写 java.exe 路径。\n\n" + ex.Message);
        }
    }

    [RelayCommand]
    private void ClearJava() => CustomJavaPath = "";

    [RelayCommand]
    private async Task DeleteVersionAsync()
    {
        if (_instance is null)
        {
            return;
        }

        var detail = _instance.VersionIsolation
            ? "会删除整个版本文件夹，其中的存档、模组与配置都会一起消失。"
            : "会删除版本文件夹；存档与模组在共享的 MC 文件夹里，不会被删除。";

        if (!await _dialogs.ShowConfirmAsync("删除版本", $"确定要删除“{_instance.Name}”吗？\n{detail}", "删除", "取消"))
        {
            return;
        }

        await _saveGate.WaitAsync();
        try
        {
            var id = _instance.Id;
            await _repository.DeleteAsync(id);
            if (string.Equals(_folders.GetSelectedVersionId(), id, StringComparison.Ordinal))
            {
                await _folders.SetSelectedVersionAsync(null);
            }

            _instance = null;
            VersionDeleted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除版本失败");
            await _dialogs.ShowMessageAsync("删除失败", ex.Message);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>挑一张本地图片作为版本图标；挑完立刻保存。</summary>
    [RelayCommand]
    private async Task PickIconAsync()
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id)
            {
                CommitButtonText = "选择",
            };

            foreach (var extension in IconExtensions)
            {
                picker.FileTypeFilter.Add(extension);
            }

            var file = await picker.PickSingleFileAsync();
            if (string.IsNullOrEmpty(file?.Path))
            {
                return;
            }

            _pendingIconSource = file.Path;
            _iconChanged = true;
            IconPath = file.Path;
            ScheduleAutoSave(immediate: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "选择版本图标失败");
            await _dialogs.ShowMessageAsync("无法打开文件选择器", "请稍后重试。\n\n" + ex.Message);
        }
    }

    /// <summary>恢复默认图标，立刻保存。</summary>
    [RelayCommand]
    private void ClearIcon()
    {
        _pendingIconSource = null;
        _iconChanged = true;
        IconPath = null;
        ScheduleAutoSave(immediate: true);
    }

    /// <summary>
    /// 安排一次自动保存：开关、图标这类一次性改动立刻写盘，
    /// 输入框里的文字则等用户停手后再写，避免每敲一个字符就改一次文件夹名。
    /// </summary>
    private void ScheduleAutoSave(bool immediate = false)
    {
        if (_suppressAutoSave || _instance is null)
        {
            return;
        }

        _autoSaveCts?.Cancel();
        _autoSaveCts = null;

        if (immediate)
        {
            _ = SaveAsync();
            return;
        }

        var cts = new CancellationTokenSource();
        _autoSaveCts = cts;
        _ = SaveAfterDelayAsync(cts);
    }

    private async Task SaveAfterDelayAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(AutoSaveDelay, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_autoSaveCts, cts))
            {
                _autoSaveCts = null;
            }

            cts.Dispose();
        }

        await SaveAsync();
    }

    private async Task SaveAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            await SaveCoreAsync();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task SaveCoreAsync()
    {
        var instance = _instance;
        if (instance is null)
        {
            return;
        }

        var targetId = VersionIdInput.Trim();
        if (targetId.Length == 0)
        {
            ErrorMessage = "版本 id 不能为空。";
            return;
        }

        // id 就是版本文件夹名，先挡掉 Windows 不允许的字符，
        // 免得 BuildId 悄悄替换成下划线、用户以为名字没生效
        if (targetId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || targetId.EndsWith('.'))
        {
            ErrorMessage = "版本 id 不能包含 \\ / : * ? \" < > | 等字符，也不能以点结尾。";
            return;
        }

        if (!TryParseResolution(WindowWidthInput, WindowHeightInput, out var parsedWidth, out var parsedHeight, out var resolutionError))
        {
            ErrorMessage = resolutionError;
            return;
        }

        var wasIsolated = instance.VersionIsolation;

        try
        {
            IsBusy = true;
            ErrorMessage = null;

            var oldId = instance.Id;
            var renamed = !string.Equals(targetId, oldId, StringComparison.Ordinal);
            if (renamed)
            {
                instance = await _repository.RenameAsync(oldId, targetId);
                _instance = instance;
                VersionId = instance.Id;

                if (string.Equals(_folders.GetSelectedVersionId(), oldId, StringComparison.Ordinal))
                {
                    await _folders.SetSelectedVersionAsync(instance.Id);
                    IsSelectedForLaunch = true;
                }

                // 回写规范化后的 id 不该再触发一次保存
                _suppressAutoSave = true;
                try
                {
                    VersionIdInput = instance.Id;
                    VersionName = instance.Name;
                    VersionSummary = $"{instance.MinecraftVersion} · {instance.DisplayLoader}";
                }
                finally
                {
                    _suppressAutoSave = false;
                }

                OnPropertyChanged(nameof(EffectiveGameDirectory));
            }

            // 关闭隔离不搬文件：版本文件夹原样留着，下次再开启还在。
            // 开启时才问一次要不要把共享目录的现有内容带过来。
            CopySummary? copyResult = null;
            if (!wasIsolated && VersionIsolation)
            {
                if (await _dialogs.ShowConfirmAsync(
                        "开启版本隔离",
                        "是否把 MC 文件夹根下的 Mod、存档与配置复制到该版本文件夹？\n" +
                        "复制不会改动共享目录，已存在的同名文件也不会被覆盖。\n" +
                        "选择「不复制」则该版本从版本文件夹的现有内容开始。",
                        "复制",
                        "不复制"))
                {
                    copyResult = await Task.Run(() => VersionContent.CopySharedContent(
                        _gameDirectories.MinecraftRoot,
                        _gameDirectories.GetVersionDirectory(instance.Id)));
                }
            }

            instance.VersionIsolation = VersionIsolation;
            instance.IsFavorite = IsFavorite;
            instance.IsHidden = IsHidden;
            instance.DefaultModProfileId = SelectedDefaultModProfile?.Id;
            instance.JavaPath = string.IsNullOrWhiteSpace(CustomJavaPath) ? null : CustomJavaPath.Trim();
            instance.MaxMemoryMb = UseCustomMemory ? MemoryAllocator.Clamp(CustomMemoryMb) : null;
            instance.CustomWindowTitle = string.IsNullOrWhiteSpace(CustomWindowTitle) ? null : CustomWindowTitle.Trim();
            instance.WindowWidth = parsedWidth;
            instance.WindowHeight = parsedHeight;
            instance.Fullscreen = Fullscreen;
            instance.ExtraJvmArguments = string.IsNullOrWhiteSpace(ExtraJvmArguments) ? null : ExtraJvmArguments.Trim();
            instance.ExtraGameArguments = string.IsNullOrWhiteSpace(ExtraGameArguments) ? null : ExtraGameArguments.Trim();

            if (_iconChanged)
            {
                await _repository.SetIconAsync(instance, _pendingIconSource);
                _pendingIconSource = null;
                _iconChanged = false;
                IconPath = instance.IconPath;
            }

            await _repository.SaveSettingsAsync(instance);

            StatusMessage = copyResult is { } summary
                ? $"已自动保存，并复制了 {summary.CopiedFiles} 个文件（跳过已存在的 {summary.SkippedFiles} 个）。"
                : renamed
                    ? $"已自动保存，版本 id 改为“{instance.Id}”。"
                    : "已自动保存";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "自动保存版本设置失败");
            ErrorMessage = "自动保存失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static bool TryParseResolution(
        string widthText,
        string heightText,
        out int? width,
        out int? height,
        out string? error)
    {
        var wBlank = string.IsNullOrWhiteSpace(widthText);
        var hBlank = string.IsNullOrWhiteSpace(heightText);

        if (wBlank && hBlank)
        {
            width = null;
            height = null;
            error = null;
            return true;
        }

        if (wBlank || hBlank)
        {
            width = null;
            height = null;
            error = "自定义分辨率需要同时填写宽度和高度（或全部留空使用默认 854×480）。";
            return false;
        }

        if (!int.TryParse(widthText.Trim(), out var parsedW) || parsedW < 100 || parsedW > 16384
            || !int.TryParse(heightText.Trim(), out var parsedH) || parsedH < 100 || parsedH > 16384)
        {
            width = null;
            height = null;
            error = "分辨率宽高请输入 100 ~ 16384 之间的整数。";
            return false;
        }

        width = parsedW;
        height = parsedH;
        error = null;
        return true;
    }

    /// <summary>
    /// 从版本文件夹里的 <c>PCL\Setup.ini</c> 迁移收藏、版本隔离与自定义图标。
    /// </summary>
    [RelayCommand]
    private async Task MigrateFromPclAsync()
    {
        await FlushPendingSaveAsync();

        var instance = _instance;
        if (instance is null)
        {
            return;
        }

        var migrated = PclSettingsMigration.TryRead(_gameDirectories, instance.Id);
        if (migrated is null)
        {
            await _dialogs.ShowMessageAsync(
                "没有可迁移的设置",
                $"没有找到 {PclSettingsMigration.GetSetupPath(_gameDirectories, instance.Id)}，" +
                "或其中没有收藏、版本隔离与自定义图标。");
            return;
        }

        var items = new List<string>
        {
            migrated.IsFavorite ? "收藏：是" : "收藏：否",
        };

        if (migrated.VersionIsolation is { } migratedIsolation)
        {
            items.Add(migratedIsolation ? "版本隔离：开" : "版本隔离：关");
        }

        if (migrated.CustomIconPath is not null)
        {
            items.Add(@"版本图标：PCL\Logo.png");
        }

        if (!await _dialogs.ShowConfirmAsync(
                "从 PCL 迁移设置",
                "将迁移以下设置：\n\n" + string.Join('\n', items) + "\n\n现有的同名设置会被覆盖。",
                "迁移",
                "取消"))
        {
            return;
        }

        await _saveGate.WaitAsync();
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            _suppressAutoSave = true;
            try
            {
                instance.IsFavorite = migrated.IsFavorite;
                IsFavorite = migrated.IsFavorite;

                if (migrated.VersionIsolation is { } isolation)
                {
                    instance.VersionIsolation = isolation;
                    VersionIsolation = isolation;
                }

                if (migrated.CustomIconPath is { } iconPath)
                {
                    await _repository.SetIconAsync(instance, iconPath);
                    IconPath = instance.IconPath;
                }

                await _repository.SaveSettingsAsync(instance);
            }
            finally
            {
                _suppressAutoSave = false;
            }

            StatusMessage = "已从 PCL 迁移设置";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "从 PCL 迁移版本设置失败");
            ErrorMessage = "迁移失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
            _saveGate.Release();
        }
    }
}
