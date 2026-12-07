using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Solar.App.Views;
using Solar.Core.Launch;
using Solar.Core.Settings;

namespace Solar.App.Services;

/// <summary>标题栏「正在运行的游戏」列表条目。</summary>
public sealed partial class RunningGameItemViewModel : ObservableObject
{
    public RunningGameItemViewModel(GameProcessSession session)
    {
        Session = session;
        RefreshElapsed();
    }

    public GameProcessSession Session { get; }

    public Guid Id => Session.Id;

    public string VersionName => Session.Version.Name;

    public int ProcessId => Session.ProcessId;

    public string PidText => $"PID {Session.ProcessId}";

    public string StateText => Session.State == GameProcessState.Starting ? "正在启动" : "运行中";

    [ObservableProperty]
    private string _elapsedText = "0 秒";

    public void RefreshElapsed()
    {
        ElapsedText = CrashAnalysisResult.FormatDuration(Session.Elapsed);
        OnPropertyChanged(nameof(StateText));
    }
}

/// <summary>
/// 协调游戏进程监视与 UI：维护运行中列表、自动弹出实时日志窗口、
/// 游玩期间崩溃时恢复主窗口并展示诊断弹窗，以及一键导出脱敏崩溃包。
/// </summary>
public sealed partial class GameProcessCoordinator : ObservableObject
{
    private readonly IGameProcessManager _processManager;
    private readonly ICrashReportExporter _exporter;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly TaskbarProgressService _taskbarProgress;
    private readonly ILogger<GameProcessCoordinator> _logger;

    private readonly Dictionary<Guid, GameLogWindow> _logWindows = new();
    private DispatcherQueueTimer? _elapsedTimer;

    public GameProcessCoordinator(
        IGameProcessManager processManager,
        ICrashReportExporter exporter,
        ISettingsService settings,
        IDialogService dialogs,
        TaskbarProgressService taskbarProgress,
        ILogger<GameProcessCoordinator> logger)
    {
        _processManager = processManager;
        _exporter = exporter;
        _settings = settings;
        _dialogs = dialogs;
        _taskbarProgress = taskbarProgress;
        _logger = logger;

        _processManager.SessionStarted += OnSessionStarted;
        _processManager.SessionStateChanged += OnSessionStateChanged;
        _processManager.SessionExited += OnSessionExited;
        _processManager.SessionCrashed += OnSessionCrashed;

        SyncRunningSessions();
    }

    public ObservableCollection<RunningGameItemViewModel> RunningSessions { get; } = new();

    public bool HasRunningGames => RunningSessions.Count > 0;

    public int RunningCount => RunningSessions.Count;

    public string RunningPillText
    {
        get
        {
            if (RunningSessions.Count == 0)
            {
                return "";
            }

            if (RunningSessions.Count == 1)
            {
                var item = RunningSessions[0];
                return item.Session.State == GameProcessState.Starting
                    ? $"启动中 · {item.VersionName}"
                    : $"运行中 · {item.VersionName} ({item.ElapsedText})";
            }

            return $"运行中 · {RunningSessions.Count} 个游戏";
        }
    }

    public void ShowLogWindow(GameProcessSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        RunOnUi(() =>
        {
            if (_logWindows.TryGetValue(session.Id, out var existing))
            {
                if (existing.AppWindow?.Presenter is OverlappedPresenter presenter
                    && presenter.State == OverlappedPresenterState.Minimized)
                {
                    presenter.Restore();
                }

                existing.Activate();
                return;
            }

            var window = new GameLogWindow(session, this);
            _logWindows[session.Id] = window;
            window.Closed += (_, _) => _logWindows.Remove(session.Id);
            window.Activate();
        });
    }

    public void CloseAllLogWindows()
    {
        var windows = _logWindows.Values.ToArray();
        _logWindows.Clear();

        foreach (var window in windows)
        {
            try
            {
                window.Close();
            }
            catch
            {
            }
        }
    }

    public async Task RequestKillSessionAsync(GameProcessSession session, XamlRoot? xamlRootOverride = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsActive)
        {
            return;
        }

        var message = $"确定要强制结束「{session.Version.Name}」（PID {session.ProcessId}）吗？\n未保存的游戏进度或存档可能会丢失。";
        bool confirmed;

        var mainXamlRoot = App.MainWindow?.Content?.XamlRoot;
        if (xamlRootOverride is not null && !ReferenceEquals(xamlRootOverride, mainXamlRoot))
        {
            var dialog = new ContentDialog
            {
                Title = "强制结束游戏？",
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "强制结束",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = xamlRootOverride,
            };

            confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        else
        {
            confirmed = await _dialogs.ShowConfirmAsync(
                "强制结束游戏？",
                message,
                primaryText: "强制结束",
                closeText: "取消");
        }

        if (confirmed)
        {
            session.Kill();
        }
    }

