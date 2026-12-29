using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Solar.Core.Launch;
using Solar.Core.Settings;
using Solar.Mcp.Protocol;
using Solar.Mcp.Runtime;

namespace Solar.Mcp.Tools;

/// <summary>聚合全部 MCP 工具、按权限档位拦截至高危操作，并把每次调用记入审计日志。</summary>
public sealed class McpToolCatalog
{
    private readonly ISettingsService _settings;
    private readonly McpAuditLog _auditLog;
    private readonly ILogger<McpToolCatalog> _logger;
    private readonly Dictionary<string, McpToolRegistration> _tools;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public McpToolCatalog(
        IEnumerable<IMcpToolProvider> providers,
        ISettingsService settings,
        McpAuditLog auditLog,
        ILogger<McpToolCatalog> logger)
    {
        _settings = settings;
        _auditLog = auditLog;
        _logger = logger;

        _tools = new Dictionary<string, McpToolRegistration>(StringComparer.OrdinalIgnoreCase);
        var defs = new List<McpToolDefinition>();
        foreach (var provider in providers)
        {
            foreach (var reg in provider.GetTools())
            {
                _tools[reg.Definition.Name] = reg;
                defs.Add(reg.Definition);
            }
        }

        _definitions = defs;
    }

    public IReadOnlyList<McpToolDefinition> ListDefinitions() => _definitions;

    public async Task<McpToolCallResult> InvokeAsync(
        string name,
        JsonObject? arguments,
        CancellationToken ct = default)
    {
        var args = arguments ?? new JsonObject();
        var summary = SummarizeArguments(args);
        var sw = Stopwatch.StartNew();

        if (!_tools.TryGetValue(name, out var tool))
        {
            var err = $"未找到名为「{name}」的工具。";
            _auditLog.Record(new McpAuditEntry(DateTimeOffset.Now, name, summary, false, sw.ElapsedMilliseconds, err));
            return McpToolCallResult.Error(err);
        }

        var currentLevel = _settings.Current.McpPermissionLevel;
        if (tool.RequiredPermission > currentLevel)
        {
            var denied = $"权限不足：工具「{name}」需要 {DescribePermission(tool.RequiredPermission)} 权限，"
                         + $"当前启动器设置为 {DescribePermission(currentLevel)}。请在 Solar Launcher「设置 → MCP 服务」中调整权限档位。";
            _auditLog.Record(new McpAuditEntry(DateTimeOffset.Now, name, summary, false, sw.ElapsedMilliseconds, "权限不足"));
            return McpToolCallResult.Error(denied);
        }

        try
        {
            var result = await tool.Handler(args, ct).ConfigureAwait(false);
            var ok = result.IsError != true;
            var msg = ok ? null : Truncate(result.Content.FirstOrDefault()?.Text, 120);
            _auditLog.Record(new McpAuditEntry(DateTimeOffset.Now, name, summary, ok, sw.ElapsedMilliseconds, msg));
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _auditLog.Record(new McpAuditEntry(DateTimeOffset.Now, name, summary, false, sw.ElapsedMilliseconds, "请求已取消"));
            return McpToolCallResult.Error("工具调用已取消。");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MCP 工具执行失败: {Tool}", name);
            var safeMessage = CrashDataRedactor.Redact(ex.Message);
            _auditLog.Record(new McpAuditEntry(DateTimeOffset.Now, name, summary, false, sw.ElapsedMilliseconds, Truncate(safeMessage, 120)));
            return McpToolCallResult.Error(safeMessage);
        }
    }

    private static string DescribePermission(McpPermissionLevel level) => level switch
    {
        McpPermissionLevel.ReadOnly => "只读诊断 (ReadOnly)",
        McpPermissionLevel.Standard => "调试与调优 (Standard)",
        McpPermissionLevel.Full => "完全控制 (Full)",
        _ => level.ToString(),
    };

    private static string SummarizeArguments(JsonObject args)
    {
        if (args.Count == 0)
        {
            return "(无参数)";
        }

        var parts = new List<string>();
        foreach (var (key, value) in args)
        {
            if (key.Contains("token", StringComparison.OrdinalIgnoreCase)
                || key.Contains("key", StringComparison.OrdinalIgnoreCase)
                || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || key.Equals("content", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"{key}=[…]");
                continue;
            }

            var raw = value?.ToJsonString() ?? "null";
            parts.Add($"{key}={Truncate(CrashDataRedactor.Redact(raw), 48)}");
        }

        return Truncate(string.Join(", ", parts), 140) ?? "";
    }

    private static string? Truncate(string? text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
        {
            return text;
        }

        return text[..maxLen] + "…";
    }
}
