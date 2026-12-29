using Microsoft.Extensions.DependencyInjection;
using Solar.Mcp.Prompts;
using Solar.Mcp.Protocol;
using Solar.Mcp.Resources;
using Solar.Mcp.Runtime;
using Solar.Mcp.Server;
using Solar.Mcp.Tools;

namespace Solar.Mcp;

public static class SolarMcpServiceCollectionExtensions
{
    /// <summary>注册 Solar Launcher 内置 MCP 服务、协议引擎与全部工具集。</summary>
    public static IServiceCollection AddSolarMcp(this IServiceCollection services)
    {
        services.AddSingleton<McpAuditLog>();
        services.AddSingleton<McpChangeNotifier>();
        services.AddSingleton<McpJobManager>();
        services.AddSingleton<GameConfigEditor>();

        services.AddSingleton<IMcpToolProvider, EnvironmentTools>();
        services.AddSingleton<IMcpToolProvider, VersionTools>();
        services.AddSingleton<IMcpToolProvider, ContentAndModTools>();
        services.AddSingleton<IMcpToolProvider, ConfigTools>();
        services.AddSingleton<IMcpToolProvider, LaunchAndDebugTools>();
        services.AddSingleton<IMcpToolProvider, JobTools>();

        services.AddSingleton<McpToolCatalog>();
        services.AddSingleton<McpResourceProvider>();
        services.AddSingleton<McpPromptProvider>();
        services.AddSingleton<McpServerEngine>();
        services.AddSingleton<McpHttpServer>();

        return services;
    }
}
