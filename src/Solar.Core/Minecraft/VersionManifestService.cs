using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Solar.Core.Json;
using Solar.Core.Models;
using Solar.Core.Paths;
using Solar.Core.Settings;

namespace Solar.Core.Minecraft;

public interface IVersionManifestService
{
    /// <summary>拉取官方版本清单并缓存到本地。</summary>
    Task<VersionManifest> GetManifestAsync(bool forceRefresh = false, CancellationToken ct = default);
}

public sealed class VersionManifestService(
    HttpClient http,
    AppPaths paths,
    ISettingsService settings,
    ILogger<VersionManifestService> logger) : IVersionManifestService
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private VersionManifest? _cached;
    private DateTimeOffset _cachedAt;

    private string CacheFile => Path.Combine(paths.Data, "version_manifest_v2.json");

    public async Task<VersionManifest> GetManifestAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _cached is not null && DateTimeOffset.UtcNow - _cachedAt < CacheLifetime)
        {
            return _cached;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _cached is not null && DateTimeOffset.UtcNow - _cachedAt < CacheLifetime)
            {
                return _cached;
            }

            var cacheInfo = new FileInfo(CacheFile);
            if (!forceRefresh && cacheInfo.Exists && DateTimeOffset.UtcNow - cacheInfo.LastWriteTimeUtc < CacheLifetime)
            {
                var local = await TryReadCacheAsync(ct).ConfigureAwait(false);
                if (local is { Versions.Count: > 0 })
                {
                    _cached = local;
                    _cachedAt = cacheInfo.LastWriteTimeUtc;
                    return local;
                }
            }

            try
            {
                logger.LogInformation("下载版本清单: {Url}", settings.Current.VersionManifestUrl);
                var manifest = await http.GetFromJsonAsync<VersionManifest>(
                        settings.Current.VersionManifestUrl, SolarJson.Options, ct)
                    .ConfigureAwait(false);

                if (manifest is { Versions.Count: > 0 })
                {
                    await JsonFile.WriteAsync(CacheFile, manifest, ct).ConfigureAwait(false);
                    _cached = manifest;
                    _cachedAt = DateTimeOffset.UtcNow;
                    return manifest;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "版本清单下载失败，尝试使用本地缓存");
            }

            var fallback = await TryReadCacheAsync(ct).ConfigureAwait(false);
            if (fallback is { Versions.Count: > 0 })
            {
                _cached = fallback;
                _cachedAt = DateTimeOffset.UtcNow;
                return fallback;
            }

            throw new InvalidOperationException("无法获取 Minecraft 版本清单，请检查网络连接。");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<VersionManifest?> TryReadCacheAsync(CancellationToken ct)
    {
        try
        {
            return await JsonFile.ReadAsync<VersionManifest>(CacheFile, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "读取本地版本清单缓存失败，忽略缓存");
            return null;
        }
    }
}
