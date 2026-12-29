using Solar.Core.Content;
using Solar.Core.Launch;
using Solar.Core.Paths;
using Solar.Core.Versions;
using Solar.Mcp.Protocol;
using Solar.Mcp.Tools;

namespace Solar.Mcp.Resources;

/// <summary>提供只读 MCP Resources，便于外部 Agent 快速拉取启动器状态、版本列表、Mod 清单与日志。</summary>
public sealed class McpResourceProvider(
    IVersionRepository versionRepository,
    IContentManager contentManager,
    IContentMetadataReader metadataReader,
    IMinecraftFolderService folderService,
    IGameProcessManager processManager,
    ICrashAnalyzer crashAnalyzer,
    MinecraftPaths minecraftPaths)
{
    public IReadOnlyList<McpResourceDefinition> ListResources() =>
    [
        new McpResourceDefinition
        {
            Uri = "solar://status",
            Name = "启动器运行状态",
            Description = "当前激活 MC 文件夹、选中版本、运行中与最近会话概览。",
            MimeType = "application/json",
        },
        new McpResourceDefinition
        {
            Uri = "solar://versions",
            Name = "已安装游戏版本列表",
            Description = "当前 MC 文件夹内所有已安装版本（实例）摘要。",
            MimeType = "application/json",
        },
    ];

    public IReadOnlyList<McpResourceTemplateDefinition> ListResourceTemplates() =>
    [
        new McpResourceTemplateDefinition
        {
            UriTemplate = "solar://versions/{versionId}/mods",
            Name = "指定版本的 Mod 列表",
            Description = "指定版本目录中的所有 Mod（含启用状态与内嵌元数据）。",
            MimeType = "application/json",
        },
        new McpResourceTemplateDefinition
        {
            UriTemplate = "solar://sessions/{sessionId}/logs",
            Name = "游戏会话实时日志",
            Description = "指定游戏会话内存缓冲中的脱敏日志。",
            MimeType = "text/plain",
        },
        new McpResourceTemplateDefinition
        {
            UriTemplate = "solar://sessions/{sessionId}/crash",
            Name = "游戏会话崩溃报告",
            Description = "指定游戏会话的结构化崩溃诊断结论。",
            MimeType = "application/json",
        },
    ];

    public async Task<McpResourceContent?> ReadResourceAsync(string uri, CancellationToken ct = default)
    {
        if (string.Equals(uri, "solar://status", StringComparison.OrdinalIgnoreCase))
        {
            var activeFolder = folderService.GetActiveFolder();
            var payload = new
            {
                activeFolder = new
                {
                    id = activeFolder.Id,
                    name = activeFolder.Name,
                    path = minecraftPaths.MinecraftRoot,
                    selectedVersionId = activeFolder.SelectedVersionId,
                },
                activeSessions = processManager.ActiveSessions.Select(LaunchAndDebugTools.FormatSession),
                recentSessions = processManager.RecentSessions.Take(5).Select(LaunchAndDebugTools.FormatSession),
            };
            return new McpResourceContent
            {
                Uri = uri,
                MimeType = "application/json",
                Text = McpJson.SerializeResult(payload),
            };
        }

        if (string.Equals(uri, "solar://versions", StringComparison.OrdinalIgnoreCase))
        {
            var versions = await versionRepository.GetAllAsync(ct).ConfigureAwait(false);
            var payload = versions.Select(v => new
            {
                id = v.Id,
                name = v.Name,
                minecraftVersion = v.MinecraftVersion,
                loader = v.DisplayLoader,
                versionIsolation = v.VersionIsolation,
                gameDirectory = minecraftPaths.ResolveGameDirectory(v.Id, v.VersionIsolation),
            });
            return new McpResourceContent
            {
                Uri = uri,
                MimeType = "application/json",
                Text = McpJson.SerializeResult(payload),
            };
        }

        if (uri.StartsWith("solar://versions/", StringComparison.OrdinalIgnoreCase)
            && uri.EndsWith("/mods", StringComparison.OrdinalIgnoreCase))
        {
            var versionId = Uri.UnescapeDataString(uri["solar://versions/".Length..^"/mods".Length]);
            var version = await versionRepository.GetAsync(versionId, ct).ConfigureAwait(false);
            if (version is null)
            {
                return null;
            }

            var gameDir = minecraftPaths.ResolveGameDirectory(version.Id, version.VersionIsolation);
            var mods = contentManager.List(ContentKind.Mods, gameDir).Select(p =>
            {
                var meta = metadataReader.Read(ContentKind.Mods, p, computeHash: false);
                return new
                {
                    fileName = p.Name,
                    enabled = p.IsEnabled,
                    modId = meta.ModId,
                    name = meta.Name ?? p.DisplayName,
                    version = meta.Version,
                    dependencies = meta.Dependencies,
                };
            });

            return new McpResourceContent
            {
                Uri = uri,
                MimeType = "application/json",
                Text = McpJson.SerializeResult(new { versionId = version.Id, mods }),
            };
        }

        if (uri.StartsWith("solar://sessions/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = uri["solar://sessions/".Length..];
            var slash = rest.IndexOf('/');
            if (slash > 0 && Guid.TryParse(rest[..slash], out var sid))
            {
                var sub = rest[(slash + 1)..];
                var session = processManager.ActiveSessions.FirstOrDefault(s => s.Id == sid)
                              ?? processManager.RecentSessions.FirstOrDefault(s => s.Id == sid);
                if (session is null)
                {
                    return null;
                }

                if (string.Equals(sub, "logs", StringComparison.OrdinalIgnoreCase))
                {
                    var text = CrashDataRedactor.Redact(
                        string.Join('\n', session.GetBufferedLogs().TakeLast(500).Select(e => e.Text)));
                    return new McpResourceContent
                    {
                        Uri = uri,
                        MimeType = "text/plain",
                        Text = text,
                    };
                }

                if (string.Equals(sub, "crash", StringComparison.OrdinalIgnoreCase))
                {
                    var analysis = session.CrashAnalysis ?? crashAnalyzer.Analyze(session);
                    return new McpResourceContent
                    {
                        Uri = uri,
                        MimeType = "application/json",
                        Text = McpJson.SerializeResult(LaunchAndDebugTools.FormatCrashAnalysis(analysis)),
                    };
                }
            }
        }

        return null;
    }
}
