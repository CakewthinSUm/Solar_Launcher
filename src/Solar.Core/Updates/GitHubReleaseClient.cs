using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Solar.Core.Settings;

namespace Solar.Core.Updates;

/// <summary>
/// 从 GitHub Releases API 查询最新版本并匹配对应架构与分发形态的资产。
/// </summary>
public sealed class GitHubReleaseClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly UpdateOptions _options;
    private readonly ILogger<GitHubReleaseClient> _logger;

    public GitHubReleaseClient(
        HttpClient http,
        UpdateOptions options,
        ILogger<GitHubReleaseClient> logger)
    {
        _http = http;
        _options = options;
        _logger = logger;
    }

    public async Task<UpdateInfo?> FindLatestUpdateAsync(
        SemanticVersion currentVersion,
        string architectureRid,
        AppDistributionKind distributionKind,
        UpdateChannel channel,
        CancellationToken ct = default)
    {
        var apiBase = _options.ApiBaseUrl.TrimEnd('/');
        var url = $"{apiBase}/repos/{_options.RepositoryOwner}/{_options.RepositoryName}/releases?per_page=20";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var releases = await JsonSerializer.DeserializeAsync<List<GitHubReleaseDto>>(stream, JsonOptions, ct);
        if (releases is null || releases.Count == 0)
        {
            return null;
        }

        var includePrerelease = channel switch
        {
            UpdateChannel.Prerelease => true,
            UpdateChannel.Stable => false,
            _ => currentVersion.IsPrerelease,
        };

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
        var expectedSha256 = await TryFetchExpectedSha256Async(bestRelease.Assets, bestAsset.Name, ct);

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
            var text = await _http.GetStringAsync(sumsAsset.BrowserDownloadUrl!, ct);
            return ParseSha256ForAsset(text, assetName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "获取 SHA256SUMS.txt 失败，将跳过哈希校验");
            return null;
        }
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
