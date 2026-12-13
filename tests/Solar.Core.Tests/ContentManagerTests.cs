using Solar.Core.Content;
using Solar.Core.Versions;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Xunit;

namespace Solar.Core.Tests;

/// <summary>Mods / 资源包 / 光影 的列表、导入与删除。</summary>
public sealed class ContentManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solar-test-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _paths;
    private readonly ContentManager _content;

    public ContentManagerTests()
    {
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
        _content = new ContentManager(new MinecraftPaths(_paths, new FakeSettings()));
    }

    [Fact]
    public void MissingDirectoryListsNothing()
    {
        Assert.Empty(_content.List(ContentKind.Mods));
    }

    [Fact]
    public void ListReturnsJarFilesForMods()
    {
        var mods = _content.GetContentDirectory(ContentKind.Mods);
        WriteFile(Path.Combine(mods, "sodium.jar"), "jar");
        WriteFile(Path.Combine(mods, "readme.txt"), "text");
        WriteFile(Path.Combine(mods, "config", "a.toml"), "toml");

        var packs = _content.List(ContentKind.Mods);

        // 只认 jar；说明文件和子目录都不显示，避免列表被杂物塞满
        Assert.Equal(["sodium.jar"], packs.Select(p => p.Name));
    }

    [Fact]
    public void ListAcceptsZipFilesAndFoldersForResourcePacks()
    {
        var packsDir = _content.GetContentDirectory(ContentKind.ResourcePacks);
        WriteFile(Path.Combine(packsDir, "faithful.zip"), "zip");
        WriteFile(Path.Combine(packsDir, "unzipped", "pack.mcmeta"), "meta");
        WriteFile(Path.Combine(packsDir, "notes.txt"), "text");

        var packs = _content.List(ContentKind.ResourcePacks);

        Assert.Equal(["faithful.zip", "unzipped"], packs.Select(p => p.Name).OrderBy(n => n));
        Assert.Contains(packs, p => p.Name == "unzipped" && p.IsDirectory);
    }

    [Fact]
    public void FoldersUseSeparateMetaText()
    {
        var dir = _content.GetContentDirectory(ContentKind.ShaderPacks);
        WriteFile(Path.Combine(dir, "bsl", "shaders", "block.properties"), "x");

        var pack = Assert.Single(_content.List(ContentKind.ShaderPacks));

        Assert.Equal("文件夹", pack.SizeText);
        Assert.StartsWith("文件夹 · ", pack.MetaText);
    }

    [Fact]
    public void AlwaysUsesSharedMinecraftDirectory()
    {
        // 页面暂时不区分实例与版本隔离，三个分区都读共享 .minecraft
        Assert.Equal(Path.Combine(_paths.DefaultMinecraft, "mods"), _content.GetContentDirectory(ContentKind.Mods));
        Assert.Equal(
            Path.Combine(_paths.DefaultMinecraft, "resourcepacks"),
            _content.GetContentDirectory(ContentKind.ResourcePacks));
        Assert.Equal(
            Path.Combine(_paths.DefaultMinecraft, "shaderpacks"),
            _content.GetContentDirectory(ContentKind.ShaderPacks));
    }

    [Fact]
    public async Task ImportCopiesFileWithoutRemovingSource()
    {
        var source = Path.Combine(_root, "download", "sodium.jar");
        WriteFile(source, "jar");

        await _content.ImportAsync(ContentKind.Mods, source, overwrite: false);

        Assert.Equal("jar", ReadFile(Path.Combine(_content.GetContentDirectory(ContentKind.Mods), "sodium.jar")));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task ImportWithoutOverwriteRejectsExistingName()
    {
        var target = Path.Combine(_content.GetContentDirectory(ContentKind.Mods), "a.jar");
        WriteFile(target, "old");
        var source = Path.Combine(_root, "download", "a.jar");
        WriteFile(source, "new");

        await Assert.ThrowsAsync<IOException>(
            () => _content.ImportAsync(ContentKind.Mods, source, overwrite: false));

        Assert.Equal("old", ReadFile(target));
    }

    [Fact]
    public async Task ImportWithOverwriteReplacesExistingFile()
    {
        var target = Path.Combine(_content.GetContentDirectory(ContentKind.Mods), "a.jar");
        WriteFile(target, "old");
        var source = Path.Combine(_root, "download", "a.jar");
        WriteFile(source, "new");

        await _content.ImportAsync(ContentKind.Mods, source, overwrite: true);

        Assert.Equal("new", ReadFile(target));
    }

    [Fact]
    public async Task ImportFolderCopiesWholeTree()
    {
        var source = Path.Combine(_root, "download", "bsl");
        WriteFile(Path.Combine(source, "shaders", "composite.fsh"), "shader");

        await _content.ImportAsync(ContentKind.ShaderPacks, source, overwrite: false);

        var copied = Path.Combine(
            _content.GetContentDirectory(ContentKind.ShaderPacks),
            "bsl",
            "shaders",
            "composite.fsh");
        Assert.Equal("shader", ReadFile(copied));
    }

    [Fact]
    public async Task ImportingAFolderIntoModsIsRejectedUpFront()
    {
        var source = Path.Combine(_root, "download", "old-mod");
        WriteFile(Path.Combine(source, "a.jar"), "jar");

        Assert.False(_content.CanImport(ContentKind.Mods, source, out var error));
        Assert.Contains("jar", error);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _content.ImportAsync(ContentKind.Mods, source, overwrite: false));
    }

    [Fact]
    public void UnsupportedExtensionIsRejected()
    {
        var source = Path.Combine(_root, "download", "notes.txt");
        WriteFile(source, "text");

        Assert.False(_content.CanImport(ContentKind.ResourcePacks, source, out var error));
        Assert.Contains("notes.txt", error);
    }

    [Fact]
    public void DeleteRemovesFile()
    {
        var target = Path.Combine(_content.GetContentDirectory(ContentKind.Mods), "a.jar");
        WriteFile(target, "jar");
        var pack = Assert.Single(_content.List(ContentKind.Mods));

        _content.Delete(ContentKind.Mods, pack);

        Assert.False(File.Exists(target));
    }

    [Fact]
    public void DeleteRefusesPathOutsideContentDirectory()
    {
        var outside = Path.Combine(_root, "important.txt");
        WriteFile(outside, "keep");

        var pack = new ContentPack("important.txt", outside, false, 4, DateTimeOffset.Now);

        Assert.Throws<InvalidOperationException>(
            () => _content.Delete(ContentKind.Mods, pack));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task ImportFolderWithTrailingSeparatorDoesNotWipeContentDirectory()
    {
        var existingPack = Path.Combine(_content.GetContentDirectory(ContentKind.ResourcePacks), "keep.zip");
        WriteFile(existingPack, "keep");

        var source = Path.Combine(_root, "download", "newpack");
        WriteFile(Path.Combine(source, "pack.mcmeta"), "meta");

        await _content.ImportAsync(ContentKind.ResourcePacks, source + Path.DirectorySeparatorChar, overwrite: true);

        Assert.True(File.Exists(existingPack));
        Assert.True(File.Exists(Path.Combine(_content.GetContentDirectory(ContentKind.ResourcePacks), "newpack", "pack.mcmeta")));
    }

    [Fact]
    public async Task SelfImportWithOverwritePreservesFile()
    {
        var target = Path.Combine(_content.GetContentDirectory(ContentKind.Mods), "sodium.jar");
        WriteFile(target, "keep-me");

        await _content.ImportAsync(ContentKind.Mods, target, overwrite: true);

        Assert.Equal("keep-me", ReadFile(target));
    }

    [Fact]
    public async Task IsolatedVersionDirectoryIsSeparateFromSharedRoot()
    {
        var instanceDir = Path.Combine(_paths.DefaultMinecraft, "versions", "1.21.4-fabric");
        var source = Path.Combine(_root, "download", "sodium.jar");
        WriteFile(source, "mod");

        await _content.ImportAsync(ContentKind.Mods, instanceDir, source, overwrite: false);

        Assert.Single(_content.List(ContentKind.Mods, instanceDir));
        Assert.Empty(_content.List(ContentKind.Mods));
    }

    [Fact]
    public void SetEnabledTogglesDisabledSuffixAndRejectsConflicts()
    {
        var instanceDir = Path.Combine(_paths.DefaultMinecraft, "versions", "1.21.4-fabric");
        var modPath = Path.Combine(_content.GetContentDirectory(ContentKind.Mods, instanceDir), "lithium.jar");
        WriteFile(modPath, "jar");

        var item = Assert.Single(_content.List(ContentKind.Mods, instanceDir));
        Assert.True(item.IsEnabled);

        var disabled = _content.SetEnabled(ContentKind.Mods, instanceDir, item, enabled: false);
        Assert.False(disabled.IsEnabled);
        Assert.True(disabled.IsDisabled);
        Assert.Equal("已禁用", disabled.StatusText);
        Assert.DoesNotContain("已禁用", disabled.MetaText);
        Assert.Equal("lithium.jar", disabled.DisplayName);
        Assert.Equal("lithium.jar.disabled", disabled.Name);
        Assert.True(File.Exists(disabled.FullPath));
        Assert.False(File.Exists(modPath));

        var reenabled = _content.SetEnabled(ContentKind.Mods, instanceDir, disabled, enabled: true);
        Assert.True(reenabled.IsEnabled);
        Assert.Equal("lithium.jar", reenabled.Name);
        Assert.True(File.Exists(modPath));

        // 存在同名冲突时拒绝覆盖
        WriteFile(modPath + ".disabled", "conflict");
        Assert.Throws<IOException>(() => _content.SetEnabled(ContentKind.Mods, instanceDir, reenabled, enabled: false));
    }

    [Fact]
    public async Task SavesListsOnlyFoldersAndRejectsFiles()
    {
        var instanceDir = Path.Combine(_paths.DefaultMinecraft, "versions", "1.21.4");
        var savesDir = _content.GetContentDirectory(ContentKind.Saves, instanceDir);
        WriteFile(Path.Combine(savesDir, "MyWorld", "level.dat"), "dat");
        WriteFile(Path.Combine(savesDir, "stray.zip"), "zip");

        var saves = _content.List(ContentKind.Saves, instanceDir);
        var only = Assert.Single(saves);
        Assert.Equal("MyWorld", only.Name);
        Assert.True(only.IsDirectory);

        var zipSource = Path.Combine(_root, "download", "world.zip");
        WriteFile(zipSource, "zip");
        Assert.False(_content.CanImport(ContentKind.Saves, zipSource, out _));

        var folderSource = Path.Combine(_root, "download", "ImportedWorld");
        WriteFile(Path.Combine(folderSource, "level.dat"), "dat2");
        await _content.ImportAsync(ContentKind.Saves, instanceDir, folderSource, overwrite: false);
        Assert.Equal(2, _content.List(ContentKind.Saves, instanceDir).Count);
    }

    [Fact]
    public void DisabledFilesMustHaveValidUnderlyingExtension()
    {
        var instanceDir = Path.Combine(_paths.DefaultMinecraft, "versions", "1.21.4-fabric");
        var modsDir = _content.GetContentDirectory(ContentKind.Mods, instanceDir);
        var packsDir = _content.GetContentDirectory(ContentKind.ResourcePacks, instanceDir);

        WriteFile(Path.Combine(modsDir, "sodium.jar.disabled"), "jar");
        WriteFile(Path.Combine(modsDir, "readme.txt.disabled"), "txt");
        WriteFile(Path.Combine(modsDir, ".disabled"), "empty");

        var listedMods = _content.List(ContentKind.Mods, instanceDir);
        var onlyMod = Assert.Single(listedMods);
        Assert.Equal("sodium.jar.disabled", onlyMod.Name);
        Assert.True(onlyMod.IsDisabled);

        WriteFile(Path.Combine(packsDir, "pack.zip.disabled"), "zip");
        WriteFile(Path.Combine(packsDir, "mod.jar.disabled"), "jar");

        var listedPacks = _content.List(ContentKind.ResourcePacks, instanceDir);
        var onlyPack = Assert.Single(listedPacks);
        Assert.Equal("pack.zip.disabled", onlyPack.Name);
        Assert.True(onlyPack.IsDisabled);

        var validDisabledMod = Path.Combine(_root, "download", "fabric-api.jar.disabled");
        var invalidDisabledTxt = Path.Combine(_root, "download", "notes.txt.disabled");
        var wrongKindDisabledMod = Path.Combine(_root, "download", "wrong.jar.disabled");
        WriteFile(validDisabledMod, "jar");
        WriteFile(invalidDisabledTxt, "txt");
        WriteFile(wrongKindDisabledMod, "jar");

        Assert.True(_content.CanImport(ContentKind.Mods, validDisabledMod, out _));
        Assert.False(_content.CanImport(ContentKind.Mods, invalidDisabledTxt, out _));
        Assert.False(_content.CanImport(ContentKind.ResourcePacks, wrongKindDisabledMod, out _));
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string ReadFile(string path) => File.ReadAllText(path);

    private sealed class FakeSettings : ISettingsService
    {
        public LauncherSettings Current { get; } = new();

        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
