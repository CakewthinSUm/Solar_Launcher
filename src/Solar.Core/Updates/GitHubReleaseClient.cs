using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Solar.Core.Json;
using Solar.Core.Paths;
using Solar.Core.Settings;

namespace Solar.Core.Updates;

/// <summary>
/// 从 GitHub Releases 查询最新版本并匹配对应架构与分发形态的资产。
/// <para>
/// 优先请求发版附带的静态 <c>latest.json</c>（不经过 <c>api.github.com</c>，彻底避免 60 次/小时 IP 限流 403），
/// 并配合 6 小时本地冷却与 <c>ETag</c> 304 缓存；仅在旧版本尚无 <c>latest.json</c>（404）时回退到 GitHub REST API。
/// </para>
/// </summary>
public sealed class GitHubReleaseClient
{
    public static readonly TimeSpan AutoCheckCooldown = TimeSpan.FromHours(6);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly UpdateOptions _options;
    private readonly AppPaths? _paths;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ILogger<GitHubReleaseClient> _logger;

    public GitHubReleaseClient(
        HttpClient http,
        UpdateOptions options,
        ILogger<GitHubReleaseClient> logger,
        AppPaths? paths = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _http = http;
        _options = options;
        _paths = paths;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _logger = logger;
    }

    public async Task<UpdateInfo?> FindLatestUpdateAsync(
        SemanticVersion currentVersion,
        string architectureRid,
        AppDistributionKind distributionKind,
        UpdateChannel channel,
        bool force = true,
        CancellationToken ct = default)
    {
        var manifestUrl = _options.GetManifestUrl();
        var legacyManifestUrl = _options.GetLegacyManifestUrl();
        var apiBase = _options.ApiBaseUrl.TrimEnd('/');
        var apiUrl = $"{apiBase}/repos/{_options.RepositoryOwner}/{_options.RepositoryName}/releases?per_page=20";
        var now = _utcNow();

        var cache = await TryReadCacheAsync(ct).ConfigureAwait(false);

        if (!force && cache is not null)
        {
            if (cache.Manifest is not null
                && (string.Equals(cache.ManifestUrl, manifestUrl, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cache.ManifestUrl, legacyManifestUrl, StringComparison.OrdinalIgnoreCase))
                && now - cache.ManifestCheckedAtUtc < AutoCheckCooldown)
            {
                return EvaluateManifest(cache.Manifest, currentVersion, architectureRid, distributionKind, channel);
            }

            if (cache.Manifest is null
                && cache.ApiReleases is not null
                && string.Equals(cache.ApiUrl, apiUrl, StringComparison.OrdinalIgnoreCase)
                && now - cache.ApiCheckedAtUtc < AutoCheckCooldown)
            {
                return await EvaluateReleasesAsync(
                    cache.ApiReleases, currentVersion, architectureRid, distributionKind, channel, ct).ConfigureAwait(false);
            }
        }

        // 1. 主路径：仓库内双通道静态 updates/latest.json（无 api.github.com 未认证限流）
        var (manifestResolved, manifestResult) = await TryFetchFromManifestAsync(
            manifestUrl, cache, now, currentVersion, architectureRid, distributionKind, channel, ct).ConfigureAwait(false);
        if (manifestResolved)
        {
            return manifestResult;
        }

        // 2. 次级回退：旧版 Release 静态 latest.json（仅当主清单返回 404 时请求）
        if (!string.Equals(legacyManifestUrl, manifestUrl, StringComparison.OrdinalIgnoreCase))
        {
            var (legacyResolved, legacyResult) = await TryFetchFromManifestAsync(
                legacyManifestUrl, cache, now, currentVersion, architectureRid, distributionKind, channel, ct).ConfigureAwait(false);
            if (legacyResolved)
            {
                return legacyResult;
            }
        }

        // 3. 最终回退：仅当两份静态清单均不存在（404）时请求 api.github.com
        return await FetchFromGitHubApiAsync(
            apiUrl, cache, now, currentVersion, architectureRid, distributionKind, channel, ct).ConfigureAwait(false);
    }

