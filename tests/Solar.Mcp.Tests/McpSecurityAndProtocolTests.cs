using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Solar.Core;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Mcp.Protocol;
using Solar.Mcp.Runtime;
using Solar.Mcp.Server;
using Xunit;

namespace Solar.Mcp.Tests;

public sealed class McpSecurityAndProtocolTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServiceProvider _sp;

    public McpSecurityAndProtocolTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SolarMcpTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSolarCore(_tempRoot);
        services.AddSolarMcp();
        _sp = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _sp.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void TokenGenerator_GeneratesUniqueTokensAndVerifiesInConstantTime()
    {
        var token1 = McpTokenGenerator.GenerateToken();
        var token2 = McpTokenGenerator.GenerateToken();

        Assert.NotEqual(token1, token2);
        Assert.True(token1.Length >= 40);
        Assert.True(McpTokenGenerator.VerifyBearerToken($"Bearer {token1}", token1));
        Assert.True(McpTokenGenerator.VerifyBearerToken($"bearer {token1}", token1));
        Assert.False(McpTokenGenerator.VerifyBearerToken($"Bearer {token2}", token1));
        Assert.False(McpTokenGenerator.VerifyBearerToken(token1, token1));
        Assert.False(McpTokenGenerator.VerifyBearerToken(null, token1));

        var masked = McpTokenGenerator.MaskToken(token1);
        Assert.DoesNotContain(token1, masked);
        Assert.Contains("••••", masked);

        var configJson = McpTokenGenerator.BuildClientConfigJson(27182, token1);
        using var doc = JsonDocument.Parse(configJson);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("solar-launcher");
        Assert.Equal("http://127.0.0.1:27182/mcp", server.GetProperty("url").GetString());
        Assert.Equal($"Bearer {token1}", server.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [Theory]
    [InlineData("127.0.0.1:27182", true)]
    [InlineData("localhost:27182", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("evil.example:27182", false)]
    [InlineData("192.168.1.5:27182", false)]
    [InlineData("", false)]
    public void HttpServer_ValidatesHostHeaderStrictly(string host, bool expected)
    {
        Assert.Equal(expected, McpHttpServer.IsAllowedHost(host));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("http://127.0.0.1:3000", true)]
    [InlineData("http://localhost:5173", true)]
    [InlineData("https://evil.example", false)]
    [InlineData("not-a-url", false)]
    public void HttpServer_BlocksCrossOriginRequests(string? origin, bool expected)
    {
        Assert.Equal(expected, McpHttpServer.IsAllowedOrigin(origin));
    }

    [Fact]
    public async Task Settings_DefaultMcpDisabled_AndTokenPersistsProtected()
    {
        var settings = _sp.GetRequiredService<ISettingsService>();
        Assert.False(settings.Current.McpEnabled);
        Assert.Equal(27182, settings.Current.McpPort);
        Assert.Equal(McpPermissionLevel.Standard, settings.Current.McpPermissionLevel);

        var secret = McpTokenGenerator.GenerateToken();
        settings.Current.McpAuthToken = secret;
        settings.Current.McpEnabled = true;
        await settings.SaveAsync();

        // 确认磁盘文件中不是明文（Windows 下经 DPAPI 加密）
        var rawFile = await File.ReadAllTextAsync(_sp.GetRequiredService<AppPaths>().SettingsFile);
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain(secret, rawFile);
        }

        // 重新加载后应透明还原明文密钥
        await settings.LoadAsync();
        Assert.True(settings.Current.McpEnabled);
        Assert.Equal(secret, settings.Current.McpAuthToken);
    }

    [Fact]
    public async Task ServerEngine_HandlesInitializePingToolsAndPrompts()
    {
        var engine = _sp.GetRequiredService<McpServerEngine>();

        var init = await engine.HandleAsync(new JsonRpcRequest
        {
            Id = 1,
            Method = "initialize",
            Params = new JsonObject { ["protocolVersion"] = "2025-03-26" },
        });
        Assert.NotNull(init);
        Assert.Null(init!.Error);

        var notif = await engine.HandleAsync(new JsonRpcRequest
        {
            Method = "notifications/initialized",
        });
        Assert.Null(notif);

        var toolsResp = await engine.HandleAsync(new JsonRpcRequest { Id = 2, Method = "tools/list" });
        Assert.NotNull(toolsResp?.Result);
        var toolsJson = JsonSerializer.Serialize(toolsResp!.Result, McpJson.Options);
        Assert.Contains("launch_game", toolsJson);
        Assert.Contains("analyze_crash", toolsJson);
        Assert.Contains("install_online_content", toolsJson);
        Assert.Contains("create_game_version", toolsJson);
        Assert.Contains("check_launcher_update", toolsJson);
        Assert.DoesNotContain("apply_launcher_update", toolsJson);

        var promptResp = await engine.HandleAsync(new JsonRpcRequest
        {
            Id = 3,
            Method = "prompts/get",
            Params = new JsonObject
            {
                ["name"] = "bisect_mod_conflict",
                ["arguments"] = new JsonObject { ["version_id"] = "1.21.4-Fabric" },
            },
        });
        Assert.NotNull(promptResp?.Result);
        Assert.Null(promptResp!.Error);

        var unknown = await engine.HandleAsync(new JsonRpcRequest { Id = 4, Method = "nonexistent/method" });
        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, unknown?.Error?.Code);
    }

    [Fact]
    public async Task ToolCatalog_EnforcesPermissionLevelsAndRecordsAuditLog()
    {
        var settings = _sp.GetRequiredService<ISettingsService>();
        var engine = _sp.GetRequiredService<McpServerEngine>();
        var audit = _sp.GetRequiredService<McpAuditLog>();

        settings.Current.McpPermissionLevel = McpPermissionLevel.ReadOnly;

        // ReadOnly 模式下调用 Standard 工具必须被拦截
        var denied = await engine.HandleAsync(new JsonRpcRequest
        {
            Id = 10,
            Method = "tools/call",
            Params = new JsonObject
            {
                ["name"] = "toggle_content",
                ["arguments"] = new JsonObject
                {
                    ["file_names"] = new JsonArray("demo.jar"),
                    ["enabled"] = false,
                },
            },
        });

        var callResult = Assert.IsType<McpToolCallResult>(denied!.Result);
        Assert.True(callResult.IsError);
        Assert.Contains("权限不足", callResult.Content[0].Text);

        // Standard 模式下调用 Full 工具（delete_version）也必须被拦截
        settings.Current.McpPermissionLevel = McpPermissionLevel.Standard;
        var deniedFull = await engine.HandleAsync(new JsonRpcRequest
        {
            Id = 11,
            Method = "tools/call",
            Params = new JsonObject
            {
                ["name"] = "delete_version",
                ["arguments"] = new JsonObject
                {
                    ["version_id"] = "demo",
                    ["confirm_version_id"] = "demo",
                },
            },
        });
        var fullResult = Assert.IsType<McpToolCallResult>(deniedFull!.Result);
        Assert.True(fullResult.IsError);
        Assert.Contains("权限不足", fullResult.Content[0].Text);

        // 审计日志应完整记录上述两次调用
        var recent = audit.GetRecent();
        Assert.True(recent.Count >= 2);
        Assert.Equal("delete_version", recent[0].ToolName);
        Assert.False(recent[0].Succeeded);
    }
}
