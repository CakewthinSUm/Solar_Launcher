using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Launch;
using Solar.Core.Minecraft;
using Solar.Core.Models;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;
using Xunit;

namespace Solar.Core.Tests;

public sealed class GameProcessManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "solar-pm-" + Guid.NewGuid().ToString("N")[..8]);

    public GameProcessManagerTests()
    {
        Directory.CreateDirectory(_root);
    }

    private LaunchContext CreateContext(string name)
    {
        var gameDir = Path.Combine(_root, name);
        Directory.CreateDirectory(gameDir);

        return new LaunchContext
        {
            Game = new GameVersion
            {
                Id = name,
                Name = "测试版本-" + name,
                MinecraftVersion = "1.21.4",
            },
            Version = new ResolvedVersion
            {
                Detail = new VersionDetail { Id = "1.21.4", Type = "release" },
                Chain = [],
            },
            Paths = new MinecraftPaths(new AppPaths(_root), new SettingsService(new AppPaths(_root))),
            Settings = new LauncherSettings(),
            JavaPath = "java.exe",
            PlayerName = "Steve",
            Uuid = "8667ba71-b85a-4004-af54-457a9734eed7",
            AccessToken = "0",
            GameDirectory = gameDir,
            NativesDirectory = Path.Combine(_root, "natives"),
            AssetsDirectory = Path.Combine(_root, "assets"),
        };
    }

    private static GameProcessManager CreateManager(IGameLauncher launcher) =>
        new(launcher, new CrashAnalyzer(), NullLogger<GameProcessManager>.Instance);

    [Fact]
    public async Task NormalExitZeroMarksExitedWithoutCrash()
    {
        var launcher = new ScriptedLauncher(_root, "echo [12:00:00] [main/INFO]: Ready & exit /b 0");
        var manager = CreateManager(launcher);

        GameProcessSession? crashed = null;
        manager.SessionCrashed += (_, s) => crashed = s;

        var session = manager.StartSession(CreateContext("ok"));
        manager.MarkRunning(session);
        await session.FinalizedTask;

        Assert.Equal(GameProcessState.Exited, session.State);
        Assert.Equal(0, session.ExitCode);
        Assert.Null(session.CrashAnalysis);
        Assert.Null(crashed);
        Assert.Empty(manager.ActiveSessions);
        Assert.Single(manager.RecentSessions);
    }

    [Fact]
    public async Task NonZeroExitWithoutStoppingMarksCrashed()
    {
        var launcher = new ScriptedLauncher(
            _root,
            "echo [12:00:00] [main/ERROR]: java.lang.OutOfMemoryError: Java heap space & exit /b 1");
        var manager = CreateManager(launcher);

        var crashedTcs = new TaskCompletionSource<GameProcessSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SessionCrashed += (_, s) => crashedTcs.TrySetResult(s);

        var session = manager.StartSession(CreateContext("crash-nonzero"));
        manager.MarkRunning(session);
        await session.FinalizedTask;
        var crashed = await crashedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(session, crashed);
        Assert.Equal(GameProcessState.Crashed, session.State);
        Assert.Equal(1, session.ExitCode);
        Assert.NotNull(session.CrashAnalysis);
        Assert.Equal(CrashCauseKind.OutOfMemory, session.CrashAnalysis!.Kind);
    }

    [Fact]
    public async Task NonZeroExitWithGracefulStoppingLineDoesNotFalsePositive()
    {
        var launcher = new ScriptedLauncher(
            _root,
            "echo [12:00:00] [Server thread/INFO]: Stopping! & exit /b 1");
        var manager = CreateManager(launcher);

        GameProcessSession? crashed = null;
        manager.SessionCrashed += (_, s) => crashed = s;

        var session = manager.StartSession(CreateContext("graceful"));
        manager.MarkRunning(session);
        await session.FinalizedTask;

        Assert.Equal(GameProcessState.Exited, session.State);
        Assert.Null(crashed);
        Assert.Null(session.CrashAnalysis);
    }

    [Fact]
    public async Task ZeroExitWithCrashReportKeywordMarksCrashed()
    {
        var launcher = new ScriptedLauncher(
            _root,
            "echo [12:00:00] [Render thread/ERROR]: This crash report has been saved to: C:\\crash.txt & exit /b 0");
        var manager = CreateManager(launcher);

        var crashedTcs = new TaskCompletionSource<GameProcessSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SessionCrashed += (_, s) => crashedTcs.TrySetResult(s);

        var session = manager.StartSession(CreateContext("crash-zero"));
        manager.MarkRunning(session);
        await session.FinalizedTask;
        await crashedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(GameProcessState.Crashed, session.State);
        Assert.NotNull(session.CrashAnalysis);
    }

    [Fact]
    public async Task KillMarksKilledAndSuppressesCrashEvent()
    {
        var launcher = new ScriptedLauncher(_root, "ping -n 30 127.0.0.1 >nul");
        var manager = CreateManager(launcher);

        GameProcessSession? crashed = null;
        manager.SessionCrashed += (_, s) => crashed = s;

        var session = manager.StartSession(CreateContext("kill"));
        manager.MarkRunning(session);
        session.Kill();
        await session.FinalizedTask;

        Assert.Equal(GameProcessState.Killed, session.State);
        Assert.Null(crashed);
        Assert.Null(session.CrashAnalysis);
    }

    [Fact]
    public async Task SubscribeLogsProvidesAtomicSnapshotAndRingBufferTrim()
    {
        var launcher = new ScriptedLauncher(_root, "ping -n 10 127.0.0.1 >nul");
        var manager = CreateManager(launcher);

        var session = manager.StartSession(CreateContext("ring"));
        try
        {
            var total = GameProcessSession.MaxBufferedLines + 25;
            for (var i = 0; i < total; i++)
            {
                session.AppendLog(new GameLogEntry(
                    DateTimeOffset.Now,
                    GameLogLevel.Info,
                    GameLogSource.StandardOutput,
                    $"line-{i}"));
            }

            var received = new List<string>();
            var (snapshot, subscription) = session.SubscribeLogs(e => received.Add(e.Text));
            using (subscription)
            {
                Assert.Equal(GameProcessSession.MaxBufferedLines, snapshot.Count);
                Assert.Equal("line-25", snapshot[0].Text);
                Assert.Equal($"line-{total - 1}", snapshot[^1].Text);

                session.AppendLog(new GameLogEntry(
                    DateTimeOffset.Now,
                    GameLogLevel.Warn,
                    GameLogSource.StandardError,
                    "live-line"));

                Assert.Single(received);
                Assert.Equal("live-line", received[0]);
            }
        }
        finally
        {
            session.Kill();
            await session.FinalizedTask;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class ScriptedLauncher(string root, string command) : IGameLauncher
    {
        public LaunchedGame Start(LaunchContext context, Action<GameLogEntry>? onLogLine = null)
        {
            var logPath = Path.Combine(root, $"proc-{Guid.NewGuid():N}.log");
            var startInfo = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(command);

            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            var writer = new StreamWriter(logPath, append: false) { AutoFlush = true };
            var sync = new object();
            var openStreams = 2;
            var outputTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            void Handle(string? line, GameLogSource source)
            {
                GameLogEntry? entry = null;
                lock (sync)
                {
                    if (line is null)
                    {
                        if (--openStreams <= 0)
                        {
                            writer.Dispose();
                            outputTcs.TrySetResult();
                        }

                        return;
                    }

                    writer.WriteLine(line);
                    entry = new GameLogEntry(DateTimeOffset.Now, GameLogParser.DetectLevel(line, source), source, line);
                }

                if (entry is not null)
                {
                    onLogLine?.Invoke(entry);
                }
            }

            process.OutputDataReceived += (_, e) => Handle(e.Data, GameLogSource.StandardOutput);
            process.ErrorDataReceived += (_, e) => Handle(e.Data, GameLogSource.StandardError);
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            return new LaunchedGame(process, logPath, outputTcs.Task);
        }
    }
}
