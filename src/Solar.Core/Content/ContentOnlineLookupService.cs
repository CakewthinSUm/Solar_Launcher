using System.Text.Json;
using Microsoft.Extensions.Logging;
using Solar.Core.Mods;
using Solar.Core.Paths;

namespace Solar.Core.Content;

public interface IContentOnlineLookupService
{
    /// <summary>
    /// 按 SHA-1 批量查询本地文件对应的在线项目信息，带持久化磁盘缓存（命中 7 天、未命中 24 小时）。
    /// <paramref name="forceRefresh"/> 为 true 时忽略本地缓存重新查询。
    /// 网络不可达时静默降级，仅返回命中的缓存项。
    /// </summary>
    Task<IReadOnlyDictionary<string, ContentOnlineMatch>> LookupBySha1Async(
        IReadOnlyCollection<string> sha1Hashes,
        bool forceRefresh = false,
        CancellationToken ct = default);
}

public sealed class ContentOnlineLookupService(
    IModCatalogService catalog,
    AppPaths paths,
    ILogger<ContentOnlineLookupService> logger) : IContentOnlineLookupService
{
    private static readonly TimeSpan HitLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan MissLifetime = TimeSpan.FromHours(24);
    private const int MaxEntries = 2000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private Dictionary<string, CacheEntry>? _entries;

    private string CachePath => Path.Combine(paths.Data, "contentcache", "hash-lookup.json");

    public async Task<IReadOnlyDictionary<string, ContentOnlineMatch>> LookupBySha1Async(
        IReadOnlyCollection<string> sha1Hashes,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var normalized = sha1Hashes
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new Dictionary<string, ContentOnlineMatch>(StringComparer.OrdinalIgnoreCase);
        if (normalized.Count == 0)
        {
            return result;
        }

        var now = DateTimeOffset.UtcNow;
        var toQuery = new List<string>();

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cache = await LoadCacheUnlockedAsync(ct).ConfigureAwait(false);
            foreach (var hash in normalized)
            {
                if (!forceRefresh && cache.TryGetValue(hash, out var entry))
                {
                    var ttl = entry.Match is not null ? HitLifetime : MissLifetime;
                    if (now - entry.CheckedAt <= ttl)
                    {
                        if (entry.Match is not null)
                        {
                            result[hash] = entry.Match;
                        }

                        continue;
                    }
                }

                toQuery.Add(hash);
            }
        }
        finally
        {
            _cacheLock.Release();
        }

        if (toQuery.Count == 0)
        {
            return result;
        }

        IReadOnlyDictionary<string, ContentOnlineMatch> fetched;
        try
        {
            fetched = await catalog.LookupBySha1Async(toQuery, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "在线哈希反查失败，已保留本地缓存结果");
            return result;
        }

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cache = await LoadCacheUnlockedAsync(ct).ConfigureAwait(false);
            var checkedAt = DateTimeOffset.UtcNow;

            foreach (var hash in toQuery)
            {
                if (fetched.TryGetValue(hash, out var match))
                {
                    result[hash] = match;
                    cache[hash] = new CacheEntry(match, checkedAt);
                }
                else
                {
                    cache[hash] = new CacheEntry(null, checkedAt);
                }
            }

            PruneUnlocked(cache, checkedAt);
            await SaveCacheUnlockedAsync(cache, ct).ConfigureAwait(false);
        }
        finally
        {
            _cacheLock.Release();
        }

        return result;
    }

    private async Task<Dictionary<string, CacheEntry>> LoadCacheUnlockedAsync(CancellationToken ct)
    {
        if (_entries is not null)
        {
            return _entries;
        }

        try
        {
            if (File.Exists(CachePath))
            {
                await using var stream = File.OpenRead(CachePath);
                var loaded = await JsonSerializer.DeserializeAsync<Dictionary<string, CacheEntry>>(stream, Json, ct)
                    .ConfigureAwait(false);
                if (loaded is not null)
                {
                    _entries = new Dictionary<string, CacheEntry>(loaded, StringComparer.OrdinalIgnoreCase);
                    return _entries;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "读取内容哈希缓存失败，将重建缓存");
        }

        _entries = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        return _entries;
    }

    private async Task SaveCacheUnlockedAsync(Dictionary<string, CacheEntry> cache, CancellationToken ct)
    {
        var temp = $"{CachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            await using (var stream = File.Create(temp))
            {
                await JsonSerializer.SerializeAsync(stream, cache, Json, ct).ConfigureAwait(false);
            }

            File.Move(temp, CachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (IOException)
            {
            }

            logger.LogDebug(ex, "写入内容哈希缓存失败");
        }
    }

    private static void PruneUnlocked(Dictionary<string, CacheEntry> cache, DateTimeOffset now)
    {
        if (cache.Count <= MaxEntries)
        {
            return;
        }

        var expired = cache
            .Where(kv => now - kv.Value.CheckedAt > (kv.Value.Match is not null ? HitLifetime : MissLifetime))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in expired)
        {
            cache.Remove(key);
        }

        if (cache.Count <= MaxEntries)
        {
            return;
        }

        foreach (var key in cache.OrderBy(kv => kv.Value.CheckedAt).Take(cache.Count - MaxEntries).Select(kv => kv.Key).ToList())
        {
            cache.Remove(key);
        }
    }

    private sealed record CacheEntry(ContentOnlineMatch? Match, DateTimeOffset CheckedAt);
}
