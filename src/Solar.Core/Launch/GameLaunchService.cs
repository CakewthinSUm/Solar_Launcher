using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Solar.Core.Accounts;
using Solar.Core.Content;
using Solar.Core.Download;
using Solar.Core.Java;
using Solar.Core.Loaders;
using Solar.Core.Minecraft;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;

namespace Solar.Core.Launch;

/// <summary>启动流程的阶段，供 UI 显示进度文案。</summary>
public enum LaunchStage
{
    Authenticating,
    DetectingJava,
    InstallingLoader,
    ResolvingVersion,
    Downloading,
    Starting,

    /// <summary>进程已拉起，等游戏窗口真正出现才算启动成功。</summary>
    WaitingForWindow,
}

/// <summary>
/// 阶段变化。带进度类下载的阶段（如安装加载器）会在 <see cref="Ratio"/> 里给出 0~1 的比例，
/// 其余阶段为 0——0 表示这一步没有可细分的进度，UI 应显示不确定状态而不是 0%。
/// </summary>
public sealed record LaunchStageChanged(LaunchStage Stage, string Message, double Ratio = 0);

/// <summary>启动选项：控制是否阻塞等待游戏窗口以及等待超时。</summary>
public sealed record LaunchOptions(
    bool WaitForWindow = true,
    TimeSpan? WindowTimeout = null);

/// <summary>启动预检（Dry-Run）结果，不含任何真实访问令牌。</summary>
public sealed record LaunchDryRunResult
{
    public required string VersionId { get; init; }
    public required string VersionName { get; init; }
    public required string MinecraftVersion { get; init; }
    public required string LoaderDisplay { get; init; }
    public required string GameDirectory { get; init; }
    public required string NativesDirectory { get; init; }
    public required string AssetsDirectory { get; init; }
    public required int MaxMemoryMb { get; init; }
    public string? SelectedJavaPath { get; init; }
    public string? SelectedJavaVersion { get; init; }
    public int? SelectedJavaMajor { get; init; }
    public string? RequiredJavaDescription { get; init; }
    public bool JavaSatisfiesRequirement { get; init; }
    public bool HasActiveAccount { get; init; }
    public string? ActiveAccountName { get; init; }
    public bool VersionJsonExists { get; init; }
    public bool ClientJarExists { get; init; }
    public IReadOnlyList<string> JvmArguments { get; init; } = [];
    public IReadOnlyList<string> GameArguments { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
    public bool CanLaunch => Errors.Count == 0;
}

public interface IGameLaunchService
{
    /// <summary>完整流程：解析版本 → 选 Java → 补齐文件 → 启动并托管进程。</summary>
    Task<GameProcessSession> LaunchSessionAsync(
        GameVersion instance,
        IProgress<DownloadProgress>? downloadProgress = null,
        IProgress<LaunchStageChanged>? stageProgress = null,
        CancellationToken ct = default);

    /// <summary>带启动选项的完整流程：支持非阻塞启动或自定义等待窗口超时。</summary>
    Task<GameProcessSession> LaunchSessionAsync(
        GameVersion instance,
        LaunchOptions? options,
        IProgress<DownloadProgress>? downloadProgress = null,
        IProgress<LaunchStageChanged>? stageProgress = null,
        CancellationToken ct = default) =>
        LaunchSessionAsync(instance, downloadProgress, stageProgress, ct);

    /// <summary>完整流程：解析版本 → 选 Java → 补齐文件 → 启动进程。</summary>
    Task<Process> LaunchAsync(
        GameVersion instance,
        IProgress<DownloadProgress>? downloadProgress = null,
        IProgress<LaunchStageChanged>? stageProgress = null,
        CancellationToken ct = default);

    /// <summary>只补齐文件，不启动（用于"预下载"）。</summary>
    Task PrepareAsync(
        GameVersion instance,
        IProgress<DownloadProgress>? downloadProgress = null,
        IProgress<LaunchStageChanged>? stageProgress = null,
        CancellationToken ct = default);

