using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Content;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Versions;
using Xunit;

namespace Solar.Core.Tests;

public class ModTranslationTests
{
    [Theory]
    [InlineData(ModSource.Modrinth, ModProjectType.Mod, "sodium", "Sodium", "钠")]
    [InlineData(ModSource.CurseForge, ModProjectType.Mod, "create", "Create", "机械动力")]
    [InlineData(ModSource.CurseForge, ModProjectType.Mod, "jei", "Just Enough Items (JEI)", "JEI 物品管理器")]
    [InlineData(ModSource.Modrinth, ModProjectType.Mod, "farmers-delight", "Farmer's Delight", "农夫乐事")]
    [InlineData(ModSource.Modrinth, ModProjectType.Mod, "xaeros-minimap", "Xaero's Minimap", "Xaero 的小地图")]
    [InlineData(ModSource.Modrinth, ModProjectType.Mod, "jade", "Jade", "玉")]
    [InlineData(ModSource.Modrinth, ModProjectType.Mod, "appleskin", "AppleSkin", "苹果皮")]
    [InlineData(ModSource.Modrinth, ModProjectType.Shader, "complementary-reimagined", "Complementary Reimagined", "互补光影 · 重制版")]
    [InlineData(ModSource.Modrinth, ModProjectType.Modpack, "fabulously-optimized", "Fabulously Optimized", "极佳优化")]
    public void EmbeddedDictionaryMatchesCoreEntries(
        ModSource source,
        ModProjectType type,
        string slug,
        string title,
        string expectedChinese)
    {
        var service = new ModTranslationService();
        var project = new ModProject
        {
            Source = source,
            ProjectType = type,
            Id = "id-" + slug,
            Slug = slug,
            Title = title,
        };

        var entry = service.FindForProject(project);

        Assert.NotNull(entry);
        Assert.Equal(expectedChinese, entry!.ChineseName);
    }

    [Fact]
    public void LocalLookupMatchesModIdCaseAndSeparatorInsensitive()
    {
        var service = new ModTranslationService();

        Assert.Equal("Fabric API", service.FindForLocal(ContentKind.Mods, "FABRIC_API", null)?.ChineseName);
        Assert.Equal("钠", service.FindForLocal(ContentKind.Mods, "Sodium", null)?.ChineseName);
        Assert.Equal("苹果皮", service.FindForLocal(ContentKind.Mods, "appleskin", "SomeJar.jar")?.ChineseName);
        Assert.Equal("农夫乐事", service.FindForLocal(ContentKind.Mods, "farmersdelight", null)?.ChineseName);
        Assert.Equal("互补光影 · 重制版", service.FindForLocal(ContentKind.ShaderPacks, null, "Complementary Reimagined")?.ChineseName);
        Assert.Null(service.FindForLocal(ContentKind.Saves, null, "Sodium"));
    }

    [Fact]
    public void FindForProjectFallsBackToNormalizedTitleAndWebsiteUrl()
    {
        var service = new ModTranslationService();

        var byTitle = new ModProject
        {
            Source = ModSource.Modrinth,
            ProjectType = ModProjectType.Mod,
            Id = "custom",
            Slug = null,
            Title = "Entity Culling!",
        };
        Assert.Equal("实体剔除", service.FindForProject(byTitle)?.ChineseName);

        var byUrl = new ModProject
        {
            Source = ModSource.CurseForge,
            ProjectType = ModProjectType.Mod,
            Id = "328085",
            Slug = null,
            Title = "Unknown Display",
            WebsiteUrl = "https://www.curseforge.com/minecraft/mc-mods/create",
        };
        Assert.Equal("机械动力", service.FindForProject(byUrl)?.ChineseName);
    }

    [Fact]
    public void SearchChineseRanksExactBeforePrefixBeforeContainsAndFiltersType()
    {
        var service = new ModTranslationService();

        var sodiumHits = service.SearchChinese("钠", ModProjectType.Mod);
        Assert.NotEmpty(sodiumHits);
        Assert.Equal("钠", sodiumHits[0].Entry.ChineseName);
        Assert.Equal(100, sodiumHits[0].Score);
        Assert.Contains(sodiumHits, m => m.Entry.ChineseName == "钠 · 扩展");

        var minimapHits = service.SearchChinese("小地图", ModProjectType.Mod);
        Assert.Contains(minimapHits, m => m.Entry.ChineseName == "Xaero 的小地图");
        Assert.Contains(minimapHits, m => m.Entry.ChineseName == "旅行地图");

        var recipeHits = service.SearchChinese("合成表", ModProjectType.Mod);
        Assert.Contains(recipeHits, m => m.Entry.ChineseName == "JEI 物品管理器");

        var createHits = service.SearchChinese("机械动力", ModProjectType.Mod);
        Assert.Equal("机械动力", createHits[0].Entry.ChineseName);

        // 按类型隔离：在光影分区搜 Mod 名不应返回 Mod
        Assert.Empty(service.SearchChinese("机械动力", ModProjectType.Shader));
        Assert.NotEmpty(service.SearchChinese("互补光影", ModProjectType.Shader));
    }