    private async Task<(bool Resolved, UpdateInfo? Update)> TryFetchFromManifestAsync(
        string manifestUrl,
        UpdateCheckCache? cache,
        DateTimeOffset now,
        SemanticVersion currentVersion,
        string architectureRid,
        AppDistributionKind distributionKind,
        UpdateChannel channel,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (cache?.Manifest is not null
            && string.Equals(cache.ManifestUrl, manifestUrl, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(cache.ManifestETag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", cache.ManifestETag);
        }

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified && cache?.Manifest is not null)
        {
            cache.ManifestCheckedAtUtc = now;
            await TryWriteCacheAsync(cache, ct).ConfigureAwait(false);
            return (true, EvaluateManifest(cache.Manifest, currentVersion, architectureRid, distributionKind, channel));
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogDebug("静态更新清单不存在（404），回退到 GitHub Releases API: {Url}", manifestUrl);
            return (false, null);
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            if (cache?.Manifest is not null)
            {
                _logger.LogWarning("请求静态更新清单受限（HTTP {Status}），已回退使用本地缓存", (int)response.StatusCode);
                return (true, EvaluateManifest(cache.Manifest, currentVersion, architectureRid, distributionKind, channel));
            }

            throw new HttpRequestException(
                $"请求更新清单受限（HTTP {(int)response.StatusCode}），请稍后重试。",
                null,
                response.StatusCode);
        }

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var manifest = await JsonSerializer.DeserializeAsync<UpdateManifestDto>(stream, JsonOptions, ct).ConfigureAwait(false);
        if (manifest is null || (string.IsNullOrWhiteSpace(manifest.Version) && manifest.Channels is null))
        {
            return (false, null);
        }

        var updatedCache = cache ?? new UpdateCheckCache();
        updatedCache.ManifestUrl = manifestUrl;
        updatedCache.ManifestETag = response.Headers.ETag?.ToString();
        updatedCache.ManifestCheckedAtUtc = now;
        updatedCache.Manifest = manifest;
        await TryWriteCacheAsync(updatedCache, ct).ConfigureAwait(false);

        return (true, EvaluateManifest(manifest, currentVersion, architectureRid, distributionKind, channel));
    }

    private async Task<UpdateInfo?> FetchFromGitHubApiAsync(
        string apiUrl,
        UpdateCheckCache? cache,
        DateTimeOffset now,
        SemanticVersion currentVersion,
        string architectureRid,
        AppDistributionKind distributionKind,
        UpdateChannel channel,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        if (cache?.ApiReleases is not null
            && string.Equals(cache.ApiUrl, apiUrl, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(cache.ApiETag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", cache.ApiETag);
        }

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified && cache?.ApiReleases is not null)
        {
            cache.ApiCheckedAtUtc = now;
            await TryWriteCacheAsync(cache, ct).ConfigureAwait(false);
            return await EvaluateReleasesAsync(
                cache.ApiReleases, currentVersion, architectureRid, distributionKind, channel, ct).ConfigureAwait(false);
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            if (cache?.ApiReleases is not null)
            {
                _logger.LogWarning("GitHub API 触发限流（HTTP {Status}），已回退使用本地缓存", (int)response.StatusCode);
                return await EvaluateReleasesAsync(
                    cache.ApiReleases, currentVersion, architectureRid, distributionKind, channel, ct).ConfigureAwait(false);
            }

            throw new HttpRequestException(
                "GitHub API 触发限流（HTTP 403），请稍后重试，或等待新版发布包含静态 latest.json 清单。",
                null,
                response.StatusCode);
        }

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var releases = await JsonSerializer.DeserializeAsync<List<GitHubReleaseDto>>(stream, JsonOptions, ct).ConfigureAwait(false);
        if (releases is null || releases.Count == 0)
        {
            return null;
        }

        var updatedCache = cache ?? new UpdateCheckCache();
        updatedCache.ApiUrl = apiUrl;
        updatedCache.ApiETag = response.Headers.ETag?.ToString();
        updatedCache.ApiCheckedAtUtc = now;
        updatedCache.ApiReleases = releases;
        await TryWriteCacheAsync(updatedCache, ct).ConfigureAwait(false);

        return await EvaluateReleasesAsync(
            releases, currentVersion, architectureRid, distributionKind, channel, ct).ConfigureAwait(false);
    }

    private UpdateInfo? EvaluateManifest(
        UpdateManifestDto manifest,
        SemanticVersion currentVersion,
        string architectureRid,
        AppDistributionKind distributionKind,
        UpdateChannel channel)
    {
        var includePrerelease = ShouldIncludePrerelease(currentVersion, channel);

        if (manifest.Channels is not null)
        {
            UpdateInfo? best = null;

            if (manifest.Channels.Stable is not null)
            {
                best = EvaluateSingleManifest(
                    manifest.Channels.Stable,
                    currentVersion,
                    architectureRid,
                    distributionKind,
                    includePrerelease,
                    forcePrereleaseFlag: false);
            }

            if (includePrerelease && manifest.Channels.Prerelease is not null)
            {
                var pre = EvaluateSingleManifest(
                    manifest.Channels.Prerelease,
                    currentVersion,
                    architectureRid,
                    distributionKind,
                    includePrerelease,
                    forcePrereleaseFlag: true);
                if (pre is not null && (best is null || pre.Version > best.Version))
                {
                    best = pre;
                }
            }

            return best;
        }

        return EvaluateSingleManifest(
            manifest,
            currentVersion,
            architectureRid,
            distributionKind,
            includePrerelease,
            forcePrereleaseFlag: false);
    }

    private UpdateInfo? EvaluateSingleManifest(
        UpdateManifestDto manifest,
        SemanticVersion currentVersion,
        string architectureRid,
        AppDistributionKind distributionKind,
        bool includePrerelease,
        bool forcePrereleaseFlag)
    {
        if (!SemanticVersion.TryParse(manifest.Version ?? manifest.Tag, out var version) || version is null)
        {
            return null;
        }

        var isPrerelease = forcePrereleaseFlag || manifest.Prerelease || version.IsPrerelease;
        if (!includePrerelease && isPrerelease)
        {
            return null;
        }

        if (version <= currentVersion)
        {
            return null;
        }

        var asset = SelectManifestAsset(manifest.Assets, architectureRid, distributionKind);
        if (asset is null || string.IsNullOrWhiteSpace(asset.Url) || string.IsNullOrWhiteSpace(asset.Name))
        {
            _logger.LogDebug(
                "跳过静态清单版本 {Version}：未找到匹配 {Rid}/{Kind} 的发布资产",
                version,
                architectureRid,
                distributionKind);
            return null;
        }

        var expectedSha256 = NormalizeSha256(asset.Sha256);
        var tag = string.IsNullOrWhiteSpace(manifest.Tag) ? $"v{version}" : manifest.Tag!;
        var title = string.IsNullOrWhiteSpace(manifest.Title) ? tag : manifest.Title!;
        var releaseUrl = string.IsNullOrWhiteSpace(manifest.ReleaseUrl)
            ? $"https://github.com/{_options.RepositoryOwner}/{_options.RepositoryName}/releases"
            : manifest.ReleaseUrl!;

        return new UpdateInfo(
            Version: version,
            TagName: tag,
            Title: title,
            ReleaseNotes: manifest.Notes ?? "",
            PublishedAt: manifest.PublishedAt,
            IsPrerelease: isPrerelease,
            ReleasePageUrl: releaseUrl,
            AssetName: asset.Name,
            DownloadUrl: asset.Url,
            AssetSize: asset.Size,
            ExpectedSha256: expectedSha256);
    }

    private static bool ShouldIncludePrerelease(SemanticVersion currentVersion, UpdateChannel channel) =>
        channel switch
        {
            UpdateChannel.Prerelease => true,
            UpdateChannel.Stable => false,
            _ => currentVersion.IsPrerelease,
        };

    private async Task<UpdateInfo?> EvaluateReleasesAsync(
        IReadOnlyList<GitHubReleaseDto> releases,
        SemanticVersion currentVersion,
        string architectureRid,
        AppDistributionKind distributionKind,
        UpdateChannel channel,
        CancellationToken ct)
    {
        var includePrerelease = ShouldIncludePrerelease(currentVersion, channel);

        (SemanticVersion Version, GitHubReleaseDto Release, GitHubAssetDto Asset)? best = null;

        foreach (var release in releases)
        {
            if (release.Draft)
            {
                continue;
            }

            if (!SemanticVersion.TryParse(release.TagName, out var version) || version is null)
            {
                continue;
            }

            var isPrerelease = release.Prerelease || version.IsPrerelease;
            if (!includePrerelease && isPrerelease)
            {
                continue;
            }

            if (version <= currentVersion)
            {
                continue;
            }

            var asset = SelectMatchingAsset(release.Assets, architectureRid, distributionKind);
            if (asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
            {
                _logger.LogDebug(
                    "跳过版本 {Tag}：未找到匹配 {Rid}/{Kind} 的发布资产",
                    release.TagName,
                    architectureRid,
                    distributionKind);
                continue;
            }

            if (best is null || version > best.Value.Version)
            {
                best = (version, release, asset);
            }
        }

        if (best is null)
        {
            return null;
        }

        var (bestVersion, bestRelease, bestAsset) = best.Value;
        var expectedSha256 = await TryFetchExpectedSha256Async(bestRelease.Assets, bestAsset.Name, ct).ConfigureAwait(false);

        return new UpdateInfo(
            Version: bestVersion,
            TagName: bestRelease.TagName ?? $"v{bestVersion}",
            Title: string.IsNullOrWhiteSpace(bestRelease.Name) ? $"v{bestVersion}" : bestRelease.Name!,
            ReleaseNotes: bestRelease.Body ?? "",
            PublishedAt: bestRelease.PublishedAt,
            IsPrerelease: bestRelease.Prerelease || bestVersion.IsPrerelease,
            ReleasePageUrl: bestRelease.HtmlUrl
                ?? $"https://github.com/{_options.RepositoryOwner}/{_options.RepositoryName}/releases",
            AssetName: bestAsset.Name!,
            DownloadUrl: bestAsset.BrowserDownloadUrl!,
            AssetSize: bestAsset.Size,
            ExpectedSha256: expectedSha256);
    }

    internal static UpdateManifestAssetDto? SelectManifestAsset(
        IReadOnlyDictionary<string, UpdateManifestAssetDto>? assets,
        string architectureRid,
        AppDistributionKind distributionKind)
    {
        if (assets is null || assets.Count == 0)
        {
            return null;
        }

        var preferredKey = distributionKind == AppDistributionKind.SingleFile
            ? $"{architectureRid}-singlefile"
            : $"{architectureRid}-portable";

        foreach (var pair in assets)
        {
            if (string.Equals(pair.Key, preferredKey, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value?.Url)
                && !string.IsNullOrWhiteSpace(pair.Value?.Name))
            {
                return pair.Value;
            }
        }

        var candidates = assets.Values
            .Where(v => v is not null && !string.IsNullOrWhiteSpace(v.Name) && !string.IsNullOrWhiteSpace(v.Url))
            .Select(v => new GitHubAssetDto
            {
                Name = v.Name,
                Size = v.Size,
                BrowserDownloadUrl = v.Url,
            })
            .ToList();

        var matched = SelectMatchingAsset(candidates, architectureRid, distributionKind);
        if (matched is null)
        {
            return null;
        }

        return assets.Values.FirstOrDefault(v =>
            string.Equals(v.Name, matched.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(v.Url, matched.BrowserDownloadUrl, StringComparison.OrdinalIgnoreCase));
    }

    internal static GitHubAssetDto? SelectMatchingAsset(
        IReadOnlyList<GitHubAssetDto>? assets,
        string architectureRid,
        AppDistributionKind distributionKind)
    {
        if (assets is null || assets.Count == 0)
        {
            return null;
        }

        if (distributionKind == AppDistributionKind.SingleFile)
        {
            var exeSuffix = $"-{architectureRid}-singlefile.exe";
            var zipSuffix = $"-{architectureRid}-singlefile.zip";

            return assets.FirstOrDefault(a =>
                       !string.IsNullOrWhiteSpace(a.Name)
                       && a.Name.EndsWith(exeSuffix, StringComparison.OrdinalIgnoreCase))
                   ?? assets.FirstOrDefault(a =>
                       !string.IsNullOrWhiteSpace(a.Name)
                       && a.Name.EndsWith(zipSuffix, StringComparison.OrdinalIgnoreCase));
        }

        var portableSuffix = $"-{architectureRid}.zip";
        var singleFileZipSuffix = $"-{architectureRid}-singlefile.zip";

        return assets.FirstOrDefault(a =>
            !string.IsNullOrWhiteSpace(a.Name)
            && a.Name.EndsWith(portableSuffix, StringComparison.OrdinalIgnoreCase)
            && !a.Name.EndsWith(singleFileZipSuffix, StringComparison.OrdinalIgnoreCase));
    }

    internal static string? ParseSha256ForAsset(string content, string assetName)
    {
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(assetName))
        {
            return null;
        }

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            // 兼容 "hash  filename" 与 "hash *filename"（sha256sum 标准格式）
            var parts = line.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                continue;
            }

            var hash = parts[0].Trim();
            var name = parts[1].Trim().TrimStart('*');
            if (hash.Length == 64
                && hash.All(Uri.IsHexDigit)
                && string.Equals(Path.GetFileName(name), assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }

        return null;
    }

    private static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        return trimmed.Length == 64 && trimmed.All(Uri.IsHexDigit)
            ? trimmed.ToLowerInvariant()
            : null;
    }

    private async Task<string?> TryFetchExpectedSha256Async(
        IReadOnlyList<GitHubAssetDto>? assets,
        string? assetName,
        CancellationToken ct)
    {
        if (assets is null || string.IsNullOrWhiteSpace(assetName))
        {
            return null;
        }

        var sumsAsset = assets.FirstOrDefault(a =>
            string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl));

        if (sumsAsset is null)
        {
            return null;
        }

        try
        {
            var text = await _http.GetStringAsync(sumsAsset.BrowserDownloadUrl!, ct).ConfigureAwait(false);
            return ParseSha256ForAsset(text, assetName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "获取 SHA256SUMS.txt 失败，将跳过哈希校验");
            return null;
        }
    }

    private async Task<UpdateCheckCache?> TryReadCacheAsync(CancellationToken ct)
    {
        if (_paths is null)
        {
            return null;
        }

        try
        {
            return await JsonFile.ReadAsync<UpdateCheckCache>(_paths.UpdateCacheFile, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取更新缓存失败，将忽略缓存");
            return null;
        }
    }

    private async Task TryWriteCacheAsync(UpdateCheckCache cache, CancellationToken ct)
    {
        if (_paths is null)
        {
            return;
        }

        try
        {
            await JsonFile.WriteAsync(_paths.UpdateCacheFile, cache, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "写入更新缓存失败");
        }
    }

    private sealed class UpdateCheckCache
    {
        public string? ManifestUrl { get; set; }
        public string? ManifestETag { get; set; }
        public DateTimeOffset ManifestCheckedAtUtc { get; set; }
        public UpdateManifestDto? Manifest { get; set; }

        public string? ApiUrl { get; set; }
        public string? ApiETag { get; set; }
        public DateTimeOffset ApiCheckedAtUtc { get; set; }
        public List<GitHubReleaseDto>? ApiReleases { get; set; }
    }

    internal sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("body")]
        public string? Body { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubAssetDto>? Assets { get; set; }
    }

    internal sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }
    }
}
