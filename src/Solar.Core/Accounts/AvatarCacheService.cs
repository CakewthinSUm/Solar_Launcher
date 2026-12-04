using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Solar.Core.Paths;

namespace Solar.Core.Accounts;

/// <summary>
/// 玩家 Minecraft 皮肤头像本地缓存服务。
/// </summary>
public interface IAvatarCacheService
{
    /// <summary>返回已缓存的本地头像路径（文件存在且非空）；未缓存返回 null。</summary>
    string? TryGetCachedPath(string? uuid);

    /// <summary>获取（或按 TTL 刷新）玩家的 MC 皮肤头像本地路径；离线或全部源失败时返回已有缓存或 null。</summary>
    Task<string?> GetAvatarPathAsync(string? uuid, bool forceRefresh = false, CancellationToken ct = default);
}

public sealed class AvatarCacheService(
    HttpClient http,
    AppPaths paths,
    ILogger<AvatarCacheService> logger) : IAvatarCacheService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan EndpointTimeout = TimeSpan.FromSeconds(8);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly Func<string, string>[] EndpointBuilders =
    [
        uuid => $"https://mc-heads.net/avatar/{uuid}/64",
        uuid => $"https://minotar.net/helm/{uuid}/64.png",
        uuid => $"https://crafatar.com/avatars/{uuid}?size=64&overlay",
    ];

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public string? TryGetCachedPath(string? uuid)
    {
        var normalized = NormalizeUuid(uuid);
        if (normalized is null)
        {
            return null;
        }

        var path = GetCachePath(normalized);
        return IsNonEmptyFile(path) ? path : null;
    }

    public async Task<string?> GetAvatarPathAsync(
        string? uuid,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var normalized = NormalizeUuid(uuid);
        if (normalized is null)
        {
            return null;
        }

        var cachePath = GetCachePath(normalized);
        if (!forceRefresh && IsFreshCache(cachePath))
        {
            return cachePath;
        }

        var gate = _locks.GetOrAdd(normalized, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && IsFreshCache(cachePath))
            {
                return cachePath;
            }

            foreach (var buildUrl in EndpointBuilders)
            {
                ct.ThrowIfCancellationRequested();
                var url = buildUrl(normalized);
                var bytes = await TryDownloadPngAsync(url, ct).ConfigureAwait(false);
                if (bytes is null)
                {
                    continue;
                }

                WriteAtomic(cachePath, bytes);
                return cachePath;
            }

            return IsNonEmptyFile(cachePath) ? cachePath : null;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<byte[]?> TryDownloadPngAsync(string url, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(EndpointTimeout);

            using var response = await http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
            return HasPngSignature(bytes) ? bytes : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "获取玩家皮肤头像失败: {Url}", url);
            return null;
        }
    }

    private string GetCachePath(string normalizedUuid) =>
        Path.Combine(paths.Avatars, $"{normalizedUuid}.png");

    private static void WriteAtomic(string destination, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, destination, overwrite: true);
        }
        catch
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

            throw;
        }
    }

    internal static string? NormalizeUuid(string? uuid)
    {
        if (string.IsNullOrWhiteSpace(uuid))
        {
            return null;
        }

        var stripped = uuid.Trim().Replace("-", "", StringComparison.Ordinal);
        if (stripped.Length != 32)
        {
            return null;
        }

        foreach (var ch in stripped)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return null;
            }
        }

        return stripped.ToLowerInvariant();
    }

    private static bool HasPngSignature(byte[] bytes) =>
        bytes.Length >= PngSignature.Length && bytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature);

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool IsFreshCache(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                   && info.Length > 0
                   && DateTime.UtcNow - info.LastWriteTimeUtc < CacheTtl;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
