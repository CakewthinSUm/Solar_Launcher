using Solar.Core.Paths;
using Solar.Core.Settings;
using Xunit;

namespace Solar.Core.Tests;

/// <summary>多 MC 文件夹管理、切换、版本记忆与持久化往返。</summary>
public sealed class MinecraftFolderServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solar-folders-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _app;
    private readonly SettingsService _settings;
    private readonly MinecraftPaths _paths;
    private readonly MinecraftFolderService _service;

    public MinecraftFolderServiceTests()
    {
        _app = new AppPaths(_root);
        _app.EnsureCreated();
        _settings = new SettingsService(_app);
        _paths = new MinecraftPaths(_app, _settings);
        _service = new MinecraftFolderService(_app, _settings, _paths);
    }

    [Fact]
    public void EmptySettingsInitializesDefaultFolderAndPreservesLegacyDirectory()
    {
        var customDir = Path.Combine(_root, "legacy-mc");
        _settings.Current.MinecraftDirectory = customDir;

        var folders = _service.GetFolders();

        var only = Assert.Single(folders);
        Assert.Equal("default", only.Id);
        Assert.Equal(customDir, _service.ResolvePath(only));
        Assert.Equal(customDir, _paths.MinecraftRoot);
    }

    [Fact]
    public async Task AddSwitchRenameAndRemoveFoldersUpdatesMinecraftRoot()
    {
        var dirB = Path.Combine(_root, "pack-b", ".minecraft");
        Directory.CreateDirectory(dirB);

        var added = await _service.AddFolderAsync("整合包B", dirB, activate: true);

        Assert.Equal(2, _service.GetFolders().Count);
        Assert.Equal(added.Id, _service.GetActiveFolder().Id);
        Assert.Equal(dirB, _paths.MinecraftRoot);

        await _service.RenameFolderAsync(added.Id, "我的整合包");
        Assert.Equal("我的整合包", _service.GetActiveFolder().Name);

        // 重复路径应被拦截
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AddFolderAsync("重复", dirB));

        // 切换回默认文件夹
        await _service.SetActiveFolderAsync("default");
        Assert.Equal(_app.DefaultMinecraft, _paths.MinecraftRoot);

        // 删除非激活文件夹
        await _service.RemoveFolderAsync(added.Id);
        Assert.Single(_service.GetFolders());

        // 不能删除最后一个文件夹
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.RemoveFolderAsync("default"));
    }

    [Fact]
    public async Task EachFolderRemembersSelectedVersionAndPersistsAcrossReload()
    {
        var dirB = Path.Combine(_root, "pack-b");
        Directory.CreateDirectory(dirB);

        await _service.SetSelectedVersionAsync("1.21.4");
        var folderB = await _service.AddFolderAsync("B", dirB, activate: true);
        await _service.SetSelectedVersionAsync("1.20.1-forge");

        Assert.Equal("1.20.1-forge", _service.GetSelectedVersionId());

        await _service.SetActiveFolderAsync("default");
        Assert.Equal("1.21.4", _service.GetSelectedVersionId());

        // 通过新的 SettingsService 从磁盘重载，验证深拷贝持久化完整无丢失
        var reloadedSettings = new SettingsService(_app);
        await reloadedSettings.LoadAsync();
        var reloadedPaths = new MinecraftPaths(_app, reloadedSettings);
        var reloadedService = new MinecraftFolderService(_app, reloadedSettings, reloadedPaths);

        Assert.Equal(2, reloadedService.GetFolders().Count);
        Assert.Equal("1.21.4", reloadedService.GetSelectedVersionId());

        await reloadedService.SetActiveFolderAsync(folderB.Id);
        Assert.Equal("1.20.1-forge", reloadedService.GetSelectedVersionId());
        Assert.Equal(dirB, reloadedPaths.MinecraftRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
