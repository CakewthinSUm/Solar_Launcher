namespace Solar.Mcp.Runtime;

public sealed record McpAuditEntry(
    DateTimeOffset Timestamp,
    string ToolName,
    string ArgumentsSummary,
    bool Succeeded,
    long DurationMs,
    string? Message = null)
{
    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss");
    public string StatusText => Succeeded ? "成功" : "失败";
    public string DurationText => DurationMs < 1000 ? $"{DurationMs} ms" : $"{DurationMs / 1000.0:0.0} s";
}

/// <summary>记录外部 Agent 通过 MCP 发起的最近调用，供启动器界面实时审计。</summary>
public sealed class McpAuditLog
{
    private const int MaxEntries = 100;
    private readonly object _sync = new();
    private readonly List<McpAuditEntry> _entries = [];

    public event EventHandler<McpAuditEntry>? EntryAdded;

    public IReadOnlyList<McpAuditEntry> GetRecent(int maxCount = 50)
    {
        lock (_sync)
        {
            return _entries.Take(Math.Clamp(maxCount, 1, MaxEntries)).ToArray();
        }
    }

    public void Record(McpAuditEntry entry)
    {
        lock (_sync)
        {
            _entries.Insert(0, entry);
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
            }
        }

        EntryAdded?.Invoke(this, entry);
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }
    }
}

public enum McpChangeKind
{
    Versions,
    Content,
    Settings,
    Folders,
    Java,
}

public sealed record McpChangeEventArgs(McpChangeKind Kind, string? VersionId = null, string? Detail = null);

/// <summary>轻量变更事件总线：MCP 工具修改磁盘或设置后通知 UI 刷新。</summary>
public sealed class McpChangeNotifier
{
    public event EventHandler<McpChangeEventArgs>? Changed;

    public void Notify(McpChangeKind kind, string? versionId = null, string? detail = null) =>
        Changed?.Invoke(this, new McpChangeEventArgs(kind, versionId, detail));
}
