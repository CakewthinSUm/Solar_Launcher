using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Solar.App.Services;
using Solar.Core.Launch;

namespace Solar.App.ViewModels;

public sealed class GameLogItemViewModel
{
    public GameLogItemViewModel(GameLogEntry entry)
    {
        Entry = entry;
        TimestampText = entry.Timestamp.ToLocalTime().ToString("HH:mm:ss");
        LevelBadgeText = entry.Level switch
        {
            GameLogLevel.Fatal => "FATAL",
            GameLogLevel.Error => "ERROR",
            GameLogLevel.Warn => "WARN",
            GameLogLevel.Debug => "DEBUG",
            _ => "INFO",
        };
    }

    public GameLogEntry Entry { get; }

    public string TimestampText { get; }

    public string LevelBadgeText { get; }

    public string Text => Entry.Text;

    public bool IsErrorOrFatal => Entry.Level is GameLogLevel.Error or GameLogLevel.Fatal;

    public bool IsWarn => Entry.Level == GameLogLevel.Warn;

    public bool IsNormalLevel => Entry.Level is GameLogLevel.Info or GameLogLevel.Debug;
}

/// <summary>独立实时日志窗口的视图模型，负责节流缓冲、级别筛选与关键词检索。</summary>
public sealed partial class GameLogWindowViewModel : ViewModelBase, IDisposable
{
    private readonly GameProcessSession _session;
    private readonly GameProcessCoordinator _coordinator;
    private readonly object _queueLock = new();
    private readonly Queue<GameLogEntry> _incomingQueue = new();
    private readonly List<GameLogEntry> _allEntries = [];
    private readonly IDisposable _logSubscription;
    private bool _disposed;

    [ObservableProperty]
    private int _selectedLevelIndex;

    [ObservableProperty]
    private string _searchQuery = "";

    [ObservableProperty]
    private bool _autoScroll = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProcessActive))]
    [NotifyPropertyChangedFor(nameof(IsProcessCrashed))]
    [NotifyPropertyChangedFor(nameof(IsProcessNormalOrKilled))]
    [NotifyPropertyChangedFor(nameof(HasCrashAnalysis))]
    [NotifyPropertyChangedFor(nameof(ProcessStateText))]
    private GameProcessState _processState;

    [ObservableProperty]
    private string _countSummaryText = "0 行";

    public GameLogWindowViewModel(GameProcessSession session, GameProcessCoordinator coordinator)
    {
        _session = session;
        _coordinator = coordinator;
        _processState = session.State;

        var (snapshot, subscription) = session.SubscribeLogs(EnqueueIncoming);
        _logSubscription = subscription;

        foreach (var entry in snapshot)
        {
            _allEntries.Add(entry);
            if (MatchesFilter(entry))
            {
                DisplayedLogs.Add(new GameLogItemViewModel(entry));
            }
        }

        UpdateCountSummary();
        session.StateChanged += OnSessionStateChanged;
    }

    public ObservableCollection<GameLogItemViewModel> DisplayedLogs { get; } = new();

    public string WindowTitle => $"日志 · {_session.Version.Name} (PID {_session.ProcessId})";

    public string HeaderSubtitle =>
        $"{_session.Version.MinecraftVersion} · {_session.Version.DisplayLoader} · PID {_session.ProcessId}";

    public bool IsProcessActive => ProcessState is GameProcessState.Starting or GameProcessState.Running;

    public bool IsProcessCrashed => ProcessState == GameProcessState.Crashed;

    public bool IsProcessNormalOrKilled => ProcessState is GameProcessState.Exited or GameProcessState.Killed;

    public bool HasCrashAnalysis => _session.CrashAnalysis is not null;

    public string ProcessStateText => ProcessState switch
    {
        GameProcessState.Starting => "正在启动…",
        GameProcessState.Running => "运行中",
        GameProcessState.Exited => $"已退出（退出码 {_session.ExitCode?.ToString() ?? "0"}）",
        GameProcessState.Killed => "已手动终止",
        GameProcessState.Crashed => $"已崩溃（退出码 {CrashAnalysisResult.FormatExitCode(_session.ExitCode)}）",
        _ => "",
    };

    public GameProcessSession Session => _session;

    /// <summary>UI 线程每 80ms 调用一次，批量排空后台队列并同步到虚拟化列表。</summary>
    public bool FlushPendingLogs()
    {
        List<GameLogEntry>? batch = null;
        lock (_queueLock)
        {
            if (_incomingQueue.Count == 0)
            {
                return false;
            }

            batch = new List<GameLogEntry>(_incomingQueue.Count);
            while (_incomingQueue.Count > 0)
            {
                batch.Add(_incomingQueue.Dequeue());
            }
        }

        var trimmed = false;
        var added = 0;

        foreach (var entry in batch)
        {
            if (_allEntries.Count >= GameProcessSession.MaxBufferedLines)
            {
                _allEntries.RemoveAt(0);
                trimmed = true;
            }

            _allEntries.Add(entry);
            if (!trimmed && MatchesFilter(entry))
            {
                DisplayedLogs.Add(new GameLogItemViewModel(entry));
                added++;
            }
        }

        if (trimmed)
        {
            RebuildFiltered();
            return DisplayedLogs.Count > 0;
        }

        UpdateCountSummary();
        return added > 0;
    }

    public string BuildAllLogsText() =>
        string.Join(Environment.NewLine, DisplayedLogs.Select(item => item.Text));

    [RelayCommand]
    private void ClearDisplayed()
    {
        lock (_queueLock)
        {
            _incomingQueue.Clear();
        }

        _allEntries.Clear();
        DisplayedLogs.Clear();
        UpdateCountSummary();
    }

    public event EventHandler<GameProcessState>? ProcessStateUpdated;

    partial void OnSelectedLevelIndexChanged(int value) => RebuildFiltered();

    partial void OnSearchQueryChanged(string value) => RebuildFiltered();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _logSubscription.Dispose();
        _session.StateChanged -= OnSessionStateChanged;
    }

    private void EnqueueIncoming(GameLogEntry entry)
    {
        lock (_queueLock)
        {
            if (_disposed)
            {
                return;
            }

            _incomingQueue.Enqueue(entry);
        }
    }

    private void OnSessionStateChanged(object? sender, GameProcessState nextState)
    {
        ProcessStateUpdated?.Invoke(this, nextState);
    }

    public void SyncStateFromSession()
    {
        ProcessState = _session.State;
        OnPropertyChanged(nameof(HasCrashAnalysis));
        OnPropertyChanged(nameof(ProcessStateText));
    }

    private void RebuildFiltered()
    {
        DisplayedLogs.Clear();
        foreach (var entry in _allEntries)
        {
            if (MatchesFilter(entry))
            {
                DisplayedLogs.Add(new GameLogItemViewModel(entry));
            }
        }

        UpdateCountSummary();
    }

    private bool MatchesFilter(GameLogEntry entry)
    {
        var minLevel = SelectedLevelIndex switch
        {
            1 => GameLogLevel.Info,
            2 => GameLogLevel.Warn,
            3 => GameLogLevel.Error,
            _ => GameLogLevel.Debug,
        };

        if (entry.Level < minLevel)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery)
            && !entry.Text.Contains(SearchQuery.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void UpdateCountSummary()
    {
        CountSummaryText = DisplayedLogs.Count == _allEntries.Count
            ? $"{DisplayedLogs.Count} 行"
            : $"{DisplayedLogs.Count} / {_allEntries.Count} 行";
    }
}
