using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Solar.Core.Download;
using Solar.Core.Paths;
using Solar.Core.Settings;

namespace Solar.Core.Java;

/// <summary>Mojang 官方 Java 运行时清单中的一项可下载运行时。</summary>
public sealed record AvailableJavaRuntime(
    string Component,
    string VersionName,
    int MajorVersion,
    string ManifestUrl,
    string ManifestSha1,
    string DisplayName);

/// <summary>Java 运行时下载进度。</summary>
public sealed record JavaDownloadProgress(
    int CompletedFiles,
    int TotalFiles,
    long DownloadedBytes,
    long TotalBytes,
    string CurrentFile)
{
    public double Ratio => TotalBytes > 0
        ? Math.Clamp((double)DownloadedBytes / TotalBytes, 0, 1)
        : TotalFiles > 0
            ? Math.Clamp((double)CompletedFiles / TotalFiles, 0, 1)
            : 0;
}

public interface IJavaDownloadService
{
    /// <summary>获取当前系统架构下 Mojang 官方提供的可用 Java 运行时列表。</summary>
    Task<IReadOnlyList<AvailableJavaRuntime>> GetAvailableRuntimesAsync(CancellationToken ct = default);

    /// <summary>下载并校验指定的 Mojang Java 运行时组件（如 <c>java-runtime-delta</c>）。</summary>
    Task<JavaRuntime> DownloadAsync(
        string component,
        IProgress<JavaDownloadProgress>? progress = null,
        CancellationToken ct = default);

    /// <summary>按版本要求自动挑选并下载合适的 Mojang Java 运行时。</summary>
    Task<JavaRuntime> DownloadForRequirementAsync(
        JavaRequirement requirement,
        IProgress<JavaDownloadProgress>? progress = null,
        CancellationToken ct = default);

    /// <summary>删除启动器托管目录下的指定 Java 运行时。</summary>
    Task DeleteManagedRuntimeAsync(JavaRuntime runtime, CancellationToken ct = default);
}

