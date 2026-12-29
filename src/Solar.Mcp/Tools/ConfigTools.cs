using System.Text.Json.Nodes;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;
using Solar.Mcp.Protocol;
using Solar.Mcp.Runtime;

namespace Solar.Mcp.Tools;

/// <summary>沙箱化读写游戏 options.txt 与 config/ 下的模组配置，自动备份并支持一键回滚。</summary>
public sealed class ConfigTools(
    IVersionRepository versionRepository,
    MinecraftPaths minecraftPaths,
    GameConfigEditor configEditor) : IMcpToolProvider
{
    public IEnumerable<McpToolRegistration> GetTools()
    {
        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_game_configs",
                Description = "列出指定版本游戏目录下的 options.txt 及 config/、defaultconfigs/ 内的模组配置文件。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["version_id"] = McpSchema.String("目标版本 ID；留空则读取共享目录。"),
                    ["subdir"] = McpSchema.String("可选子目录过滤，例如 config/sodium。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            async (args, ct) =>
            {
                var (version, gameDir, _) = await ResolvePathsAsync(args, ct).ConfigureAwait(false);
                var subdir = McpSchema.GetString(args, "subdir");
                var files = configEditor.ListConfigs(gameDir, subdir);
                return McpToolCallResult.SuccessJson(new
                {
                    versionId = version?.Id,
                    gameDirectory = gameDir,
                    count = files.Count,
                    files,
                });
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "read_game_config",
                Description = "读取指定版本的 options.txt 或 config/ 内单个文本配置文件内容（限制 512 KB）。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID；留空则读取共享目录。"),
                        ["relative_path"] = McpSchema.String("相对于游戏目录的路径，例如 options.txt 或 config/sodium-options.json。"),
                    },
                    "relative_path"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            async (args, ct) =>
            {
                var (version, gameDir, _) = await ResolvePathsAsync(args, ct).ConfigureAwait(false);
                var relPath = McpSchema.RequireString(args, "relative_path");
                var (content, size) = await configEditor.ReadConfigAsync(gameDir, relPath, ct).ConfigureAwait(false);
                return McpToolCallResult.SuccessJson(new
                {
                    versionId = version?.Id,
                    relativePath = relPath,
                    sizeBytes = size,
                    content,
                });
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "edit_game_config",
                Description = "安全修改指定版本的 options.txt 或 config/ 下配置文件（支持整文件写入 content 或精确局部替换 find_text/replace_text）。覆盖前会自动创建备份并返回 backup_id。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID；留空则操作共享目录。"),
                        ["relative_path"] = McpSchema.String("相对于游戏目录的配置文件路径。"),
                        ["content"] = McpSchema.String("整文件写入的新内容（与 find_text 二选一）。"),
                        ["find_text"] = McpSchema.String("局部替换时要查找的精确文本片段。"),
                        ["replace_text"] = McpSchema.String("局部替换后的文本。"),
                        ["replace_all"] = McpSchema.Bool("局部替换是否替换全部匹配项，默认 false（只替换第一处）。"),
                    },
                    "relative_path"),
            },
            McpPermissionLevel.Standard,
            async (args, ct) =>
            {
                var (version, gameDir, backupDir) = await ResolvePathsAsync(args, ct).ConfigureAwait(false);
                var relPath = McpSchema.RequireString(args, "relative_path");
                var content = McpSchema.GetString(args, "content");
                var findText = McpSchema.GetString(args, "find_text");
                var replaceText = McpSchema.GetString(args, "replace_text");
                var replaceAll = McpSchema.GetBool(args, "replace_all") ?? false;

                var (backupId, normalized, size) = await configEditor.WriteConfigAsync(
                    gameDir,
                    backupDir,
                    relPath,
                    content,
                    findText,
                    replaceText,
                    replaceAll,
                    ct).ConfigureAwait(false);

                return McpToolCallResult.SuccessJson(new
                {
                    saved = true,
                    versionId = version?.Id,
                    relativePath = normalized,
                    newSizeBytes = size,
                    backupId = string.IsNullOrEmpty(backupId) ? null : backupId,
                });
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "list_config_backups",
                Description = "列出指定版本由 MCP 修改配置前自动生成的历史备份。",
                InputSchema = McpSchema.Object(new Dictionary<string, JsonObject>
                {
                    ["version_id"] = McpSchema.String("目标版本 ID；留空则查询共享目录。"),
                }),
                Annotations = new McpToolAnnotations { ReadOnlyHint = true },
            },
            McpPermissionLevel.ReadOnly,
            async (args, ct) =>
            {
                var (version, _, backupDir) = await ResolvePathsAsync(args, ct).ConfigureAwait(false);
                var backups = configEditor.ListBackups(backupDir);
                return McpToolCallResult.SuccessJson(new
                {
                    versionId = version?.Id,
                    count = backups.Count,
                    backups,
                });
            });

        yield return new McpToolRegistration(
            new McpToolDefinition
            {
                Name = "restore_config_backup",
                Description = "根据 backup_id 一键回滚之前被修改的游戏或模组配置文件。",
                InputSchema = McpSchema.Object(
                    new Dictionary<string, JsonObject>
                    {
                        ["version_id"] = McpSchema.String("目标版本 ID；留空则操作共享目录。"),
                        ["backup_id"] = McpSchema.String("备份 ID（来自 edit_game_config 或 list_config_backups）。"),
                    },
                    "backup_id"),
            },
            McpPermissionLevel.Standard,
            async (args, ct) =>
            {
                var (version, gameDir, backupDir) = await ResolvePathsAsync(args, ct).ConfigureAwait(false);
                var backupId = McpSchema.RequireString(args, "backup_id");
                var restoredPath = await configEditor.RestoreBackupAsync(gameDir, backupDir, backupId, ct)
                    .ConfigureAwait(false);
                return McpToolCallResult.SuccessJson(new
                {
                    restored = true,
                    versionId = version?.Id,
                    backupId,
                    relativePath = restoredPath,
                });
            });
    }

    private async Task<(GameVersion? Version, string GameDirectory, string BackupRoot)> ResolvePathsAsync(
        JsonObject args,
        CancellationToken ct)
    {
        var versionId = McpSchema.GetString(args, "version_id")?.Trim();
        if (string.IsNullOrWhiteSpace(versionId))
        {
            return (null, minecraftPaths.MinecraftRoot, Path.Combine(minecraftPaths.MinecraftRoot, ".solar-config-backups"));
        }

        var version = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"找不到版本：{versionId}");
        var gameDir = minecraftPaths.ResolveGameDirectory(version.Id, version.VersionIsolation);
        var backupDir = Path.Combine(minecraftPaths.GetVersionSettingsDirectory(version.Id), "config-backups");
        return (version, gameDir, backupDir);
    }
}
