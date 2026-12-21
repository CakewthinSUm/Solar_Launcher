using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Solar.Core.Mods;

/// <summary>
/// 带“换源重试”与自适应对冲的 JSON 请求。
/// <para>
/// 模组源有两个特性决定了不能直接用 <see cref="HttpClient.GetFromJsonAsync{TValue}(string, CancellationToken)"/>：
/// 一是国内直连官方经常超时，需要自动降级到镜像；二是镜像缺字段/缺接口时返回的是
/// 404 或格式不对的内容，必须能被识别成“这个源不行”而不是当成业务错误。
/// </para>
/// </summary>
public sealed class ModHttp
{
    /// <summary>
    /// 单个候选地址的超时。已有对冲并发后不必等待过久，10 秒足够判断单源是否彻底不可用。
    /// </summary>
    private static readonly TimeSpan DefaultPerAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 阶梯对冲延迟：首选地址超过此时间未响应即并发启动下一个候选地址，
    /// 既能在直连畅通时不额外打扰镜像，也能在直连卡死时于 ~1.2 秒内切到镜像。
    /// </summary>
    private static readonly TimeSpan DefaultHedgeDelay = TimeSpan.FromMilliseconds(1200);

    /// <summary>慢/失败主机的降级冷却时间，冷却期内优先使用健康主机。</summary>
    private static readonly TimeSpan DefaultDegradedCooldown = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly ModEndpoints _endpoints;
    private readonly ILogger<ModHttp> _logger;
    private readonly TimeSpan _perAttemptTimeout;
    private readonly TimeSpan _hedgeDelay;
    private readonly TimeSpan _degradedCooldown;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _degradedHosts = new(StringComparer.OrdinalIgnoreCase);

    public ModHttp(HttpClient http, ModEndpoints endpoints, ILogger<ModHttp> logger)
        : this(http, endpoints, logger, DefaultPerAttemptTimeout, DefaultHedgeDelay, DefaultDegradedCooldown, null)
    {
    }

    internal ModHttp(
        HttpClient http,
        ModEndpoints endpoints,
        ILogger<ModHttp> logger,
        TimeSpan perAttemptTimeout,
        TimeSpan hedgeDelay,
        TimeSpan degradedCooldown,
        Func<DateTimeOffset>? clock = null)
    {
        _http = http;
        _endpoints = endpoints;
        _logger = logger;
        _perAttemptTimeout = perAttemptTimeout;
        _hedgeDelay = hedgeDelay;
        _degradedCooldown = degradedCooldown;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>清空主机健康状态记录（用户在设置里更换源或镜像后调用）。</summary>
    public void ResetHostHealth() => _degradedHosts.Clear();

    public Task<T> GetJsonAsync<T>(
        Uri official,
        JsonSerializerOptions options,
        CancellationToken ct) where T : class =>
        ExecuteWithHedgingAsync(
            official,
            _endpoints.Candidates(official),
            (candidate, token) => GetJsonFromAsync<T>(candidate, options, token),
            ct);

    /// <summary>POST JSON 并读回 JSON，与 <see cref="GetJsonAsync{T}"/> 共享换源与对冲逻辑。</summary>
    public Task<T> PostJsonAsync<T>(
        Uri official,
        object body,
        JsonSerializerOptions options,
        CancellationToken ct) where T : class =>
        ExecuteWithHedgingAsync(
            official,
            _endpoints.Candidates(official),
            async (candidate, token) =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(_perAttemptTimeout);

                using var request = new HttpRequestMessage(HttpMethod.Post, candidate)
                {
                    Content = JsonContent.Create(body, options: options),
                };

                using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var result = await response.Content
                    .ReadFromJsonAsync<T>(options, cts.Token)
                    .ConfigureAwait(false);

                return result ?? throw new InvalidOperationException("响应内容为空。");
            },
            ct);

