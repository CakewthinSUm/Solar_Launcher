using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Solar.Core.Paths;
using Solar.Core.Settings;

namespace Solar.Core.Java;

/// <summary>单版本设置中的特殊 Java 选择标识。</summary>
public static class JavaSelectionValues
{
    /// <summary>覆盖全局固定 Java，强制按当前版本要求自动匹配 Java。</summary>
    public const string Auto = "auto";
}

/// <summary>Java 运行时的来源。</summary>
public enum JavaSource
{
    /// <summary>系统扫描或环境变量/注册表自动发现。</summary>
    AutoDetected = 0,

    /// <summary>由启动器自动/手动下载并托管在应用数据目录中。</summary>
    Managed = 1,

    /// <summary>由用户手动浏览或导入并持久化保存。</summary>
    Manual = 2,
}

public sealed record JavaRuntime(
    string Path,
    string Version,
    int MajorVersion,
    bool Is64Bit = true,
    bool IsJdk = false,
    string? Vendor = null,
    JavaSource Source = JavaSource.AutoDetected)
{
    public string ArchitectureLabel => Is64Bit ? "64 位" : "32 位";

    public string KindLabel => IsJdk ? "JDK" : "JRE";

    public string DisplayName => string.IsNullOrWhiteSpace(Vendor)
        ? $"Java {MajorVersion} ({Version}) · {ArchitectureLabel}"
        : $"Java {MajorVersion} ({Version}) · {ArchitectureLabel} · {Vendor}";

    public override string ToString() => $"Java {MajorVersion} ({Version})";
}

public interface IJavaDetector
{
    /// <summary>探测本机可用的 Java（默认使用内存缓存），按架构与版本号从高到低返回。</summary>
    Task<IReadOnlyList<JavaRuntime>> DetectAsync(CancellationToken ct = default);

    /// <summary>探测本机可用的 Java，可指定是否强制重新全盘扫描。</summary>
    Task<IReadOnlyList<JavaRuntime>> DetectAsync(bool forceRefresh, CancellationToken ct = default);

    /// <summary>直接探测单个 java.exe（或 javaw.exe / JDK 根目录）的版本与架构信息。</summary>
    Task<JavaRuntime?> ProbeAsync(string javaPath, CancellationToken ct = default);

    /// <summary>清除探测结果缓存，下次调用 <see cref="DetectAsync(CancellationToken)"/> 时重新扫描。</summary>
    void InvalidateCache();

    /// <summary>
    /// 在要求范围内选择最合适的 Java：优先恰好是下限的版本，
    /// 其次范围内最低的更高版本；同大版本优先 64 位、最新小版本与 JDK。
    /// 没有满足要求的返回 null，由调用方给出可操作的提示或触发自动下载。
    /// </summary>
    JavaRuntime? Select(IReadOnlyList<JavaRuntime> runtimes, JavaRequirement requirement);
}

