using System.Text.Json.Nodes;
using Solar.Mcp.Protocol;
using Solar.Mcp.Tools;

namespace Solar.Mcp.Prompts;

/// <summary>内置常用排障与调优 Prompt 模板，引导外部 Agent 高效利用 Solar Launcher 工具闭环。</summary>
public sealed class McpPromptProvider
{
    public IReadOnlyList<McpPromptDefinition> ListPrompts() =>
    [
        new McpPromptDefinition
        {
            Name = "diagnose_crash",
            Description = "诊断指定 Minecraft 版本的启动或运行期崩溃并给出修复步骤。",
            Arguments =
            [
                new McpPromptArgument
                {
                    Name = "version_id",
                    Description = "发生崩溃的游戏版本 ID（留空则优先排查最近一次崩溃会话）。",
                    Required = false,
                },
            ],
        },
        new McpPromptDefinition
        {
            Name = "bisect_mod_conflict",
            Description = "使用二分法批量开关 Mod 定位引起崩溃或冲突的模组。",
            Arguments =
            [
                new McpPromptArgument
                {
                    Name = "version_id",
                    Description = "要排查 Mod 冲突的版本 ID。",
                    Required = true,
                },
            ],
        },
        new McpPromptDefinition
        {
            Name = "optimize_instance",
            Description = "检查指定版本的 Java、内存、JVM 参数与 Mod 更新，提出性能与稳定性优化建议。",
            Arguments =
            [
                new McpPromptArgument
                {
                    Name = "version_id",
                    Description = "要优化的版本 ID。",
                    Required = true,
                },
            ],
        },
    ];

    public Task<McpPromptResult?> GetPromptAsync(string name, JsonObject? args, CancellationToken ct = default)
    {
        var versionId = args is not null ? McpSchema.GetString(args, "version_id") : null;
        var targetLabel = string.IsNullOrWhiteSpace(versionId) ? "最近崩溃的版本" : $"版本「{versionId}」";

        McpPromptResult? result = name.Trim().ToLowerInvariant() switch
        {
            "diagnose_crash" => new McpPromptResult(
                "Minecraft 崩溃诊断工作流",
                [
                    new McpPromptMessage(
                        "user",
                        new McpContentBlock(
                            "text",
                            $"请帮我诊断 Solar Launcher 中 {targetLabel} 的崩溃原因：\n"
                            + "1. 先调用 `analyze_crash` 与 `get_game_logs`（按需查 crash_report / latest_log）获取根因与堆栈；\n"
                            + "2. 调用 `get_version`、`dry_run_launch` 与 `list_content(kind='mods')` 检查 Java、内存、依赖缺失或版本错配；\n"
                            + "3. 清晰总结根因与涉及的 Mod/配置，并给出可执行的修复动作（例如禁用冲突 Mod、补齐前置依赖、调整 Java/内存或修复配置文件）。")),
                ]),

            "bisect_mod_conflict" => new McpPromptResult(
                "Mod 冲突二分法排查指南",
                [
                    new McpPromptMessage(
                        "user",
                        new McpContentBlock(
                            "text",
                            $"请对 Solar Launcher 的 {targetLabel} 执行 Mod 冲突二分排查：\n"
                            + "1. 先调用 `list_content(kind='mods')` 记录当前已启用的全部 Mod 清单（保留核心前置库如 fabric-api / architectury）；\n"
                            + "2. 使用 `toggle_content` 批量禁用一半非核心 Mod，再用 `launch_game(wait_mode='window')` 验证是否复现崩溃；\n"
                            + "3. 每次测试后用 `stop_game` 关闭正常启动的测试窗口，不断折半缩小范围直至锁定最小冲突集合；\n"
                            + "4. 排查结束后务必恢复无关 Mod 的启用状态，并报告具体冲突 Mod 及建议替代/升级版本。")),
                ]),

            "optimize_instance" => new McpPromptResult(
                "实例配置与性能调优",
                [
                    new McpPromptMessage(
                        "user",
                        new McpContentBlock(
                            "text",
                            $"请全面检查 Solar Launcher 的 {targetLabel} 并给出优化建议：\n"
                            + "1. 调用 `get_environment_info`、`get_version` 与 `dry_run_launch`，核对宿主机内存、Java 主版本与 JVM 参数；\n"
                            + "2. 调用 `list_content(kind='mods')` 与 `check_content_updates`，检查是否有过时 Mod 或缺失主流性能优化 Mod；\n"
                            + "3. 汇总具体改进清单（内存上限、Java 切换、JVM 参数、Mod 更新），说明收益与风险后再按我的确认执行。")),
                ]),

            _ => null,
        };

        return Task.FromResult(result);
    }
}