    /// <summary>仅做启动预检与脱敏命令行构建，不下载文件、不拉起进程。</summary>
    Task<LaunchDryRunResult> DryRunAsync(
        GameVersion instance,
        CancellationToken ct = default);
}

public sealed class GameLaunchService(
    MinecraftPaths paths,
    ISettingsService settings,
    IVersionResolver resolver,
    IJavaDetector javaDetector,
    IGameDownloader downloader,
    IGameProcessManager processManager,
    LaunchContextFactory contextFactory,
    IAccountStore accountStore,
    IMicrosoftAuthService authService,
    ILoaderInstaller loaderInstaller,
    IVersionRepository versionRepository,
    ILogger<GameLaunchService> logger,
    IJavaDownloadService? javaDownloader = null,
    IModProfileService? modProfiles = null,
    IKeybindVaultService? keybindVault = null) : IGameLaunchService
{
    /// <summary>
    /// 等窗口的上限。大型整合包初始化几十秒很常见，给足余量；
    /// 超过这个时间基本可以判定卡死，继续等只会让用户以为没反应。
    /// </summary>
    private static readonly TimeSpan GameWindowTimeout = TimeSpan.FromMinutes(5);

    public async Task<Process> LaunchAsync(
        GameVersion instance,
        IProgress<DownloadProgress>? downloadProgress = null,
        IProgress<LaunchStageChanged>? stageProgress = null,
        CancellationToken ct = default)
    {
        var session = await LaunchSessionAsync(instance, downloadProgress, stageProgress, ct)
            .ConfigureAwait(false);
        return session.Process;
    }

    public Task<GameProcessSession> LaunchSessionAsync(
        GameVersion instance,
        IProgress<DownloadProgress>? downloadProgress = null,
        IProgress<LaunchStageChanged>? stageProgress = null,
        CancellationToken ct = default) =>
        LaunchSessionAsync(instance, options: null, downloadProgress, stageProgress, ct);

    public async Task<GameProcessSession> LaunchSessionAsync(
        GameVersion instance,
        LaunchOptions? options,
        IProgress<DownloadProgress>? downloadProgress = null,
        IProgress<LaunchStageChanged>? stageProgress = null,
        CancellationToken ct = default)
    {
        var effectiveOptions = options ?? new LaunchOptions();

        // 预检与 PCL 一致：路径里的特殊字符会让参数解析出错，必须在启动前拦住
        Precheck(instance);

        stageProgress?.Report(new LaunchStageChanged(LaunchStage.Authenticating, "正在验证账户…"));
        var account = await AcquireAccountAsync(ct).ConfigureAwait(false);

        var (version, java) = await PrepareCoreAsync(instance, downloadProgress, stageProgress, ct)
            .ConfigureAwait(false);

        var gameDirectory = paths.ResolveGameDirectory(instance.Id, instance.VersionIsolation);
        if (modProfiles is not null && !string.IsNullOrWhiteSpace(instance.DefaultModProfileId))
        {
            var profileConfig = modProfiles.Load(gameDirectory);
            var exists = profileConfig.Profiles.Any(p =>
                string.Equals(p.Id, instance.DefaultModProfileId, StringComparison.OrdinalIgnoreCase));
            if (exists && !string.Equals(profileConfig.ActiveProfileId, instance.DefaultModProfileId, StringComparison.OrdinalIgnoreCase))
            {
                stageProgress?.Report(new LaunchStageChanged(LaunchStage.Starting, "正在切换 Mod 集…"));
                modProfiles.SwitchProfile(gameDirectory, instance.DefaultModProfileId);
            }
        }

        stageProgress?.Report(new LaunchStageChanged(LaunchStage.Starting, "正在启动游戏…"));

        var logConfig = GetLogConfigPath(version);
        var context = contextFactory.Create(
            instance, version, java.Path, account, logConfig, java.MajorVersion);

        // 首次启动预处理 options.txt（语言 + 无障碍引导），规则与 PCL 一致
        EnsureFirstRunOptions(instance, context.GameDirectory, settings.Current.GameLanguage);
        keybindVault?.SyncBeforeLaunch(context.GameDirectory);

        var session = processManager.StartSession(context);
        if (keybindVault is not null)
        {
            var capturedDir = context.GameDirectory;
            _ = session.FinalizedTask.ContinueWith(
                _ => keybindVault.CaptureFromOptions(capturedDir),
                TaskScheduler.Default);
        }

        if (!effectiveOptions.WaitForWindow)
        {
            // 非阻塞模式：后台继续观察窗口并更新会话状态，调用方立刻拿到 session_id / pid
            _ = MonitorDetachedStartupAsync(instance, session, effectiveOptions.WindowTimeout);
            return session;
        }

        try
        {
            // 进程起来不等于启动成功：Java 参数错误、缺库、加载器崩溃都会让进程很快退出。
            // 等到窗口真的出现再报成功，失败时把日志尾部带出来，用户不用自己翻日志。
            stageProgress?.Report(new LaunchStageChanged(LaunchStage.WaitingForWindow, "正在等待游戏窗口…"));
            await WaitForGameWindowAsync(session, stageProgress, effectiveOptions.WindowTimeout, ct)
                .ConfigureAwait(false);

            processManager.MarkRunning(session);
            instance.LastPlayedAt = DateTimeOffset.Now;
            await versionRepository.SaveSettingsAsync(instance, ct).ConfigureAwait(false);
            logger.LogInformation("版本 {Version} 已启动，pid={Pid}", instance.Name, session.ProcessId);

            return session;
        }
        catch (OperationCanceledException)
        {
            session.Kill();
            await Task.WhenAny(session.FinalizedTask, Task.Delay(3000)).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            var summary = (ex as LaunchException)?.Summary ?? ex.Message;
            var details = (ex as LaunchException)?.Details;
            var analysis = await processManager.FailStartupAsync(session, summary).ConfigureAwait(false);
            throw new GameLaunchException(summary, details, analysis, session.LogPath, ex);
        }
    }

    private async Task MonitorDetachedStartupAsync(
        GameVersion instance,
        GameProcessSession session,
        TimeSpan? timeout)
    {
        try
        {
            await WaitForGameWindowAsync(session, stageProgress: null, timeout, CancellationToken.None)
                .ConfigureAwait(false);
            processManager.MarkRunning(session);
            instance.LastPlayedAt = DateTimeOffset.Now;
            await versionRepository.SaveSettingsAsync(instance, CancellationToken.None).ConfigureAwait(false);
            logger.LogInformation("版本 {Version} 已启动（异步观察），pid={Pid}", instance.Name, session.ProcessId);
        }
        catch (Exception ex)
        {
            var summary = (ex as LaunchException)?.Summary ?? ex.Message;
            logger.LogWarning(ex, "版本 {Version} 后台启动观察失败: {Summary}", instance.Name, summary);
            try
            {
                await processManager.FailStartupAsync(session, summary).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public async Task<LaunchDryRunResult> DryRunAsync(GameVersion instance, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var errors = new List<string>();

        var gameDirectory = paths.ResolveGameDirectory(instance.Id, instance.VersionIsolation);
        var versionDirectory = paths.GetVersionDirectory(instance.Id);
        var nativesDirectory = paths.GetNativesDirectory(instance.Id);
        var assetsDirectory = paths.Assets;

        if (string.IsNullOrWhiteSpace(instance.MinecraftVersion))
        {
            errors.Add($"版本「{instance.Name}」没有设置 Minecraft 版本。");
        }

        foreach (var path in new[] { gameDirectory, versionDirectory })
        {
            if (path.Contains('!') || path.Contains(';'))
            {
                errors.Add($"游戏路径中不能包含 ! 或 ;（{path}）。");
            }
        }

        var activeAccountId = accountStore.ActiveAccountId;
        var activeAccount = string.IsNullOrWhiteSpace(activeAccountId)
            ? null
            : await accountStore.GetAsync(activeAccountId, ct).ConfigureAwait(false);
        if (activeAccount is null)
        {
            warnings.Add("当前未登录账户，正式启动前需先在「账户」页登录微软账户。");
        }

        var locator = new GameFileLocator(paths);
        var versionJsonExists = locator.FindVersionJson(instance.Id) is not null;
        var clientJarExists = locator.FindVersionJar(instance.Id) is not null
                              || locator.FindVersionJar(instance.MinecraftVersion) is not null;
        if (!versionJsonExists)
        {
            warnings.Add($"未找到本地版本 JSON（versions/{instance.Id}/{instance.Id}.json），首次启动会尝试从清单补全。");
        }

        if (!clientJarExists)
        {
            warnings.Add("未找到本地客户端 jar，启动或修复文件时会自动下载。");
        }

        ResolvedVersion? resolved = null;
        try
        {
            resolved = await resolver.ResolveAsync(instance.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add($"解析版本元数据失败：{ex.Message}");
        }

        JavaRequirement? requirement = resolved is not null ? JavaRequirements.For(instance, resolved) : null;
        JavaRuntime? selectedJava = null;
        var javaSatisfies = false;

        try
        {
            var explicitPath = string.Equals(instance.JavaPath, JavaSelectionValues.Auto, StringComparison.OrdinalIgnoreCase)
                ? null
                : !string.IsNullOrWhiteSpace(instance.JavaPath)
                    ? instance.JavaPath
                    : settings.Current.JavaPath;

            if (!string.IsNullOrWhiteSpace(explicitPath) && (File.Exists(explicitPath) || Directory.Exists(explicitPath)))
            {
                selectedJava = await ProbeExplicitJavaAsync(explicitPath, requirement?.MinMajor, ct).ConfigureAwait(false);
            }
            else
            {
                var runtimes = await javaDetector.DetectAsync(ct).ConfigureAwait(false);
                selectedJava = requirement is not null && runtimes.Count > 0
                    ? javaDetector.Select(runtimes, requirement) ?? runtimes[0]
                    : runtimes.FirstOrDefault();
            }

            if (selectedJava is null)
            {
                if (settings.Current.AutoDownloadJava)
                {
                    warnings.Add($"本机未检测到满足 {requirement?.Describe() ?? "要求"} 的 Java，但已开启自动下载，启动时会自动补齐。");
                }
                else
                {
                    errors.Add($"本机未检测到可用 Java（需要 {requirement?.Describe() ?? "Java"}），且未开启自动下载。");
                }
            }
            else if (requirement is not null)
            {
                javaSatisfies = requirement.IsSatisfiedBy(selectedJava);
                if (!javaSatisfies)
                {
                    warnings.Add($"当前选中的 {selectedJava} 不满足版本要求（{requirement.Describe()}），可能导致启动崩溃。");
                }
            }
            else
            {
                javaSatisfies = true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"探测 Java 时出现异常：{ex.Message}");
        }

        IReadOnlyList<string> jvmArgs = [];
        IReadOnlyList<string> gameArgs = [];
        var maxMemoryMb = instance.MaxMemoryMb ?? settings.Current.MaxMemoryMb;

        if (resolved is not null)
        {
            try
            {
                var dummyAccount = new AccountSession(
                    activeAccount?.Username ?? "Player",
                    activeAccount?.Uuid ?? "00000000000000000000000000000000",
                    "[REDACTED]",
                    activeAccount?.Xuid ?? "",
                    "msa");
                var logConfig = GetLogConfigPath(resolved);
                var ctx = contextFactory.Create(
                    instance,
                    resolved,
                    selectedJava?.Path ?? "java",
                    dummyAccount,
                    logConfig,
                    selectedJava?.MajorVersion ?? requirement?.MinMajor ?? 21);
                maxMemoryMb = ctx.MaxMemoryMb;
                var builder = new ArgumentBuilder();
                jvmArgs = builder.BuildJvmArguments(ctx).Select(a => CrashDataRedactor.Redact(a)).ToList();
                gameArgs = builder.BuildGameArguments(ctx).Select(a => CrashDataRedactor.Redact(a)).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"构建启动参数失败：{ex.Message}");
            }
        }

        return new LaunchDryRunResult
        {
            VersionId = instance.Id,
            VersionName = instance.Name,
            MinecraftVersion = instance.MinecraftVersion,
            LoaderDisplay = instance.DisplayLoader,
            GameDirectory = gameDirectory,
            NativesDirectory = nativesDirectory,
            AssetsDirectory = assetsDirectory,
            MaxMemoryMb = maxMemoryMb,
            SelectedJavaPath = selectedJava?.Path,
            SelectedJavaVersion = selectedJava?.Version,
            SelectedJavaMajor = selectedJava?.MajorVersion,
            RequiredJavaDescription = requirement?.Describe(),
            JavaSatisfiesRequirement = javaSatisfies,
            HasActiveAccount = activeAccount is not null,
            ActiveAccountName = activeAccount?.Username,
            VersionJsonExists = versionJsonExists,
            ClientJarExists = clientJarExists,
            JvmArguments = jvmArgs,
            GameArguments = gameArgs,
            Warnings = warnings,
            Errors = errors,
        };
    }

    /// <summary>
    /// 首次启动时预处理 options.txt，对齐 PCL 的 <c>McLaunchPrerun</c>：
    /// <list type="bullet">
    /// <item>游戏把 options.txt 放在 <c>config/yosbr/</c> 时（Yosbr 模组）改那份；</item>
    /// <item>只在还没有语言设置、或游戏目录还没有 <c>saves</c> 时改写语言，
    /// 避免覆盖整合包自带 options.txt 里的选择；</item>
    /// <item>1.1–1.10 只认大写结尾的 <c>zh_CN</c> / <c>zh_TW</c>，小写会被游戏当成英文。</item>
    /// </list>
    /// 另外，新建 options.txt 时顺手关掉无障碍引导——否则每个新版本第一次启动
    /// 都会停在「Welcome to Minecraft!」那个界面上。
    /// </summary>
    internal static void EnsureFirstRunOptions(
        GameVersion instance,
        string gameDirectory,
        GameLanguage language)
    {
        var optionsPath = Path.Combine(gameDirectory, "options.txt");
        var createdNew = !File.Exists(optionsPath);

        if (createdNew)
        {
            var yosbrPath = Path.Combine(gameDirectory, "config", "yosbr", "options.txt");
            if (File.Exists(yosbrPath))
            {
                optionsPath = yosbrPath;
                createdNew = false;
            }
        }

        var mc = JavaRequirements.ParseMinecraftVersion(instance.MinecraftVersion);
        if (mc is { Major: 1, Minor: 0 })
        {
            // 1.0 及以前没有语言选项
            return;
        }

        try
        {
            var current = OptionsIni.Read(optionsPath, "lang") ?? "none";
            var hasSaves = Directory.Exists(Path.Combine(gameDirectory, "saves"));

            // 玩家已经在这里玩过（有存档）就尊重他改过的语言
            var required = current == "none" || !hasSaves
                ? LanguageCode(language)
                : current.ToLowerInvariant();

            // 1.1–1.10 必须大写结尾
            if (mc is { Major: 1, Minor: <= 10 } && required.Length >= 2)
            {
                required = required[..^2] + required[^2..].ToUpperInvariant();
            }

            if (!string.Equals(current, required, StringComparison.Ordinal))
            {
                // 与 PCL 一致：先写一个占位值再写目标值，避免游戏读到的还是旧缓存
                OptionsIni.Write(optionsPath, "lang", "-");
                OptionsIni.Write(optionsPath, "lang", required);
            }

            if (createdNew && OptionsIni.Read(optionsPath, "onboardAccessibility") is null)
            {
                OptionsIni.Write(optionsPath, "onboardAccessibility", "false");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 写不了就退回游戏自己的首次引导，不影响启动
        }
    }

    private static string LanguageCode(GameLanguage language) => language switch
    {
        GameLanguage.ChineseTraditional => "zh_tw",
        GameLanguage.English => "en_us",
        _ => "zh_cn",
    };

    /// <summary>
    /// 启动前预检，对齐 PCL 的 <c>McLaunchPrecheck</c>：
    /// 路径里的 <c>!</c> 和 <c>;</c> 会在命令行解析时被吞掉，必须提前拦住。
    /// </summary>
    private void Precheck(GameVersion instance)
    {
        if (string.IsNullOrWhiteSpace(instance.MinecraftVersion))
        {
            throw new InvalidOperationException($"版本「{instance.Name}」没有设置 Minecraft 版本。");
        }

        var gameDirectory = paths.ResolveGameDirectory(instance.Id, instance.VersionIsolation);
        var versionDirectory = paths.GetVersionDirectory(instance.Id);

        foreach (var path in new[] { gameDirectory, versionDirectory })
        {
            if (path.Contains('!') || path.Contains(';'))
            {
                throw new InvalidOperationException(
                    $"游戏路径中不能包含 ! 或 ;（{path}）。请把游戏目录移到别的路径后重试。");
            }
        }
    }

    /// <summary>
    /// 等游戏窗口出现。判定顺序参照 PCL 的 Watcher：
    /// 日志里的崩溃关键字优先，其次是进程退出、窗口出现、日志里程碑。
    /// </summary>
    private async Task WaitForGameWindowAsync(
        GameProcessSession session,
        IProgress<LaunchStageChanged>? stageProgress,
        TimeSpan? timeout,
        CancellationToken ct)
    {
        var process = session.Process;
        var monitor = new GameLogMonitor(session.LogPath);
        var effectiveTimeout = timeout is { } custom && custom > TimeSpan.Zero ? custom : GameWindowTimeout;
        var deadline = DateTimeOffset.UtcNow + effectiveTimeout;
        var loaderWindowLogged = false;
        var lastReportedMilestone = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            monitor.Poll();

            if (monitor.CrashDetected)
            {
                var details = string.IsNullOrWhiteSpace(monitor.Tail)
                    ? monitor.CrashLine
                    : string.IsNullOrWhiteSpace(monitor.CrashLine)
                        ? monitor.Tail
                        : $"{monitor.CrashLine}\n{monitor.Tail}";
                throw new LaunchException("游戏启动时发生崩溃", details, session.LogPath);
            }

            if (monitor.Ended)
            {
                throw new LaunchException("游戏在加载完成前意外退出", monitor.Tail, session.LogPath);
            }

            if (monitor.Milestones > lastReportedMilestone)
            {
                lastReportedMilestone = monitor.Milestones;
                var milestoneMessage = lastReportedMilestone switch
                {
                    1 => "游戏进程已启动，正在初始化…",
                    2 => "正在加载玩家配置…",
                    3 => "正在初始化渲染引擎 (LWJGL)…",
                    4 => "正在初始化音频引擎…",
                    >= 5 => "正在加载游戏材质…",
                    _ => "正在等待游戏窗口…",
                };
                stageProgress?.Report(new LaunchStageChanged(LaunchStage.WaitingForWindow, milestoneMessage));
            }

            bool exited;
            try
            {
                exited = process.HasExited;
            }
            catch (InvalidOperationException)
            {
                // 刚好在这一刻退出，与下面的 HasExited 同理
                throw GameExited(session);
            }

            if (exited)
            {
                throw GameExited(session);
            }

            switch (GameWindowFinder.Probe(session.ProcessId, out var title))
            {
                case GameWindowFinder.WindowKind.Game:
                    logger.LogInformation("游戏窗口已出现: {Title}", title);
                    return;

                case GameWindowFinder.WindowKind.Loader when !loaderWindowLogged:
                    // 加载器窗口不是游戏本体，继续等；只记一次日志
                    loaderWindowLogged = true;
                    logger.LogInformation("模组加载器窗口已出现，继续等待游戏窗口: {Title}", title);
                    stageProgress?.Report(new LaunchStageChanged(
                        LaunchStage.WaitingForWindow,
                        $"模组加载器已启动 ({title})，正在等待游戏窗口…"));
                    break;

                case GameWindowFinder.WindowKind.JavaError:
                    // Java 自己弹了报错框（例如版本要求的 JVM 参数当前 Java 不支持），
                    // 这不是游戏窗口，继续等只会白等
                    throw new LaunchException(
                        $"Java 启动失败：{title}",
                        ReadLogTail(session.LogPath, 10),
                        session.LogPath);
            }

            // 反作弊或安全软件可能挡住窗口枚举；日志已经走到"材质已加载"就说明游戏起来了
            if (monitor.Milestones >= 5)
            {
                logger.LogInformation("日志显示游戏已加载完成，按启动成功处理（未枚举到窗口）");
                return;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new LaunchException(
                    $"等待游戏窗口超时（{effectiveTimeout.TotalSeconds:0} 秒）",
                    monitor.Tail,
                    session.LogPath);
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private static LaunchException GameExited(GameProcessSession session)
    {
        var code = -1;
        try
        {
            if (session.Process.HasExited)
            {
                code = session.Process.ExitCode;
            }
        }
        catch (InvalidOperationException)
        {
        }

        var tail = ReadLogTail(session.LogPath, 10);

        return new LaunchException(
            $"游戏进程已退出（退出码 {code}）",
            tail,
            session.LogPath);
    }

    /// <summary>读游戏日志的最后几行；日志正被写入，必须允许共享读取。</summary>
    private static string ReadLogTail(string path, int lines)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var all = reader.ReadToEnd()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimEnd('\r'))
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .ToArray();

            return string.Join('\n', all.TakeLast(lines));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>启动前取一份新的账户凭据；令牌有时效，不能缓存。</summary>
    private async Task<AccountSession> AcquireAccountAsync(CancellationToken ct)
    {
        var accountId = accountStore.ActiveAccountId;
        if (string.IsNullOrEmpty(accountId))
        {
            throw new AccountException(
                AccountErrorKind.NotSignedIn,
                "还没有登录微软账户，请先到「账户」页登录。");
        }

        return await authService.AcquireSessionAsync(accountId, ct).ConfigureAwait(false);
    }

    /// <summary>只补齐文件，不要求登录（未登录也能预下载）。</summary>
    public async Task PrepareAsync(
        GameVersion instance,
        IProgress<DownloadProgress>? downloadProgress = null,
        IProgress<LaunchStageChanged>? stageProgress = null,
        CancellationToken ct = default)
    {
        await PrepareCoreAsync(instance, downloadProgress, stageProgress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 首次启动模组版本时按需安装加载器。
    /// 放在启动流程里而不是创建版本时，是因为安装要下载几百 MB，
    /// 建版本时同步等待体验很差。
    /// </summary>
    private async Task EnsureLoaderAsync(
        GameVersion instance,
        JavaRuntime java,
        IProgress<LaunchStageChanged>? stageProgress,
        CancellationToken ct)
    {
        if (instance.Loader == ModLoader.Vanilla || instance.LoaderInstalled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(instance.LoaderVersion))
        {
            throw new InvalidOperationException(
                $"版本「{instance.Name}」的 {instance.Loader} 版本未设置，无法安装加载器。");
        }

        stageProgress?.Report(new LaunchStageChanged(
            LaunchStage.InstallingLoader,
            $"正在安装 {instance.Loader} {instance.LoaderVersion}…"));

        var installer = loaderInstaller;
        var progress = stageProgress is null
            ? null
            : new Progress<LoaderInstallProgress>(p =>
                stageProgress.Report(new LaunchStageChanged(
                    LaunchStage.InstallingLoader,
                    p.Total > 0 ? $"{p.Stage} ({p.Current}/{p.Total})" : p.Stage,
                    // 只有安装步骤（processors）会给真实计数；其余子阶段是 (0, 1)，按比例算出来是 0，
                    // 让 UI 显示不确定进度即可
                    p.Ratio > 0 ? p.Ratio : p.Total > 0 ? (double)p.Current / p.Total : 0)));

        // 加载器直接装进该版本的文件夹：版本文件夹名就是版本 id，装完不需要再改路径
        var versionId = await installer.InstallAsync(
            instance.Loader,
            instance.MinecraftVersion,
            instance.LoaderVersion,
            java.Path,
            progress,
            ct,
            targetVersionId: instance.Id).ConfigureAwait(false);

        instance.LoaderInstalled = true;
        await versionRepository.SaveSettingsAsync(instance, ct).ConfigureAwait(false);

        logger.LogInformation("加载器安装完成: {VersionId}", versionId);
    }

    private async Task<(ResolvedVersion Version, JavaRuntime Java)> PrepareCoreAsync(
        GameVersion instance,
        IProgress<DownloadProgress>? downloadProgress,
        IProgress<LaunchStageChanged>? stageProgress,
        CancellationToken ct)
    {
        stageProgress?.Report(new LaunchStageChanged(LaunchStage.DetectingJava, "正在选择 Java…"));

        // 加载器安装需要 Java，所以先确定 Java；此时版本可能还不存在
        var java = await SelectJavaAsync(
            instance,
            requirement: null,
            stageProgress,
            LaunchStage.DetectingJava,
            ct).ConfigureAwait(false);

        await EnsureLoaderAsync(instance, java, stageProgress, ct).ConfigureAwait(false);

        stageProgress?.Report(new LaunchStageChanged(LaunchStage.ResolvingVersion, "正在解析版本…"));
        var version = await resolver.ResolveAsync(instance.Id, ct).ConfigureAwait(false);

        // 版本解析出来后才能知道它要求的 Java 范围（含模组加载器与 OptiFine 的约束）
        var requirement = JavaRequirements.For(instance, version);
        java = await SelectJavaAsync(
            instance,
            requirement,
            stageProgress,
            LaunchStage.ResolvingVersion,
            ct).ConfigureAwait(false);

        stageProgress?.Report(new LaunchStageChanged(LaunchStage.Downloading, "正在检查并补齐文件…"));
        await downloader.DownloadAsync(instance, version, downloadProgress, ct).ConfigureAwait(false);

        return (version, java);
    }

    /// <param name="requirement">
    /// 版本要求的 Java 范围；为 null 时（版本尚未解析）先取最新的 Java 用于安装加载器。
    /// </param>
    private async Task<JavaRuntime> SelectJavaAsync(
        GameVersion instance,
        JavaRequirement? requirement,
        IProgress<LaunchStageChanged>? stageProgress,
        LaunchStage currentStage,
        CancellationToken ct)
    {
        // 版本级覆盖优先，其次全局设置；若版本指定了 JavaSelectionValues.Auto，则强制忽略全局固定 Java
        var explicitPath = string.Equals(instance.JavaPath, JavaSelectionValues.Auto, StringComparison.OrdinalIgnoreCase)
            ? null
            : !string.IsNullOrWhiteSpace(instance.JavaPath)
                ? instance.JavaPath
                : settings.Current.JavaPath;

        if (!string.IsNullOrWhiteSpace(explicitPath) && (File.Exists(explicitPath) || Directory.Exists(explicitPath)))
        {
            var explicitJava = await ProbeExplicitJavaAsync(explicitPath, requirement?.MinMajor, ct)
                .ConfigureAwait(false);

            // 用户指定的 Java 优先，但不合适时要提醒——这类问题最后都会以难懂的崩溃出现
            if (requirement is not null && !requirement.IsSatisfiedBy(explicitJava))
            {
                logger.LogWarning(
                    "指定的 Java {Java} 不满足要求（{Requirement}），仍按用户设置使用",
                    explicitJava,
                    requirement.Describe());
            }

            return explicitJava;
        }

        var runtimes = await javaDetector.DetectAsync(ct).ConfigureAwait(false);

        if (runtimes.Count > 0 && requirement is null)
        {
            // 版本未解析时用最新的 Java：安装器的 processor 都是现代工具，版本越新越稳
            return runtimes[0];
        }

        var selected = requirement is not null && runtimes.Count > 0
            ? javaDetector.Select(runtimes, requirement)
            : null;

        if (selected is not null)
        {
            logger.LogInformation("需要 {Requirement}，选用 {Selected}", requirement!.Describe(), selected);
            return selected;
        }

        // 未找到合适的 Java：如启用了自动下载，则从 Mojang 运行时清单自动补齐
        if (settings.Current.AutoDownloadJava && javaDownloader is not null)
        {
            var downloadReq = requirement ?? new JavaRequirement(21);
            logger.LogInformation("本机缺少 {Requirement}，开始自动下载官方 Java 运行时", downloadReq.Describe());

            var downloadProgress = new Progress<JavaDownloadProgress>(p =>
            {
                var countText = p.TotalFiles > 0 ? $"（{p.CompletedFiles}/{p.TotalFiles}）" : "";
                stageProgress?.Report(new LaunchStageChanged(
                    currentStage,
                    $"正在自动下载 {downloadReq.Describe()}{countText}…",
                    p.Ratio));
            });

            var downloaded = await javaDownloader
                .DownloadForRequirementAsync(downloadReq, downloadProgress, ct)
                .ConfigureAwait(false);
            logger.LogInformation("自动下载 Java 完成: {Java}", downloaded);
            return downloaded;
        }

        if (runtimes.Count == 0)
        {
            throw new InvalidOperationException(
                "没有找到可用的 Java。请先安装 Java，或在设置中开启自动下载 / 手动指定 java.exe 路径。");
        }

        throw new InvalidOperationException(
            $"该版本需要 {requirement!.Describe()}，但只检测到 {string.Join("、", runtimes)}。"
            + "请安装对应版本的 Java，或在设置里开启自动下载 / 指定 java.exe 路径。");
    }

    private async Task<JavaRuntime> ProbeExplicitJavaAsync(
        string javaPath,
        int? requiredMajor,
        CancellationToken ct)
    {
        var probed = await javaDetector.ProbeAsync(javaPath, ct).ConfigureAwait(false);
        if (probed is not null)
        {
            return probed;
        }

        // 探测不到（例如损坏或参数异常）也照用，只是不知道版本号
        logger.LogWarning("无法探测指定 Java 的版本，直接使用: {Path}", javaPath);
        return new JavaRuntime(javaPath, "unknown", requiredMajor ?? 8);
    }

    /// <summary>log4j 配置文件路径；版本没有该字段时返回 null。</summary>
    public string? GetLogConfigPath(ResolvedVersion version)
    {
        if (version.Detail.Logging?.Client?.File is not { } file)
        {
            return null;
        }

        var name = file.Id ?? file.Path ?? "client-log4j.xml";
        return Path.Combine(paths.Assets, "log_configs", name);
    }
}