    /// <summary>
    /// 带 CurseForge API Key 的请求。Key 只加在官方地址上——镜像自己持有 Key，
    /// 把用户的 Key 发给第三方镜像既没必要也不安全。
    /// </summary>
    public Task<T> GetCurseForgeJsonAsync<T>(Uri official, JsonSerializerOptions options, CancellationToken ct)
        where T : class =>
        ExecuteWithHedgingAsync(
            official,
            _endpoints.RequestCandidates(official, ModSource.CurseForge),
            (candidate, token) => GetJsonFromAsync<T>(candidate, options, token, CurseForgeKeyFor(candidate)),
            ct);

    /// <summary>POST JSON 并读回 JSON。CurseForge 的批量接口是 POST。</summary>
    public Task<T> PostCurseForgeJsonAsync<T>(
        Uri official,
        object body,
        JsonSerializerOptions options,
        CancellationToken ct) where T : class =>
        ExecuteWithHedgingAsync(
            official,
            _endpoints.RequestCandidates(official, ModSource.CurseForge),
            async (candidate, token) =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(_perAttemptTimeout);

                using var request = new HttpRequestMessage(HttpMethod.Post, candidate)
                {
                    Content = JsonContent.Create(body, options: options),
                };
                AddCurseForgeKey(request, candidate);

                using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var result = await response.Content
                    .ReadFromJsonAsync<T>(options, cts.Token)
                    .ConfigureAwait(false);

                return result ?? throw new InvalidOperationException("响应内容为空。");
            },
            ct);

    /// <summary>只探测一个地址是否可下载，用于安装前的连通性判断。返回第一个可用的地址。</summary>
    public Uri? PickReachableDownloadUrl(Uri official)
    {
        // 下载走单独的 HttpClient，这里只决定顺序，不做真实探测——
        // 真实探测要多一次往返，而下载失败本来就会重试。
        var candidates = _endpoints.Candidates(official);
        return candidates.Count > 0 ? candidates[0] : null;
    }

    internal IReadOnlyList<Uri> OrderByHealth(IReadOnlyList<Uri> candidates)
    {
        if (candidates.Count <= 1)
        {
            return candidates;
        }

        var now = _clock();
        var healthy = new List<Uri>(candidates.Count);
        var degraded = new List<Uri>(candidates.Count);

        foreach (var candidate in candidates)
        {
            if (_degradedHosts.TryGetValue(candidate.Host, out var until) && now < until)
            {
                degraded.Add(candidate);
            }
            else
            {
                healthy.Add(candidate);
            }
        }

        if (degraded.Count == 0 || healthy.Count == 0)
        {
            return candidates;
        }

        healthy.AddRange(degraded);
        return healthy;
    }

    private async Task<T> ExecuteWithHedgingAsync<T>(
        Uri official,
        IReadOnlyList<Uri> candidates,
        Func<Uri, CancellationToken, Task<T>> send,
        CancellationToken ct) where T : class
    {
        if (candidates.Count == 0)
        {
            throw new ModSourceException(official, []);
        }

        if (candidates.Count == 1)
        {
            var single = candidates[0];
            try
            {
                var result = await send(single, ct).ConfigureAwait(false);
                _degradedHosts.TryRemove(single.Host, out _);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "请求失败: {Uri}", single);
                throw new ModSourceException(official, [new InvalidOperationException($"{single.Host}: {ex.Message}", ex)]);
            }
        }

        var ordered = OrderByHealth(candidates);
        using var winnerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inFlight = new List<(Uri Candidate, Task<T> Task)>(ordered.Count);
        var errors = new List<Exception>(ordered.Count);
        var nextIndex = 0;

        while (inFlight.Count > 0 || nextIndex < ordered.Count)
        {
            if (inFlight.Count == 0)
            {
                var candidate = ordered[nextIndex++];
                inFlight.Add((candidate, send(candidate, winnerCts.Token)));
            }

            Task finished;
            if (nextIndex < ordered.Count)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(winnerCts.Token);
                var delayTask = Task.Delay(_hedgeDelay, delayCts.Token);
                var race = new List<Task>(inFlight.Count + 1);
                foreach (var item in inFlight)
                {
                    race.Add(item.Task);
                }

                race.Add(delayTask);

                finished = await Task.WhenAny(race).ConfigureAwait(false);
                if (ReferenceEquals(finished, delayTask))
                {
                    if (ct.IsCancellationRequested)
                    {
                        ObserveRemaining(inFlight);
                        ct.ThrowIfCancellationRequested();
                    }

                    var nextCandidate = ordered[nextIndex++];
                    inFlight.Add((nextCandidate, send(nextCandidate, winnerCts.Token)));
                    continue;
                }

                delayCts.Cancel();
            }
            else
            {
                var waitList = new List<Task>(inFlight.Count);
                foreach (var item in inFlight)
                {
                    waitList.Add(item.Task);
                }

                finished = await Task.WhenAny(waitList).ConfigureAwait(false);
            }

            var idx = inFlight.FindIndex(x => ReferenceEquals(x.Task, finished));
            var (completedCandidate, completedTask) = inFlight[idx];
            inFlight.RemoveAt(idx);

            if (completedTask.IsCompletedSuccessfully)
            {
                winnerCts.Cancel();
                ObserveRemaining(inFlight);

                _degradedHosts.TryRemove(completedCandidate.Host, out _);
                if (!ReferenceEquals(completedCandidate, ordered[0]))
                {
                    _degradedHosts[ordered[0].Host] = _clock() + _degradedCooldown;
                }

                return await completedTask.ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested)
            {
                ObserveRemaining(inFlight);
                ct.ThrowIfCancellationRequested();
            }

            try
            {
                await completedTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "请求失败，尝试下一个源: {Uri}", completedCandidate);
                errors.Add(new InvalidOperationException($"{completedCandidate.Host}: {ex.Message}", ex));
                _degradedHosts[completedCandidate.Host] = _clock() + _degradedCooldown;
            }
        }

        throw new ModSourceException(official, errors);
    }

    private static void ObserveRemaining<T>(List<(Uri Candidate, Task<T> Task)> remaining)
    {
        foreach (var (_, task) in remaining)
        {
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private async Task<T> GetJsonFromAsync<T>(
        Uri uri,
        JsonSerializerOptions options,
        CancellationToken ct,
        string? apiKey = null) where T : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_perAttemptTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        }

        using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);

        // 403/404 在镜像上通常意味着“这个接口没实现”，换个源可能就好了
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}", null, response.StatusCode);
        }

        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<T>(options, cts.Token).ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("响应内容为空。");
    }

    /// <summary>只给官方地址加 Key；镜像地址不加。</summary>
    private string? CurseForgeKeyFor(Uri candidate) =>
        candidate.Host.Equals("api.curseforge.com", StringComparison.OrdinalIgnoreCase)
            ? _endpoints.CurseForgeApiKey
            : null;

    private void AddCurseForgeKey(HttpRequestMessage request, Uri candidate)
    {
        if (CurseForgeKeyFor(candidate) is { } key)
        {
            request.Headers.TryAddWithoutValidation("x-api-key", key);
        }
    }
}

/// <summary>所有候选地址都失败时抛出。消息里带上每个源的原因，便于排查。</summary>
public sealed class ModSourceException(Uri official, IReadOnlyList<Exception> errors)
    : Exception(BuildMessage(official, errors))
{
    public IReadOnlyList<Exception> Errors { get; } = errors;

    private static string BuildMessage(Uri official, IReadOnlyList<Exception> errors)
    {
        var detail = errors.Count == 0
            ? "没有可用的地址"
            : string.Join("；", errors.Select(e => e.Message));

        return $"无法访问 {official.Host}（{detail}）。请检查网络，或在设置里换一个 Mod 镜像。";
    }
}