public sealed partial class JavaDetector(
    ILogger<JavaDetector> logger,
    MinecraftPaths paths,
    AppPaths? appPaths = null,
    ISettingsService? settings = null) : IJavaDetector
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly EnumerationOptions ScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        MaxRecursionDepth = 5,
    };

    private static readonly string[] ScoopJavaKeywords =
    [
        "java",
        "jdk",
        "temurin",
        "zulu",
        "corretto",
        "graalvm",
        "openjdk",
        "sapmachine",
        "liberica",
    ];

    private readonly SemaphoreSlim _cacheGate = new(1, 1);
    private IReadOnlyList<JavaRuntime>? _cache;
    private long _cacheGeneration;

    [GeneratedRegex(@"version ""(?<version>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex VersionPattern();

    public Task<IReadOnlyList<JavaRuntime>> DetectAsync(CancellationToken ct = default) =>
        DetectAsync(forceRefresh: false, ct);

    public async Task<IReadOnlyList<JavaRuntime>> DetectAsync(bool forceRefresh, CancellationToken ct = default)
    {
        if (!forceRefresh && Volatile.Read(ref _cache) is { } fastCache)
        {
            return fastCache;
        }

        await _cacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _cache is not null)
            {
                return _cache;
            }

            var generation = Volatile.Read(ref _cacheGeneration);
            var detected = await ScanAllAsync(ct).ConfigureAwait(false);

            if (Volatile.Read(ref _cacheGeneration) == generation)
            {
                _cache = detected;
            }

            return detected;
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    public void InvalidateCache()
    {
        Interlocked.Increment(ref _cacheGeneration);
        Volatile.Write(ref _cache, null);
    }

    public async Task<JavaRuntime?> ProbeAsync(string javaPath, CancellationToken ct = default)
    {
        var resolved = ResolveJavaExecutablePath(javaPath);
        if (resolved is null)
        {
            return null;
        }

        return await ProbeExecutableAsync(resolved, ct).ConfigureAwait(false);
    }

    public JavaRuntime? Select(IReadOnlyList<JavaRuntime> runtimes, JavaRequirement requirement)
    {
        var candidates = runtimes.Where(requirement.IsSatisfiedBy).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        // 在 64 位系统上优先 64 位 Java（32 位 JVM 无法分配大内存、不支持 ZGC 且无法加载 64 位 natives）
        if (Environment.Is64BitOperatingSystem)
        {
            var x64 = candidates.Where(r => r.Is64Bit).ToList();
            if (x64.Count > 0)
            {
                candidates = x64;
            }
        }

        // 恰好是下限最稳（模组生态通常只验证过这个版本）；
        // 其次范围内最低的更高版本，避免直接跳到最新的大版本。
        var targetMajor = candidates.Any(r => r.MajorVersion == requirement.MinMajor)
            ? requirement.MinMajor
            : candidates.Min(r => r.MajorVersion);

        return candidates
            .Where(r => r.MajorVersion == targetMajor)
            .OrderByDescending(r => r.Version, VersionStringComparer.Instance)
            .ThenByDescending(r => r.IsJdk)
            .First();
    }

    private async Task<IReadOnlyList<JavaRuntime>> ScanAllAsync(CancellationToken ct)
    {
        var candidates = CollectCandidates();

        var results = new ConcurrentBag<JavaRuntime>();
        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (candidate, token) =>
            {
                var runtime = await ProbeExecutableAsync(candidate, token).ConfigureAwait(false);
                if (runtime is not null)
                {
                    results.Add(runtime);
                }
            }).ConfigureAwait(false);

        return results
            .GroupBy(r => NormalizePathKey(r.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(r => r.Is64Bit)
            .ThenByDescending(r => r.MajorVersion)
            .ThenByDescending(r => r.Version, VersionStringComparer.Instance)
            .ThenByDescending(r => r.IsJdk)
            .ToList();
    }

    private List<string> CollectCandidates()
    {
        var rawCandidates = new List<string>();

        // 1. 用户手动导入的路径
        if (settings?.Current.CustomJavaPaths is { Count: > 0 } customPaths)
        {
            foreach (var custom in customPaths)
            {
                if (ResolveJavaExecutablePath(custom) is { } resolved)
                {
                    rawCandidates.Add(resolved);
                }
            }
        }

        // 2. JAVA_HOME 与 PATH（解析软链接以避开 Oracle javapath 重复）
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            AddExecutableIfPresent(rawCandidates, System.IO.Path.Combine(javaHome.Trim(), "bin", "java.exe"), resolveLink: true);
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var entry in pathEnv.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = entry.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir))
                {
                    continue;
                }

                AddExecutableIfPresent(rawCandidates, System.IO.Path.Combine(dir, "java.exe"), resolveLink: true);
            }
        }

        // 3. Windows 注册表
        rawCandidates.AddRange(WindowsRegistryReader.GetJavaExecutableCandidates());

        // 4. 常见安装目录、托管目录与第三方启动器目录
        foreach (var root in GetSearchRoots())
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            try
            {
                rawCandidates.AddRange(Directory.EnumerateFiles(root, "java.exe", ScanOptions));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "扫描 Java 目录失败: {Root}", root);
            }
        }

        return rawCandidates
            .Select(TryGetFullPath)
            .Where(static p => !string.IsNullOrEmpty(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }

    private static void AddExecutableIfPresent(List<string> candidates, string path, bool resolveLink)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            if (resolveLink)
            {
                var target = new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null && File.Exists(target.FullName))
                {
                    candidates.Add(target.FullName);
                    return;
                }
            }

            candidates.Add(path);
        }
        catch
        {
        }
    }

    private IEnumerable<string> GetSearchRoots()
    {
        // 启动器托管下载的 Java（跨 MC 文件夹共享）
        if (appPaths is not null)
        {
            yield return appPaths.Java;
        }

        // 当前 MC 文件夹的 runtime/
        yield return paths.Runtimes;

        foreach (var programFiles in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            if (string.IsNullOrEmpty(programFiles))
            {
                continue;
            }

            yield return System.IO.Path.Combine(programFiles, "Java");
            yield return System.IO.Path.Combine(programFiles, "Eclipse Adoptium");
            yield return System.IO.Path.Combine(programFiles, "AdoptOpenJDK");
            yield return System.IO.Path.Combine(programFiles, "Microsoft");
            yield return System.IO.Path.Combine(programFiles, "Zulu");
            yield return System.IO.Path.Combine(programFiles, "BellSoft");
            yield return System.IO.Path.Combine(programFiles, "Amazon Corretto");
            yield return System.IO.Path.Combine(programFiles, "Semeru");
            yield return System.IO.Path.Combine(programFiles, "OpenJDK");
            yield return System.IO.Path.Combine(programFiles, "SapMachine");
            yield return System.IO.Path.Combine(programFiles, "Oracle");
            yield return System.IO.Path.Combine(programFiles, "Minecraft Launcher", "runtime");
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
        {
            yield return System.IO.Path.Combine(appData, ".minecraft", "runtime");
            yield return System.IO.Path.Combine(appData, "PCL", "Java");
            yield return System.IO.Path.Combine(appData, ".hmcl", "java");
            yield return System.IO.Path.Combine(appData, "PrismLauncher", "java");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            yield return System.IO.Path.Combine(
                localAppData,
                "Packages",
                "Microsoft.4297127D64EC6_8wekyb3d8bbwe",
                "LocalCache",
                "Local",
                "runtime");
            yield return System.IO.Path.Combine(localAppData, "Programs", "Eclipse Adoptium");
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
        {
            yield return System.IO.Path.Combine(userProfile, ".jdks");

            var scoopApps = System.IO.Path.Combine(userProfile, "scoop", "apps");
            if (Directory.Exists(scoopApps))
            {
                IEnumerable<string> matchingApps = [];
                try
                {
                    matchingApps = Directory.EnumerateDirectories(scoopApps)
                        .Where(dir =>
                        {
                            var name = System.IO.Path.GetFileName(dir);
                            return ScoopJavaKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
                        })
                        .ToList();
                }
                catch
                {
                }

                foreach (var appDir in matchingApps)
                {
                    yield return appDir;
                }
            }
        }
    }

    private async Task<JavaRuntime?> ProbeExecutableAsync(string javaPath, CancellationToken ct)
    {
        try
        {
            var startInfo = new ProcessStartInfo(javaPath, "-version")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ProbeTimeout);
            var token = timeoutCts.Token;

            string stderr;
            try
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync(token);
                var stderrTask = process.StandardError.ReadToEndAsync(token);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                stderr = stderrTask.Result;
                await process.WaitForExitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }

                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                logger.LogDebug("探测 Java 超时: {Path}", javaPath);
                return null;
            }

            var match = VersionPattern().Match(stderr);
            if (!match.Success)
            {
                return null;
            }

            var version = match.Groups["version"].Value;
            var major = ParseMajor(version);
            if (major <= 0)
            {
                return null;
            }

            var is64Bit = stderr.Contains("64-Bit", StringComparison.OrdinalIgnoreCase)
                          || stderr.Contains("amd64", StringComparison.OrdinalIgnoreCase)
                          || stderr.Contains("aarch64", StringComparison.OrdinalIgnoreCase)
                          || (!stderr.Contains("32-Bit", StringComparison.OrdinalIgnoreCase)
                              && !javaPath.Contains("Program Files (x86)", StringComparison.OrdinalIgnoreCase));

            var binDir = System.IO.Path.GetDirectoryName(javaPath);
            var isJdk = !string.IsNullOrEmpty(binDir)
                        && File.Exists(System.IO.Path.Combine(binDir, "javac.exe"));
            var homeDir = !string.IsNullOrEmpty(binDir)
                ? System.IO.Path.GetDirectoryName(binDir)
                : null;
            var releaseFile = !string.IsNullOrEmpty(homeDir)
                ? System.IO.Path.Combine(homeDir, "release")
                : null;

            var vendor = (!string.IsNullOrEmpty(releaseFile) ? ParseReleaseImplementor(releaseFile) : null)
                         ?? ParseVendorFromStderr(stderr);

            var source = DetermineSource(javaPath);
            return new JavaRuntime(javaPath, version, major, is64Bit, isJdk, vendor, source);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "探测 Java 失败: {Path}", javaPath);
            return null;
        }
    }

    private JavaSource DetermineSource(string javaPath)
    {
        var full = NormalizePathKey(javaPath);

        if (appPaths is not null && IsUnderDirectory(full, appPaths.Java))
        {
            return JavaSource.Managed;
        }

        if (settings?.Current.CustomJavaPaths is { Count: > 0 } customPaths)
        {
            foreach (var custom in customPaths)
            {
                var resolvedCustom = ResolveJavaExecutablePath(custom);
                if (resolvedCustom is not null
                    && string.Equals(NormalizePathKey(resolvedCustom), full, StringComparison.OrdinalIgnoreCase))
                {
                    return JavaSource.Manual;
                }
            }
        }

        return JavaSource.AutoDetected;
    }

    internal static string? ResolveJavaExecutablePath(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var full = TryGetFullPath(input.Trim().Trim('"'));
        if (string.IsNullOrEmpty(full))
        {
            return null;
        }

        if (Directory.Exists(full))
        {
            var binJava = System.IO.Path.Combine(full, "bin", "java.exe");
            if (File.Exists(binJava))
            {
                return binJava;
            }

            var directJava = System.IO.Path.Combine(full, "java.exe");
            return File.Exists(directJava) ? directJava : null;
        }

        if (string.Equals(System.IO.Path.GetFileName(full), "javaw.exe", StringComparison.OrdinalIgnoreCase))
        {
            var sibling = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(full) ?? "",
                "java.exe");
            if (File.Exists(sibling))
            {
                return sibling;
            }
        }

        return File.Exists(full) ? full : null;
    }

    internal static string? ParseReleaseImplementor(string releaseFilePath)
    {
        try
        {
            if (!File.Exists(releaseFilePath))
            {
                return null;
            }

            foreach (var line in File.ReadLines(releaseFilePath))
            {
                if (!line.StartsWith("IMPLEMENTOR=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = line["IMPLEMENTOR=".Length..].Trim().Trim('"').Trim();
                if (string.IsNullOrWhiteSpace(value)
                    || string.Equals(value, "N/A", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return value;
            }
        }
        catch
        {
        }

        return null;
    }

    internal static string? ParseVendorFromStderr(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return null;
        }

        if (stderr.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return "Microsoft";
        }

        if (stderr.Contains("Temurin", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Adoptium", StringComparison.OrdinalIgnoreCase))
        {
            return "Eclipse Temurin";
        }

        if (stderr.Contains("Zulu", StringComparison.OrdinalIgnoreCase))
        {
            return "Azul Zulu";
        }

        if (stderr.Contains("Liberica", StringComparison.OrdinalIgnoreCase))
        {
            return "BellSoft Liberica";
        }

        if (stderr.Contains("Corretto", StringComparison.OrdinalIgnoreCase))
        {
            return "Amazon Corretto";
        }

        if (stderr.Contains("GraalVM", StringComparison.OrdinalIgnoreCase))
        {
            return "GraalVM";
        }

        if (stderr.Contains("Java(TM)", StringComparison.OrdinalIgnoreCase))
        {
            return "Oracle";
        }

        if (stderr.Contains("OpenJDK", StringComparison.OrdinalIgnoreCase))
        {
            return "OpenJDK";
        }

        return null;
    }

    /// <summary>把 1.8.0_402 / 8u51 解析成 8，把 17.0.9 解析成 17。</summary>
    public static int ParseMajor(string version)
    {
        var parts = version.Split(['.', '_', '-', '+', 'u', 'U'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !int.TryParse(parts[0], out var first))
        {
            return 0;
        }

        if (first == 1 && parts.Length > 1 && int.TryParse(parts[1], out var legacy))
        {
            return legacy;
        }

        return first;
    }

    /// <summary>按语义版本比较两个 Java 版本字符串（支持 1.8.0_402 与 21.0.5+11-LTS）。</summary>
    public static int CompareVersion(string? left, string? right)
    {
        var a = ParseVersionTuple(left);
        var b = ParseVersionTuple(right);
        return a.CompareTo(b);
    }

    private static (int Major, int Minor, int Patch, int Update) ParseVersionTuple(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return default;
        }

        var tokens = version.Split(['.', '_', '-', '+', 'u', 'U'], StringSplitOptions.RemoveEmptyEntries);
        var numbers = new List<int>(4);
        foreach (var token in tokens)
        {
            if (int.TryParse(token, out var value))
            {
                numbers.Add(value);
            }
            else
            {
                // 遇到如 "b06" / "LTS" 等标签时，提取纯数字前缀或直接忽略
                var digits = new string(token.TakeWhile(char.IsDigit).ToArray());
                if (digits.Length > 0 && int.TryParse(digits, out var partial))
                {
                    numbers.Add(partial);
                }
            }
        }

        if (numbers.Count == 0)
        {
            return default;
        }

        var offset = numbers[0] == 1 && numbers.Count > 1 ? 1 : 0;
        var major = numbers[offset];
        var minor = numbers.Count > offset + 1 ? numbers[offset + 1] : 0;
        var patch = numbers.Count > offset + 2 ? numbers[offset + 2] : 0;
        var update = numbers.Count > offset + 3 ? numbers[offset + 3] : 0;
        return (major, minor, patch, update);
    }

    private static string? TryGetFullPath(string path)
    {
        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizePathKey(string path) =>
        (TryGetFullPath(path) ?? path).TrimEnd('\\', '/');

    private static bool IsUnderDirectory(string candidatePath, string directoryPath)
    {
        var dir = NormalizePathKey(directoryPath);
        if (string.IsNullOrEmpty(dir))
        {
            return false;
        }

        return candidatePath.StartsWith(dir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               || candidatePath.StartsWith(dir + System.IO.Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class VersionStringComparer : IComparer<string>
    {
        public static readonly VersionStringComparer Instance = new();

        public int Compare(string? x, string? y) => CompareVersion(x, y);
    }
}
