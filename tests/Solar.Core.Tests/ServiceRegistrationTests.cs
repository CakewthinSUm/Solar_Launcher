using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Solar.Core;
using Solar.Core.Content;
using Solar.Core.Java;
using Solar.Core.Launch;
using Solar.Core.Modpacks;
using Solar.Core.Mods;
using Solar.Core.Paths;
using Solar.Core.Updates;
using Solar.Core.Versions;
using Xunit;

namespace Solar.Core.Tests;

/// <summary>DI 接线：新增/改名的服务都能从容器里解析出来。</summary>
public sealed class ServiceRegistrationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "solar-di-" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void CoreServicesResolve()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSolarCore(_root);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });

        Assert.NotNull(provider.GetRequiredService<MinecraftPaths>());
        Assert.NotNull(provider.GetRequiredService<IMinecraftFolderService>());
        Assert.NotNull(provider.GetRequiredService<IVersionRepository>());
        Assert.NotNull(provider.GetRequiredService<IVersionScanner>());
        Assert.NotNull(provider.GetRequiredService<IVersionCreationService>());
        Assert.NotNull(provider.GetRequiredService<IGameLaunchService>());
        Assert.NotNull(provider.GetRequiredService<IGameProcessManager>());
        Assert.NotNull(provider.GetRequiredService<ICrashAnalyzer>());
        Assert.NotNull(provider.GetRequiredService<ICrashReportExporter>());
        Assert.NotNull(provider.GetRequiredService<IModpackService>());
        Assert.NotNull(provider.GetRequiredService<IJavaDetector>());
        Assert.NotNull(provider.GetRequiredService<IJavaDownloadService>());
        Assert.NotNull(provider.GetRequiredService<IContentManager>());
        Assert.NotNull(provider.GetRequiredService<IContentMetadataReader>());
        Assert.NotNull(provider.GetRequiredService<IContentOnlineLookupService>());
        Assert.NotNull(provider.GetRequiredService<IModTranslationService>());
        Assert.NotNull(provider.GetRequiredService<IContentUpdateService>());
        Assert.NotNull(provider.GetRequiredService<IUpdateService>());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
