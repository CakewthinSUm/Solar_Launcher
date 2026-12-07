using System.Diagnostics;
using Solar.Core.Versions;

namespace Solar.Core.Launch;

public enum GameProcessState
{
    Starting,
    Running,
    Exited,
    Killed,
    Crashed,
}

/// <summary>单次已启动游戏进程的实时会话、环形日志缓冲与生命周期状态。</summary>
public sealed class GameProcessSession
{
    public const int MaxBufferedLines = 2500;

    private readonly object _sync = new();
    private readonly Queue<GameLogEntry> _logs = new();
    private readonly List<Action<GameLogEntry>> _listeners = [];
    private readonly TaskCompletionSource _finalizedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal GameProcessSession(
        GameVersion version,
        LaunchedGame launched,
        string gameDirectory,
        string javaPath,
        int maxMemoryMb)
    {
        Version = version;
        Process = launched.Process;
        ProcessId = launched.Process.Id;
        LogPath = launched.LogPath;
        OutputCompleted = launched.OutputCompleted;
        GameDirectory = gameDirectory;
        JavaPath = javaPath;
        MaxMemoryMb = maxMemoryMb;
    }

    public Guid Id { get; } = Guid.NewGuid();

    public GameVersion Version { get; }

    public Process Process { get; }

    /// <summary>启动时缓存的 PID（Process.Dispose 后仍可安全读取）。</summary>
    public int ProcessId { get; }

    public string LogPath { get; }

    public string GameDirectory { get; }

    public string JavaPath { get; }

    public int MaxMemoryMb { get; }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;

    public DateTimeOffset? ExitedAt { get; internal set; }

    public TimeSpan Elapsed => (ExitedAt ?? DateTimeOffset.Now) - StartedAt;

    public int? ExitCode { get; internal set; }

    public GameProcessState State { get; private set; } = GameProcessState.Starting;

    public bool IsActive => State is GameProcessState.Starting or GameProcessState.Running;

    public bool ReachedRunning { get; internal set; }

    public bool KilledByUser { get; internal set; }

    public string? StartupFailureReason { get; internal set; }

    public CrashAnalysisResult? CrashAnalysis { get; internal set; }

    internal bool RuntimeCrashKeywordSeen { get; private set; }

    internal bool GracefulShutdownSeen { get; private set; }

    public Task OutputCompleted { get; }

    public Task FinalizedTask => _finalizedTcs.Task;

    public event EventHandler<GameProcessState>? StateChanged;

    public IReadOnlyList<GameLogEntry> GetBufferedLogs()
    {
        lock (_sync)
        {
            return _logs.ToArray();
        }
    }

    /// <summary>在锁内原子获取历史日志快照并注册实时监听，保证不丢行也不重复。</summary>
    public (IReadOnlyList<GameLogEntry> Snapshot, IDisposable Subscription) SubscribeLogs(
        Action<GameLogEntry> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);

        lock (_sync)
        {
            _listeners.Add(listener);
            return (_logs.ToArray(), new LogSubscription(this, listener));
        }
    }

    /// <summary>由用户主动强制结束整个游戏进程树（不计为游戏崩溃）。</summary>
    public void Kill()
    {
        KilledByUser = true;
        TryKillProcessTree();
    }

    internal void TryKillProcessTree()
    {
        try
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    internal void AppendLog(GameLogEntry entry)
    {
        Action<GameLogEntry>[] snapshotListeners;

        lock (_sync)
        {
            while (_logs.Count >= MaxBufferedLines)
            {
                _logs.Dequeue();
            }

            _logs.Enqueue(entry);
            ScanKeywordsLocked(entry.Text);
            snapshotListeners = _listeners.Count == 0 ? [] : _listeners.ToArray();
        }

        foreach (var listener in snapshotListeners)
        {
            try
            {
                listener(entry);
            }
            catch
            {
            }
        }
    }

    internal void SetState(GameProcessState nextState)
    {
        if (State == nextState)
        {
            return;
        }

        State = nextState;
        StateChanged?.Invoke(this, nextState);
    }

    internal void MarkFinalized() => _finalizedTcs.TrySetResult();

    private void Unsubscribe(Action<GameLogEntry> listener)
    {
        lock (_sync)
        {
            _listeners.Remove(listener);
        }
    }

    private void ScanKeywordsLocked(string line)
    {
        if (string.IsNullOrEmpty(line) || line.Contains("[CHAT]", StringComparison.Ordinal))
        {
            return;
        }

        if (!RuntimeCrashKeywordSeen
            && (line.Contains("Crash report saved to", StringComparison.Ordinal)
                || line.Contains("This crash report has been saved to:", StringComparison.Ordinal)
                || line.Contains("Could not save crash report to", StringComparison.Ordinal)
                || line.Contains("/ERROR]: Unable to launch", StringComparison.Ordinal)
                || line.Contains("An exception was thrown, the game will display an error screen and halt.", StringComparison.Ordinal)
                || line.Contains("A fatal error has been detected by the Java Runtime Environment", StringComparison.Ordinal)
                || line.Contains("java.lang.OutOfMemoryError", StringComparison.Ordinal)
                || line.Contains("java.lang.UnsupportedClassVersionError", StringComparison.Ordinal)
                || line.Contains("#@!@# Game crashed!", StringComparison.Ordinal)))
        {
            RuntimeCrashKeywordSeen = true;
        }

        if (!GracefulShutdownSeen
            && (line.Contains("Stopping!", StringComparison.Ordinal)
                || line.Contains("Stopping worker threads", StringComparison.Ordinal)))
        {
            GracefulShutdownSeen = true;
        }
    }

    private sealed class LogSubscription(GameProcessSession owner, Action<GameLogEntry> listener) : IDisposable
    {
        private Action<GameLogEntry>? _listener = listener;

        public void Dispose()
        {
            var target = Interlocked.Exchange(ref _listener, null);
            if (target is not null)
            {
                owner.Unsubscribe(target);
            }
        }
    }
}
