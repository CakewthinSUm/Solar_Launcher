using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Solar.App.Services;
using Solar.Core.Java;
using Solar.Core.Memory;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Updates;

namespace Solar.App.ViewModels;

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly IMinecraftFolderService _folders;
    private readonly IJavaDetector _javaDetector;
    private readonly IJavaDownloadService _javaDownloadService;
    private readonly IMemoryAllocationService _memory;
    private readonly IDialogService _dialogs;
    private readonly AppPaths _paths;

    private bool _syncingJavaSelection;
    private CancellationTokenSource? _javaDownloadCts;

    /// <summary>换源后要清掉磁盘缓存与主机健康记录，否则还会拿到旧源的内容或沿用旧源的降级状态。</summary>
    private readonly ModCache _modCache;
    private readonly ModHttp _modHttp;
    private readonly ILogger<SettingsViewModel> _logger;

    /// <summary>0 = 自动分配，1 = 手动配置。RadioButtons 只认索引。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutomaticMemory))]
    [NotifyPropertyChangedFor(nameof(IsManualMemory))]
    private int _memoryModeIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MemoryLimitText))]
    [NotifyPropertyChangedFor(nameof(MemorySliderValue))]
    private int _maxMemoryMb;

    [ObservableProperty]
    private int _memorySliderMaximum = MemoryAllocator.MaximumMb;

    [ObservableProperty]
    private int _memorySliderMinimum = MemoryAllocator.MinimumMb;

    [ObservableProperty]
    private string _systemMemoryText = "正在检测…";

    [ObservableProperty]
    private string _autoMemoryPreview = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveMinecraftDirectory))]
    private string _minecraftDirectory = "";

    [ObservableProperty]
    private string _javaPath = "";

    [ObservableProperty]
    private bool _autoDownloadJava = true;

    [ObservableProperty]
    private JavaChoiceItem? _selectedJavaChoice;

    [ObservableProperty]
    private bool _isDownloadingJava;

    [ObservableProperty]
    private string _javaDownloadStatus = "";

    [ObservableProperty]
    private double _javaDownloadProgress;

    [ObservableProperty]
    private string _extraJvmArguments = "";

    [ObservableProperty]
    private string _extraGameArguments = "";

    [ObservableProperty]
    private string _versionManifestUrl = "";

    [ObservableProperty]
    private int _downloadThreads;

    [ObservableProperty]
    private string _downloadMirrorUrl = "";

    [ObservableProperty]
    private string _detectedJava = "未检测";

    /// <summary>0 = 每次询问，1 = 总是开启，2 = 总是关闭。ComboBox 只认索引。</summary>
    [ObservableProperty]
    private int _DefaultIsolationIndex;

    /// <summary>首次启动写进 options.txt 的语言：0 = 简体中文，1 = 繁體中文，2 = English。</summary>
    [ObservableProperty]
    private int _gameLanguageIndex;

    /// <summary>0 = 不执行任何操作，1 = 最小化，2 = 关闭。ComboBox 只认索引。</summary>
    [ObservableProperty]
    private int _afterLaunchActionIndex;

    [ObservableProperty]
    private bool _autoOpenLogWindow;

    /// <summary>0 = 官方优先，1 = 镜像优先，2 = 仅镜像。</summary>
    [ObservableProperty]
    private int _modSourcePreferenceIndex;

    [ObservableProperty]
    private string _modMirrorUrl = "";

    /// <summary>CurseForge 官方 API 的 Key。留空时只能走镜像（镜像自带 Key）。</summary>
    [ObservableProperty]
    private string _curseForgeApiKey = "";

    [ObservableProperty]
    private bool _autoCheckUpdates;

    /// <summary>0 = 自动跟随，1 = 仅正式版，2 = 包含预发布版。</summary>
    [ObservableProperty]
    private int _updateChannelIndex;

    public SettingsViewModel(
        ISettingsService settings,
        IMinecraftFolderService folders,
        IJavaDetector javaDetector,
        IJavaDownloadService javaDownloadService,
        IMemoryAllocationService memory,
        IDialogService dialogs,
        AppPaths paths,
        ModCache modCache,
        ModHttp modHttp,
        AppUpdateCoordinator updates,
        McpHostCoordinator mcp,
        ILogger<SettingsViewModel> logger)
    {
        _settings = settings;
        _folders = folders;
        _javaDetector = javaDetector;
        _javaDownloadService = javaDownloadService;
        _memory = memory;
        _dialogs = dialogs;
        _paths = paths;
        _modCache = modCache;
        _modHttp = modHttp;
        Updates = updates;
        Mcp = mcp;
        _logger = logger;

        RebuildJavaLists([]);
        LoadFromSettings();
        RefreshMemoryInfo();
    }

    public ObservableCollection<JavaChoiceItem> JavaChoices { get; } = [];

    public ObservableCollection<JavaRuntimeItem> DetectedJavaItems { get; } = [];

    public bool HasDetectedJavas => DetectedJavaItems.Count > 0;

    public AppUpdateCoordinator Updates { get; }

    public McpHostCoordinator Mcp { get; }

    public string DataRoot => _paths.Root;

    public bool IsAutomaticMemory => MemoryModeIndex == 0;

    public bool IsManualMemory => MemoryModeIndex == 1;
    /// <summary>滑条旁的数值，按 GB/MB 显示更直观。</summary>
    public string MemoryLimitText => MaxMemoryMb >= 1024
        ? $"{MaxMemoryMb} MB（约 {MaxMemoryMb / 1024.0:0.#} GB）"
        : $"{MaxMemoryMb} MB";

    /// <summary>
    /// Slider 的值是 double，而设置里存的是整数 MB。
    /// x:Bind 是强类型的，不经过转换器就无法在两者之间双向绑定，所以在这里做桥接。
    /// </summary>
    public double MemorySliderValue
    {
        get => MaxMemoryMb;
        set
        {
            // 滑条按 StepFrequency 取值，浮点误差可能让它停在 4095.999…，四舍五入回整数
            var rounded = (int)Math.Round(value);
            if (rounded != MaxMemoryMb)
            {
                MaxMemoryMb = MemoryAllocator.Clamp(rounded);
            }
        }
    }

    /// <summary>
    /// 实际会用的目录，直接显示给用户看。
    /// 输入框是逐字符绑定的，用户可能在中途输入非法路径，
    /// 这里不能抛异常，否则绑定会中断甚至闪退。
    /// </summary>
    public string EffectiveMinecraftDirectory
    {
        get
        {
            try
            {
                return _paths.ResolveMinecraftDirectory(MinecraftDirectory);
            }
            catch
            {
                return "路径无效";
            }
        }
    }

    /// <summary>版本清单的官方地址；输入框留空时保存的就是它。</summary>
    private const string DefaultVersionManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.PropertyName == nameof(HasUnsavedChanges))
        {
            SaveCommand.NotifyCanExecuteChanged();
            return;
        }

        if (e.PropertyName is not nameof(IsBusy)
            and not nameof(DetectedJava)
            and not nameof(SystemMemoryText)
            and not nameof(AutoMemoryPreview)
            and not nameof(EffectiveMinecraftDirectory)
            and not nameof(SelectedJavaChoice)
            and not nameof(IsDownloadingJava)
            and not nameof(JavaDownloadStatus)
            and not nameof(JavaDownloadProgress)
            and not nameof(HasDetectedJavas)
            and not nameof(ErrorMessage)
            and not nameof(StatusMessage))
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(HasUnsavedChanges)));
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>界面上的值与已保存的设置是否有出入。</summary>
    public bool HasUnsavedChanges
    {
        get
        {
            var saved = _settings.Current;

            // 判定规则与 TrySaveAsync 写入时的规范化保持一致：
            // 只差空白、大小写，或改回了原值，都不算未保存。
            return (IsManualMemory ? MemoryAllocationMode.Manual : MemoryAllocationMode.Automatic) != saved.MemoryAllocationMode
                   || MemoryAllocator.Clamp(MaxMemoryMb) != saved.MaxMemoryMb
                   || MinecraftDirectoryChanged
                   || NullIfBlank(JavaPath) != saved.JavaPath
                   || AutoDownloadJava != saved.AutoDownloadJava
                   || (NullIfBlank(ExtraJvmArguments) ?? "") != saved.ExtraJvmArguments
                   || (NullIfBlank(ExtraGameArguments) ?? "") != saved.ExtraGameArguments
                   || NormalizedVersionManifestUrl != saved.VersionManifestUrl
                   || Math.Clamp(DownloadThreads, 1, 32) != saved.DownloadThreads
                   || NullIfBlank(DownloadMirrorUrl) != saved.DownloadMirrorUrl
                   || (VersionIsolationScope)Math.Clamp(DefaultIsolationIndex, 0, 4) != saved.DefaultIsolationScope
                   || (GameLanguage)Math.Clamp(GameLanguageIndex, 0, 2) != saved.GameLanguage
                   || (AfterLaunchAction)Math.Clamp(AfterLaunchActionIndex, 0, 2) != saved.AfterLaunchAction
                   || AutoOpenLogWindow != saved.AutoOpenLogWindow
                   || (ModSourcePreference)Math.Clamp(ModSourcePreferenceIndex, 0, 2) != saved.ModSourcePreference
                   || NullIfBlank(ModMirrorUrl) != saved.ModMirrorUrl
                   || NullIfBlank(CurseForgeApiKey) != saved.CurseForgeApiKey
                   || AutoCheckUpdates != saved.AutoCheckUpdates
                   || (UpdateChannel)Math.Clamp(UpdateChannelIndex, 0, 2) != saved.UpdateChannel;
        }
    }

    /// <summary>
    /// 游戏目录按「实际会用的路径」比：留空和显式填默认目录是一回事，
    /// 大小写与末尾分隔符也不算修改。
    /// </summary>
    private bool MinecraftDirectoryChanged
    {
        get
        {
            try
            {
                return !string.Equals(
                    _paths.ResolveMinecraftDirectory(MinecraftDirectory).TrimEnd('\\', '/'),
                    _paths.ResolveMinecraftDirectory(_settings.Current.MinecraftDirectory).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                // 路径不合法时退回文本比较；保存时还会再校验一次
                return NullIfBlank(MinecraftDirectory) != _settings.Current.MinecraftDirectory;
            }
        }
    }

    private string NormalizedVersionManifestUrl => string.IsNullOrWhiteSpace(VersionManifestUrl)
        ? DefaultVersionManifestUrl
        : VersionManifestUrl.Trim();

    private void LoadFromSettings() => LoadFromSettings(_settings.Current);

    private void LoadFromSettings(LauncherSettings s)
    {
        MemoryModeIndex = s.MemoryAllocationMode == MemoryAllocationMode.Manual ? 1 : 0;
        MaxMemoryMb = MemoryAllocator.Clamp(s.MaxMemoryMb);
        _syncingJavaSelection = true;
        try
        {
            JavaPath = s.JavaPath ?? "";
            SyncSelectedJavaChoiceFromPath();
        }
        finally
        {
            _syncingJavaSelection = false;
        }
        AutoDownloadJava = s.AutoDownloadJava;
        ExtraJvmArguments = s.ExtraJvmArguments ?? "";
        ExtraGameArguments = s.ExtraGameArguments ?? "";
        MinecraftDirectory = s.MinecraftDirectory ?? "";
        VersionManifestUrl = s.VersionManifestUrl;
        DownloadThreads = s.DownloadThreads;
        DownloadMirrorUrl = s.DownloadMirrorUrl ?? "";
        DefaultIsolationIndex = (int)s.DefaultIsolationScope;
        GameLanguageIndex = (int)s.GameLanguage;
        AfterLaunchActionIndex = (int)s.AfterLaunchAction;
        AutoOpenLogWindow = s.AutoOpenLogWindow;
        ModSourcePreferenceIndex = (int)s.ModSourcePreference;
        ModMirrorUrl = s.ModMirrorUrl ?? "";
        CurseForgeApiKey = s.CurseForgeApiKey ?? "";
        AutoCheckUpdates = s.AutoCheckUpdates;
        UpdateChannelIndex = (int)s.UpdateChannel;
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>
    /// 读取物理内存，刷新自动分配的预览值。
    /// 滑条上限不超过物理内存，但不强行压低用户已存的值——
    /// 换到内存更小的机器上打开设置时，不该悄悄把用户设好的 16GB 改成 8GB。
    /// </summary>
    private void RefreshMemoryInfo()
    {
        try
        {
            var info = _memory.GetSystemMemory();
            if (info.TotalMb <= 0)
            {
                SystemMemoryText = "未能检测到物理内存";
                AutoMemoryPreview = "";
                return;
            }

            SystemMemoryText = $"物理内存 {FormatMb(info.TotalMb)}，当前可用 {FormatMb(info.AvailableMb)}";

            // 滑条上限取物理内存总量（向下取整到 512MB）。
            // 必须把当前值也算进去：Slider 会把超出上限的 Value 拉回上限并回写绑定，
            // 那等于又悄悄改掉了用户的设置。
            MemorySliderMaximum = Math.Clamp(
                Math.Max(info.TotalMb / 512 * 512, MaxMemoryMb),
                MemoryAllocator.MinimumMb,
                MemoryAllocator.MaximumMb);

            // 预览按当前激活 MC 文件夹的共享目录里的模组数量估算；版本开启隔离后用的是自己的目录，实际值可能不同
            var activeRoot = _folders.ResolvePath(_folders.GetActiveFolder());
            var mods = MemoryAllocationService.CountMods(activeRoot);
            var recommended = MemoryAllocator.Recommend(info.TotalMb, info.AvailableMb, mods);
            AutoMemoryPreview = $"当前会分配 {FormatMb(recommended)}（按共享游戏目录里的 {mods} 个模组估算）";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取物理内存失败");
            SystemMemoryText = "未能检测到物理内存";
            AutoMemoryPreview = "";
        }
    }

    private static string FormatMb(int mb) => mb >= 1024 ? $"{mb / 1024.0:0.#} GB" : $"{mb} MB";

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await _settings.LoadAsync();
        var activeFolder = _folders.GetActiveFolder();
        _settings.Current.MinecraftDirectory = string.IsNullOrEmpty(activeFolder.Path) ? null : activeFolder.Path;
        LoadFromSettings();
        Mcp.SyncFromSettings();
        RefreshMemoryInfo();
        await DetectJavaAsync();
    }

    /// <summary>
    /// 用系统文件夹选择器挑 .minecraft 目录。
    /// 走 Windows App SDK 的 <c>Microsoft.Windows.Storage.Pickers</c>：
    /// 它接收 WindowId，非打包应用里不需要再做 InitializeWithWindow。
    /// </summary>
    [RelayCommand]
    private async Task BrowseMinecraftDirectoryAsync()
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window.AppWindow.Id)
            {
                CommitButtonText = "选择此文件夹",
            };

            var result = await picker.PickSingleFolderAsync();
            if (!string.IsNullOrEmpty(result?.Path))
            {
                MinecraftDirectory = result.Path;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "选择 .minecraft 目录失败");
            await _dialogs.ShowMessageAsync("无法打开文件夹选择器", "请直接在输入框里填写路径。\n\n" + ex.Message);
        }
    }

    /// <summary>恢复默认值（程序目录下的 .minecraft），保存后生效。</summary>
    [RelayCommand]
    private void UseDefaultMinecraftDirectory() => MinecraftDirectory = "";

    /// <summary>用系统文件选择器挑 java.exe。</summary>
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

            var result = await picker.PickSingleFileAsync();
            if (!string.IsNullOrEmpty(result?.Path))
            {
                JavaPath = result.Path;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "选择 java.exe 失败");
            await _dialogs.ShowMessageAsync("无法打开文件选择器", "请直接在输入框里填写 java.exe 的完整路径。\n\n" + ex.Message);
        }
    }

    /// <summary>
    /// 校验并规范化 .minecraft 路径：指到默认目录时存空值（保持便携），
    /// 目录不存在就建出来，建不出来（无权限、驱动器不存在）则在保存前报错。
    /// </summary>
    private bool TryNormalizeMinecraftDirectory(out string? normalized, out string error)
    {
        normalized = null;
        error = "";

        if (string.IsNullOrWhiteSpace(MinecraftDirectory))
        {
            return true;
        }

        string full;
        try
        {
            full = _paths.ResolveMinecraftDirectory(MinecraftDirectory);
        }
        catch (Exception ex)
        {
            error = "无法解析该路径：" + ex.Message;
            return false;
        }

        if (File.Exists(full))
        {
            error = $"{full} 是一个文件，请选择文件夹。";
            return false;
        }

        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception ex)
        {
            error = $"无法创建目录 {full}：{ex.Message}";
            return false;
        }

        // 与默认目录相同时不落盘，用户把程序换个位置也能跟着走
        normalized = string.Equals(full, _paths.DefaultMinecraft, StringComparison.OrdinalIgnoreCase)
            ? null
            : full;

        return true;
    }

    partial void OnJavaPathChanged(string value)
    {
        if (_syncingJavaSelection)
        {
            return;
        }

        _syncingJavaSelection = true;
        try
        {
            SyncSelectedJavaChoiceFromPath();
        }
        finally
        {
            _syncingJavaSelection = false;
        }
    }

    partial void OnSelectedJavaChoiceChanged(JavaChoiceItem? value)
    {
        if (_syncingJavaSelection || value is null)
        {
            return;
        }

        _syncingJavaSelection = true;
        try
        {
            JavaPath = value.Value;
        }
        finally
        {
            _syncingJavaSelection = false;
        }
    }

    [RelayCommand]
    private async Task DetectJavaAsync()
    {
        try
        {
            IsBusy = true;
            var runtimes = await _javaDetector.DetectAsync(forceRefresh: true);
            RebuildJavaLists(runtimes);
            DetectedJava = runtimes.Count == 0
                ? "未检测到 Java，可开启自动下载或手动导入 java.exe"
                : $"已检测到 {runtimes.Count} 个 Java：" + string.Join("；", runtimes.Select(r => r.ToString()));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "检测 Java 失败");
            DetectedJava = "检测失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>导入一个 java.exe 并持久化保存到自定义 Java 列表。</summary>
    [RelayCommand]
    private async Task ImportJavaAsync()
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id)
            {
                CommitButtonText = "导入 Java",
            };
            picker.FileTypeFilter.Add(".exe");

            var result = await picker.PickSingleFileAsync();
            if (string.IsNullOrEmpty(result?.Path))
            {
                return;
            }

            IsBusy = true;
            var probed = await _javaDetector.ProbeAsync(result.Path);
            if (probed is null)
            {
                await _dialogs.ShowMessageAsync(
                    "无效的 Java 可执行文件",
                    "未能识别所选文件的 Java 版本，请确认选择的是有效的 java.exe 或 javaw.exe。");
                return;
            }

            var customList = _settings.Current.CustomJavaPaths;
            if (!customList.Any(p => string.Equals(p, probed.Path, StringComparison.OrdinalIgnoreCase)))
            {
                customList.Add(probed.Path);
                await _settings.SaveAsync();
                _javaDetector.InvalidateCache();
            }

            await DetectJavaAsync();
            StatusMessage = $"已导入 {probed.DisplayName}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入 Java 失败");
            await _dialogs.ShowMessageAsync("导入 Java 失败", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>按大版本或组件名下载 Mojang 官方 Java 运行时。</summary>
    [RelayCommand]
    private async Task DownloadJavaAsync(string? majorOrComponent)
    {
        if (IsDownloadingJava || string.IsNullOrWhiteSpace(majorOrComponent))
        {
            return;
        }

        _javaDownloadCts?.Cancel();
        _javaDownloadCts?.Dispose();
        _javaDownloadCts = new CancellationTokenSource();
        var ct = _javaDownloadCts.Token;

        try
        {
            ErrorMessage = null;
            StatusMessage = null;
            IsDownloadingJava = true;
            JavaDownloadProgress = 0;
            JavaDownloadStatus = "正在获取 Mojang 官方 Java 清单…";

            var progress = new Progress<JavaDownloadProgress>(p =>
            {
                JavaDownloadProgress = p.Ratio * 100;
                JavaDownloadStatus = p.TotalFiles > 0
                    ? $"正在下载 {p.CurrentFile}（{p.CompletedFiles}/{p.TotalFiles}）"
                    : $"正在准备 {p.CurrentFile}…";
            });

            JavaRuntime runtime = majorOrComponent.Trim() switch
            {
                "8" => await _javaDownloadService.DownloadForRequirementAsync(
                    new JavaRequirement(8, 8, "jre-legacy"), progress, ct),
                "17" => await _javaDownloadService.DownloadForRequirementAsync(
                    new JavaRequirement(17, 17, "java-runtime-gamma"), progress, ct),
                "21" => await _javaDownloadService.DownloadForRequirementAsync(
                    new JavaRequirement(21, 21, "java-runtime-delta"), progress, ct),
                "25" => await _javaDownloadService.DownloadForRequirementAsync(
                    new JavaRequirement(25, null, "java-runtime-epsilon"), progress, ct),
                var component => await _javaDownloadService.DownloadAsync(component, progress, ct),
            };

            JavaDownloadProgress = 100;
            JavaDownloadStatus = $"下载完成：{runtime.DisplayName}";
            await DetectJavaAsync();
            StatusMessage = $"已下载并就绪：{runtime.DisplayName}";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消 Java 下载";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "下载 Java 失败: {Target}", majorOrComponent);
            ErrorMessage = "下载 Java 失败：" + ex.Message;
        }
        finally
        {
            IsDownloadingJava = false;
        }
    }

    [RelayCommand]
    private void CancelJavaDownload() => _javaDownloadCts?.Cancel();

    private void RebuildJavaLists(IReadOnlyList<JavaRuntime> runtimes)
    {
        _syncingJavaSelection = true;
        try
        {
            JavaChoices.Clear();
            JavaChoices.Add(new JavaChoiceItem(
                "",
                "自动选择合适的 Java（推荐）",
                "启动时按游戏与加载器版本自动匹配最稳定的 Java"));

            foreach (var runtime in runtimes)
            {
                JavaChoices.Add(new JavaChoiceItem(runtime.Path, runtime.DisplayName, runtime.Path));
            }

            DetectedJavaItems.Clear();
            foreach (var runtime in runtimes)
            {
                DetectedJavaItems.Add(new JavaRuntimeItem(
                    runtime,
                    OpenJavaFolder,
                    RemoveCustomJavaAsync,
                    DeleteManagedJavaAsync));
            }

            OnPropertyChanged(nameof(HasDetectedJavas));
            SyncSelectedJavaChoiceFromPath();
        }
        finally
        {
            _syncingJavaSelection = false;
        }
    }

    private void SyncSelectedJavaChoiceFromPath()
    {
        var current = NullIfBlank(JavaPath) ?? "";
        SelectedJavaChoice = JavaChoices.FirstOrDefault(c =>
            string.Equals(c.Value, current, StringComparison.OrdinalIgnoreCase));
    }

    private void OpenJavaFolder(JavaRuntimeItem item)
    {
        var dir = Path.GetDirectoryName(item.Path);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "打开 Java 目录失败: {Dir}", dir);
        }
    }

    private async Task RemoveCustomJavaAsync(JavaRuntimeItem item)
    {
        try
        {
            var removed = _settings.Current.CustomJavaPaths.RemoveAll(p =>
                string.Equals(p.Trim(), item.Path, StringComparison.OrdinalIgnoreCase)) > 0;
            if (!removed)
            {
                return;
            }

            await _settings.SaveAsync();
            _javaDetector.InvalidateCache();
            await DetectJavaAsync();
            StatusMessage = $"已从列表中移除：{item.Title}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "移除自定义 Java 失败");
            ErrorMessage = "移除失败：" + ex.Message;
        }
    }

    private async Task DeleteManagedJavaAsync(JavaRuntimeItem item)
    {
        var componentDir = Path.GetDirectoryName(Path.GetDirectoryName(item.Path)) ?? item.Path;
        if (!await _dialogs.ShowConfirmAsync(
                "删除托管 Java",
                $"确定要删除由启动器下载的 {item.Title} 吗？\n目录：{componentDir}",
                "删除",
                "取消"))
        {
            return;
        }

        try
        {
            await _javaDownloadService.DeleteManagedRuntimeAsync(item.Runtime);
            if (string.Equals(NullIfBlank(JavaPath), item.Path, StringComparison.OrdinalIgnoreCase))
            {
                JavaPath = "";
            }

            await DetectJavaAsync();
            StatusMessage = $"已删除托管 Java：{item.Title}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除托管 Java 失败");
            ErrorMessage = "删除失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 恢复默认值：只改界面上的值，点保存才写盘。
    /// 这样用户可以先把各项看一遍再决定，也可以直接离开放弃。
    /// </summary>
    [RelayCommand]
    private void ResetToDefaults() => LoadFromSettings(new LauncherSettings());

    [RelayCommand]
    private Task CheckForUpdatesAsync() =>
        Updates.CheckManuallyAsync((UpdateChannel)Math.Clamp(UpdateChannelIndex, 0, 2));

    [RelayCommand]
    private Task OpenUpdateDialogAsync() => Updates.ShowUpdateDialogAndInstallAsync();

    [RelayCommand(CanExecute = nameof(HasUnsavedChanges))]
    private async Task SaveAsync()
    {
        if (!await TrySaveAsync())
        {
            return;
        }

        StatusMessage = "设置已保存";
    }

    /// <summary>离开页面时询问是否保存未提交的修改。</summary>
    public Task<SaveChangesChoice> AskSaveBeforeLeavingAsync() =>
        _dialogs.ShowSaveChangesAsync("设置尚未保存", "设置的修改还没有保存，离开前要保存吗？");

    /// <summary>
    /// 校验并写入设置。失败时已经提示过用户，返回 false。
    /// 与 <see cref="SaveAsync"/> 分开，供离开页面确认等场景直接复用。
    /// </summary>
    public async Task<bool> TrySaveAsync()
    {
        if (!TryNormalizeMinecraftDirectory(out var minecraftDirectory, out var pathError))
        {
            await _dialogs.ShowMessageAsync("路径无效", pathError);
            return false;
        }

        var directoryChanged = MinecraftDirectoryChanged;
        var s = _settings.Current;
        var previous = (
            s.MemoryAllocationMode,
            s.MaxMemoryMb,
            s.MinecraftDirectory,
            s.JavaPath,
            s.AutoDownloadJava,
            s.ExtraJvmArguments,
            s.ExtraGameArguments,
            s.VersionManifestUrl,
            s.DownloadThreads,
            s.DownloadMirrorUrl,
            s.DefaultIsolationScope,
            s.GameLanguage,
            s.AfterLaunchAction,
            s.AutoOpenLogWindow,
            s.ModSourcePreference,
            s.ModMirrorUrl,
            s.CurseForgeApiKey,
            s.AutoCheckUpdates,
            s.UpdateChannel);

        s.MemoryAllocationMode = IsManualMemory ? MemoryAllocationMode.Manual : MemoryAllocationMode.Automatic;
        s.MaxMemoryMb = MemoryAllocator.Clamp(MaxMemoryMb);
        s.MinecraftDirectory = minecraftDirectory;
        s.JavaPath = NullIfBlank(JavaPath);
        s.AutoDownloadJava = AutoDownloadJava;
        s.ExtraJvmArguments = NullIfBlank(ExtraJvmArguments) ?? "";
        s.ExtraGameArguments = NullIfBlank(ExtraGameArguments) ?? "";
        s.VersionManifestUrl = NormalizedVersionManifestUrl;
        s.DownloadThreads = Math.Clamp(DownloadThreads, 1, 32);
        s.DownloadMirrorUrl = NullIfBlank(DownloadMirrorUrl);
        s.DefaultIsolationScope = (VersionIsolationScope)Math.Clamp(DefaultIsolationIndex, 0, 4);
        s.GameLanguage = (GameLanguage)Math.Clamp(GameLanguageIndex, 0, 2);
        s.AfterLaunchAction = (AfterLaunchAction)Math.Clamp(AfterLaunchActionIndex, 0, 2);
        s.AutoOpenLogWindow = AutoOpenLogWindow;

        // Mod 源三项：换了任何一个，缓存里的项目与版本都属于旧源，必须清掉
        var modSourceChanged = s.ModSourcePreference != (ModSourcePreference)Math.Clamp(ModSourcePreferenceIndex, 0, 2)
                               || s.ModMirrorUrl != NullIfBlank(ModMirrorUrl)
                               || s.CurseForgeApiKey != NullIfBlank(CurseForgeApiKey);

        s.ModSourcePreference = (ModSourcePreference)Math.Clamp(ModSourcePreferenceIndex, 0, 2);
        s.ModMirrorUrl = NullIfBlank(ModMirrorUrl);
        s.CurseForgeApiKey = NullIfBlank(CurseForgeApiKey);
        s.AutoCheckUpdates = AutoCheckUpdates;
        s.UpdateChannel = (UpdateChannel)Math.Clamp(UpdateChannelIndex, 0, 2);

        try
        {
            await _settings.SaveAsync();
            if (directoryChanged)
            {
                await _folders.UpdateActiveFolderPathAsync(minecraftDirectory);
            }

            if (modSourceChanged)
            {
                _modCache.Clear();
                _modHttp.ResetHostHealth();
            }

            OnPropertyChanged(nameof(HasUnsavedChanges));
            return true;
        }
        catch (Exception ex)
        {
            // 落盘失败时回滚内存快照，保证 HasUnsavedChanges 与其他服务读到的仍是已持久化配置
            s.MemoryAllocationMode = previous.MemoryAllocationMode;
            s.MaxMemoryMb = previous.MaxMemoryMb;
            s.MinecraftDirectory = previous.MinecraftDirectory;
            s.JavaPath = previous.JavaPath;
            s.AutoDownloadJava = previous.AutoDownloadJava;
            s.ExtraJvmArguments = previous.ExtraJvmArguments;
            s.ExtraGameArguments = previous.ExtraGameArguments;
            s.VersionManifestUrl = previous.VersionManifestUrl;
            s.DownloadThreads = previous.DownloadThreads;
            s.DownloadMirrorUrl = previous.DownloadMirrorUrl;
            s.DefaultIsolationScope = previous.DefaultIsolationScope;
            s.GameLanguage = previous.GameLanguage;
            s.AfterLaunchAction = previous.AfterLaunchAction;
            s.AutoOpenLogWindow = previous.AutoOpenLogWindow;
            s.ModSourcePreference = previous.ModSourcePreference;
            s.ModMirrorUrl = previous.ModMirrorUrl;
            s.CurseForgeApiKey = previous.CurseForgeApiKey;
            s.AutoCheckUpdates = previous.AutoCheckUpdates;
            s.UpdateChannel = previous.UpdateChannel;

            _logger.LogError(ex, "保存设置失败");
            await _dialogs.ShowMessageAsync("保存失败", ex.Message);
            return false;
        }
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