    public async Task ShowCrashReportAsync(CrashAnalysisResult analysis, GameProcessSession? session = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);

        var dialog = new CrashReportDialog(analysis, this, session);
        await _dialogs.ShowCustomAsync(dialog);
    }

    public async Task<string?> ExportCrashReportInteractiveAsync(
        CrashAnalysisResult analysis,
        Window? ownerWindow = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);

        var targetWindow = ownerWindow ?? App.MainWindow;
        if (targetWindow is null)
        {
            return null;
        }

        var safeName = SanitizeFileName(analysis.VersionName);
        var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(targetWindow.AppWindow.Id)
        {
            SuggestedFileName = $"SolarCrash-{safeName}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip",
            CommitButtonText = "保存日志包",
        };
        picker.FileTypeChoices.Add("ZIP 压缩包", [".zip"]);

        var picked = await picker.PickSaveFileAsync();
        if (string.IsNullOrWhiteSpace(picked?.Path))
        {
            return null;
        }

        await _exporter.ExportZipAsync(analysis, picked.Path);
        return picked.Path;
    }

    private void OnSessionStarted(object? sender, GameProcessSession session)
    {
        RunOnUi(() =>
        {
            SyncRunningSessions();
            if (_settings.Current.AutoOpenLogWindow)
            {
                ShowLogWindow(session);
            }
        });
    }

    private void OnSessionStateChanged(object? sender, GameProcessSession session) =>
        RunOnUi(SyncRunningSessions);

    private void OnSessionExited(object? sender, GameProcessSession session) =>
        RunOnUi(SyncRunningSessions);

    private void OnSessionCrashed(object? sender, GameProcessSession session)
    {
        // 启动阶段失败已经展示在 LaunchDock 的失败卡片中，避免重复弹窗；
        // 进入游玩（ReachedRunning）后发生的崩溃需要主动拉起窗口提示。
        if (!session.ReachedRunning || session.CrashAnalysis is not { } analysis)
        {
            return;
        }

        RunOnUi(() => _ = HandleRuntimeCrashAsync(session, analysis));
    }

    private async Task HandleRuntimeCrashAsync(GameProcessSession session, CrashAnalysisResult analysis)
    {
        try
        {
            RestoreMainWindowIfMinimized();
            await ShowCrashReportAsync(analysis, session);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "展示游戏运行期崩溃诊断弹窗失败");
        }
    }

    private void RestoreMainWindowIfMinimized()
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            if (window.AppWindow?.Presenter is OverlappedPresenter presenter
                && presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }

            window.Activate();
            _taskbarProgress.Flash();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "恢复主窗口状态失败");
        }
    }

    private void SyncRunningSessions()
    {
        var active = _processManager.ActiveSessions;

        // 移除已退出的条目
        for (var i = RunningSessions.Count - 1; i >= 0; i--)
        {
            var existing = RunningSessions[i];
            if (!active.Any(s => s.Id == existing.Id))
            {
                RunningSessions.RemoveAt(i);
            }
            else
            {
                existing.RefreshElapsed();
            }
        }

        // 添加新增条目
        foreach (var session in active)
        {
            if (!RunningSessions.Any(item => item.Id == session.Id))
            {
                RunningSessions.Add(new RunningGameItemViewModel(session));
            }
        }

        UpdateTimerState();
        NotifyRunningProperties();
    }

    private void UpdateTimerState()
    {
        var dq = App.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
        if (dq is null)
        {
            return;
        }

        if (RunningSessions.Count > 0)
        {
            if (_elapsedTimer is null)
            {
                _elapsedTimer = dq.CreateTimer();
                _elapsedTimer.Interval = TimeSpan.FromSeconds(1);
                _elapsedTimer.Tick += (_, _) =>
                {
                    foreach (var item in RunningSessions)
                    {
                        item.RefreshElapsed();
                    }

                    OnPropertyChanged(nameof(RunningPillText));
                };
            }

            if (!_elapsedTimer.IsRunning)
            {
                _elapsedTimer.Start();
            }
        }
        else if (_elapsedTimer is { IsRunning: true })
        {
            _elapsedTimer.Stop();
        }
    }

    private void NotifyRunningProperties()
    {
        OnPropertyChanged(nameof(HasRunningGames));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(RunningPillText));
    }

    private static void RunOnUi(Action action)
    {
        var dq = App.MainWindow?.DispatcherQueue;
        if (dq is null || dq.HasThreadAccess)
        {
            action();
        }
        else
        {
            dq.TryEnqueue(() => action());
        }
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "game";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim();
        return string.IsNullOrEmpty(cleaned) ? "game" : cleaned;
    }
}
