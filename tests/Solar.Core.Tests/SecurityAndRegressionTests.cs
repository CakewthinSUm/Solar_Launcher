using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Accounts;
using Solar.Core.Download;
using Solar.Core.Java;
using Solar.Core.Json;
using Solar.Core.Minecraft;
using Solar.Core.Models;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Security;
using Solar.Core.Settings;
using Solar.Core.Text;
using Solar.Core.Versions;
using Xunit;

namespace Solar.Core.Tests;

public sealed class SecurityAndRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "solar-reg-" + Guid.NewGuid().ToString("N")[..8]);

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData(@"..\..\evil.exe")]
    [InlineData("sub/mod.jar")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    public void ModInstallerRejectsUnsafeRemoteFilenames(string badName)
    {
        var dir = Path.Combine(_root, "mods");
        Assert.Throws<InvalidOperationException>(() => ModInstaller.ResolveSafeFilePath(dir, badName));
    }

    [Fact]
    public void ModInstallerRejectsParentTraversalWorldName()
    {
        var paths = new AppPaths(_root);
        var mc = new MinecraftPaths(paths, new StubSettings());
        var installer = new ModInstaller(mc, new NoopDownloader(), NullLogger<ModInstaller>.Instance);

        Assert.Throws<InvalidOperationException>(
            () => installer.GetContentDirectory(null, ModProjectType.DataPack, ".."));
    }

    [Fact]
    public void BuildIdGuardsReservedNamesAndTrailingDotAfterTruncation()
    {
        Assert.NotEqual("CON", VersionScanner.BuildId("CON"), StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual("nul.txt", VersionScanner.BuildId("nul.txt"), StringComparer.OrdinalIgnoreCase);

        var longWithDot = new string('a', 63) + ".extra";
        var id = VersionScanner.BuildId(longWithDot);
        Assert.False(id.EndsWith('.'));
        Assert.True(id.Length <= 64);
    }

    [Fact]
    public void VersionScannerSortsReleaseNewerThanPrereleaseAndDetectsRenamedForge()
    {
        var paths = new AppPaths(_root);
        var mc = new MinecraftPaths(paths, new StubSettings());
        var scanner = new VersionScanner(mc, NullLogger<VersionScanner>.Instance);

        var preDir = mc.GetVersionDirectory("1.21.4-pre1");
        Directory.CreateDirectory(preDir);
        File.WriteAllText(
            Path.Combine(preDir, "1.21.4-pre1.json"),
            """{"id":"1.21.4-pre1","type":"snapshot","mainClass":"net.minecraft.client.main.Main"}""");

        var relDir = mc.GetVersionDirectory("1.21.4");
        Directory.CreateDirectory(relDir);
        File.WriteAllText(
            Path.Combine(relDir, "1.21.4.json"),
            """{"id":"1.21.4","type":"release","mainClass":"net.minecraft.client.main.Main"}""");

        var forgeDir = mc.GetVersionDirectory("My Survival");
        Directory.CreateDirectory(forgeDir);
        File.WriteAllText(
            Path.Combine(forgeDir, "My Survival.json"),
            """
            {
              "id": "My Survival",
              "inheritsFrom": "1.20.1",
              "mainClass": "cpw.mods.bootstraplauncher.BootstrapLauncher",
              "libraries": [{ "name": "net.minecraftforge:forge:1.20.1-47.2.0" }]
            }
            """);

        var scanned = scanner.Scan();
        var relIndex = scanned.ToList().FindIndex(v => v.VersionId == "1.21.4");
        var preIndex = scanned.ToList().FindIndex(v => v.VersionId == "1.21.4-pre1");
        Assert.True(relIndex >= 0 && preIndex >= 0 && relIndex < preIndex);

        var renamedForge = Assert.Single(scanned, v => v.VersionId == "My Survival");
        Assert.Equal(ModLoader.Forge, renamedForge.Loader);
    }

    [Fact]
    public void MarkdownLitePreservesCodeBlocksVerbatim()
    {
        var md = "```java\nList<String> items = new ArrayList<>();\n```";
        var blocks = MarkdownLite.Parse(md);

        var code = Assert.Single(blocks);
        Assert.Equal(MarkdownBlockKind.Code, code.Kind);
        Assert.Contains("List<String>", code.Text);
    }

    [Fact]
    public void JavaRequirementsHonorsSnapshotJavaVersion()
    {
        var instance = new GameVersion { Id = "24w14a", MinecraftVersion = "24w14a" };
        var resolved = new ResolvedVersion
        {
            Detail = new VersionDetail
            {
                Id = "24w14a",
                JavaVersion = new JavaVersionInfo { Component = "java-runtime-delta", MajorVersion = 21 },
            },
            Chain = [],
        };

        var req = JavaRequirements.For(instance, resolved);
        Assert.Equal(21, req.MinMajor);
    }

    [Fact]
    public void MirrorRewritingPreservesMirrorBaseSubpath()
    {
        var handler = new MirrorRewritingHandler(MirrorRewritingHandler.ParseMirror("https://mirror.example.com/mc"));
        var rewritten = handler.Rewrite(new Uri("https://libraries.minecraft.net/com/example/a.jar"));

        Assert.Equal("https://mirror.example.com/mc/maven/com/example/a.jar", rewritten.AbsoluteUri);
    }

    [Fact]
    public void SolarJsonCompactProducesSingleLineJson()
    {
        var json = JsonSerializer.Serialize(new { a = 1, b = "x" }, SolarJson.Compact);
        Assert.DoesNotContain("\n", json);
    }

    [Fact]
    public void ProtectedJsonStorageEncryptsOnDiskAndReadsLegacyPlaintext()
    {
        var path = Path.Combine(_root, "msa-accounts.json");
        var storage = new ProtectedJsonStorage(path);

        // 1. 写入后落盘应为 DPAPI 密文，不含明文令牌
        var node = JsonNode.Parse("""{"account":{"accessToken":"secret-mc-token-123"}}""");
        storage.Write(node, null);

        var raw = File.ReadAllBytes(path);
        Assert.True(ProtectedJsonStorage.IsProtectedPayload(raw));
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain("secret-mc-token-123", System.Text.Encoding.UTF8.GetString(raw));
        }

        // 2. 密文能正确还原
        var restored = storage.ReadAsJsonNode();
        Assert.Equal("secret-mc-token-123", restored?["account"]?["accessToken"]?.GetValue<string>());

        // 3. 向后兼容读取旧版明文 JSON
        File.WriteAllText(path, """{"legacy":{"accessToken":"old-plain-token"}}""");
        var legacy = storage.ReadAsJsonNode();
        Assert.Equal("old-plain-token", legacy?["legacy"]?["accessToken"]?.GetValue<string>());

        // 4. 损坏文件优雅返回 null 不抛异常
        File.WriteAllBytes(path, "SOLAR_DPAPI\0not-valid-cipher"u8.ToArray());
        Assert.Null(storage.ReadAsJsonNode());
    }

    [Fact]
    public async Task SettingsServiceEncryptsCurseForgeApiKeyOnDiskAndSupportsLegacyPlaintext()
    {
        var paths = new AppPaths(_root);
        var service = new SettingsService(paths);
        service.Current.CurseForgeApiKey = "cf-secret-api-key-999";
        await service.SaveAsync();

        // 内存中保持明文
        Assert.Equal("cf-secret-api-key-999", service.Current.CurseForgeApiKey);

        // 磁盘文件中已加密（Windows 下带 dpapi: 前缀且不含明文 Key）
        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("dpapi:", rawJson);
            Assert.DoesNotContain("cf-secret-api-key-999", rawJson);
        }

        // 重新加载后还原为明文
        var reloaded = new SettingsService(paths);
        await reloaded.LoadAsync();
        Assert.Equal("cf-secret-api-key-999", reloaded.Current.CurseForgeApiKey);

        // 向后兼容旧版明文 settings.json
        await File.WriteAllTextAsync(paths.SettingsFile, """{"CurseForgeApiKey":"legacy-plain-key"}""");
        var legacy = new SettingsService(paths);
        await legacy.LoadAsync();
        Assert.Equal("legacy-plain-key", legacy.Current.CurseForgeApiKey);
    }

    [Fact]
    public void AppPathsConsolidatesCredentialFilesUnderDataDirectory()
    {
        var testPaths = new AppPaths(_root);
        Assert.True(testPaths.IsTestMode);
        Assert.Equal(Path.Combine(testPaths.Data, "msal-cache.bin"), testPaths.MsalCacheFile);
        Assert.Equal(Path.Combine(testPaths.Data, "msa-accounts.json"), testPaths.MsaAccountsFile);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class StubSettings : ISettingsService
    {
        public LauncherSettings Current { get; } = new();
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopDownloader : IModFileDownloader
    {
        public Task DownloadAsync(ModFile file, string targetPath, CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
