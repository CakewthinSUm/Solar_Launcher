using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Addons;
using Solar.Core.Download;
using Solar.Core.Versions;
using Solar.Core.Java;
using Solar.Core.Loaders;
using Solar.Core.Minecraft;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Xunit;

namespace Solar.Core.Tests;

/// <summary>
/// 创建版本的编排：用假的下载器与安装器验证步骤顺序、进度上报，
/// 以及「失败也保留记录」这条约定。
/// </summary>
public sealed class VersionCreationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solar-create-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _paths;
    private readonly FakeSettings _settings = new();
    private readonly MinecraftPaths _mcPaths;
    private readonly VersionRepository _repository;
    private readonly FakeLoaderInstaller _loaderInstaller = new();
    private readonly FakeDownloader _downloader = new();

    public VersionCreationTests()
    {
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
        _mcPaths = new MinecraftPaths(_paths, _settings);
        _mcPaths.EnsureCreated();

        var scanner = new VersionScanner(_mcPaths, NullLogger<VersionScanner>.Instance);
        _repository = new VersionRepository(
            _mcPaths, scanner, NullLogger<VersionRepository>.Instance);
    }

    private VersionCreationService CreateService() => new(
        _mcPaths,
        _repository,
        new FakeResolver(_mcPaths),
        _downloader,
        _loaderInstaller,
        new FakeOptiFine(),
        new FakeLiteLoaderInstaller(),
        new FakeModInstaller(_mcPaths),
        new FakeJavaDetector(),
        new HttpClient(new FakeHandler()),
        NullLogger<VersionCreationService>.Instance);

    [Fact]
    public async Task VanillaVersionIsSavedWithoutLoader()
    {
        var progress = new List<VersionCreateProgress>();

        var instance = await CreateService().CreateAsync(
            new VersionCreateRequest("原版版本", "1.21.4", new ComponentSelection(), false),
            new Progress<VersionCreateProgress>(progress.Add));

        Assert.Equal("原版版本", instance.Name);
        Assert.Equal("原版版本", instance.Id);
        Assert.Equal("1.21.4", instance.MinecraftVersion);
        Assert.Equal(ModLoader.Vanilla, instance.Loader);
        Assert.True(instance.LoaderInstalled);
        Assert.False(instance.VersionIsolation);
        Assert.False(instance.IsModable);

        var saved = await _repository.GetAsync(instance.Id);
        Assert.NotNull(saved);
        Assert.False(saved!.IsModable);

        Assert.Equal(1, _downloader.Calls);
        Assert.Equal(0, _loaderInstaller.Calls);

        // 阶段要覆盖准备与下载，界面上的进度条才有东西可显示
        Assert.Contains(progress, p => p.Stage == VersionCreateStage.Preparing);
        Assert.Contains(progress, p => p.Stage == VersionCreateStage.DownloadingGame);
    }

    [Fact]
    public async Task LoaderVersionInstallsLoaderBeforeDownloading()
    {
        var instance = await CreateService().CreateAsync(
            new VersionCreateRequest(
                "Fabric 版本",
                "1.21.4",
                new ComponentSelection { Loader = ModLoader.Fabric, LoaderVersion = "0.16.9" },
                true));

        Assert.Equal(ModLoader.Fabric, instance.Loader);
        Assert.Equal("0.16.9", instance.LoaderVersion);
        Assert.True(instance.LoaderInstalled);
        Assert.Equal("Fabric 版本", instance.Id);
        Assert.True(instance.VersionIsolation);
        Assert.True(instance.IsModable);

        // 落盘后重新扫描也能读回来，供列表分组使用
        var saved = await _repository.GetAsync(instance.Id);
        Assert.True(saved!.IsModable);

        // 自定义文件夹名直接作为加载器的目标版本 id
        Assert.Equal(instance.Id, _loaderInstaller.TargetVersionId);
        Assert.DoesNotContain("installer-temp", _downloader.VersionIds);
    }

    [Fact]
    public async Task FabricApiIsDownloadedIntoIsolatedModsFolder()
    {
        var instance = await CreateService().CreateAsync(
            new VersionCreateRequest(
                "带 API",
                "1.21.4",
                new ComponentSelection
                {
                    Loader = ModLoader.Fabric,
                    LoaderVersion = "0.16.9",
                    FabricApi = new AddonModVersion(
                        "0.119.4+1.21.4",
                        new Solar.Core.Mods.ModFile(
                            "fabric-api.jar", "https://example.invalid/fabric-api.jar", null, 0)),
                },
                VersionIsolation: true));

        Assert.Contains("fabric-api.jar", instance.CompanionMods);

        var modsDirectory = Path.Combine(_mcPaths.Versions, instance.Id, "mods");
        Assert.True(Directory.Exists(modsDirectory));
        Assert.True(File.Exists(Path.Combine(modsDirectory, "fabric-api.jar")));
    }

    [Fact]
    public async Task FailureKeepsVersionRecordForRetry()
    {
        _downloader.Throw = new InvalidOperationException("网络断了");

        var service = CreateService();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(
            new VersionCreateRequest(
                "半成品",
                "1.21.4",
                new ComponentSelection { Loader = ModLoader.Fabric, LoaderVersion = "0.16.9" },
                false)));

        var all = await _repository.GetAllAsync();

        Assert.Single(all);
        Assert.Equal("半成品", all[0].Name);
    }

    [Fact]
    public async Task MissingLoaderVersionIsRejected()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(
            new VersionCreateRequest(
                "没有版本",
                "1.21.4",
                new ComponentSelection { Loader = ModLoader.Forge, LoaderVersion = null },
                false)));
    }

    [Fact]
    public async Task ExistingVersionNameIsRejectedBeforeDownloading()
    {
        // 已有同名版本：加载器安装器原本会直接覆盖它的版本 JSON 与设置
        var directory = _mcPaths.GetVersionDirectory("Fabric 版本");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "Fabric 版本.json"),
            """{"id":"Fabric 版本","mainClass":"net.minecraft.client.main.Main"}""");

        var settingsFile = _mcPaths.GetVersionSettingsFile("Fabric 版本");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
        File.WriteAllText(settingsFile, """{"DisplayName":"原有版本"}""");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(
            new VersionCreateRequest(
                "Fabric 版本",
                "1.21.4",
                new ComponentSelection { Loader = ModLoader.Fabric, LoaderVersion = "0.16.9" },
                true)));

        Assert.Contains("已存在同名版本", error.Message);

        // 检查发生在下载之前，已有版本没有被改动
        Assert.Equal(0, _downloader.Calls);
        Assert.Equal(0, _loaderInstaller.Calls);
        Assert.Equal("原有版本", (await _repository.GetAsync("Fabric 版本"))!.Name);
    }

    [Fact]
    public async Task ExistingCustomNameIsRejectedBeforeDownloading()
    {
        Directory.CreateDirectory(_mcPaths.GetVersionDirectory("我的原版"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(
            new VersionCreateRequest("我的原版", "1.21.4", new ComponentSelection(), false)));

        Assert.Equal(0, _downloader.Calls);
    }

    [Fact]
    public async Task ExistingVanillaFolderIsRejectedWhenNameIsEmpty()
    {
        // 没有自定义名、也没有附加组件时，版本 id 就是游戏版本号
        var directory = _mcPaths.GetVersionDirectory("1.21.4");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "1.21.4.json"),
            """{"id":"1.21.4","mainClass":"net.minecraft.client.main.Main"}""");

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(
            new VersionCreateRequest("", "1.21.4", new ComponentSelection(), false)));

        Assert.Equal(0, _downloader.Calls);
    }

    [Fact]
    public async Task OptiFineWithLoaderGoesToModsInsteadOfProfile()
    {
        var instance = await CreateService().CreateAsync(
            new VersionCreateRequest(
                "Forge + OptiFine",
                "1.20.1",
                new ComponentSelection
                {
                    Loader = ModLoader.Forge,
                    LoaderVersion = "47.3.0",
                    OptiFine = new OptiFineBuild("1.20.1", "HD_U", "I6", "OptiFine_1.20.1_HD_U_I6.jar", null),
                },
                VersionIsolation: true));

        // 有主加载器时不生成 OptiFine profile，版本 Id 仍是创建时指定的名字
        Assert.Equal("Forge + OptiFine", instance.Id);
        Assert.Equal("1.20.1_HD_U_I6", instance.OptiFineVersion);
        Assert.Contains("OptiFine_1.20.1_HD_U_I6.jar", instance.CompanionMods);
    }

    [Fact]
    public void OnlyLoadersAndLiteLoaderCountAsModable()
    {
        Assert.False(new ComponentSelection().IsModable);

        // 与 PCL 一致：OptiFine 不是模组加载器，只有 OptiFine 的版本算常规版本
        Assert.False(new ComponentSelection
        {
            OptiFine = new OptiFineBuild("1.12.2", "HD_U", "G5", "OptiFine_1.12.2_HD_U_G5.jar", null),
        }.IsModable);

        // 有加载器时 OptiFine 只是附加 Mod，不改变可装 Mod 的判定
        Assert.True(new ComponentSelection
        {
            Loader = ModLoader.Forge,
            LoaderVersion = "47.3.0",
            OptiFine = new OptiFineBuild("1.20.1", "HD_U", "I6", "OptiFine_1.20.1_HD_U_I6.jar", null),
        }.IsModable);

        Assert.True(new ComponentSelection
        {
            LiteLoader = new LiteLoaderBuild("1.12.2", "1.12.2-RC", "com.mumfrey.liteloader.launch.LiteLoaderTweaker", []),
        }.IsModable);

        Assert.True(new ComponentSelection { Loader = ModLoader.Fabric, LoaderVersion = "0.16.9" }.IsModable);
    }

    [Fact]
    public void DisplayLoaderIncludesAddons()
    {
        var instance = new GameVersion
        {
            Loader = ModLoader.Fabric,
            LoaderVersion = "0.16.9",
            OptiFineVersion = "1.20.1_HD_U_I6",
        };

        Assert.Equal("Fabric 0.16.9 · OptiFine 1.20.1_HD_U_I6", instance.DisplayLoader);

        var optifineOnly = new GameVersion { OptiFineVersion = "1.12.2_HD_U_G5" };
        Assert.Equal("OptiFine 1.12.2_HD_U_G5", optifineOnly.DisplayLoader);

        var vanilla = new GameVersion();
        Assert.Equal("原版", vanilla.DisplayLoader);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // 测试清理失败不影响结果
        }
    }

    private sealed class FakeLoaderInstaller : ILoaderInstaller
    {
        public int Calls { get; private set; }
        public string? TargetVersionId { get; private set; }

        public Task<string> InstallAsync(
            ModLoader loader,
            string minecraftVersion,
            string loaderVersion,
            string javaPath,
            IProgress<LoaderInstallProgress>? progress = null,
            CancellationToken ct = default,
            string? targetVersionId = null)
        {
            Calls++;
            TargetVersionId = targetVersionId;
            progress?.Report(new LoaderInstallProgress("正在下载加载器库", 1, 2));

            if (!string.IsNullOrWhiteSpace(targetVersionId))
            {
                return Task.FromResult(targetVersionId);
            }

            var id = loader switch
            {
                ModLoader.Fabric => $"fabric-loader-{loaderVersion}-{minecraftVersion}",
                ModLoader.Quilt => $"quilt-loader-{loaderVersion}-{minecraftVersion}",
                ModLoader.NeoForge => $"neoforge-{loaderVersion}",
                _ => $"{minecraftVersion}-forge-{loaderVersion}",
            };

            return Task.FromResult(id);
        }
    }

    private sealed class FakeDownloader : IGameDownloader
    {
        public int Calls { get; private set; }
        public List<string> VersionIds { get; } = new();
        public Exception? Throw { get; set; }

        public Task DownloadAsync(
            GameVersion instance,
            ResolvedVersion version,
            IProgress<DownloadProgress>? progress = null,
            CancellationToken ct = default)
        {
            Calls++;
            VersionIds.Add(instance.Id);

            if (Throw is not null)
            {
                throw Throw;
            }

            progress?.Report(new DownloadProgress(1, 1, 100, 100) { CurrentFile = "client.jar" });
            return Task.CompletedTask;
        }
    }

    private sealed class FakeResolver(MinecraftPaths paths) : IVersionResolver
    {
        public Task<ResolvedVersion> ResolveAsync(string versionId, CancellationToken ct = default)
        {
            // 真实解析器会把版本 JSON 落盘；版本列表靠它识别版本
            Directory.CreateDirectory(paths.GetVersionDirectory(versionId));
            var jsonPath = paths.GetVersionJsonPath(versionId);
            if (!File.Exists(jsonPath))
            {
                File.WriteAllText(
                    jsonPath,
                    $$"""{"id":"{{versionId}}","mainClass":"net.minecraft.client.main.Main"}""");
            }

            return Task.FromResult(new ResolvedVersion
            {
                Detail = new Solar.Core.Models.VersionDetail
                {
                    Id = versionId,
                    MainClass = "net.minecraft.client.main.Main",
                },
                Chain = [],
            });
        }

        public Task<Solar.Core.Models.VersionDetail> DownloadVersionJsonAsync(
            Solar.Core.Models.VersionSummary summary, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeOptiFine : IOptiFineService
    {
        public Task<IReadOnlyList<OptiFineBuild>> GetBuildsAsync(string minecraftVersion, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OptiFineBuild>>([]);

        public string GetInstallerUrl(OptiFineBuild build) => "https://example.invalid/optifine.jar";

        public Task<string> InstallAsync(
            OptiFineBuild build,
            string minecraftVersion,
            string vanillaJarPath,
            string vanillaJsonPath,
            string javaPath,
            IProgress<LoaderInstallProgress>? progress = null,
            CancellationToken ct = default) =>
            Task.FromResult($"{minecraftVersion}-OptiFine_{build.DisplayVersion}");
    }

    private sealed class FakeLiteLoaderInstaller : ILiteLoaderInstaller
    {
        public Task<string> InstallAsync(
            LiteLoaderBuild build,
            string minecraftVersion,
            IProgress<LoaderInstallProgress>? progress = null,
            CancellationToken ct = default) =>
            Task.FromResult($"{minecraftVersion}-LiteLoader");
    }

    /// <summary>
    /// 附加 Mod 现在走 <see cref="Solar.Core.Mods.IModInstaller"/>。这里照它的落点规则
    /// （实例实际使用的游戏目录下的 mods/）把文件写出去，让隔离相关的断言仍然有效。
    /// </summary>
    private sealed class FakeModInstaller(MinecraftPaths paths) : Solar.Core.Mods.IModInstaller
    {
        public string GetContentDirectory(
            GameVersion? instance,
            Solar.Core.Mods.ModProjectType type,
            string? world = null) =>
            Path.Combine(
                instance is null
                    ? paths.MinecraftRoot
                    : paths.ResolveGameDirectory(instance.Id, instance.VersionIsolation),
                type.ContentFolder() ?? "mods");

        public bool IsInstalled(
            GameVersion? instance,
            Solar.Core.Mods.ModProjectType type,
            Solar.Core.Mods.ModFile file,
            string? world = null) =>
            File.Exists(Path.Combine(GetContentDirectory(instance, type, world), file.FileName));

        public IReadOnlyList<string> GetWorlds(GameVersion? instance) => [];

        public Task<Solar.Core.Mods.ModInstallResult> InstallAsync(
            GameVersion? instance,
            Solar.Core.Mods.ModProjectType type,
            Solar.Core.Mods.ModInstallPlan plan,
            string? world = null,
            bool overwrite = false,
            IProgress<Solar.Core.Download.DownloadProgress>? progress = null,
            CancellationToken ct = default)
        {
            var directory = GetContentDirectory(instance, type, world);
            Directory.CreateDirectory(directory);

            var files = new List<string>();
            foreach (var item in plan.Pending)
            {
                var name = item.Version!.File.FileName;
                File.WriteAllText(Path.Combine(directory, name), "stub");
                files.Add(name);
            }

            return Task.FromResult(new Solar.Core.Mods.ModInstallResult(files.Count, 0, files));
        }
    }

    private sealed class FakeJavaDetector : IJavaDetector
    {
        public Task<IReadOnlyList<JavaRuntime>> DetectAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JavaRuntime>>([new JavaRuntime("java.exe", "21", 21)]);

        public Task<IReadOnlyList<JavaRuntime>> DetectAsync(bool forceRefresh, CancellationToken ct = default) =>
            DetectAsync(ct);

        public Task<JavaRuntime?> ProbeAsync(string javaPath, CancellationToken ct = default) =>
            Task.FromResult<JavaRuntime?>(new JavaRuntime(javaPath, "21", 21));

        public void InvalidateCache() { }

        public JavaRuntime? Select(IReadOnlyList<JavaRuntime> runtimes, Solar.Core.Java.JavaRequirement requirement) =>
            runtimes.FirstOrDefault(requirement.IsSatisfiedBy);
    }

    private sealed class FakeSettings : Solar.Core.Settings.ISettingsService
    {
        public Solar.Core.Settings.LauncherSettings Current { get; } = new();
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // 附加 Mod 的下载：返回一小段内容，验证落盘即可
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4]),
            };

            return Task.FromResult(response);
        }
    }
}
