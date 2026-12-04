using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Solar.App.Formatting;
using Solar.App.Services;
using Solar.Core.Accounts;
using Solar.Core.Download;
using Solar.Core.Versions;
using Solar.Core.Java;
using Solar.Core.Launch;
using Solar.Core.Paths;
using Solar.Core.Settings;

namespace Solar.App.ViewModels;

public sealed partial class HomeViewModel : ViewModelBase
{
    /// <summary>下载与加载器会上报得很频繁，界面最多每 80ms 刷新一次。</summary>
    private const int UiSyncIntervalMs = 80;

    private readonly IVersionRepository _versions;
    private readonly IMinecraftFolderService _folders;
    private readonly IJavaDetector _javaDetector;
    private readonly IGameLaunchService _launchService;
    private readonly IAccountStore _accounts;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly TaskbarProgressService _taskbar;
    private readonly ILogger<HomeViewModel> _logger;

    private CancellationTokenSource? _launchCts;
    private CancellationTokenSource? _autoCollapseCts;
    private LaunchProgressTracker? _tracker;
    private long _lastUiSyncTimestamp;
    private bool _suppressSelectionSave;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedVersionSummary))]
    [NotifyPropertyChangedFor(nameof(IsolationHint))]
    [NotifyPropertyChangedFor(nameof(IsolationStatus))]
    [NotifyPropertyChangedFor(nameof(HasSelectedVersion))]
    private GameVersion? _SelectedVersion;

    [ObservableProperty]
    private string _activeFolderSummary = "";

    [ObservableProperty]
    private string _javaStatus = "未检测";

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
    private string _launchHeadline = "";

    /// <summary>启动时快照的版本描述，避免导航回来时 RefreshAsync 改了选择导致卡片标题变化。</summary>
    [ObservableProperty]
    private string _LaunchingVersionName = "";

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
    [NotifyPropertyChangedFor(nameof(IsLaunchRunning))]
    [NotifyPropertyChangedFor(nameof(IsLaunchSucceeded))]
    [NotifyPropertyChangedFor(nameof(IsLaunchFailed))]
    [NotifyPropertyChangedFor(nameof(IsLaunchCanceled))]
    private LaunchOutcome _launchResult = LaunchOutcome.Running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedIn))]
    private string _accountSummary = "未登录";

    public HomeViewModel(
        IVersionRepository versions,
        IMinecraftFolderService folders,
        IJavaDetector javaDetector,
        IGameLaunchService launchService,
        IAccountStore accounts,
        ISettingsService settings,
        IDialogService dialogs,
        TaskbarProgressService taskbar,
        ILogger<HomeViewModel> logger)
    {
        _versions = versions;
        _folders = folders;
        _javaDetector = javaDetector;
        _launchService = launchService;
        _accounts = accounts;
        _settings = settings;
        _dialogs = dialogs;
        _taskbar = taskbar;
        _logger = logger;
    }

    public bool HasSelectedVersion => SelectedVersion is not null;

    /// <summary>没有登录账户时启动必定失败，提前在界面上标出来。</summary>
    public bool IsSignedIn => !string.IsNullOrEmpty(_accounts.ActiveAccountId);

    /// <summary>点了启动但一个版本都没有时，在卡片里给出警告。</summary>
    [ObservableProperty]
    private bool _IsNoVersionWarningOpen;

    public ObservableCollection<GameVersion> Versions { get; } = new();

    /// <summary>步骤条数据源；每次启动重建一次，进度事件只改条目的状态。</summary>
    public ObservableCollection<LaunchStageItem> LaunchStages { get; } = new();

    public bool HasLaunchStats => !string.IsNullOrWhiteSpace(LaunchStats);

    public bool HasLaunchError => !string.IsNullOrWhiteSpace(LaunchErrorMessage);

    public bool IsLaunchRunning => LaunchResult == LaunchOutcome.Running;

    public bool IsLaunchSucceeded => LaunchResult == LaunchOutcome.Succeeded;

    public bool IsLaunchFailed => LaunchResult == LaunchOutcome.Failed;

    public bool IsLaunchCanceled => LaunchResult == LaunchOutcome.Canceled;

    public string SelectedVersionSummary => SelectedVersion is { } instance
        ? $"{instance.MinecraftVersion} · {instance.DisplayLoader}"
        : "先到“管理”创建一个版本";

    /// <summary>主页只展示隔离状态，修改统一在「管理 → 版本 → 设置」里做。</summary>
    public string IsolationStatus => SelectedVersion is not { } version
        ? "—"
        : version.VersionIsolation ? "已隔离" : "未隔离";

    /// <summary>状态下方的一行说明，解释当前版本实际用哪份游戏目录。</summary>
    public string IsolationHint => SelectedVersion is not { } version
        ? ""
        : version.VersionIsolation
            ? "游戏目录就是该版本的文件夹，存档与模组都在里面。"
            : "与其它未开启隔离的版本共用存档、模组与配置，可在版本的设置页里修改。";

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await RefreshAsync();
    }

    partial void OnSelectedVersionChanged(GameVersion? value)
    {
        if (!_suppressSelectionSave)
        {
            _ = _folders.SetSelectedVersionAsync(value?.Id);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            IsBusy = true;
            ErrorMessage = null;

            var activeFolder = _folders.GetActiveFolder();
            ActiveFolderSummary = $"当前目录：{activeFolder.Name} · {_folders.ResolvePath(activeFolder)}";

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

            // 版本列表重载后，之前那次「没有版本」的警告不再适用
            IsNoVersionWarningOpen = false;

            // 优先还原当前 MC 文件夹记忆的版本，其次保留页面先前选中的版本
            _suppressSelectionSave = true;
            try
            {
                if (!IsLaunchCardOpen)
                {
                    SelectedVersion = Versions.FirstOrDefault(item => string.Equals(item.Id, storedId, StringComparison.Ordinal))
                                      ?? Versions.FirstOrDefault(item => string.Equals(item.Id, previousId, StringComparison.Ordinal))
                                      ?? Versions.FirstOrDefault();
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

            var runtimes = await _javaDetector.DetectAsync();
            JavaStatus = runtimes.Count == 0
                ? "未找到 Java"
                : $"已检测 {runtimes.Count} 个 Java · 推荐 Java {runtimes[0].MajorVersion}";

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

        AccountSummary = active is null ? "未登录" : active.Username;
        OnPropertyChanged(nameof(IsSignedIn));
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
            ErrorMessage = "还没有登录微软账户，请先到「账户」页登录后再启动。";
            return;
        }

        if (IsLaunching)
        {
            return;
        }

        _autoCollapseCts?.Cancel();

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

        try
        {
            var process = await _launchService.LaunchAsync(
                instance, downloadProgress, stageProgress, token);

            tracker.Complete();
            SyncLaunchState(force: true);
            StatusMessage = $"已启动“{instance.Name}”";

            // 成功态停留一会儿再缩回按钮
            ScheduleAutoCollapse(tracker, TimeSpan.FromSeconds(2.5));

            // 进程起来不等于窗口已经出现，设置里的“最小化/关闭启动器”等窗口出来再执行。
            // 不 await：启动流程到此结束，按钮要立刻恢复可用；退出后统一释放 Process 句柄。
            var afterLaunch = _settings.Current.AfterLaunchAction;
            var afterLaunchTask = afterLaunch != AfterLaunchAction.Nothing
                ? ApplyAfterLaunchActionAsync(process, afterLaunch)
                : Task.CompletedTask;

            _ = ObserveProcessLifetimeAsync(process, instance.Name, afterLaunchTask);
        }
        catch (OperationCanceledException)
        {
            tracker.Cancel();
            SyncLaunchState(force: true);
            ScheduleAutoCollapse(tracker, TimeSpan.FromSeconds(1.5));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启动版本 {Name} 失败", instance.Name);
            tracker.Fail(ex.Message);
            SyncLaunchState(force: true);
            // 错误直接显示在卡片里，不再弹模态框挡住进度详情
        }
        finally
        {
            IsLaunching = false;
            _taskbar.Reset();
            _launchCts?.Dispose();
            _launchCts = null;
        }
    }

    /// <summary>
    /// 等游戏窗口真的出现，再按设置最小化或关闭启动器。
    /// <para>
    /// 只看进程是否启动成功是不够的：Java 初始化、加载模组都发生在窗口出来之前，
    /// 这时就把启动器收起来，用户既看不到启动进度，也看不到启动失败的报错。
    /// </para>
    /// </summary>
    private async Task ApplyAfterLaunchActionAsync(Process process, AfterLaunchAction action)
    {
        try
        {
            if (!await WaitForGameWindowAsync(process).ConfigureAwait(false))
            {
                // 窗口出现前进程就退出了，多半是启动失败：保持启动器可见，方便排查
                _logger.LogWarning("游戏窗口未出现，跳过启动器窗口处理");
                return;
            }

            if (App.MainWindow is not { } window)
            {
                return;
            }

            // 窗口操作必须在 UI 线程上做；主窗口可能在等待期间已关闭，lambda 内必须兜底捕获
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
        catch (Exception ex)
        {
            // 收起窗口失败不该影响已经启动的游戏
            _logger.LogWarning(ex, "游戏启动后处理启动器窗口失败");
        }
    }

    private async Task ObserveProcessLifetimeAsync(Process process, string versionName, Task afterLaunchTask)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            _logger.LogInformation("游戏进程已退出: {Name}", versionName);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "等待游戏进程退出失败: {Name}", versionName);
        }
        finally
        {
            try
            {
                await afterLaunchTask.ConfigureAwait(false);
            }
            catch
            {
            }

            process.Dispose();
        }
    }

    /// <summary>
    /// 轮询到游戏进程建出主窗口为止；进程退出则返回 false。
    /// 不设超时：大型整合包几十秒才出窗口很常见，提前放弃等于设置失效。
    /// 循环随进程结束自然退出，且每次启动只跑一次。
    /// </summary>
    private static async Task<bool> WaitForGameWindowAsync(Process process)
    {
        while (!process.HasExited)
        {
            try
            {
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    return true;
                }
            }
            catch (InvalidOperationException)
            {
                // 刚好在这一刻退出，与上面的 HasExited 同理
                return false;
            }

            await Task.Delay(250).ConfigureAwait(false);
        }

        return false;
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

    private void PrepareLaunchUi(GameVersion instance, LaunchProgressTracker tracker)
    {
        LaunchStages.Clear();
        for (var i = 0; i < tracker.Plan.Count; i++)
        {
            LaunchStages.Add(new LaunchStageItem(tracker.Plan[i], i == tracker.Plan.Count - 1));
        }

        LaunchResult = LaunchOutcome.Running;
        LaunchProgress = 0;
        LaunchPercentText = "0%";
        LaunchHeadline = "正在启动";
        LaunchingVersionName = $"{instance.Name} · {instance.MinecraftVersion} · {instance.DisplayLoader}";
        LaunchStageMessage = "正在准备启动…";
        LaunchDetail = "";
        LaunchStats = "";
        LaunchErrorMessage = "";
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
        LaunchHeadline = tracker.Outcome switch
        {
            LaunchOutcome.Succeeded => "游戏已启动",
            LaunchOutcome.Failed => "启动失败",
            LaunchOutcome.Canceled => "已取消",
            _ => "正在启动",
        };

        return true;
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
}
