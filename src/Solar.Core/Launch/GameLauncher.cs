using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Solar.Core.Paths;

namespace Solar.Core.Launch;

/// <summary>一次启动的结果：游戏进程、日志文件以及标准输出/错误流刷写完成信号。</summary>
public sealed record LaunchedGame(Process Process, string LogPath, Task OutputCompleted)
{
    public LaunchedGame(Process process, string logPath)
        : this(process, logPath, Task.CompletedTask)
    {
    }
}

public interface IGameLauncher
{
    /// <summary>启动游戏进程。调用方负责等待窗口出现与退出。</summary>
    LaunchedGame Start(LaunchContext context, Action<GameLogEntry>? onLogLine = null);
}

public sealed class GameLauncher(AppPaths paths, ILogger<GameLauncher> logger) : IGameLauncher
{
    public LaunchedGame Start(LaunchContext context, Action<GameLogEntry>? onLogLine = null)
    {
        var builder = new ArgumentBuilder();
        var jvmArguments = builder.BuildJvmArguments(context);
        var gameArguments = builder.BuildGameArguments(context);

        Directory.CreateDirectory(context.GameDirectory);
        Directory.CreateDirectory(context.NativesDirectory);

        var startInfo = new ProcessStartInfo(context.JavaPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = context.GameDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,

            // 启动参数里给游戏固定了 UTF-8 输出（stdout.encoding），
            // 这里必须按同一种编码解码，否则中文日志会变成乱码
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };

        foreach (var argument in jvmArguments.Concat(gameArguments))
        {
            startInfo.ArgumentList.Add(argument);
        }

        Directory.CreateDirectory(paths.Logs);
        var logPath = Path.Combine(paths.Logs, $"game-{context.Game.Id}-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}.log");
        logger.LogInformation("启动游戏，日志: {LogPath}", logPath);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var outputCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 游戏输出可能很多，必须异步写盘，否则管道写满会让进程卡住。
        // stdout 与 stderr 并发回调，需要加锁串行写入，并在两条流都收到 EOF (e.Data == null) 后才关闭日志流，
        // 避免 process.Exited 早于最后几行崩溃输出到达而截断日志。
        var logWriter = new StreamWriter(logPath, append: false) { AutoFlush = true };
        var logLock = new object();
        var openStreams = 2;
        var disposed = false;

        void HandleOutput(string? line, GameLogSource source)
        {
            GameLogEntry? entry = null;

            lock (logLock)
            {
                if (disposed)
                {
                    return;
                }

                if (line is null)
                {
                    if (--openStreams <= 0)
                    {
                        disposed = true;
                        try
                        {
                            logWriter.Flush();
                            logWriter.Dispose();
                        }
                        catch
                        {
                        }
                        finally
                        {
                            outputCompleted.TrySetResult();
                        }
                    }

                    return;
                }

                var safeLine = !string.IsNullOrWhiteSpace(context.AccessToken)
                               && context.AccessToken.Length >= 16
                               && line.Contains(context.AccessToken, StringComparison.Ordinal)
                    ? line.Replace(context.AccessToken, "[REDACTED]", StringComparison.Ordinal)
                    : line;

                try
                {
                    logWriter.WriteLine(safeLine);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (IOException)
                {
                }

                entry = new GameLogEntry(
                    DateTimeOffset.Now,
                    GameLogParser.DetectLevel(safeLine, source),
                    source,
                    safeLine);
            }

            if (entry is not null && onLogLine is not null)
            {
                try
                {
                    onLogLine(entry);
                }
                catch
                {
                }
            }
        }

        process.OutputDataReceived += (_, e) => HandleOutput(e.Data, GameLogSource.StandardOutput);
        process.ErrorDataReceived += (_, e) => HandleOutput(e.Data, GameLogSource.StandardError);

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("无法启动游戏进程。");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            lock (logLock)
            {
                if (!disposed)
                {
                    disposed = true;
                    logWriter.Dispose();
                }
            }

            outputCompleted.TrySetResult();
            process.Dispose();
            throw;
        }

        logger.LogInformation(
            "游戏进程已启动: pid={Pid}, java={Java}",
            process.Id,
            context.JavaPath);

        return new LaunchedGame(process, logPath, outputCompleted.Task);
    }
}
