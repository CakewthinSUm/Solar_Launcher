using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Content;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Versions;
using Xunit;

namespace Solar.Core.Tests;

public sealed class ModVersionHandlingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solar-mvh-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _paths;
    private readonly MinecraftPaths _mcPaths;
    private readonly ContentMetadataReader _metadataReader;
    private readonly ContentManager _contentManager;

    public ModVersionHandlingTests()
    {
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
        _mcPaths = new MinecraftPaths(_paths, new FakeSettings());
        _metadataReader = new ContentMetadataReader(_paths);
        _contentManager = new ContentManager(_mcPaths);
    }

    [Fact]
    public void BuildBackupPathStripsDisabledAndHandlesCollisions()
    {
        var dir = Path.Combine(_root, "bak-test");
        Directory.CreateDirectory(dir);
        var sourceDisabled = Path.Combine(dir, "sodium-0.6.12.jar.disabled");

        var first = ContentBackupHelper.BuildBackupPath(sourceDisabled);
        Assert.Equal(Path.Combine(dir, "sodium-0.6.12.jar.bak"), first);

        File.WriteAllText(first, "existing");
        var second = ContentBackupHelper.BuildBackupPath(sourceDisabled);
        Assert.NotEqual(first, second);
        Assert.EndsWith(".bak", second, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sodium-0.6.12.jar", ContentBackupHelper.GetOriginalFileNameFromBackup(Path.GetFileName(second)));
    }

    [Fact]
    public void ListBackupsReturnsOnlyValidInPlaceBackups()
    {
        var gameDir = Path.Combine(_root, "game-list");
        var modsDir = Path.Combine(gameDir, "mods");
        Directory.CreateDirectory(modsDir);
        WriteFabricModJar(Path.Combine(modsDir, "sodium-0.6.13.jar"), "sodium", "Sodium", "0.6.13");
        WriteFabricModJar(Path.Combine(modsDir, "sodium-0.6.12.jar.bak"), "sodium", "Sodium", "0.6.12");
        WriteFabricModJar(Path.Combine(modsDir, "sodium-0.6.11.jar.20261230-190000.bak"), "sodium", "Sodium", "0.6.11");
        File.WriteAllText(Path.Combine(modsDir, "notes.txt.bak"), "ignore");
        File.WriteAllText(Path.Combine(modsDir, ".hidden.jar.bak"), "ignore");

        var active = _contentManager.List(ContentKind.Mods, gameDir);
        Assert.Equal(["sodium-0.6.13.jar"], active.Select(p => p.Name));

        var backups = _contentManager.ListBackups(ContentKind.Mods, gameDir);
        Assert.Equal(2, backups.Count);
        Assert.Contains(backups, b => b.Name == "sodium-0.6.12.jar.bak");
        Assert.Contains(backups, b => b.Name == "sodium-0.6.11.jar.20261230-190000.bak");
    }

    [Fact]
    public void RestoreBackupSwapsCurrentAndBackupPreservingDisabledState()
    {
        var gameDir = Path.Combine(_root, "game-restore");
        var modsDir = Path.Combine(gameDir, "mods");
        Directory.CreateDirectory(modsDir);
        var currentPath = Path.Combine(modsDir, "sodium-0.6.13.jar.disabled");
        var backupPath = Path.Combine(modsDir, "sodium-0.6.12.jar.bak");
        WriteFabricModJar(currentPath, "sodium", "Sodium", "0.6.13");
        WriteFabricModJar(backupPath, "sodium", "Sodium", "0.6.12");

        var currentPack = _contentManager.List(ContentKind.Mods, gameDir).Single();
        var backupPack = _contentManager.ListBackups(ContentKind.Mods, gameDir).Single();

        var restored = _contentManager.RestoreBackup(ContentKind.Mods, gameDir, currentPack, backupPack);

        Assert.Equal("sodium-0.6.12.jar.disabled", restored.Name);
        Assert.True(restored.IsDisabled);
        Assert.True(File.Exists(restored.FullPath));
        Assert.False(File.Exists(currentPath));
        Assert.False(File.Exists(backupPath));

        var newBackup = Assert.Single(_contentManager.ListBackups(ContentKind.Mods, gameDir));
        Assert.Equal("sodium-0.6.13.jar.bak", newBackup.Name);
    }

    [Fact]
    public void GroupDuplicatesDetectsConflictsIgnoresPlaceholdersAndUnrelatedMods()
    {
        var now = DateTimeOffset.UtcNow;
        var items = new List<(ContentPack Pack, ContentMetadata Meta, ContentOnlineMatch? Match)>
        {
            (new ContentPack("sodium-0.6.12.jar", "a", false, 1, now), new ContentMetadata { ModId = "sodium", Version = "0.6.12" }, null),
            (new ContentPack("sodium-0.6.13.jar", "b", false, 1, now), new ContentMetadata { ModId = "sodium", Version = "0.6.13" }, null),
            (new ContentPack("create-1.0.jar", "c", false, 1, now), new ContentMetadata { ModId = "create", Version = "1.0" }, null),
            (new ContentPack("create-deco-1.0.jar", "d", false, 1, now), new ContentMetadata { ModId = "createdeco", Version = "1.0" }, null),
            (new ContentPack("bad1.jar", "e", false, 1, now), new ContentMetadata { ModId = "examplemod", Version = "1.0" }, null),
            (new ContentPack("bad2.jar", "f", false, 1, now), new ContentMetadata { ModId = "examplemod", Version = "2.0" }, null),
            (new ContentPack("lithium-1.9.jar", "g", false, 1, now), new ContentMetadata { ModId = "lithium", Version = "1.9.0" }, null),
            (new ContentPack("lithium-1.10.jar.disabled", "h", false, 1, now), new ContentMetadata { ModId = "lithium", Version = "1.10.0" }, null),
            (new ContentPack("proj-1.jar", "i", false, 1, now), ContentMetadata.Empty, new ContentOnlineMatch(new ModProject { Source = ModSource.Modrinth, Id = "P1", Title = "X" }, VersionNumber: "1.0.0-beta.1")),
            (new ContentPack("proj-2.jar", "j", false, 1, now), ContentMetadata.Empty, new ContentOnlineMatch(new ModProject { Source = ModSource.Modrinth, Id = "P1", Title = "X" }, VersionNumber: "1.0.0")),
        };

        var groups = ModIdentityMatcher.GroupDuplicates(items, x => x.Pack, x => x.Meta, x => x.Match);

        Assert.Equal(3, groups.Count);

        var sodiumGroup = Assert.Single(groups, g => g.GroupKey == "mod:sodium");
        Assert.True(sodiumGroup.HasEnabledConflict);
        Assert.Equal("sodium-0.6.13.jar", sodiumGroup.NewestItem.Pack.Name);

        var lithiumGroup = Assert.Single(groups, g => g.GroupKey == "mod:lithium");
        Assert.False(lithiumGroup.HasEnabledConflict);
        Assert.Equal("lithium-1.10.jar.disabled", lithiumGroup.NewestItem.Pack.Name);

        var projGroup = Assert.Single(groups, g => g.GroupKey == "proj:Modrinth:p1");
        Assert.True(projGroup.HasEnabledConflict);
        Assert.Equal("proj-2.jar", projGroup.NewestItem.Pack.Name);
    }

    [Fact]
    public void GroupDuplicatesPrefersEnabledCopyWhenSameVersionEvenIfDisabledIsNewer()
    {
        var earlier = new DateTimeOffset(2026, 7, 13, 16, 14, 0, TimeSpan.Zero);
        var later = new DateTimeOffset(2026, 7, 20, 19, 27, 0, TimeSpan.Zero);
        var items = new List<(ContentPack Pack, ContentMetadata Meta, ContentOnlineMatch? Match)>
        {
            (new ContentPack("appleskin-3.0.8.jar", "a", false, 1, earlier), new ContentMetadata { ModId = "appleskin", Version = "3.0.8+mc1.21.11" }, null),
            (new ContentPack("appleskin-3.0.8.jar.disabled", "b", false, 1, later), new ContentMetadata { ModId = "appleskin", Version = "3.0.8+mc1.21.11" }, null),
        };

        var group = Assert.Single(ModIdentityMatcher.GroupDuplicates(items, x => x.Pack, x => x.Meta, x => x.Match));
        Assert.False(group.HasEnabledConflict);
        Assert.Equal("appleskin-3.0.8.jar", group.NewestItem.Pack.Name);
    }

    [Fact]
    public async Task ModInstallerSilentlyArchivesOlderSameModVersionsToBak()
    {
        var modsDir = Path.Combine(_mcPaths.MinecraftRoot, "mods");
        Directory.CreateDirectory(modsDir);
        var oldEnabled = Path.Combine(modsDir, "sodium-0.6.11.jar");
        var oldDisabled = Path.Combine(modsDir, "sodium-0.6.12.jar.disabled");
        var unrelated = Path.Combine(modsDir, "lithium-0.14.8.jar");
        WriteFabricModJar(oldEnabled, "sodium", "Sodium", "0.6.11");
        WriteFabricModJar(oldDisabled, "sodium", "Sodium", "0.6.12");
        WriteFabricModJar(unrelated, "lithium", "Lithium", "0.14.8");

        var newJarBytes = BuildFabricModJarBytes("sodium", "Sodium", "0.6.13");
        var newSha1 = Convert.ToHexString(SHA1.HashData(newJarBytes)).ToLowerInvariant();
        var downloader = new FixedBytesDownloader(newJarBytes);
        var installer = new ModInstaller(_mcPaths, downloader, NullLogger<ModInstaller>.Instance, _metadataReader);

        var project = new ModProject { Source = ModSource.Modrinth, Id = "AANobbMI", Title = "Sodium", ProjectType = ModProjectType.Mod };
        var version = new ModVersion
        {
            Source = ModSource.Modrinth,
            Id = "v3",
            ProjectId = "AANobbMI",
            Name = "0.6.13",
            VersionNumber = "0.6.13",
            File = new ModFile("sodium-0.6.13.jar", "https://example.com/sodium-0.6.13.jar", newSha1, newJarBytes.Length),
        };
        var plan = new ModInstallPlan([new ModInstallItem(project, version, ModDependencyKind.Required, false, true)]);

        var result = await installer.InstallAsync(null, ModProjectType.Mod, plan);

        Assert.Equal(1, result.Installed);
        Assert.True(File.Exists(Path.Combine(modsDir, "sodium-0.6.13.jar")));
        Assert.True(File.Exists(unrelated));
        Assert.False(File.Exists(oldEnabled));
        Assert.False(File.Exists(oldDisabled));
        Assert.True(File.Exists(Path.Combine(modsDir, "sodium-0.6.11.jar.bak")));
        Assert.True(File.Exists(Path.Combine(modsDir, "sodium-0.6.12.jar.bak")));
    }

    [Fact]
    public async Task ImportWithBackupArchivesOlderSameModAndDeleteAllBackupsCleansThem()
    {
        var gameDir = Path.Combine(_root, "game-import");
        var modsDir = Path.Combine(gameDir, "mods");
        Directory.CreateDirectory(modsDir);
        WriteFabricModJar(Path.Combine(modsDir, "iris-1.8.0.jar"), "iris", "Iris", "1.8.0");
        WriteFabricModJar(Path.Combine(modsDir, "sodium-0.6.13.jar"), "sodium", "Sodium", "0.6.13");

        var sourceNew = Path.Combine(_root, "downloads", "iris-1.8.1.jar");
        WriteFabricModJar(sourceNew, "iris", "Iris", "1.8.1");

        var archived = await _contentManager.ImportWithBackupAsync(ContentKind.Mods, gameDir, sourceNew, overwrite: true, _metadataReader);

        Assert.Equal(["iris-1.8.0.jar.bak"], archived);
        Assert.True(File.Exists(Path.Combine(modsDir, "iris-1.8.1.jar")));
        Assert.True(File.Exists(Path.Combine(modsDir, "sodium-0.6.13.jar")));
        Assert.False(File.Exists(Path.Combine(modsDir, "iris-1.8.0.jar")));
        Assert.True(File.Exists(Path.Combine(modsDir, "iris-1.8.0.jar.bak")));

        var deleted = _contentManager.DeleteAllBackups(ContentKind.Mods, gameDir);
        Assert.Equal(1, deleted);
        Assert.Empty(_contentManager.ListBackups(ContentKind.Mods, gameDir));
    }

    [Fact]
    public async Task ApplyUpdateArchivesExtraObsoletePacksToBak()
    {
        var gameDir = Path.Combine(_root, "game-upd-extra");
        var modsDir = Path.Combine(gameDir, "mods");
        Directory.CreateDirectory(modsDir);
        var currentPath = Path.Combine(modsDir, "demo-1.1.jar");
        var extraPath = Path.Combine(modsDir, "demo-1.0.jar");
        WriteFabricModJar(currentPath, "demo", "Demo", "1.1");
        WriteFabricModJar(extraPath, "demo", "Demo", "1.0");

        var newBytes = BuildFabricModJarBytes("demo", "Demo", "1.2");
        var newSha1 = Convert.ToHexString(SHA1.HashData(newBytes)).ToLowerInvariant();
        var service = new ContentUpdateService(
            new EmptyCatalog(),
            new FixedBytesDownloader(newBytes),
            _metadataReader,
            NullLogger<ContentUpdateService>.Instance);

        var currentPack = new ContentPack("demo-1.1.jar", currentPath, false, 10, DateTimeOffset.UtcNow);
        var extraPack = new ContentPack("demo-1.0.jar", extraPath, false, 10, DateTimeOffset.UtcNow);
        var match = new ContentOnlineMatch(new ModProject { Source = ModSource.Modrinth, Id = "p1", Title = "Demo" }, VersionId: "v1");
        var target = new ModVersion
        {
            Source = ModSource.Modrinth,
            Id = "v2",
            ProjectId = "p1",
            Name = "1.2",
            VersionNumber = "1.2",
            File = new ModFile("demo-1.2.jar", "https://example.com/demo-1.2.jar", newSha1, newBytes.Length),
            GameVersions = ["1.21.4"],
            Loaders = [ModLoader.Fabric],
        };

        var result = await service.ApplyUpdateAsync(ContentKind.Mods, gameDir, currentPack, match, target, [extraPack]);

        Assert.True(File.Exists(Path.Combine(modsDir, "demo-1.2.jar")));
        Assert.False(File.Exists(currentPath));
        Assert.False(File.Exists(extraPath));
        Assert.True(File.Exists(Path.Combine(modsDir, "demo-1.1.jar.bak")));
        Assert.True(File.Exists(Path.Combine(modsDir, "demo-1.0.jar.bak")));
        Assert.Equal(2, result.ArchivedBackupPaths!.Count);
    }

    [Fact]
    public void ModLoaderCompatibilityCheckerValidatesFabricAndNeoForgeRanges()
    {
        var fabricJar = Path.Combine(_root, "fabric-req.jar");
        WriteJarWithEntry(fabricJar, "fabric.mod.json", """
        {
          "schemaVersion": 1,
          "id": "sodium-extra",
          "name": "Sodium Extra",
          "version": "0.9.6",
          "depends": { "fabricloader": ">=0.20.1" }
        }
        """);

        var oldFabric = new GameVersion { Id = "v1", MinecraftVersion = "1.21.11", Loader = ModLoader.Fabric, LoaderVersion = "0.19.3" };
        var newFabric = new GameVersion { Id = "v2", MinecraftVersion = "1.21.11", Loader = ModLoader.Fabric, LoaderVersion = "0.20.1" };

        var fail = ModLoaderCompatibilityChecker.Check(fabricJar, oldFabric);
        Assert.False(fail.IsCompatible);
        Assert.Contains("0.20.1", fail.Reason);
        Assert.Contains("0.19.3", fail.Reason);
        Assert.True(ModLoaderCompatibilityChecker.Check(fabricJar, newFabric).IsCompatible);

        Assert.True(ModLoaderCompatibilityChecker.SatisfiesMavenRange("21.1.5", "[21.1.0,)"));
        Assert.False(ModLoaderCompatibilityChecker.SatisfiesMavenRange("21.0.9", "[21.1.0,)"));
    }

    [Fact]
    public async Task ApplyUpdateRejectsIncompatibleFabricLoaderWithoutTouchingOldFile()
    {
        var gameDir = Path.Combine(_root, "game-loader-guard");
        var modsDir = Path.Combine(gameDir, "mods");
        Directory.CreateDirectory(modsDir);
        var oldPath = Path.Combine(modsDir, "sodium-extra-0.9.0.jar");
        WriteFabricModJar(oldPath, "sodium-extra", "Sodium Extra", "0.9.0");

        var newBytes = BuildJarWithEntryBytes("fabric.mod.json", """
        {
          "schemaVersion": 1,
          "id": "sodium-extra",
          "name": "Sodium Extra",
          "version": "0.9.6",
          "depends": { "fabricloader": ">=0.20.1" }
        }
        """);
        var newSha1 = Convert.ToHexString(SHA1.HashData(newBytes)).ToLowerInvariant();
        var service = new ContentUpdateService(
            new EmptyCatalog(),
            new FixedBytesDownloader(newBytes),
            _metadataReader,
            NullLogger<ContentUpdateService>.Instance);

        var currentPack = new ContentPack("sodium-extra-0.9.0.jar", oldPath, false, 10, DateTimeOffset.UtcNow);
        var match = new ContentOnlineMatch(new ModProject { Source = ModSource.Modrinth, Id = "p1", Title = "Sodium Extra" }, VersionId: "v1");
        var target = new ModVersion
        {
            Source = ModSource.Modrinth,
            Id = "v2",
            ProjectId = "p1",
            Name = "0.9.6",
            VersionNumber = "0.9.6",
            File = new ModFile("sodium-extra-0.9.6.jar", "https://example.com/sodium-extra-0.9.6.jar", newSha1, newBytes.Length),
            GameVersions = ["1.21.11"],
            Loaders = [ModLoader.Fabric],
        };
        var gameVersion = new GameVersion { Id = "v", MinecraftVersion = "1.21.11", Loader = ModLoader.Fabric, LoaderVersion = "0.19.3" };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyUpdateAsync(ContentKind.Mods, gameDir, currentPack, match, target, null, gameVersion));

        Assert.True(File.Exists(oldPath));
        Assert.Single(Directory.GetFiles(modsDir));
        Assert.Empty(_contentManager.ListBackups(ContentKind.Mods, gameDir));
    }

    private static void WriteJarWithEntry(string path, string entryName, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, BuildJarWithEntryBytes(entryName, content));
    }

    private static byte[] BuildJarWithEntryBytes(string entryName, string content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(content);
        }

        return ms.ToArray();
    }

    private static void WriteFabricModJar(string path, string id, string name, string version)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, BuildFabricModJarBytes(id, name, version));
    }

    private static byte[] BuildFabricModJarBytes(string id, string name, string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("fabric.mod.json");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write($$"""
            {
              "schemaVersion": 1,
              "id": "{{id}}",
              "name": "{{name}}",
              "version": "{{version}}",
              "description": "Test mod {{name}} {{version}}"
            }
            """);
        }

        return ms.ToArray();
    }

    private sealed class FakeSettings : ISettingsService
    {
        public LauncherSettings Current { get; } = new();
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FixedBytesDownloader(byte[] data) : IModFileDownloader
    {
        public Task DownloadAsync(ModFile file, string targetPath, CancellationToken ct = default)
        {
            File.WriteAllBytes(targetPath, data);
            return Task.CompletedTask;
        }
    }

    private sealed class EmptyCatalog : IModCatalogService
    {
        public Task<ModSearchPage> SearchAsync(ModSearchQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ModProject> GetProjectAsync(ModSource source, string projectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ModVersion>> GetVersionsAsync(ModSource source, string projectId, ModVersionQuery query, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ModVersion>>([]);
        public Task<IReadOnlyList<ModCategory>> GetCategoriesAsync(ModSource source, ModProjectType type = ModProjectType.Mod, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ModInstallPlan> BuildInstallPlanAsync(ModProject project, ModVersion version, string? gameVersion, ModLoader? loader, CancellationToken ct = default) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