    [Fact]
    public void UserOverrideAndPclWikiFormatMergeCorrectly()
    {
        const string baseTsv = "mod\tsodium\tsodium\tsodium\t钠\tSodium\t\n";
        const string overrideData = """
            # comment line
            mod	sodium	sodium	sodium	钠（自定义）	Sodium,钠	1234
            x-autofish@x+-autofish|自动钓鱼XPlus版(XPlus AutoFish)
            """;

        using var baseStream = new MemoryStream(Encoding.UTF8.GetBytes(baseTsv));
        using var overrideStream = new MemoryStream(Encoding.UTF8.GetBytes(overrideData));
        var service = new ModTranslationService(baseStream, overrideStream);

        var sodium = service.FindForProject(new ModProject
        {
            Source = ModSource.Modrinth,
            Id = "AANobbMI",
            Slug = "sodium",
            Title = "Sodium",
        });
        Assert.NotNull(sodium);
        Assert.Equal("钠（自定义）", sodium!.ChineseName);
        Assert.Equal(1234, sodium.McModId);

        var autoFish = service.FindForProject(new ModProject
        {
            Source = ModSource.Modrinth,
            Id = "af",
            Slug = "x-autofish",
            Title = "XPlus AutoFish",
        });
        Assert.NotNull(autoFish);
        Assert.Equal("自动钓鱼XPlus版", autoFish!.ChineseName);
        Assert.Contains("XPlus AutoFish", autoFish.Aliases);
    }

    [Fact]
    public async Task CatalogServiceTranslatesChineseSearchPinsExactHitAndEnrichesAllPaths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "solar-tr-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var paths = new AppPaths(tempRoot);
            var cache = new ModCache(paths, NullLogger<ModCache>.Instance);
            var translations = new ModTranslationService();

            var sodiumProject = new ModProject
            {
                Source = ModSource.Modrinth,
                ProjectType = ModProjectType.Mod,
                Id = "AANobbMI",
                Slug = "sodium",
                Title = "Sodium",
                Downloads = 1000,
            };
            var unrelatedHigherDownloads = new ModProject
            {
                Source = ModSource.Modrinth,
                ProjectType = ModProjectType.Mod,
                Id = "other1",
                Slug = "some-other-mod",
                Title = "Some Other Mod",
                Downloads = 999_999,
            };
            var depProject = new ModProject
            {
                Source = ModSource.Modrinth,
                ProjectType = ModProjectType.Mod,
                Id = "P7dR8mSH",
                Slug = "fabric-api",
                Title = "Fabric API",
                Downloads = 500_000,
            };

            var fake = new FakeModCatalog(
                ModSource.Modrinth,
                items: [unrelatedHigherDownloads, sodiumProject],
                projects: new Dictionary<string, ModProject>
                {
                    ["AANobbMI"] = sodiumProject,
                    ["P7dR8mSH"] = depProject,
                },
                sha1Matches: new Dictionary<string, ContentOnlineMatch>
                {
                    ["abc123"] = new(sodiumProject, "v1", "0.6.0", "Sodium 0.6.0", ["1.21.4"], [ModLoader.Fabric]),
                },
                versionsByProject: new Dictionary<string, IReadOnlyList<ModVersion>>
                {
                    ["P7dR8mSH"] =
                    [
                        new ModVersion
                        {
                            Source = ModSource.Modrinth,
                            Id = "fapi-1",
                            ProjectId = "P7dR8mSH",
                            Name = "Fabric API 0.115.0",
                            VersionNumber = "0.115.0",
                            File = new ModFile("fabric-api.jar", "https://example.com/fapi.jar", null, 100),
                            GameVersions = ["1.21.4"],
                            Loaders = [ModLoader.Fabric],
                            ReleaseType = ModReleaseType.Release,
                        },
                    ],
                });

            var service = new ModCatalogService([fake], NullLogger<ModCatalogService>.Instance, cache, translations);

