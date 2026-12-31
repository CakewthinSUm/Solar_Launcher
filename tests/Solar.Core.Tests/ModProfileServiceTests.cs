using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Content;
using Solar.Core.Launch;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;
using Xunit;

namespace Solar.Core.Tests;

public sealed class ModProfileServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solar-prof-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _modsDir;
    private readonly string _libraryDir;

    public ModProfileServiceTests()
    {
        _modsDir = Path.Combine(_root, "mods");
        _libraryDir = ContentFolders.GetModsLibraryDirectory(_root);
        Directory.CreateDirectory(_modsDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void SwitchProfileMovesInactiveModsToLibraryAndKeepsSharedModsUntouched()
    {
        WriteDummyJar(Path.Combine(_modsDir, "sodium-1.21.4.jar"), "sodium", "1.21.4");
        WriteDummyJar(Path.Combine(_modsDir, "litematica-1.21.4.jar"), "litematica", "1.0");
        WriteDummyJar(Path.Combine(_modsDir, "create-1.20.1.jar"), "create", "0.5.1");

        var service = new ModProfileService();
        var tech = service.CreateProfile(
            _root,
            "生电",
            "1.21.4",
            ModLoader.Fabric,
            [
                new ModProfileEntry { FileName = "sodium-1.21.4.jar", ModId = "sodium" },
                new ModProfileEntry { FileName = "litematica-1.21.4.jar", ModId = "litematica" },
            ]);
        var build = service.CreateProfile(
            _root,
            "建筑",
            "1.21.4",
            ModLoader.Fabric,
            [
                new ModProfileEntry { FileName = "sodium-1.21.4.jar", ModId = "sodium" },
                new ModProfileEntry { FileName = "create-1.20.1.jar", ModId = "create" },
            ]);

        var firstSwitch = service.SwitchProfile(_root, tech.Id);
        Assert.Equal(tech.Id, firstSwitch.ActiveProfileId);
        Assert.Equal(1, firstSwitch.DisabledCount);
        Assert.Equal(2, firstSwitch.UnchangedCount);
        Assert.True(File.Exists(Path.Combine(_modsDir, "sodium-1.21.4.jar")));
        Assert.True(File.Exists(Path.Combine(_modsDir, "litematica-1.21.4.jar")));
        Assert.False(File.Exists(Path.Combine(_modsDir, "create-1.20.1.jar")));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "create-1.20.1.jar")));

        var secondSwitch = service.SwitchProfile(_root, build.Id);
        Assert.Equal(build.Id, secondSwitch.ActiveProfileId);
        Assert.Equal(1, secondSwitch.EnabledCount);
        Assert.Equal(1, secondSwitch.DisabledCount);
        Assert.Equal(1, secondSwitch.UnchangedCount);
        Assert.True(File.Exists(Path.Combine(_modsDir, "sodium-1.21.4.jar")));
        Assert.True(File.Exists(Path.Combine(_modsDir, "create-1.20.1.jar")));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "litematica-1.21.4.jar")));
        Assert.Empty(secondSwitch.MissingFiles);
    }

    [Fact]
    public void SwitchProfileHandlesMultiVersionCoexistenceByExactFileName()
    {
        WriteDummyJar(Path.Combine(_modsDir, "xaero-1.21.4.jar"), "xaerominimap", "25.2");
        WriteDummyJar(Path.Combine(_modsDir, "xaero-1.20.1.jar"), "xaerominimap", "24.6");

        var service = new ModProfileService();
        var p121 = service.CreateProfile(_root, "1.21.4", "1.21.4", ModLoader.Fabric,
            [new ModProfileEntry { FileName = "xaero-1.21.4.jar", ModId = "xaerominimap" }]);
        var p120 = service.CreateProfile(_root, "1.20.1", "1.20.1", ModLoader.Forge,
            [new ModProfileEntry { FileName = "xaero-1.20.1.jar", ModId = "xaerominimap" }]);

        service.SwitchProfile(_root, p121.Id);
        Assert.True(File.Exists(Path.Combine(_modsDir, "xaero-1.21.4.jar")));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "xaero-1.20.1.jar")));

        service.SwitchProfile(_root, p120.Id);
        Assert.True(File.Exists(Path.Combine(_modsDir, "xaero-1.20.1.jar")));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "xaero-1.21.4.jar")));
    }

    [Fact]
    public void CrudAndDuplicateAndDeleteKeepDiskFilesIntact()
    {
        WriteDummyJar(Path.Combine(_modsDir, "a.jar"), "mod_a", "1.0");
        var service = new ModProfileService();

        var created = service.CreateFromCurrentEnabled(
            _root,
            "基础",
            new GameVersion { Id = "v1", MinecraftVersion = "1.21.4", Loader = ModLoader.Fabric },
            activate: true);

        Assert.Single(created.Entries);
        var copy = service.DuplicateProfile(_root, created.Id, "基础副本");
        Assert.NotEqual(created.Id, copy.Id);
        Assert.Single(copy.Entries);

        var updated = service.UpdateProfileMetadata(_root, copy.Id, "改名集", "1.20.1", ModLoader.Forge);
        Assert.Equal("改名集", updated.Name);
        Assert.Equal("1.20.1", updated.MinecraftVersion);
        Assert.Equal(ModLoader.Forge, updated.Loader);

        service.DeleteProfile(_root, created.Id);
        var reloaded = service.Load(_root);
        Assert.Equal(copy.Id, reloaded.ActiveProfileId);
        Assert.Single(reloaded.Profiles);
        Assert.True(File.Exists(Path.Combine(_modsDir, "a.jar")));
    }

    [Fact]
    public void CheckCompatibilityAllowsQuiltForFabricAndWarnsOnMismatch()
    {
        var service = new ModProfileService();
        var fabricProfile = new ModProfile
        {
            Id = "f",
            Name = "Fabric集",
            MinecraftVersion = "1.21.4",
            Loader = ModLoader.Fabric,
        };

        var fabricVersion = new GameVersion { MinecraftVersion = "1.21.4", Loader = ModLoader.Fabric };
        var quiltVersion = new GameVersion { MinecraftVersion = "1.21.4", Loader = ModLoader.Quilt };
        var forgeVersion = new GameVersion { MinecraftVersion = "1.20.1", Loader = ModLoader.Forge };

        Assert.True(service.CheckCompatibility(fabricProfile, fabricVersion).IsCompatible);
        Assert.True(service.CheckCompatibility(fabricProfile, quiltVersion).IsCompatible);
        Assert.False(service.CheckCompatibility(fabricProfile, forgeVersion).IsCompatible);
    }

    [Fact]
    public void SwitchProfileBlocksWhenGameIsRunning()
    {
        WriteDummyJar(Path.Combine(_modsDir, "a.jar"), "mod_a", "1.0");
        var dummyProcess = new GameProcessSession(
            new GameVersion { Id = "v1", MinecraftVersion = "1.21.4" },
            new LaunchedGame(System.Diagnostics.Process.GetCurrentProcess(), Path.Combine(_root, "dummy.log")),
            _root,
            "java",
            2048);

        var manager = new StubProcessManager([dummyProcess]);
        var service = new ModProfileService(manager);
        var p = service.CreateProfile(_root, "测试集", "1.21.4", ModLoader.Fabric, []);

        Assert.Throws<InvalidOperationException>(() => service.SwitchProfile(_root, p.Id));
        Assert.True(File.Exists(Path.Combine(_modsDir, "a.jar")));
    }

    [Fact]
    public void SwitchProfileRollsBackAllMovesWhenFileIsLocked()
    {
        var firstPath = Path.Combine(_modsDir, "a.jar");
        var secondPath = Path.Combine(_modsDir, "b.jar");
        WriteDummyJar(firstPath, "mod_a", "1.0");
        WriteDummyJar(secondPath, "mod_b", "1.0");

        var service = new ModProfileService();
        var original = service.CreateProfile(_root, "原始集", "1.21.4", ModLoader.Fabric,
        [
            new ModProfileEntry { FileName = "a.jar", ModId = "mod_a" },
            new ModProfileEntry { FileName = "b.jar", ModId = "mod_b" },
        ], activate: true);
        var target = service.CreateProfile(_root, "空集", "1.21.4", ModLoader.Fabric, []);

        using (var lockStream = new FileStream(secondPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => service.SwitchProfile(_root, target.Id));
        }

        Assert.True(File.Exists(firstPath));
        Assert.True(File.Exists(secondPath));
        Assert.False(File.Exists(Path.Combine(_libraryDir, "a.jar")));
        Assert.False(File.Exists(Path.Combine(_libraryDir, "b.jar")));
        Assert.Equal(original.Id, service.Load(_root).ActiveProfileId);
    }

    [Fact]
    public void OnFileReplacedSupportsSyncAndForkModes()
    {
        var service = new ModProfileService();
        var p1 = service.CreateProfile(_root, "生电", "1.21.4", ModLoader.Fabric,
            [new ModProfileEntry { FileName = "sodium-0.6.13.jar", ModId = "sodium" }], activate: true);
        var p2 = service.CreateProfile(_root, "建筑", "1.21.4", ModLoader.Fabric,
            [new ModProfileEntry { FileName = "sodium-0.6.13.jar", ModId = "sodium" }], activate: false);

        var forkedCount = service.OnFileReplaced(
            _root, "sodium-0.6.13.jar", "sodium-0.6.14.jar", "sodium", "Sodium", ModProfileUpdateMode.ForkCurrentProfileOnly);
        Assert.Equal(1, forkedCount);

        var afterFork = service.Load(_root);
        Assert.Equal("sodium-0.6.14.jar", afterFork.Profiles.First(p => p.Id == p1.Id).Entries[0].FileName);
        Assert.Equal("sodium-0.6.13.jar", afterFork.Profiles.First(p => p.Id == p2.Id).Entries[0].FileName);

        var syncCount = service.OnFileReplaced(
            _root, "sodium-0.6.13.jar", "sodium-0.6.14.jar", "sodium", "Sodium", ModProfileUpdateMode.SyncAllReferencingProfiles);
        Assert.Equal(1, syncCount);
        var afterSync = service.Load(_root);
        Assert.Equal("sodium-0.6.14.jar", afterSync.Profiles.First(p => p.Id == p2.Id).Entries[0].FileName);
    }

    [Fact]
    public async Task ContentManagerListsLibraryModsAndProtectsSiblingsOnImport()
    {
        var paths = new MinecraftPaths(new AppPaths(_root), new DummySettingsService());
        var manager = new ContentManager(paths);
        var reader = new StubMetadataReader();

        var old120Path = Path.Combine(_modsDir, "sodium-1.20.1.jar");
        WriteDummyJar(old120Path, "sodium", "0.5.11");

        var source121Dir = Path.Combine(_root, "incoming");
        Directory.CreateDirectory(source121Dir);
        var new121Source = Path.Combine(source121Dir, "sodium-1.21.4.jar");
        WriteDummyJar(new121Source, "sodium", "0.6.13");

        var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sodium-1.20.1.jar" };
        var archived = await manager.ImportWithBackupAsync(
            ContentKind.Mods, _root, new121Source, overwrite: false, reader, protectedFiles);

        Assert.Empty(archived);
        Assert.True(File.Exists(Path.Combine(_modsDir, "sodium-1.21.4.jar")));
        Assert.False(File.Exists(old120Path));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "sodium-1.20.1.jar")));

        var listed = manager.List(ContentKind.Mods, _root);
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, p => p.Name == "sodium-1.21.4.jar" && p.IsEnabled && !p.IsInLibrary);
        Assert.Contains(listed, p => p.Name == "sodium-1.20.1.jar" && p.IsDisabled && p.IsInLibrary);

        // 禁用并移回仓库
        var disabled = manager.SetEnabled(ContentKind.Mods, _root, listed.First(p => p.Name == "sodium-1.21.4.jar"), enabled: false, moveToLibraryWhenDisabling: true);
        Assert.True(disabled.IsInLibrary);
        Assert.True(File.Exists(Path.Combine(_libraryDir, "sodium-1.21.4.jar")));
    }

    [Fact]
    public async Task ContentUpdateServiceGuardsCrossVersionAndSupportsForkAndReuse()
    {
        var catalog = new EmptyCatalogService();
        var downloader = new CountingFakeDownloader();
        var reader = new StubMetadataReader();
        var service = new ContentUpdateService(catalog, downloader, reader, NullLogger<ContentUpdateService>.Instance);

        var old120Pack = new ContentPack("sodium-1.20.1.jar", Path.Combine(_modsDir, "sodium-1.20.1.jar"), false, 10, DateTimeOffset.UtcNow);
        var match120 = new ContentOnlineMatch(SampleProject(), GameVersions: ["1.20.1"], Loaders: [ModLoader.Forge]);
        var target121Version = new GameVersion { Id = "v121", MinecraftVersion = "1.21.4", Loader = ModLoader.Fabric };

        var guardResult = await service.CheckUpdateAsync(ContentKind.Mods, target121Version, old120Pack, ContentMetadata.Empty, match120);
        Assert.Equal(ContentUpdateStatus.UnsupportedEnvironment, guardResult.Status);

        // 测试分叉更新保留旧版到 modslibrary/
        var oldPath = Path.Combine(_modsDir, "sodium-0.6.13.jar");
        WriteDummyJar(oldPath, "sodium", "0.6.13");
        var currentPack = new ContentPack("sodium-0.6.13.jar", oldPath, false, new FileInfo(oldPath).Length, DateTimeOffset.UtcNow);
        var currentMatch = new ContentOnlineMatch(SampleProject(), VersionId: "v1", VersionNumber: "0.6.13", GameVersions: ["1.21.4"], Loaders: [ModLoader.Fabric]);
        var nextVersion = new ModVersion
        {
            Source = ModSource.Modrinth,
            Id = "v2",
            ProjectId = "sodium",
            VersionNumber = "0.6.14",
            Name = "0.6.14",
            GameVersions = ["1.21.4"],
            Loaders = [ModLoader.Fabric],
            File = new ModFile("sodium-0.6.14.jar", "https://example.com/sodium-0.6.14.jar", null, 12),
        };

        var applied = await service.ApplyUpdateAsync(
            ContentKind.Mods, _root, currentPack, currentMatch, nextVersion, extraObsoletePacks: null, target121Version, keepOldInLibrary: true);
        Assert.Equal("sodium-0.6.14.jar", applied.Pack.Name);
        Assert.True(File.Exists(Path.Combine(_modsDir, "sodium-0.6.14.jar")));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "sodium-0.6.13.jar")));
        Assert.Empty(applied.ArchivedBackupPaths ?? []);
        Assert.Equal(1, downloader.DownloadCount);

        // 测试零重复下载：仓库里已有 SHA-1 一致的新文件时不再触发 downloader
        var existingBytes = Encoding.UTF8.GetBytes("reusable-jar-content");
        var expectedSha1 = Convert.ToHexString(SHA1.HashData(existingBytes)).ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(_libraryDir, "sodium-0.6.15.jar"), existingBytes);

        var reuseVersion = nextVersion with
        {
            Id = "v3",
            VersionNumber = "0.6.15",
            File = new ModFile("sodium-0.6.15.jar", "https://example.com/sodium-0.6.15.jar", expectedSha1, existingBytes.Length),
        };
        var reused = await service.ApplyUpdateAsync(
            ContentKind.Mods, _root, applied.Pack, applied.OnlineMatch, reuseVersion, extraObsoletePacks: null, target121Version, keepOldInLibrary: false);
        Assert.Equal("sodium-0.6.15.jar", reused.Pack.Name);
        Assert.Equal(1, downloader.DownloadCount); // 未增加下载次数
    }

    [Fact]
    public void KeybindVaultRestoresMissingKeysWithoutOverwritingExisting()
    {
        var optionsPath = Path.Combine(_root, "options.txt");
        File.WriteAllLines(optionsPath,
        [
            "lang:zh_cn",
            "key_key.inventory:key.keyboard.e",
            "key_key.create.toolbelt:key.keyboard.left.alt",
        ]);

        var vault = new KeybindVaultService();
        var captured = vault.CaptureFromOptions(_root);
        Assert.Equal(2, captured);

        // 模拟切到无 Create 的集退出后：create 键被抹掉，inventory 被玩家改成了 i
        File.WriteAllLines(optionsPath,
        [
            "lang:zh_cn",
            "key_key.inventory:key.keyboard.i",
        ]);

        var restored = vault.RestoreMissingToOptions(_root);
        Assert.Equal(1, restored);

        var lines = File.ReadAllLines(optionsPath);
        Assert.Contains("key_key.inventory:key.keyboard.i", lines); // 保留玩家最新修改
        Assert.Contains("key_key.create.toolbelt:key.keyboard.left.alt", lines); // 补回缺失键位
    }

    private static void WriteDummyJar(string path, string modId, string version)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("fabric.mod.json");
        using var writer = new StreamWriter(entry.Open());
        writer.Write($"{{\"schemaVersion\":1,\"id\":\"{modId}\",\"version\":\"{version}\",\"name\":\"{modId}\"}}");
    }

    private static ModProject SampleProject() => new()
    {
        Id = "sodium",
        Slug = "sodium",
        Title = "Sodium",
        Source = ModSource.Modrinth,
        ProjectType = ModProjectType.Mod,
    };

    private sealed class StubProcessManager(IReadOnlyList<GameProcessSession> active) : IGameProcessManager
    {
        public IReadOnlyList<GameProcessSession> ActiveSessions => active;
        public IReadOnlyList<GameProcessSession> RecentSessions => [];
        public event EventHandler<GameProcessSession>? SessionStarted { add { } remove { } }
        public event EventHandler<GameProcessSession>? SessionStateChanged { add { } remove { } }
        public event EventHandler<GameProcessSession>? SessionExited { add { } remove { } }
        public event EventHandler<GameProcessSession>? SessionCrashed { add { } remove { } }
        public GameProcessSession StartSession(LaunchContext context) => throw new NotSupportedException();
        public void MarkRunning(GameProcessSession session) { }
        public Task<CrashAnalysisResult> FailStartupAsync(GameProcessSession session, string failureReason) => throw new NotSupportedException();
    }

    private sealed class DummySettingsService : ISettingsService
    {
        public LauncherSettings Current { get; } = new();
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubMetadataReader : IContentMetadataReader
    {
        public ContentMetadata Read(ContentKind kind, ContentPack pack, bool computeHash = false)
        {
            var id = pack.DisplayName.StartsWith("sodium", StringComparison.OrdinalIgnoreCase) ? "sodium" : pack.DisplayName;
            return new ContentMetadata { ModId = id, Name = id };
        }

        public string? ComputeSha1(ContentPack pack)
        {
            if (!File.Exists(pack.FullPath))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(pack.FullPath);
            return Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
        }
    }

    private sealed class EmptyCatalogService : IModCatalogService
    {
        public Task<ModSearchPage> SearchAsync(ModSearchQuery query, CancellationToken ct = default) =>
            Task.FromResult(new ModSearchPage());
        public Task<ModProject> GetProjectAsync(ModSource source, string projectId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<ModVersion>> GetVersionsAsync(ModSource source, string projectId, ModVersionQuery query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ModVersion>>([]);
        public Task<IReadOnlyList<ModCategory>> GetCategoriesAsync(ModSource source, ModProjectType type = ModProjectType.Mod, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ModCategory>>([]);
        public Task<ModInstallPlan> BuildInstallPlanAsync(ModProject project, ModVersion version, string? gameVersion, ModLoader? loader, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class CountingFakeDownloader : IModFileDownloader
    {
        public int DownloadCount { get; private set; }

        public Task DownloadAsync(ModFile file, string destinationPath, CancellationToken ct = default)
        {
            DownloadCount++;
            File.WriteAllText(destinationPath, $"downloaded:{file.FileName}");
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("1.21.11", "1.21.11")]
    [InlineData("~1.21.5", "1.21.5+")]
    [InlineData(">=1.21.5- <=1.21.5", "1.21.5")]
    [InlineData(">=1.21.4 <=1.21.5", "1.21.4–1.21.5")]
    [InlineData("[1.20.1,1.21)", "1.20.1+")]
    [InlineData("[1.21.4,1.21.5]", "1.21.4–1.21.5")]
    [InlineData("1.21.x", "1.21.x")]
    [InlineData("*", null)]
    [InlineData("", null)]
    public void NormalizeMcVersionSpec_HandlesCommonRanges(string raw, string? expected)
    {
        Assert.Equal(expected, ContentMetadata.NormalizeMcVersionSpec(raw));
    }

    [Fact]
    public void FormatMcVersions_PrefersReleasesAndBuildsConciseRange()
    {
        Assert.Equal("1.21.11", ContentMetadata.FormatMcVersions(["1.21.11"]));
        Assert.Equal("1.20.1–1.20.4", ContentMetadata.FormatMcVersions(["1.20.4", "24w14a", "1.20.1", "1.20.2"]));
    }

    [Theory]
    [InlineData("InventoryProfilesNext-fabric-1.20.3-1.10.11.jar", "1.20.3")]
    [InlineData("cwb-5.0.1+1.21.11.fabric.jar", "1.21.11")]
    [InlineData("v1.12.0", null)]
    public void TryExtractMcVersionFromText_AvoidsModVersions(string input, string? expected)
    {
        Assert.Equal(expected, ContentMetadata.TryExtractMcVersionFromText(input));
    }

    [Fact]
    public void ContentMetadataReader_ExtractsMinecraftVersionFromFabricAndToml()
    {
        var reader = new ContentMetadataReader(new AppPaths(_root));

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var fabricJar = Path.Combine(_modsDir, "demo-fabric.jar");
        using (var zip = ZipFile.Open(fabricJar, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("fabric.mod.json");
            using var writer = new StreamWriter(entry.Open(), utf8NoBom);
            writer.Write("""
                {
                  "id": "demo",
                  "name": "Demo Fabric",
                  "version": "1.0.0",
                  "depends": { "minecraft": "~1.21.5" }
                }
                """);
        }

        var fabricPack = new ContentPack("demo-fabric.jar", fabricJar, false, 100, DateTimeOffset.UtcNow);
        var fabricMeta = reader.Read(ContentKind.Mods, fabricPack);
        Assert.Equal("Fabric", fabricMeta.Loader);
        Assert.Equal("1.21.5+", fabricMeta.MinecraftVersion);

        var tomlJar = Path.Combine(_modsDir, "demo-forge.jar");
        using (var zip = ZipFile.Open(tomlJar, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("META-INF/mods.toml");
            using var writer = new StreamWriter(entry.Open(), utf8NoBom);
            writer.Write("""
                [[mods]]
                modId="demo"
                version="1.2.3"
                displayName="Demo Forge"

                [[dependencies.demo]]
                modId="minecraft"
                mandatory=true
                versionRange="[1.20.1,1.21)"
                """);
        }

        var tomlPack = new ContentPack("demo-forge.jar", tomlJar, false, 100, DateTimeOffset.UtcNow);
        var tomlMeta = reader.Read(ContentKind.Mods, tomlPack);
        Assert.Equal("Forge", tomlMeta.Loader);
        Assert.Equal("1.20.1+", tomlMeta.MinecraftVersion);
    }

    [Fact]
    public void ReconcileActiveProfile_AddsExternalJarsAndIgnoresTempFiles()
    {
        WriteDummyJar(Path.Combine(_modsDir, "existing.jar"), "existing", "1.0");
        var service = new ModProfileService();
        var profile = service.CreateProfile(_root, "生电", "1.21.4", ModLoader.Fabric,
            [new ModProfileEntry { FileName = "existing.jar", ModId = "existing" }], activate: true);

        WriteDummyJar(Path.Combine(_modsDir, "added.jar"), "added", "1.0");
        File.WriteAllText(Path.Combine(_modsDir, "old.jar.bak"), "bak");
        File.WriteAllText(Path.Combine(_modsDir, ".hidden.jar"), "hidden");
        File.WriteAllText(Path.Combine(_modsDir, "_temp.jar"), "temp");
        File.WriteAllText(Path.Combine(_modsDir, "notes.txt"), "note");

        var changed = service.ReconcileActiveProfile(_root, new StubMetadataReader());

        Assert.True(changed);
        var reloaded = service.Load(_root).Profiles.Single(p => p.Id == profile.Id);
        Assert.Equal(2, reloaded.Entries.Count);
        Assert.Contains(reloaded.Entries, e => e.FileName == "existing.jar");
        Assert.Contains(reloaded.Entries, e => e.FileName == "added.jar");

        Assert.False(service.ReconcileActiveProfile(_root));
    }

    [Fact]
    public void ReconcileActiveProfile_RemovesDeletedAndDisabledOnlyFromActiveProfile()
    {
        WriteDummyJar(Path.Combine(_modsDir, "keep.jar"), "keep", "1.0");
        WriteDummyJar(Path.Combine(_modsDir, "disabled.jar.disabled"), "disabled", "1.0");
        var service = new ModProfileService();
        var active = service.CreateProfile(_root, "当前集", "1.21.4", ModLoader.Fabric,
        [
            new ModProfileEntry { FileName = "keep.jar" },
            new ModProfileEntry { FileName = "deleted.jar" },
            new ModProfileEntry { FileName = "disabled.jar" },
        ], activate: true);
        var other = service.CreateProfile(_root, "其他集", "1.21.4", ModLoader.Fabric,
        [
            new ModProfileEntry { FileName = "deleted.jar" },
            new ModProfileEntry { FileName = "disabled.jar" },
        ], activate: false);

        var changed = service.ReconcileActiveProfile(_root);

        Assert.True(changed);
        var config = service.Load(_root);
        var updatedActive = config.Profiles.Single(p => p.Id == active.Id);
        var updatedOther = config.Profiles.Single(p => p.Id == other.Id);
        Assert.Single(updatedActive.Entries);
        Assert.Equal("keep.jar", updatedActive.Entries[0].FileName);
        Assert.Equal(2, updatedOther.Entries.Count);
    }

    [Fact]
    public void ReconcileActiveProfile_ReturnsFalseWhenNoActiveProfile()
    {
        WriteDummyJar(Path.Combine(_modsDir, "a.jar"), "mod_a", "1.0");
        var service = new ModProfileService();
        var profile = service.CreateProfile(_root, "未激活", "1.21.4", ModLoader.Fabric, [], activate: false);

        var changed = service.ReconcileActiveProfile(_root);

        Assert.False(changed);
        Assert.Empty(service.Load(_root).Profiles.Single(p => p.Id == profile.Id).Entries);
    }

    [Fact]
    public void SwitchProfile_ReconcilesOutgoingActiveProfileBeforeSwitching()
    {
        Directory.CreateDirectory(_libraryDir);
        var keepPath = Path.Combine(_modsDir, "keep.jar");
        var removedPath = Path.Combine(_modsDir, "removed.jar");
        var bOnlyPath = Path.Combine(_libraryDir, "b-only.jar");
        WriteDummyJar(keepPath, "keep", "1.0");
        WriteDummyJar(removedPath, "removed", "1.0");
        WriteDummyJar(bOnlyPath, "b_only", "1.0");

        var service = new ModProfileService();
        var profileA = service.CreateProfile(_root, "A", "1.21.4", ModLoader.Fabric,
        [
            new ModProfileEntry { FileName = "keep.jar" },
            new ModProfileEntry { FileName = "removed.jar" },
        ], activate: true);
        var profileB = service.CreateProfile(_root, "B", "1.21.4", ModLoader.Fabric,
        [
            new ModProfileEntry { FileName = "b-only.jar" },
        ], activate: false);

        // Simulate external changes in mods/ while A is active
        File.Delete(removedPath);
        WriteDummyJar(Path.Combine(_modsDir, "added.jar"), "added", "1.0");

        // Switch A -> B: A should capture added.jar and drop removed.jar
        service.SwitchProfile(_root, profileB.Id);
        var afterSwitchToB = service.Load(_root).Profiles.Single(p => p.Id == profileA.Id);
        Assert.Equal(2, afterSwitchToB.Entries.Count);
        Assert.Contains(afterSwitchToB.Entries, e => e.FileName == "keep.jar");
        Assert.Contains(afterSwitchToB.Entries, e => e.FileName == "added.jar");
        Assert.DoesNotContain(afterSwitchToB.Entries, e => e.FileName == "removed.jar");
        Assert.True(File.Exists(Path.Combine(_libraryDir, "added.jar")));
        Assert.True(File.Exists(Path.Combine(_modsDir, "b-only.jar")));

        // Switch B -> A: added.jar and keep.jar should come back to mods/
        service.SwitchProfile(_root, profileA.Id);
        Assert.True(File.Exists(Path.Combine(_modsDir, "keep.jar")));
        Assert.True(File.Exists(Path.Combine(_modsDir, "added.jar")));
        Assert.False(File.Exists(Path.Combine(_modsDir, "b-only.jar")));
    }

    [Fact]
    public void DeleteProfile_LastActiveClearsActiveAndKeepsFiles_NonLastSwitchesOrBlocksWhenRunning()
    {
        Directory.CreateDirectory(_libraryDir);
        WriteDummyJar(Path.Combine(_modsDir, "a.jar"), "mod_a", "1.0");
        WriteDummyJar(Path.Combine(_libraryDir, "b.jar"), "mod_b", "1.0");

        var dummyProcess = new GameProcessSession(
            new GameVersion { Id = "v1", MinecraftVersion = "1.21.4" },
            new LaunchedGame(System.Diagnostics.Process.GetCurrentProcess(), Path.Combine(_root, "dummy.log")),
            _root,
            "java",
            2048);

        var runningService = new ModProfileService(new StubProcessManager([dummyProcess]));
        var pA = runningService.CreateProfile(_root, "A", "1.21.4", ModLoader.Fabric,
            [new ModProfileEntry { FileName = "a.jar" }], activate: true);
        var pB = runningService.CreateProfile(_root, "B", "1.21.4", ModLoader.Fabric,
            [new ModProfileEntry { FileName = "b.jar" }], activate: false);

        // Deleting active profile with another profile remaining fails while game is running without deleting A
        Assert.Throws<InvalidOperationException>(() => runningService.DeleteProfile(_root, pA.Id));
        var stillHasBoth = runningService.Load(_root);
        Assert.Equal(2, stillHasBoth.Profiles.Count);
        Assert.Equal(pA.Id, stillHasBoth.ActiveProfileId);

        // Once game is closed, deleting active profile A auto-switches to B and moves files
        var service = new ModProfileService();
        service.DeleteProfile(_root, pA.Id);
        var afterDeleteA = service.Load(_root);
        Assert.Equal(pB.Id, afterDeleteA.ActiveProfileId);
        Assert.Single(afterDeleteA.Profiles);
        Assert.True(File.Exists(Path.Combine(_modsDir, "b.jar")));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "a.jar")));

        // Deleting the last remaining active profile sets ActiveProfileId to null and leaves disk files intact
        service.DeleteProfile(_root, pB.Id);
        var afterDeleteB = service.Load(_root);
        Assert.Null(afterDeleteB.ActiveProfileId);
        Assert.Empty(afterDeleteB.Profiles);
        Assert.True(File.Exists(Path.Combine(_modsDir, "b.jar")));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "a.jar")));
    }
}
