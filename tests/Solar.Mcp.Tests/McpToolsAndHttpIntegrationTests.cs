using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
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

public sealed class McpToolsAndHttpIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _mcDir;
    private readonly ServiceProvider _sp;

    public McpToolsAndHttpIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SolarMcpInt_" + Guid.NewGuid().ToString("N")[..8]);
        _mcDir = Path.Combine(_tempRoot, ".minecraft");
        Directory.CreateDirectory(_mcDir);

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSolarCore(_tempRoot);
        services.AddSolarMcp();
        _sp = services.BuildServiceProvider();

        var settings = _sp.GetRequiredService<ISettingsService>();
        settings.Current.MinecraftDirectory = _mcDir;
        settings.Current.CurseForgeApiKey = "super-secret-cf-key-12345";
        settings.Current.McpAuthToken = McpTokenGenerator.GenerateToken();
        settings.Current.McpPermissionLevel = McpPermissionLevel.Standard;

        SeedDemoVersion();
    }

    private void SeedDemoVersion()
    {
        var verDir = Path.Combine(_mcDir, "versions", "1.21.4-Fabric");
        var modsDir = Path.Combine(verDir, "mods");
        var crashDir = Path.Combine(verDir, "crash-reports");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(crashDir);
        Directory.CreateDirectory(Path.Combine(verDir, ".solar"));

        File.WriteAllText(
            Path.Combine(verDir, "1.21.4-Fabric.json"),
            """
            {
              "id": "1.21.4-Fabric",
              "inheritsFrom": "1.21.4",
              "type": "release",
              "mainClass": "net.fabricmc.loader.impl.launch.knot.KnotClient",
              "libraries": [
                { "name": "net.fabricmc:fabric-loader:0.16.9" }
              ]
            }
            """);

        File.WriteAllText(
            Path.Combine(verDir, ".solar", "version.json"),
            """{"versionIsolation":true,"isModable":true,"loaderInstalled":true}""");

        File.WriteAllBytes(Path.Combine(modsDir, "sodium-fabric-0.6.0.jar"), [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        File.WriteAllBytes(Path.Combine(modsDir, "iris-fabric-1.8.0.jar"), [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);

        File.WriteAllText(
            Path.Combine(crashDir, "crash-2026-12-28-client.txt"),
            """
            ---- Minecraft Crash Report ----
            java.lang.OutOfMemoryError: Java heap space
            Suspected Mods:
            	Sodium (sodium)
            """);
    }

    public void Dispose()
    {
        _sp.GetRequiredService<McpHttpServer>().Stop();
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
    public async Task CoreTools_EndToEnd_VersionModToggleCrashAndSecretRedaction()
    {
        var engine = _sp.GetRequiredService<McpServerEngine>();

        // 1. 列出版本
        var listVersions = await CallToolAsync(engine, "list_versions", new JsonObject());
        Assert.True(listVersions.IsError != true);
        Assert.Contains("1.21.4-Fabric", listVersions.Content[0].Text);

        // 2. 批量禁用 Mod（二分法核心能力）
        var disable = await CallToolAsync(engine, "toggle_content", new JsonObject
        {
            ["version_id"] = "1.21.4-Fabric",
            ["kind"] = "mods",
            ["file_names"] = new JsonArray("sodium-fabric-0.6.0.jar", "iris-fabric-1.8.0.jar"),
            ["enabled"] = false,
        });
        Assert.True(disable.IsError != true);
        Assert.Contains("sodium-fabric-0.6.0.jar.disabled", disable.Content[0].Text);
        Assert.Contains("iris-fabric-1.8.0.jar.disabled", disable.Content[0].Text);

        // 3. 重新启用单个 Mod
        var enableOne = await CallToolAsync(engine, "toggle_content", new JsonObject
        {
            ["version_id"] = "1.21.4-Fabric",
            ["kind"] = "mods",
            ["file_names"] = new JsonArray("sodium-fabric-0.6.0.jar"),
            ["enabled"] = true,
        });
        Assert.True(enableOne.IsError != true);
        Assert.True(File.Exists(Path.Combine(_mcDir, "versions", "1.21.4-Fabric", "mods", "sodium-fabric-0.6.0.jar")));

        // 4. 修改版本独立设置（内存与 JVM 参数）
        var updateVer = await CallToolAsync(engine, "update_version_settings", new JsonObject
        {
            ["version_id"] = "1.21.4-Fabric",
            ["max_memory_mb"] = 6144,
            ["extra_jvm_arguments"] = "-XX:+UseG1GC",
        });
        Assert.True(updateVer.IsError != true);

        var verDetail = await CallToolAsync(engine, "get_version", new JsonObject { ["version_id"] = "1.21.4-Fabric" });
        Assert.Contains("6144", verDetail.Content[0].Text);
        Assert.Contains("-XX:+UseG1GC", verDetail.Content[0].Text);

        // 5. 离线崩溃诊断应识别 OOM 与疑似模组 Sodium
        var crash = await CallToolAsync(engine, "analyze_crash", new JsonObject { ["version_id"] = "1.21.4-Fabric" });
        Assert.True(crash.IsError != true);
        Assert.Contains("OutOfMemory", crash.Content[0].Text);
        Assert.Contains("sodium", crash.Content[0].Text, StringComparison.OrdinalIgnoreCase);

        // 6. 读取全局设置绝不暴露 CurseForgeApiKey 或 McpAuthToken 原文
        var launcherSettings = await CallToolAsync(engine, "get_launcher_settings", new JsonObject());
        Assert.DoesNotContain("super-secret-cf-key-12345", launcherSettings.Content[0].Text);
        Assert.DoesNotContain(_sp.GetRequiredService<ISettingsService>().Current.McpAuthToken!, launcherSettings.Content[0].Text);
        Assert.Contains("\"hasCurseForgeApiKey\": true", launcherSettings.Content[0].Text);
    }

    [Fact]
    public async Task JobManager_TracksCompletionAndCancellation()
    {
        var jobs = _sp.GetRequiredService<McpJobManager>();

        var doneJob = jobs.StartJob("test", "快速任务", ctx =>
        {
            ctx.Report("working", "进行中", 0.5);
            return Task.FromResult<object?>(new { ok = true });
        });

        McpJobSnapshot? snap = null;
        for (var i = 0; i < 40; i++)
        {
            snap = jobs.GetJob(doneJob.JobId);
            if (snap?.State == McpJobState.Succeeded)
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.Equal(McpJobState.Succeeded, snap?.State);

        var longJob = jobs.StartJob("test_cancel", "可取消任务", async ctx =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ctx.CancellationToken);
            return null;
        });

        Assert.True(jobs.CancelJob(longJob.JobId));
        for (var i = 0; i < 40; i++)
        {
            snap = jobs.GetJob(longJob.JobId);
            if (snap?.State == McpJobState.Cancelled)
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.Equal(McpJobState.Cancelled, snap?.State);
    }

    [Fact]
    public async Task HttpServer_EnforcesBearerAuthAndServesStreamableHttpMcp()
    {
        var port = AllocateFreePort();
        var settings = _sp.GetRequiredService<ISettingsService>();
        var token = settings.Current.McpAuthToken!;
        var server = _sp.GetRequiredService<McpHttpServer>();

        server.Start(port);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };

            // 1. 无鉴权密钥 -> 401
            using var unauthResp = await http.PostAsync(
                "mcp",
                new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            // 2. 错误密钥 -> 401
            using var badAuthReq = new HttpRequestMessage(HttpMethod.Post, "mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"),
            };
            badAuthReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-key");
            using var badAuthResp = await http.SendAsync(badAuthReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badAuthResp.StatusCode);

            // 3. 跨站 Origin -> 403
            using var crossOriginReq = new HttpRequestMessage(HttpMethod.Post, "mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"),
            };
            crossOriginReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            crossOriginReq.Headers.Add("Origin", "https://evil.example");
            using var crossOriginResp = await http.SendAsync(crossOriginReq);
            Assert.Equal(HttpStatusCode.Forbidden, crossOriginResp.StatusCode);

            // 4. 正确密钥 initialize -> 200 + Mcp-Session-Id
            using var initReq = new HttpRequestMessage(HttpMethod.Post, "mcp")
            {
                Content = new StringContent(
                    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""",
                    Encoding.UTF8,
                    "application/json"),
            };
            initReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var initResp = await http.SendAsync(initReq);
            Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
            Assert.True(initResp.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues));
            var sessionId = sessionValues.First();
            var initBody = await initResp.Content.ReadAsStringAsync();
            Assert.Contains("solar-launcher", initBody);

            // 5. notifications/initialized -> 202
            using var notifReq = new HttpRequestMessage(HttpMethod.Post, "mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Encoding.UTF8, "application/json"),
            };
            notifReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            notifReq.Headers.Add("Mcp-Session-Id", sessionId);
            using var notifResp = await http.SendAsync(notifReq);
            Assert.Equal(HttpStatusCode.Accepted, notifResp.StatusCode);

            // 6. 调用 tools/call list_versions -> 200 返回真实版本
            using var callReq = new HttpRequestMessage(HttpMethod.Post, "mcp")
            {
                Content = new StringContent(
                    """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"list_versions","arguments":{}}}""",
                    Encoding.UTF8,
                    "application/json"),
            };
            callReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            callReq.Headers.Add("Mcp-Session-Id", sessionId);
            using var callResp = await http.SendAsync(callReq);
            Assert.Equal(HttpStatusCode.OK, callResp.StatusCode);
            var callBody = await callResp.Content.ReadAsStringAsync();
            Assert.Contains("1.21.4-Fabric", callBody);

            // 7. DELETE 结束会话 -> 204
            using var delReq = new HttpRequestMessage(HttpMethod.Delete, "mcp");
            delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            delReq.Headers.Add("Mcp-Session-Id", sessionId);
            using var delResp = await http.SendAsync(delReq);
            Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
        }
        finally
        {
            server.Stop();
        }
    }

    private static async Task<McpToolCallResult> CallToolAsync(McpServerEngine engine, string name, JsonObject args)
    {
        var resp = await engine.HandleAsync(new JsonRpcRequest
        {
            Id = 1,
            Method = "tools/call",
            Params = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = args,
            },
        });
        Assert.NotNull(resp);
        Assert.Null(resp!.Error);
        return Assert.IsType<McpToolCallResult>(resp.Result);
    }

    private static int AllocateFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
