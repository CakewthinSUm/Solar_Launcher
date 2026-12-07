using Microsoft.Extensions.Logging;

namespace Solar.Core.Launch;

public interface IGameProcessManager
{
    IReadOnlyList<GameProcessSession> ActiveSessions { get; }

    IReadOnlyList<GameProcessSession> RecentSessions { get; }

    event EventHandler<GameProcessSession>? SessionStarted;

    event EventHandler<GameProcessSession>? SessionStateChanged;

    event EventHandler<GameProcessSession>? SessionExited;

    event EventHandler<GameProcessSession>? SessionCrashed;

    GameProcessSession StartSession(LaunchContext context);

    void MarkRunning(GameProcessSession session);

    Task<CrashAnalysisResult> FailStartupAsync(GameProcessSession session, string failureReason);
}

/// <summary>统一托管所有已启动的游戏进程，负责多开会话跟踪、退出监测与崩溃判定。</summary>
public sealed class GameProcessManager(
    IGameLauncher launcher,
    ICrashAnalyzer crashAnalyzer,
    ILogger<GameProcessManager> logger) : IGameProcessManager
{
    private const int MaxRecentSessions = 10;

    private readonly object _sync = new();
    private readonly List<GameProcessSession> _activeSessions = [];
    private readonly List<GameProcessSession> _recentSessions = [];

    public IReadOnlyList<GameProcessSession> ActiveSessions
    {
        get
        {
            lock (_sync)
            {
                return _activeSessions.ToArray();
            }
        }
    }

    public IReadOnlyList<GameProcessSession> RecentSessions
    {
        get
        {
            lock (_sync)
            {
                return _recentSessions.ToArray();
            }
        }
    }

    public event EventHandler<GameProcessSession>? SessionStarted;

    public event EventHandler<GameProcessSession>? SessionStateChanged;

    public event EventHandler<GameProcessSession>? SessionExited;

    public event EventHandler<GameProcessSession>? SessionCrashed;

    public GameProcessSession StartSession(LaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var bufferLock = new object();
        var pendingLines = new List<GameLogEntry>();
        GameProcessSession? session = null;

        void OnLogLine(GameLogEntry entry)
        {
            GameProcessSession? target;
            lock (bufferLock)
            {
                target = session;
                if (target is null)
                {
                    pendingLines.Add(entry);
                    return;
                }
            }

            target.AppendLog(entry);
        }

        var launched = launcher.Start(context, OnLogLine);
        var created = new GameProcessSession(
            context.Game,
            launched,
            context.GameDirectory,
            context.JavaPath,
            context.MaxMemoryMb);

        List<GameLogEntry> flushed;
        lock (bufferLock)
        {
            session = created;
            flushed = [.. pendingLines];
            pendingLines.Clear();
        }

        foreach (var entry in flushed)
        {
            created.AppendLog(entry);
        }

        lock (_sync)
        {
            _activeSessions.Add(created);
        }

        SessionStarted?.Invoke(this, created);
        _ = MonitorSessionAsync(created);
        return created;
    }

    public void MarkRunning(GameProcessSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (session.State != GameProcessState.Starting)
        {
            return;
        }

        session.ReachedRunning = true;
        session.SetState(GameProcessState.Running);
        SessionStateChanged?.Invoke(this, session);
    }

    public async Task<CrashAnalysisResult> FailStartupAsync(GameProcessSession session, string failureReason)
    {
        ArgumentNullException.ThrowIfNull(session);

        session.StartupFailureReason = failureReason;
        session.TryKillProcessTree();

        await Task.WhenAny(session.FinalizedTask, Task.Delay(3000)).ConfigureAwait(false);
        return session.CrashAnalysis ?? crashAnalyzer.Analyze(session, failureReason);
    }

    private async Task MonitorSessionAsync(GameProcessSession session)
    {
        int? exitCode = null;
        try
        {
            await session.Process.WaitForExitAsync().ConfigureAwait(false);
            try
            {
                exitCode = session.Process.ExitCode;
            }
            catch (InvalidOperationException)
            {
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "等待游戏进程退出失败: {Name} (pid={Pid})", session.Version.Name, session.ProcessId);
        }

        session.ExitedAt = DateTimeOffset.Now;
        session.ExitCode = exitCode;

        try
        {
            await Task.WhenAny(session.OutputCompleted, Task.Delay(1500)).ConfigureAwait(false);
        }
        catch
        {
        }

        var terminalState = DetermineTerminalState(session, exitCode);

        if (terminalState == GameProcessState.Crashed)
        {
            try
            {
                session.CrashAnalysis = crashAnalyzer.Analyze(session, session.StartupFailureReason);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "分析游戏崩溃日志失败: {Name}", session.Version.Name);
            }
        }

        lock (_sync)
        {
            _activeSessions.Remove(session);
            _recentSessions.Insert(0, session);
            if (_recentSessions.Count > MaxRecentSessions)
            {
                _recentSessions.RemoveRange(MaxRecentSessions, _recentSessions.Count - MaxRecentSessions);
            }
        }

        session.SetState(terminalState);
        session.MarkFinalized();

        try
        {
            session.Process.Dispose();
        }
        catch
        {
        }

        logger.LogInformation(
            "游戏进程已结束: {Name} (pid={Pid}), 状态={State}, 退出码={ExitCode}",
            session.Version.Name,
            session.ProcessId,
            terminalState,
            exitCode);

        SessionStateChanged?.Invoke(this, session);
        SessionExited?.Invoke(this, session);

        if (terminalState == GameProcessState.Crashed)
        {
            SessionCrashed?.Invoke(this, session);
        }
    }

    private static GameProcessState DetermineTerminalState(GameProcessSession session, int? exitCode)
    {
        if (session.KilledByUser)
        {
            return GameProcessState.Killed;
        }

        if (!string.IsNullOrWhiteSpace(session.StartupFailureReason))
        {
            return GameProcessState.Crashed;
        }

        if (session.RuntimeCrashKeywordSeen || HasFreshCrashDump(session))
        {
            return GameProcessState.Crashed;
        }

        // Windows 关机/注销 (0x40010004) 或控制台中止 (0xC000013A) 不视为游戏崩溃
        if (exitCode is { } code
            and not 0
            and not 0x40010004
            and not unchecked((int)0xC000013A)
            && !session.GracefulShutdownSeen)
        {
            return GameProcessState.Crashed;
        }

        return GameProcessState.Exited;
    }

    private static bool HasFreshCrashDump(GameProcessSession session)
    {
        var minUtc = session.StartedAt.UtcDateTime.AddSeconds(-3);
        return HasNewFile(Path.Combine(session.GameDirectory, "crash-reports"), "crash-*.txt", minUtc)
               || HasNewFile(session.GameDirectory, "hs_err_pid*.log", minUtc);
    }

    private static bool HasNewFile(string directory, string pattern, DateTime minUtc)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        try
        {
            return new DirectoryInfo(directory)
                .EnumerateFiles(pattern)
                .Any(f => f.LastWriteTimeUtc >= minUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
