using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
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

public sealed class ContentMetadataTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solar-meta-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _paths;
    private readonly ContentMetadataReader _reader;

    public ContentMetadataTests()
    {
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
        _reader = new ContentMetadataReader(_paths);
    }

    [Fact]
    public void ReadsFabricModJsonWithObjectAuthorsIconAndUrls()
    {
        var jarPath = CreateZip("sodium-fabric-0.6.5.jar.disabled", new Dictionary<string, byte[]>
        {
            ["fabric.mod.json"] = Encoding.UTF8.GetBytes("""
                {
                  "id": "sodium",
                  "name": "Sodium",
                  "version": "0.6.5+mc1.21.4",
                  "description": "§aA modern rendering engine for Minecraft.",
                  "authors": ["jellysquid3", { "name": "IMS212" }],
                  "license": ["LGPL-3.0-only", "PolyForm"],
                  "contact": {
                    "homepage": "https://modrinth.com/mod/sodium",
                    "sources": "https://github.com/CaffeineMC/sodium",
                    "issues": "javascript:alert(1)"
                  },
                  "icon": { "32": "assets/sodium/icon-32.png", "64": "assets/sodium/icon-64.png" },
                  "depends": { "fabricloader": ">=0.16", "minecraft": "1.21.4", "fabric-api": "*" }
                }
                """),
            ["assets/sodium/icon-64.png"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        });

        var pack = ToPack(jarPath);
        var meta = _reader.Read(ContentKind.Mods, pack, computeHash: true);

        Assert.Equal("Sodium", meta.Name);
        Assert.Equal("sodium", meta.ModId);
        Assert.Equal("0.6.5+mc1.21.4", meta.Version);
        Assert.Equal("A modern rendering engine for Minecraft.", meta.Description);
        Assert.Equal(["jellysquid3", "IMS212"], meta.Authors);
        Assert.Equal("Fabric", meta.Loader);
        Assert.Equal("LGPL-3.0-only, PolyForm", meta.License);
        Assert.Equal("https://modrinth.com/mod/sodium", meta.HomepageUrl);
        Assert.Equal("https://github.com/CaffeineMC/sodium", meta.SourceUrl);
        Assert.Null(meta.IssuesUrl);
        Assert.Equal(["fabric-api"], meta.Dependencies);
        Assert.Equal("fabric.mod.json", meta.MetadataSource);
        Assert.True(meta.HasIcon);
        Assert.True(File.Exists(meta.IconPath));
        Assert.Equal(Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(jarPath))).ToLowerInvariant(), meta.Sha1);
    }

    [Fact]
    public void ReadsQuiltModJson()
    {
        var jarPath = CreateZip("qsl-sample.jar", new Dictionary<string, byte[]>
        {
            ["quilt.mod.json"] = Encoding.UTF8.GetBytes("""
                {
                  "schema_version": 1,
                  "quilt_loader": {
                    "id": "example_quilt",
                    "version": "1.2.3",
                    "metadata": {
                      "name": "Example Quilt Mod",
                      "description": "Quilt test mod",
                      "contributors": { "Alice": "Owner", "Bob": "Author" },
                      "contact": { "homepage": "https://example.com" },
                      "license": "MIT"
                    },
                    "depends": [
                      { "id": "quilt_loader" },
                      { "id": "quilted_fabric_api" }
                    ]
                  }
                }
                """),
        });

        var meta = _reader.Read(ContentKind.Mods, ToPack(jarPath));

        Assert.Equal("Example Quilt Mod", meta.Name);
        Assert.Equal("example_quilt", meta.ModId);
        Assert.Equal("1.2.3", meta.Version);
        Assert.Equal("Quilt", meta.Loader);
        Assert.Equal(["Alice", "Bob"], meta.Authors);
        Assert.Equal(["quilted_fabric_api"], meta.Dependencies);
        Assert.Equal("quilt.mod.json", meta.MetadataSource);
    }

    [Fact]
    public void ReadsNeoForgeModsTomlAndResolvesJarVersionFromManifest()
    {
        var jarPath = CreateZip("create-neoforge.jar", new Dictionary<string, byte[]>
        {
            ["META-INF/MANIFEST.MF"] = Encoding.UTF8.GetBytes(
                "Manifest-Version: 1.0\r\n" +
                "Implementation-Title: Create\r\n" +
                "Implementation-Version: 6.0.4\r\n\r\n" +
                "Name: ignored.class\r\n"),
            ["META-INF/neoforge.mods.toml"] = Encoding.UTF8.GetBytes("""
                modLoader="javafml"
                license="MIT"
                issueTrackerURL="https://github.com/Creators-of-Create/Create/issues"

                [[mods]]
                modId="create"
                version="${file.jarVersion}"
                displayName="Create"
                displayURL="https://www.curseforge.com/minecraft/mc-mods/create"
                logoFile="logo.png"
                authors="simibubi, Jozufozu"
                description='''
                Aesthetic Technology
                that empowers the Player.
                '''

                [[dependencies.create]]
                modId="neoforge"
                type="required"

                [[dependencies.create]]
                modId="flywheel"
                type="required"

                [[dependencies.create]]
                modId="jei"
                type="optional"
                """),
            ["logo.png"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        });

        var meta = _reader.Read(ContentKind.Mods, ToPack(jarPath));

        Assert.Equal("Create", meta.Name);
        Assert.Equal("create", meta.ModId);
        Assert.Equal("6.0.4", meta.Version);
        Assert.Equal("NeoForge", meta.Loader);
        Assert.Equal("MIT", meta.License);
        Assert.Equal(["simibubi", "Jozufozu"], meta.Authors);
        Assert.Contains("Aesthetic Technology", meta.Description);
        Assert.Equal(["flywheel"], meta.Dependencies);
        Assert.Equal("META-INF/neoforge.mods.toml", meta.MetadataSource);
        Assert.True(meta.HasIcon);
    }

    [Fact]
    public void ReadsLegacyMcModInfoObjectWrapper()
    {
        var jarPath = CreateZip("legacy.jar", new Dictionary<string, byte[]>
        {
            ["mcmod.info"] = Encoding.UTF8.GetBytes("""
                {
                  "modListVersion": 2,
                  "modList": [
                    {
                      "modid": "legacy_mod",
                      "name": "Legacy Mod",
                      "version": "1.7.10-1.0",
                      "description": "Old school",
                      "authorList": ["DevOne"],
                      "url": "https://example.org"
                    }
                  ]
                }
                """),
        });

        var meta = _reader.Read(ContentKind.Mods, ToPack(jarPath));

        Assert.Equal("Legacy Mod", meta.Name);
        Assert.Equal("legacy_mod", meta.ModId);
        Assert.Equal("1.7.10-1.0", meta.Version);
        Assert.Equal("Forge", meta.Loader);
        Assert.Equal(["DevOne"], meta.Authors);
        Assert.Equal("mcmod.info", meta.MetadataSource);
    }

    [Fact]
    public void ReadsManifestLineFoldingFallback()
    {
        var jarPath = CreateZip("manifest-only.jar", new Dictionary<string, byte[]>
        {
            ["META-INF/MANIFEST.MF"] = Encoding.UTF8.GetBytes(
                "Manifest-Version: 1.0\r\n" +
                "Implementation-Title: Very Long\r\n" +
                " Mod Name\r\n" +
                "Implementation-Version: 2.0.0\r\n" +
                "Implementation-Vendor: Studio\r\n"),
        });

        var meta = _reader.Read(ContentKind.Mods, ToPack(jarPath));

        Assert.Equal("Very LongMod Name", meta.Name);
        Assert.Equal("2.0.0", meta.Version);
        Assert.Equal(["Studio"], meta.Authors);
        Assert.Equal("META-INF/MANIFEST.MF", meta.MetadataSource);
    }

    [Fact]
    public void ReadsResourcePackMcmetaTextComponentAndIcon()
    {
        var zipPath = CreateZip("faithful.zip", new Dictionary<string, byte[]>
        {
            ["pack.mcmeta"] = Encoding.UTF8.GetBytes("""
                {
                  "pack": {
                    "pack_format": 34,
                    "supported_formats": { "min_inclusive": 15, "max_inclusive": 46 },
                    "description": {
                      "text": "§6Faithful ",
                      "extra": [{ "text": "§b32x" }]
                    }
                  }
                }
                """),
            ["pack.png"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        });

        var meta = _reader.Read(ContentKind.ResourcePacks, ToPack(zipPath));

        Assert.Equal("Faithful 32x", meta.Description);
        Assert.Equal("资源格式 15–46", meta.FormatInfo);
        Assert.Equal("pack.mcmeta", meta.MetadataSource);
        Assert.True(meta.HasIcon);
    }

    [Fact]
    public void ReadsShaderPackFolderProperties()
    {
        var folder = Path.Combine(_root, "shaders", "Complementary");
        Directory.CreateDirectory(Path.Combine(folder, "shaders"));
        File.WriteAllText(Path.Combine(folder, "shaders", "shaders.properties"), "profile=HIGH");
        File.WriteAllBytes(Path.Combine(folder, "pack.png"), [0x89, 0x50, 0x4E, 0x47]);

        var meta = _reader.Read(ContentKind.ShaderPacks, new ContentPack("Complementary", folder, true, 0, DateTimeOffset.UtcNow));

        Assert.Equal("Iris / OptiFine 光影包", meta.FormatInfo);
        Assert.Equal(Path.Combine(folder, "pack.png"), meta.IconPath);
    }

    [Fact]
    public void ReadsSaveLevelDatNbtIconAndDatapackCount()
    {
        var worldDir = Path.Combine(_root, "saves", "New World (3)");
        Directory.CreateDirectory(Path.Combine(worldDir, "datapacks", "custom_pack"));
        File.WriteAllText(Path.Combine(worldDir, "datapacks", "extra.zip"), "zip");
        File.WriteAllText(Path.Combine(worldDir, "datapacks", "ignore.txt"), "txt");
        File.WriteAllBytes(Path.Combine(worldDir, "icon.png"), [0x89, 0x50, 0x4E, 0x47]);

        var levelDatPath = Path.Combine(worldDir, "level.dat");
        WriteSyntheticLevelDat(
            levelDatPath,
            levelName: "我的生存世界",
            versionName: "1.21.4",
            gameType: 0,
            difficulty: 2,
            hardcore: false,
            allowCommands: true,
            lastPlayedMs: 1735000000000L,
            seed: -123456789012345L);

        var meta = _reader.Read(ContentKind.Saves, new ContentPack("New World (3)", worldDir, true, 0, DateTimeOffset.UtcNow));

        Assert.Equal("我的生存世界", meta.Name);
        Assert.Equal("1.21.4", meta.Version);
        Assert.Equal("MC 1.21.4", meta.FormatInfo);
        Assert.Equal("生存模式 · 普通 · 允许作弊", meta.GameInfo);
        Assert.Equal("-123456789012345", meta.WorldSeed);
        Assert.Equal(2, meta.DatapackCount);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1735000000000L), meta.LastPlayedAt);
        Assert.Equal(Path.Combine(worldDir, "icon.png"), meta.IconPath);
        Assert.Equal("level.dat", meta.MetadataSource);
    }

    [Fact]
    public void CorruptZipReturnsEmptyMetadataWithoutThrowing()
    {
        var badJar = Path.Combine(_root, "corrupt.jar");
        File.WriteAllText(badJar, "not-a-zip-file");

        var meta = _reader.Read(ContentKind.Mods, ToPack(badJar));

        Assert.Null(meta.Name);
        Assert.False(meta.HasIcon);
    }

    [Fact]
    public void CleanTitleSearchSuggestionAndFormattingHelpersWork()
    {
        Assert.Equal("sodium-fabric-0.6.5+mc1.21.4", ContentMetadata.CleanFileNameTitle("sodium-fabric-0.6.5+mc1.21.4.jar.disabled"));
        Assert.Equal("Faithful_32x", ContentMetadata.CleanFileNameTitle("Faithful_32x.zip"));
        Assert.Equal("Reimagined-FA-PATCH_[v1.8]", ContentMetadata.CleanFileNameTitle("§aReimagined§8-§aFA-PATCH§0_§8[v1.8]§0.zip"));
        Assert.Equal("B", ContentMetadata.PickInitial("[高品质光影]BSL v7.1p5"));
        Assert.Equal("P", ContentMetadata.PickInitial("§9-PBR Retextured R2"));
        Assert.Equal("M", ContentMetadata.PickInitial("[1.19.1]MASA全家桶汉化包"));
        Assert.Equal("sodium", ContentMetadata.SuggestSearchQuery(null, "sodium-fabric-0.6.5+mc1.21.4.jar.disabled"));
        Assert.Equal("Sodium", ContentMetadata.SuggestSearchQuery("Sodium", "sodium-fabric-0.6.5+mc1.21.4.jar"));
        Assert.Equal("Hello World", ContentMetadata.StripMinecraftFormatting("§x§f§f§0§0§0§0Hello §l§aWorld§r"));
    }

    [Fact]
    public async Task OnlineLookupCachesHitsAndMisses()
    {
        var catalog = new FakeCatalog();
        var service = new ContentOnlineLookupService(catalog, _paths, NullLogger<ContentOnlineLookupService>.Instance);

        var first = await service.LookupBySha1Async(["abc", "miss"]);
        Assert.True(first.ContainsKey("abc"));
        Assert.False(first.ContainsKey("miss"));
        Assert.Equal("Complementary Reimagined", first["abc"].Project.Title);
        Assert.Equal(1, catalog.Calls);

        // 第二次命中磁盘缓存（包含未命中的否定缓存），不再打目录服务
        var second = await service.LookupBySha1Async(["abc", "miss"]);
        Assert.True(second.ContainsKey("abc"));
        Assert.Equal(1, catalog.Calls);

        // forceRefresh 时重新查询
        _ = await service.LookupBySha1Async(["abc"], forceRefresh: true);
        Assert.Equal(2, catalog.Calls);
    }

    [Fact]
    public async Task ModrinthCatalogLookupBySha1PostsHashesAndFetchesProjects()
    {
        string? capturedPostBody = null;
        string? capturedProjectsQuery = null;

        var handler = new StubHandler(async request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/version_files"))
            {
                capturedPostBody = await request.Content!.ReadAsStringAsync();
                return JsonResponse("""
                    {
                      "deadbeef": {
                        "id": "ver1",
                        "project_id": "proj1",
                        "name": "r5.3",
                        "version_number": "r5.3",
                        "game_versions": ["1.21.4"],
                        "loaders": ["iris"]
                      }
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/projects"))
            {
                capturedProjectsQuery = Uri.UnescapeDataString(request.RequestUri.Query);
                return JsonResponse("""
                    [
                      {
                        "id": "proj1",
                        "slug": "complementary-reimagined",
                        "title": "Complementary Shaders - Reimagined",
                        "description": "Beautiful shaderpack",
                        "project_type": "shader",
                        "icon_url": "https://cdn.modrinth.com/icon.png",
                        "downloads": 123456
                      }
                    ]
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var settings = new FakeSettings();
        var endpoints = new ModEndpoints(settings);
        var modHttp = new ModHttp(new HttpClient(handler), endpoints, NullLogger<ModHttp>.Instance);
        var cache = new ModCache(_paths, NullLogger<ModCache>.Instance);
        var modrinth = new ModrinthCatalog(modHttp, cache);

        var matches = await modrinth.LookupBySha1Async(["DEADBEEF"]);

        Assert.NotNull(capturedPostBody);
        Assert.Contains("deadbeef", capturedPostBody);
        Assert.Contains("sha1", capturedPostBody);
        Assert.NotNull(capturedProjectsQuery);
        Assert.Contains("proj1", capturedProjectsQuery);

        Assert.True(matches.TryGetValue("deadbeef", out var match));
        Assert.Equal("Complementary Shaders - Reimagined", match.Project.Title);
        Assert.Equal(ModProjectType.Shader, match.Project.ProjectType);
        Assert.Equal("r5.3", match.VersionNumber);
        Assert.Equal("https://modrinth.com/shader/complementary-reimagined", match.Project.WebsiteUrl);
    }

    private string CreateZip(string fileName, Dictionary<string, byte[]> entries)
    {
        var path = Path.Combine(_root, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var stream = entry.Open();
            stream.Write(bytes);
        }

        return path;
    }

    private static ContentPack ToPack(string path)
    {
        var info = new FileInfo(path);
        return new ContentPack(info.Name, path, IsDirectory: false, info.Length, info.LastWriteTimeUtc);
    }

    private static void WriteSyntheticLevelDat(
        string path,
        string levelName,
        string versionName,
        int gameType,
        byte difficulty,
        bool hardcore,
        bool allowCommands,
        long lastPlayedMs,
        long seed)
    {
        using var ms = new MemoryStream();
        // Root Compound ""
        ms.WriteByte(10);
        WriteNbtString(ms, "");
        // Data Compound
        ms.WriteByte(10);
        WriteNbtString(ms, "Data");

        ms.WriteByte(8);
        WriteNbtString(ms, "LevelName");
        WriteNbtString(ms, levelName);

        ms.WriteByte(3);
        WriteNbtString(ms, "GameType");
        WriteBigEndianInt32(ms, gameType);

        ms.WriteByte(1);
        WriteNbtString(ms, "Difficulty");
        ms.WriteByte(difficulty);

        ms.WriteByte(1);
        WriteNbtString(ms, "hardcore");
        ms.WriteByte((byte)(hardcore ? 1 : 0));

        ms.WriteByte(1);
        WriteNbtString(ms, "allowCommands");
        ms.WriteByte((byte)(allowCommands ? 1 : 0));

        ms.WriteByte(4);
        WriteNbtString(ms, "LastPlayed");
        WriteBigEndianInt64(ms, lastPlayedMs);

        // Version Compound
        ms.WriteByte(10);
        WriteNbtString(ms, "Version");
        ms.WriteByte(8);
        WriteNbtString(ms, "Name");
        WriteNbtString(ms, versionName);
        ms.WriteByte(0);

        // WorldGenSettings Compound
        ms.WriteByte(10);
        WriteNbtString(ms, "WorldGenSettings");
        ms.WriteByte(4);
        WriteNbtString(ms, "seed");
        WriteBigEndianInt64(ms, seed);
        ms.WriteByte(0);

        // End Data + End Root
        ms.WriteByte(0);
        ms.WriteByte(0);

        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        ms.Position = 0;
        ms.CopyTo(gzip);
    }

    private static void WriteNbtString(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)bytes.Length);
        s.Write(len);
        s.Write(bytes);
    }

    private static void WriteBigEndianInt32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteBigEndianInt64(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        s.Write(buf);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private sealed class FakeSettings : ISettingsService
    {
        public LauncherSettings Current { get; } = new() { ModMirrorUrl = null };

        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeCatalog : IModCatalogService
    {
        public int Calls { get; private set; }

        public Task<ModSearchPage> SearchAsync(ModSearchQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ModProject> GetProjectAsync(ModSource source, string projectId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ModVersion>> GetVersionsAsync(ModSource source, string projectId, ModVersionQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ModCategory>> GetCategoriesAsync(ModSource source, ModProjectType type = ModProjectType.Mod, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ModInstallPlan> BuildInstallPlanAsync(ModProject project, ModVersion version, string? gameVersion, ModLoader? loader, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, ContentOnlineMatch>> LookupBySha1Async(IReadOnlyCollection<string> sha1Hashes, CancellationToken ct = default)
        {
            Calls++;
            var dict = new Dictionary<string, ContentOnlineMatch>(StringComparer.OrdinalIgnoreCase);
            if (sha1Hashes.Contains("abc", StringComparer.OrdinalIgnoreCase))
            {
                dict["abc"] = new ContentOnlineMatch(new ModProject
                {
                    Source = ModSource.Modrinth,
                    ProjectType = ModProjectType.Shader,
                    Id = "p1",
                    Title = "Complementary Reimagined",
                }, VersionNumber: "r5.3");
            }

            return Task.FromResult<IReadOnlyDictionary<string, ContentOnlineMatch>>(dict);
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
