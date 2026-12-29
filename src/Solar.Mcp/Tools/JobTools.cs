using System.Text.Json.Nodes;
using Solar.Core.Settings;
using Solar.Mcp.Protocol;
using Solar.Mcp.Runtime;

namespace Solar.Mcp.Tools;

/// <summary>查询与取消长耗时后台任务（下载游戏、装整合包、批量更新 Mod、下载 Java 等）。</summary>
public sealed class JobTools(McpJobManager jobManager) : IMcpToolProvider
{
    public IEnumerable<McpToolRegistration> GetTools()
    {
        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_jobs",
                Description = "列出所有由 MCP 发起的后台任务（下载游戏、装整合包、更新 Mod、下载 Java 等）及其当前进度。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["active_only"] = McpSchema.Bool("是否只返回排队或运行中的任务，默认 false。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            (args, _) =>
            {
                var activeOnly = McpSchema.GetBool(args, "active_only") ?? false;
                var jobs = jobManager.ListJobs(activeOnly);
                return Task.FromResult(McpToolCallResult.SuccessJson(new { count = jobs.Count, jobs }));
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "get_job_status",
                Description = "查询单个后台任务的实时阶段、百分比进度与最终结果或错误信息。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["job_id"] = McpSchema.String("任务 ID。"),
                    },
                    "job_id"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            (args, _) =>
            {
                var jobId = McpSchema.RequireString(args, "job_id");
                var job = jobManager.GetJob(jobId);
                return Task.FromResult(job is null
                    ? McpToolCallResult.Error($"找不到任务：{jobId}")
                    : McpToolCallResult.SuccessJson(job));
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "cancel_job",
                Description = "取消正在执行或排队中的后台下载/安装任务。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["job_id"] = McpSchema.String("要取消的任务 ID。"),
                    },
                    "job_id"),
            },
            McpPermissionLevel.Standard,
            (args, _) =>
            {
                var jobId = McpSchema.RequireString(args, "job_id");
                var cancelled = jobManager.CancelJob(jobId);
                return Task.FromResult(cancelled
                    ? McpToolCallResult.SuccessJson(new { jobId, cancelled = true })
                    : McpToolCallResult.Error($"无法取消任务 {jobId}（可能不存在或已结束）。"));
            });
    }
}
