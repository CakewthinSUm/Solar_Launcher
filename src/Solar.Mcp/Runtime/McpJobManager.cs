using System.Collections.Concurrent;

namespace Solar.Mcp.Runtime;

public enum McpJobState
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public sealed record McpJobSnapshot(
    string JobId,
    string Kind,
    string Title,
    McpJobState State,
    string Stage,
    string Message,
    double ProgressRatio,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    object? Result,
    string? Error);

/// <summary>
/// 统一托管下载游戏、安装整合包、批量更新 Mod、下载 Java 等长耗时后台任务，
/// 避免同步阻塞触发 MCP 客户端超时。
/// </summary>
public sealed class McpJobManager
{
    private const int MaxRetainedJobs = 40;
    private readonly ConcurrentDictionary<string, JobRecord> _jobs = new(StringComparer.OrdinalIgnoreCase);

    public sealed class JobContext
    {
        private readonly JobRecord _record;

        internal JobContext(JobRecord record, CancellationToken cancellationToken)
        {
            _record = record;
            CancellationToken = cancellationToken;
        }

        public CancellationToken CancellationToken { get; }

        public void Report(string stage, string message, double ratio = 0)
        {
            lock (_record.Sync)
            {
                _record.Stage = stage;
                _record.Message = message;
                _record.ProgressRatio = Math.Clamp(ratio, 0, 1);
            }
        }
    }

    public McpJobSnapshot StartJob(
        string kind,
        string title,
        Func<JobContext, Task<object?>> work)
    {
        PruneOldJobs();

        var id = $"job_{Guid.NewGuid().ToString("N")[..10]}";
        var cts = new CancellationTokenSource();
        var record = new JobRecord(id, kind, title, cts);
        _jobs[id] = record;

        var ctx = new JobContext(record, cts.Token);
        _ = Task.Run(async () =>
        {
            lock (record.Sync)
            {
                record.State = McpJobState.Running;
                record.StartedAt = DateTimeOffset.Now;
                record.Stage = "running";
                record.Message = "任务已开始…";
            }

            try
            {
                var result = await work(ctx).ConfigureAwait(false);
                lock (record.Sync)
                {
                    record.State = McpJobState.Succeeded;
                    record.Stage = "completed";
                    record.Message = "已完成";
                    record.ProgressRatio = 1.0;
                    record.Result = result;
                    record.CompletedAt = DateTimeOffset.Now;
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                lock (record.Sync)
                {
                    record.State = McpJobState.Cancelled;
                    record.Stage = "cancelled";
                    record.Message = "任务已取消";
                    record.CompletedAt = DateTimeOffset.Now;
                }
            }
            catch (Exception ex)
            {
                lock (record.Sync)
                {
                    record.State = McpJobState.Failed;
                    record.Stage = "failed";
                    record.Message = ex.Message;
                    record.Error = ex.Message;
                    record.CompletedAt = DateTimeOffset.Now;
                }
            }
            finally
            {
                cts.Dispose();
            }
        });

        return record.ToSnapshot();
    }

    public McpJobSnapshot? GetJob(string jobId) =>
        _jobs.TryGetValue(jobId, out var record) ? record.ToSnapshot() : null;

    public IReadOnlyList<McpJobSnapshot> ListJobs(bool activeOnly = false) =>
        _jobs.Values
            .Select(r => r.ToSnapshot())
            .Where(s => !activeOnly || s.State is McpJobState.Queued or McpJobState.Running)
            .OrderByDescending(s => s.CreatedAt)
            .ToArray();

    public bool CancelJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var record))
        {
            return false;
        }

        lock (record.Sync)
        {
            if (record.State is not (McpJobState.Queued or McpJobState.Running))
            {
                return false;
            }
        }

        try
        {
            record.Cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void PruneOldJobs()
    {
        if (_jobs.Count < MaxRetainedJobs)
        {
            return;
        }

        var removable = _jobs.Values
            .Select(r => r.ToSnapshot())
            .Where(s => s.State is McpJobState.Succeeded or McpJobState.Failed or McpJobState.Cancelled)
            .OrderBy(s => s.CompletedAt ?? s.CreatedAt)
            .Take(_jobs.Count - MaxRetainedJobs + 5)
            .ToArray();

        foreach (var item in removable)
        {
            _jobs.TryRemove(item.JobId, out _);
        }
    }

    internal sealed class JobRecord(string id, string kind, string title, CancellationTokenSource cts)
    {
        public object Sync { get; } = new();
        public string Id { get; } = id;
        public string Kind { get; } = kind;
        public string Title { get; } = title;
        public CancellationTokenSource Cts { get; } = cts;
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.Now;
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public McpJobState State { get; set; } = McpJobState.Queued;
        public string Stage { get; set; } = "queued";
        public string Message { get; set; } = "等待执行…";
        public double ProgressRatio { get; set; }
        public object? Result { get; set; }
        public string? Error { get; set; }

        public McpJobSnapshot ToSnapshot()
        {
            lock (Sync)
            {
                return new McpJobSnapshot(
                    Id,
                    Kind,
                    Title,
                    State,
                    Stage,
                    Message,
                    ProgressRatio,
                    CreatedAt,
                    StartedAt,
                    CompletedAt,
                    Result,
                    Error);
            }
        }
    }
}
