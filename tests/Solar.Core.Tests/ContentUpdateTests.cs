using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Content;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Versions;
using Xunit;

namespace Solar.Core.Tests;

public sealed class ContentUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solar-upd-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _paths;

    public ContentUpdateTests()
    {
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
    }

    [Fact]
    public void EvaluateUpdateSelectsOnlyMatchingMcVersionAndLoader()
    {
        var baseTime = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var current = new ContentOnlineMatch(
            Project: SampleProject(ModProjectType.Mod),
            VersionId: "v1",
            VersionNumber: "1.0.0",
            PublishedAt: baseTime,
            ReleaseType: ModReleaseType.Release);

        var candidates = new List<ModVersion>
        {
            // 更新但 MC 版本不匹配
            Version("v-wrong-mc", "2.0.0", "wrong-mc.jar", ["1.21.5"], [ModLoader.Fabric], baseTime.AddDays(30)),
            // 更新但加载器不匹配
            Version("v-wrong-loader", "1.9.0", "wrong-loader.jar", ["1.21.4"], [ModLoader.NeoForge], baseTime.AddDays(25)),
            // 更新但缺少加载器标记（严格模式应跳过）
            Version("v-no-loader", "1.8.0", "no-loader.jar", ["1.21.4"], [], baseTime.AddDays(20)),
            // 适配当前 1.21.4 + Fabric 的 Beta（当前为 Release，应跳过）
            Version("v-beta", "1.3.0-beta.1", "beta.jar", ["1.21.4"], [ModLoader.Fabric], baseTime.AddDays(15), ModReleaseType.Beta),
            // 真正应该选中的版本
            Version("v2", "1.2.0", "sodium-1.2.0.jar", ["1.21.4"], [ModLoader.Fabric], baseTime.AddDays(10)),
            // 当前版本
            Version("v1", "1.0.0", "sodium-1.0.0.jar", ["1.21.4"], [ModLoader.Fabric], baseTime),
        };

        var result = ContentUpdateService.EvaluateUpdate(
            candidates,
            ContentKind.Mods,
            mcVersion: "1.21.4",
            loader: ModLoader.Fabric,
            currentSha1: "oldsha",
            onlineMatch: current);

        Assert.Equal(ContentUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal("v2", result.Candidate!.Id);
        Assert.Equal("1.2.0", result.Candidate.VersionNumber);
    }

    [Fact]
    public void EvaluateUpdateReportsUpToDateWhenOnlyIncompatibleVersionsAreNewer()
    {
        var baseTime = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var current = new ContentOnlineMatch(
            Project: SampleProject(ModProjectType.Mod),
            VersionId: "v1",
            VersionNumber: "1.0.0",
            PublishedAt: baseTime,
            ReleaseType: ModReleaseType.Release);

        var candidates = new List<ModVersion>
        {
            Version("v-newer-mc", "2.0.0", "new.jar", ["1.21.5"], [ModLoader.Fabric], baseTime.AddDays(20)),
            Version("v-newer-forge", "1.5.0", "forge.jar", ["1.21.4"], [ModLoader.Forge], baseTime.AddDays(10)),
            Version("v1", "1.0.0", "old.jar", ["1.21.4"], [ModLoader.Fabric], baseTime),
        };

        var result = ContentUpdateService.EvaluateUpdate(
            candidates,
            ContentKind.Mods,
            mcVersion: "1.21.4",
            loader: ModLoader.Fabric,
            currentSha1: "oldsha",
            onlineMatch: current);

        Assert.Equal(ContentUpdateStatus.UpToDate, result.Status);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void EvaluateUpdateDoesNotDowngradeNewerInstalledVersion()
    {
        var baseTime = new DateTimeOffset(2025, 2, 10, 0, 0, 0, TimeSpan.Zero);
        var current = new ContentOnlineMatch(
            Project: SampleProject(ModProjectType.Mod),
            VersionId: "v-cur",
            VersionNumber: "2.0.0",
            PublishedAt: baseTime,
            ReleaseType: ModReleaseType.Release);

        var candidates = new List<ModVersion>
        {
            Version("v-old", "1.0.0", "old.jar", ["1.21.4"], [ModLoader.Fabric], baseTime.AddDays(-10)),
        };

        var result = ContentUpdateService.EvaluateUpdate(
            candidates,
            ContentKind.Mods,
            mcVersion: "1.21.4",
            loader: ModLoader.Fabric,
            currentSha1: "cursha",
            onlineMatch: current);

        Assert.Equal(ContentUpdateStatus.UpToDate, result.Status);
    }

    [Fact]
    public void EvaluateUpdateAllowsBetaToUpgradeToBetaOrRelease()
    {
        var baseTime = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var current = new ContentOnlineMatch(
            Project: SampleProject(ModProjectType.Mod),
            VersionId: "v1-beta",
            VersionNumber: "1.0.0-beta.1",
            PublishedAt: baseTime,
            ReleaseType: ModReleaseType.Beta);

        var candidates = new List<ModVersion>
        {
            Version("v2-alpha", "2.0.0-alpha.1", "alpha.jar", ["1.21.4"], [ModLoader.Fabric], baseTime.AddDays(5), ModReleaseType.Alpha),
            Version("v1-beta2", "1.0.0-beta.2", "beta2.jar", ["1.21.4"], [ModLoader.Fabric], baseTime.AddDays(3), ModReleaseType.Beta),
        };

        var result = ContentUpdateService.EvaluateUpdate(
            candidates,
            ContentKind.Mods,
            mcVersion: "1.21.4",
            loader: ModLoader.Fabric,
            currentSha1: "sha",
            onlineMatch: current);

        Assert.Equal(ContentUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal("v1-beta2", result.Candidate!.Id);
    }

    [Fact]
    public void EvaluateUpdateMatchesShaderPackByMcVersionWithoutLoader()
    {
        var baseTime = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var current = new ContentOnlineMatch(
            Project: SampleProject(ModProjectType.Shader),
            VersionId: "r5.2",
            VersionNumber: "r5.2",
            PublishedAt: baseTime,
            ReleaseType: ModReleaseType.Release);

        var candidates = new List<ModVersion>
        {
            Version("r5.4", "r5.4", "shader-5.4.zip", ["1.21.5"], [], baseTime.AddDays(20)),
            Version("r5.3", "r5.3", "shader-5.3.zip", ["1.21.3", "1.21.4"], [], baseTime.AddDays(5)),
        };

        var result = ContentUpdateService.EvaluateUpdate(
            candidates,
            ContentKind.ShaderPacks,
            mcVersion: "1.21.4",
            loader: null,
            currentSha1: "old",
            onlineMatch: current);

        Assert.Equal(ContentUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal("r5.3", result.Candidate!.Id);
    }

    [Fact]
    public async Task CheckUpdateRejectsVanillaVersionForMods()
    {
        var service = new ContentUpdateService(
            new FakeCatalog([]),
            new FakeDownloader(_ => []),
            new ContentMetadataReader(_paths),
            NullLogger<ContentUpdateService>.Instance);

        var vanilla = new GameVersion { Id = "1.21.4", MinecraftVersion = "1.21.4", Loader = ModLoader.Vanilla };
        var pack = new ContentPack("test.jar", Path.Combine(_root, "test.jar"), false, 10, DateTimeOffset.UtcNow);
        var match = new ContentOnlineMatch(SampleProject(ModProjectType.Mod), VersionId: "v1");

        var result = await service.CheckUpdateAsync(ContentKind.Mods, vanilla, pack, ContentMetadata.Empty, match);

        Assert.Equal(ContentUpdateStatus.UnsupportedEnvironment, result.Status);
    }

    [Fact]
    public async Task ApplyUpdatePreservesDisabledSuffixAndRemovesOldFile()
    {
        var gameDir = Path.Combine(_root, "instance");
        var modsDir = Path.Combine(gameDir, "mods");
        Directory.CreateDirectory(modsDir);
        var oldPath = Path.Combine(modsDir, "demo-1.0.0.jar.disabled");
        File.WriteAllText(oldPath, "old-content");

        var newBytes = Encoding.UTF8.GetBytes("new-content");
        var newSha1 = Convert.ToHexString(SHA1.HashData(newBytes)).ToLowerInvariant();
        var targetVersion = Version("v2", "2.0.0", "demo-2.0.0.jar", ["1.21.4"], [ModLoader.Fabric], DateTimeOffset.UtcNow, sha1: newSha1);

        var service = new ContentUpdateService(
            new FakeCatalog([]),
            new FakeDownloader(_ => newBytes),
            new ContentMetadataReader(_paths),
            NullLogger<ContentUpdateService>.Instance);

        var currentPack = new ContentPack("demo-1.0.0.jar.disabled", oldPath, false, 11, DateTimeOffset.UtcNow);
        var currentMatch = new ContentOnlineMatch(SampleProject(ModProjectType.Mod), VersionId: "v1", VersionNumber: "1.0.0");

        var applied = await service.ApplyUpdateAsync(ContentKind.Mods, gameDir, currentPack, currentMatch, targetVersion);

        Assert.False(File.Exists(oldPath));
        Assert.True(applied.Pack.IsDisabled);
        Assert.Equal("demo-2.0.0.jar.disabled", applied.Pack.Name);
        Assert.Equal(newBytes, File.ReadAllBytes(applied.Pack.FullPath));
        Assert.Equal("v2", applied.OnlineMatch.VersionId);
        Assert.Equal(newSha1, applied.Metadata.Sha1);

        var expectedBackup = Path.Combine(modsDir, "demo-1.0.0.jar.bak");
        Assert.True(File.Exists(expectedBackup));
        Assert.Equal("old-content", File.ReadAllText(expectedBackup));
        Assert.NotNull(applied.ArchivedBackupPaths);
        Assert.Contains(expectedBackup, applied.ArchivedBackupPaths);
    }

    [Fact]
    public async Task ApplyUpdateKeepsOldFileWhenDownloadFails()
    {
        var gameDir = Path.Combine(_root, "instance-fail");
        var modsDir = Path.Combine(gameDir, "mods");
        Directory.CreateDirectory(modsDir);
        var oldPath = Path.Combine(modsDir, "demo-1.0.0.jar");
        File.WriteAllText(oldPath, "keep-me");

        var targetVersion = Version("v2", "2.0.0", "demo-2.0.0.jar", ["1.21.4"], [ModLoader.Fabric], DateTimeOffset.UtcNow);
        var service = new ContentUpdateService(
            new FakeCatalog([]),
            new FakeDownloader(_ => throw new IOException("network error")),
            new ContentMetadataReader(_paths),
            NullLogger<ContentUpdateService>.Instance);

        var currentPack = new ContentPack("demo-1.0.0.jar", oldPath, false, 7, DateTimeOffset.UtcNow);
        var currentMatch = new ContentOnlineMatch(SampleProject(ModProjectType.Mod), VersionId: "v1");

        await Assert.ThrowsAsync<IOException>(
            () => service.ApplyUpdateAsync(ContentKind.Mods, gameDir, currentPack, currentMatch, targetVersion));

        Assert.True(File.Exists(oldPath));
        Assert.Equal("keep-me", File.ReadAllText(oldPath));
        Assert.Single(Directory.GetFiles(modsDir));
    }

    [Fact]
    public void ShouldIncludeInUpdateFiltersDisabledWhenOnlyEnabledIsTrue()
    {
        var enabledMod = new ContentPack("sodium.jar", @"C:\mods\sodium.jar", IsDirectory: false, 100, DateTimeOffset.UtcNow);
        var disabledMod = new ContentPack("iris.jar.disabled", @"C:\mods\iris.jar.disabled", IsDirectory: false, 100, DateTimeOffset.UtcNow);
        var folderPack = new ContentPack("unpacked", @"C:\resourcepacks\unpacked", IsDirectory: true, 0, DateTimeOffset.UtcNow);

        Assert.True(ContentUpdateService.ShouldIncludeInUpdate(enabledMod, onlyEnabled: true));
        Assert.False(ContentUpdateService.ShouldIncludeInUpdate(disabledMod, onlyEnabled: true));
        Assert.False(ContentUpdateService.ShouldIncludeInUpdate(folderPack, onlyEnabled: true));

        Assert.True(ContentUpdateService.ShouldIncludeInUpdate(enabledMod, onlyEnabled: false));
        Assert.True(ContentUpdateService.ShouldIncludeInUpdate(disabledMod, onlyEnabled: false));
        Assert.False(ContentUpdateService.ShouldIncludeInUpdate(folderPack, onlyEnabled: false));
    }

    private static ModProject SampleProject(ModProjectType type) => new()
    {
        Source = ModSource.Modrinth,
        ProjectType = type,
        Id = "proj1",
        Title = "Demo",
    };

    private static ModVersion Version(
        string id,
        string versionNumber,
        string fileName,
        IReadOnlyList<string> gameVersions,
        IReadOnlyList<ModLoader> loaders,
        DateTimeOffset publishedAt,
        ModReleaseType releaseType = ModReleaseType.Release,
        string? sha1 = null) => new()
    {
        Source = ModSource.Modrinth,
        Id = id,
        ProjectId = "proj1",
        Name = versionNumber,
        VersionNumber = versionNumber,
        File = new ModFile(fileName, "https://example.com/" + fileName, sha1, 100),
        GameVersions = gameVersions,
        Loaders = loaders,
        ReleaseType = releaseType,
        PublishedAt = publishedAt,
    };

    private sealed class FakeCatalog(IReadOnlyList<ModVersion> versions) : IModCatalogService
    {
        public Task<ModSearchPage> SearchAsync(ModSearchQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ModProject> GetProjectAsync(ModSource source, string projectId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ModVersion>> GetVersionsAsync(ModSource source, string projectId, ModVersionQuery query, CancellationToken ct = default) =>
            Task.FromResult(versions);

        public Task<IReadOnlyList<ModCategory>> GetCategoriesAsync(ModSource source, ModProjectType type = ModProjectType.Mod, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ModInstallPlan> BuildInstallPlanAsync(ModProject project, ModVersion version, string? gameVersion, ModLoader? loader, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDownloader(Func<ModFile, byte[]> provider) : IModFileDownloader
    {
        public Task DownloadAsync(ModFile file, string targetPath, CancellationToken ct = default)
        {
            var bytes = provider(file);
            File.WriteAllBytes(targetPath, bytes);
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