            // 1. 中文搜索自动转英文并把精确命中置顶（即使另一项目下载量更高）
            var page = await service.SearchAsync(new ModSearchQuery
            {
                Type = ModProjectType.Mod,
                Text = "钠",
                Sort = ModSort.Relevance,
            });

            Assert.Contains(fake.SearchTerms, t => t.Contains("Sodium", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Sodium", page.Items[0].Title);
            Assert.Equal("钠", page.Items[0].ChineseName);

            // 2. 命中搜索缓存仍保留中文译名
            var cachedPage = await service.SearchAsync(new ModSearchQuery
            {
                Type = ModProjectType.Mod,
                Text = "钠",
                Sort = ModSort.Relevance,
            });
            Assert.Equal("钠", cachedPage.Items[0].ChineseName);

            // 3. GetProjectAsync 附带译名
            var detail = await service.GetProjectAsync(ModSource.Modrinth, "AANobbMI");
            Assert.Equal("钠", detail.ChineseName);

            // 4. LookupBySha1Async 附带译名
            var lookup = await service.LookupBySha1Async(["abc123"]);
            Assert.Equal("钠", lookup["abc123"].Project.ChineseName);

            // 5. BuildInstallPlanAsync 主项目与前置都附带译名
            var mainVersion = new ModVersion
            {
                Source = ModSource.Modrinth,
                Id = "s-1",
                ProjectId = "AANobbMI",
                Name = "Sodium 0.6.0",
                VersionNumber = "0.6.0",
                File = new ModFile("sodium.jar", "https://example.com/sodium.jar", null, 100),
                GameVersions = ["1.21.4"],
                Loaders = [ModLoader.Fabric],
                Dependencies = [new ModDependency("P7dR8mSH", null, ModDependencyKind.Required)],
            };
            var plan = await service.BuildInstallPlanAsync(sodiumProject, mainVersion, "1.21.4", ModLoader.Fabric);
            Assert.Equal("钠", plan.Items[0].Project.ChineseName);
            Assert.Equal("Fabric API", plan.Items[1].Project.ChineseName);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void DeduplicatePreservesChineseNameAndMcModId()
    {
        var now = DateTimeOffset.UtcNow;
        var cf = new ModProject
        {
            Source = ModSource.CurseForge,
            ProjectType = ModProjectType.Mod,
            Id = "394468",
            Title = "Sodium",
            Loaders = [ModLoader.Fabric],
            UpdatedAt = now,
            ChineseName = null,
            McModId = null,
        };
        var mr = new ModProject
        {
            Source = ModSource.Modrinth,
            ProjectType = ModProjectType.Mod,
            Id = "AANobbMI",
            Title = "Sodium",
            Loaders = [ModLoader.Fabric],
            UpdatedAt = now,
            ChineseName = "钠",
            McModId = 1234,
        };

        var merged = ModCatalogService.Deduplicate([cf, mr]);
        var item = Assert.Single(merged);
        Assert.Equal("钠", item.ChineseName);
        Assert.Equal(1234, item.McModId);
    }

    private sealed class FakeModCatalog(
        ModSource source,
        IReadOnlyList<ModProject> items,
        IReadOnlyDictionary<string, ModProject> projects,
        IReadOnlyDictionary<string, ContentOnlineMatch> sha1Matches,
        IReadOnlyDictionary<string, IReadOnlyList<ModVersion>> versionsByProject) : IModCatalog
    {
        public ModSource Source => source;

        public List<string> SearchTerms { get; } = [];

        public Task<ModSearchPage> SearchAsync(ModSearchQuery query, CancellationToken ct = default)
        {
            SearchTerms.Add(query.Text);
            return Task.FromResult(new ModSearchPage
            {
                Items = items,
                TotalHits = items.Count,
                Offset = query.Offset,
                Limit = query.Limit,
            });
        }

        public Task<ModProject> GetProjectAsync(string projectId, CancellationToken ct = default) =>
            Task.FromResult(projects[projectId]);

        public Task<IReadOnlyList<ModVersion>> GetVersionsAsync(string projectId, ModVersionQuery query, CancellationToken ct = default) =>
            Task.FromResult(versionsByProject.TryGetValue(projectId, out var list) ? list : []);

        public Task<IReadOnlyList<ModCategory>> GetCategoriesAsync(ModProjectType type = ModProjectType.Mod, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ModCategory>>([]);

        public Task<IReadOnlyDictionary<string, ContentOnlineMatch>> LookupBySha1Async(
            IReadOnlyCollection<string> sha1Hashes,
            CancellationToken ct = default) =>
            Task.FromResult(sha1Matches);
    }
}
