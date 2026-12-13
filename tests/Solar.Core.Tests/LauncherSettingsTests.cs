using Solar.Core.Json;
using Solar.Core.Settings;
using Xunit;

namespace Solar.Core.Tests;

/// <summary>settings.json 的默认值与枚举读写。</summary>
public sealed class LauncherSettingsTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "solar-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    [Fact]
    public async Task MissingFileDefaultsToAll()
    {
        var settings = (await JsonFile.ReadAsync<LauncherSettings>(_path, fallback: new LauncherSettings()))!;

        Assert.Equal(VersionIsolationScope.All, settings.DefaultIsolationScope);
    }

    [Fact]
    public async Task EmptyJsonDefaultsToAll()
    {
        await File.WriteAllTextAsync(_path, "{ }");

        var settings = await JsonFile.ReadAsync<LauncherSettings>(_path);

        Assert.NotNull(settings);
        Assert.Equal(VersionIsolationScope.All, settings.DefaultIsolationScope);
    }

    [Fact]
    public async Task ScopeRoundTrips()
    {
        await File.WriteAllTextAsync(_path, """{ "DefaultIsolationScope": 1 }""");

        var settings = (await JsonFile.ReadAsync<LauncherSettings>(_path))!;
        Assert.Equal(VersionIsolationScope.Modable, settings.DefaultIsolationScope);

        await JsonFile.WriteAsync(_path, settings);
        Assert.Contains("DefaultIsolationScope", await File.ReadAllTextAsync(_path));
    }

    [Fact]
    public async Task JavaSettingsRoundTripThroughSettingsService()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "solar-settings-svc-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var app = new Paths.AppPaths(dataRoot: dataRoot);
            app.EnsureCreated();

            var svc = new SettingsService(app);
            Assert.True(svc.Current.AutoDownloadJava);

            svc.Current.AutoDownloadJava = false;
            svc.Current.CustomJavaPaths.Add(@"C:\Java\jdk-21\bin\java.exe");
            await svc.SaveAsync();

            var reloaded = new SettingsService(app);
            await reloaded.LoadAsync();

            Assert.False(reloaded.Current.AutoDownloadJava);
            Assert.Single(reloaded.Current.CustomJavaPaths);
            Assert.Equal(@"C:\Java\jdk-21\bin\java.exe", reloaded.Current.CustomJavaPaths[0]);
        }
        finally
        {
            if (Directory.Exists(dataRoot))
            {
                Directory.Delete(dataRoot, recursive: true);
            }
        }
    }

    public void Dispose()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }
}