public sealed class JavaDownloadService(
    HttpClient http,
    AppPaths appPaths,
    ISettingsService settings,
    IJavaDetector javaDetector,
    ILogger<JavaDownloadService> logger) : IJavaDownloadService
{
    public const string AllRuntimesManifestUrl =
        "https://launchermeta.mojang.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";

    private static readonly HashSet<string> MirrorableHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "launchermeta.mojang.com",
        "piston-meta.mojang.com",
        "piston-data.mojang.com",
    };

    private sealed record ManifestFileEntry(
        string RelativePath,
        string Type,
        string? Url,
        string? Sha1,
        long Size,
        string? LinkTarget);

    public async Task<IReadOnlyList<AvailableJavaRuntime>> GetAvailableRuntimesAsync(CancellationToken ct = default)
    {
        var json = await FetchStringWithMirrorFallbackAsync(AllRuntimesManifestUrl, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);

        var platformKey = GetPlatformKey();
        JsonElement platformNode = default;
        var hasPlatform = doc.RootElement.TryGetProperty(platformKey, out platformNode);
        JsonElement fallbackX64Node = default;
        var hasFallbackX64 = platformKey == "windows-arm64"
                             && doc.RootElement.TryGetProperty("windows-x64", out fallbackX64Node);

        if (!hasPlatform && !hasFallbackX64)
        {
            return [];
        }

        var result = new Dictionary<string, AvailableJavaRuntime>(StringComparer.OrdinalIgnoreCase);

        if (hasPlatform)
        {
            CollectPlatformEntries(platformNode, result);
        }

        // Windows ARM64 下部分旧组件（如 jre-legacy）官方未提供原生包，回退到 x64 模拟运行
        if (hasFallbackX64)
        {
            CollectPlatformEntries(fallbackX64Node, result);
        }

        return result.Values
            .OrderByDescending(r => r.MajorVersion)
            .ThenBy(r => r.Component, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<JavaRuntime> DownloadAsync(
        string component,
        IProgress<JavaDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(component)
            || component.Contains("..", StringComparison.Ordinal)
            || component.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            throw new ArgumentException($"非法的 Java 组件名: {component}", nameof(component));
        }

        var runtimes = await GetAvailableRuntimesAsync(ct).ConfigureAwait(false);
        var entry = runtimes.FirstOrDefault(r =>
                        string.Equals(r.Component, component, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"在 Mojang 官方清单中找不到 Java 组件: {component}");

        logger.LogInformation("开始下载 Java 运行时: {Component} ({Version})", entry.Component, entry.VersionName);

        var manifestJson = await FetchStringWithMirrorFallbackAsync(entry.ManifestUrl, ct).ConfigureAwait(false);
        var entries = ParseManifestFiles(manifestJson);

        var javaRoot = Path.GetFullPath(appPaths.Java);
        var componentRoot = Path.GetFullPath(Path.Combine(javaRoot, entry.Component));
        if (!IsPathStrictlyInside(componentRoot, javaRoot))
        {
            throw new InvalidOperationException($"非法的目标目录: {componentRoot}");
        }

        Directory.CreateDirectory(componentRoot);

        // 1. 先创建全部目录并校验路径安全
        var files = new List<(ManifestFileEntry Entry, string TargetPath)>();
        var links = new List<(ManifestFileEntry Entry, string TargetPath)>();

        foreach (var item in entries)
        {
            var normalizedRel = item.RelativePath.Replace('/', Path.DirectorySeparatorChar);
            var targetPath = Path.GetFullPath(Path.Combine(componentRoot, normalizedRel));
            if (!IsPathStrictlyInside(targetPath, componentRoot))
            {
                throw new InvalidOperationException($"清单中包含越界路径: {item.RelativePath}");
            }

            if (string.Equals(item.Type, "directory", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(targetPath);
            }
            else if (string.Equals(item.Type, "file", StringComparison.OrdinalIgnoreCase))
            {
                var parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                files.Add((item, targetPath));
            }
            else if (string.Equals(item.Type, "link", StringComparison.OrdinalIgnoreCase))
            {
                links.Add((item, targetPath));
            }
        }

        var totalFiles = files.Count;
        var totalBytes = files.Sum(f => Math.Max(0, f.Entry.Size));
        var completedFiles = 0;
        long downloadedBytes = 0;
        long lastReportTicks = 0;

        void ReportProgress(string currentFile, bool force = false)
        {
            if (progress is null)
            {
                return;
            }

            var now = Environment.TickCount64;
            if (!force && now - Volatile.Read(ref lastReportTicks) < 60)
            {
                return;
            }

            Volatile.Write(ref lastReportTicks, now);
            progress.Report(new JavaDownloadProgress(
                Volatile.Read(ref completedFiles),
                totalFiles,
                Volatile.Read(ref downloadedBytes),
                totalBytes,
                currentFile));
        }

        ReportProgress(entry.DisplayName, force: true);

        var maxDegree = Math.Clamp(settings.Current.DownloadThreads, 1, 16);
        await Parallel.ForEachAsync(
            files,
            new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = ct },
            async (item, token) =>
            {
                var (fileEntry, targetPath) = item;
                var fileName = Path.GetFileName(targetPath);

                if (await IsValidExistingFileAsync(targetPath, fileEntry.Size, fileEntry.Sha1, token).ConfigureAwait(false))
                {
                    if (fileEntry.Size > 0)
                    {
                        Interlocked.Add(ref downloadedBytes, fileEntry.Size);
                    }

                    Interlocked.Increment(ref completedFiles);
                    ReportProgress(fileName, force: true);
                    return;
                }

                if (string.IsNullOrWhiteSpace(fileEntry.Url))
                {
                    throw new InvalidOperationException($"清单文件缺少下载地址: {fileEntry.RelativePath}");
                }

                await DownloadAndVerifyFileAsync(
                    fileEntry.Url,
                    targetPath,
                    fileEntry.Sha1,
                    delta =>
                    {
                        Interlocked.Add(ref downloadedBytes, delta);
                        ReportProgress(fileName);
                    },
                    token).ConfigureAwait(false);

                Interlocked.Increment(ref completedFiles);
                ReportProgress(fileName, force: true);
            }).ConfigureAwait(false);

        foreach (var (linkEntry, targetPath) in links)
        {
            TryCreateLink(targetPath, linkEntry.LinkTarget);
        }

        javaDetector.InvalidateCache();

        var javaExe = Path.Combine(componentRoot, "bin", "java.exe");
        var probed = await javaDetector.ProbeAsync(javaExe, ct).ConfigureAwait(false);
        return probed ?? new JavaRuntime(
            javaExe,
            entry.VersionName,
            entry.MajorVersion,
            Is64Bit: Environment.Is64BitOperatingSystem,
            Source: JavaSource.Managed);
    }

    public async Task<JavaRuntime> DownloadForRequirementAsync(
        JavaRequirement requirement,
        IProgress<JavaDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var available = await GetAvailableRuntimesAsync(ct).ConfigureAwait(false);
        if (available.Count == 0)
        {
            throw new InvalidOperationException("无法获取 Mojang 官方 Java 运行时列表。");
        }

        // 1. 优先尝试版本 JSON 推荐的 component（前提是满足版本范围约束）
        AvailableJavaRuntime? chosen = null;
        if (!string.IsNullOrWhiteSpace(requirement.RecommendedComponent))
        {
            var recommended = available.FirstOrDefault(r =>
                string.Equals(r.Component, requirement.RecommendedComponent, StringComparison.OrdinalIgnoreCase));
            if (recommended is not null && IsSatisfiedBy(requirement, recommended.MajorVersion))
            {
                chosen = recommended;
            }
        }

        // 2. 否则挑选满足要求的最稳妥版本（优先 MinMajor，其次范围内最低大版本）
        if (chosen is null)
        {
            var candidates = available
                .Where(r => IsSatisfiedBy(requirement, r.MajorVersion))
                .ToList();

            if (candidates.Count > 0)
            {
                var targetMajor = candidates.Any(r => r.MajorVersion == requirement.MinMajor)
                    ? requirement.MinMajor
                    : candidates.Min(r => r.MajorVersion);

                chosen = candidates
                    .Where(r => r.MajorVersion == targetMajor)
                    .OrderByDescending(r => r.VersionName, Comparer<string>.Create(JavaDetector.CompareVersion))
                    .First();
            }
        }

        if (chosen is null)
        {
            throw new InvalidOperationException(
                $"Mojang 官方运行时清单中没有满足 {requirement.Describe()} 的 Java 版本。");
        }

        return await DownloadAsync(chosen.Component, progress, ct).ConfigureAwait(false);
    }

    public Task DeleteManagedRuntimeAsync(JavaRuntime runtime, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var javaRoot = Path.GetFullPath(appPaths.Java);
        var exePath = Path.GetFullPath(runtime.Path);
        if (!IsPathStrictlyInside(exePath, javaRoot))
        {
            throw new InvalidOperationException("只能删除启动器下载的托管 Java 运行时。");
        }

        // 解析出 javaRoot 下的直接组件目录（例如 <Data>/java/java-runtime-delta）
        var relative = Path.GetRelativePath(javaRoot, exePath);
        var topSegment = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(topSegment))
        {
            throw new InvalidOperationException("无法定位托管 Java 组件目录。");
        }

        var componentDir = Path.GetFullPath(Path.Combine(javaRoot, topSegment));
        if (!IsPathStrictlyInside(componentDir, javaRoot))
        {
            throw new InvalidOperationException($"非法的托管 Java 目录: {componentDir}");
        }

        if (Directory.Exists(componentDir))
        {
            Directory.Delete(componentDir, recursive: true);
        }

        javaDetector.InvalidateCache();
        return Task.CompletedTask;
    }

    private static bool IsSatisfiedBy(JavaRequirement requirement, int majorVersion) =>
        majorVersion >= requirement.MinMajor
        && (requirement.MaxMajor is not { } max || majorVersion <= max);

    private static void CollectPlatformEntries(
        JsonElement platformNode,
        Dictionary<string, AvailableJavaRuntime> result)
    {
        if (platformNode.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var componentProp in platformNode.EnumerateObject())
        {
            var componentName = componentProp.Name;
            if (string.Equals(componentName, "minecraft-java-exe", StringComparison.OrdinalIgnoreCase)
                || result.ContainsKey(componentName)
                || componentProp.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in componentProp.Value.EnumerateArray())
            {
                if (!item.TryGetProperty("manifest", out var manifestEl)
                    || !item.TryGetProperty("version", out var versionEl))
                {
                    continue;
                }

                var manifestUrl = manifestEl.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
                var manifestSha1 = manifestEl.TryGetProperty("sha1", out var shaEl) ? shaEl.GetString() ?? "" : "";
                var versionName = versionEl.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;

                if (string.IsNullOrWhiteSpace(manifestUrl) || string.IsNullOrWhiteSpace(versionName))
                {
                    continue;
                }

                var major = JavaDetector.ParseMajor(versionName);
                if (major <= 0)
                {
                    continue;
                }

                result[componentName] = new AvailableJavaRuntime(
                    componentName,
                    versionName,
                    major,
                    manifestUrl,
                    manifestSha1,
                    $"Java {major} ({versionName}) · {componentName}");
                break;
            }
        }
    }

    private static List<ManifestFileEntry> ParseManifestFiles(string manifestJson)
    {
        using var doc = JsonDocument.Parse(manifestJson);
        if (!doc.RootElement.TryGetProperty("files", out var filesEl)
            || filesEl.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Java 运行时清单缺少 files 字段。");
        }

        var entries = new List<ManifestFileEntry>();
        foreach (var fileProp in filesEl.EnumerateObject())
        {
            var value = fileProp.Value;
            var type = value.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "" : "";

            string? url = null;
            string? sha1 = null;
            long size = 0;

            if (string.Equals(type, "file", StringComparison.OrdinalIgnoreCase)
                && value.TryGetProperty("downloads", out var downloadsEl)
                && downloadsEl.TryGetProperty("raw", out var rawEl))
            {
                url = rawEl.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
                sha1 = rawEl.TryGetProperty("sha1", out var shaEl) ? shaEl.GetString() : null;
                size = rawEl.TryGetProperty("size", out var sizeEl) ? sizeEl.GetInt64() : 0;
            }

            var linkTarget = string.Equals(type, "link", StringComparison.OrdinalIgnoreCase)
                             && value.TryGetProperty("target", out var targetEl)
                ? targetEl.GetString()
                : null;

            entries.Add(new ManifestFileEntry(fileProp.Name, type, url, sha1, size, linkTarget));
        }

        return entries;
    }

    private async Task<string> FetchStringWithMirrorFallbackAsync(string url, CancellationToken ct)
    {
        using var response = await SendWithMirrorFallbackAsync(
            url,
            HttpCompletionOption.ResponseContentRead,
            ct).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task DownloadAndVerifyFileAsync(
        string url,
        string targetPath,
        string? expectedSha1,
        Action<long> onBytesRead,
        CancellationToken ct)
    {
        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.part";
        try
        {
            using var response = await SendWithMirrorFallbackAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);

            await using var networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var fileStream = new FileStream(
                             tempPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 81920,
                             useAsync: true))
            {
                using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                var buffer = new byte[81920];
                int read;
                while ((read = await networkStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    sha1.AppendData(buffer, 0, read);
                    onBytesRead(read);
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(expectedSha1))
                {
                    var actualHash = Convert.ToHexString(sha1.GetHashAndReset());
                    if (!string.Equals(actualHash, expectedSha1, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"Java 文件校验失败: {Path.GetFileName(targetPath)} (期望 {expectedSha1}，实际 {actualHash})");
                    }
                }
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }
    }

    private async Task<HttpResponseMessage> SendWithMirrorFallbackAsync(
        string originalUrl,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        var mirrorUri = TryRewriteToMirror(originalUrl);
        if (mirrorUri is not null)
        {
            try
            {
                using var mirrorRequest = new HttpRequestMessage(HttpMethod.Get, mirrorUri);
                var mirrorResponse = await http.SendAsync(mirrorRequest, completionOption, ct).ConfigureAwait(false);
                if (mirrorResponse.IsSuccessStatusCode)
                {
                    return mirrorResponse;
                }

                logger.LogDebug("镜像返回 {StatusCode}，回退官方源: {Url}", (int)mirrorResponse.StatusCode, originalUrl);
                mirrorResponse.Dispose();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "镜像请求失败，回退官方源: {Url}", originalUrl);
            }
        }

        using var officialRequest = new HttpRequestMessage(HttpMethod.Get, originalUrl);
        var response = await http.SendAsync(officialRequest, completionOption, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return response;
    }

    internal Uri? TryRewriteToMirror(string originalUrl)
    {
        var mirrorBase = MirrorRewritingHandler.ParseMirror(settings.Current.DownloadMirrorUrl);
        if (mirrorBase is null || !Uri.TryCreate(originalUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!MirrorableHosts.Contains(uri.Host))
        {
            return null;
        }

        var baseText = mirrorBase.AbsoluteUri.TrimEnd('/');
        return Uri.TryCreate($"{baseText}{uri.PathAndQuery}", UriKind.Absolute, out var rewritten)
            ? rewritten
            : null;
    }

    private static async Task<bool> IsValidExistingFileAsync(
        string path,
        long expectedSize,
        string? expectedSha1,
        CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return false;
            }

            if (expectedSize > 0 && info.Length != expectedSize)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(expectedSha1))
            {
                return true;
            }

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                useAsync: true);
            var hash = await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
            return string.Equals(Convert.ToHexString(hash), expectedSha1, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryCreateLink(string targetPath, string? linkTarget)
    {
        if (string.IsNullOrWhiteSpace(linkTarget) || File.Exists(targetPath))
        {
            return;
        }

        try
        {
            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.CreateSymbolicLink(targetPath, linkTarget);
        }
        catch
        {
            // 非管理员/未开启开发者模式时创建符号链接可能失败，Windows 清单极少包含 link 条目，忽略即可
        }
    }

    private static string GetPlatformKey()
    {
        if (OperatingSystem.IsWindows())
        {
            return System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
            {
                System.Runtime.InteropServices.Architecture.Arm64 => "windows-arm64",
                System.Runtime.InteropServices.Architecture.X86 => "windows-x86",
                _ => "windows-x64",
            };
        }

        return "windows-x64";
    }

    private static bool IsPathStrictlyInside(string candidatePath, string parentDirectory)
    {
        var parent = Path.GetFullPath(parentDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return candidate.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
