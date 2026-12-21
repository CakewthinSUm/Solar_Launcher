using System.IO.Compression;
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

    [Fact]
    public async Task ExportSaveZipCreatesShareableArchiveWithRootFolder()
    {
        var instanceDir = Path.Combine(_paths.DefaultMinecraft, "versions", "1.21.4");
        var savesDir = _content.GetContentDirectory(ContentKind.Saves, instanceDir);
        var worldDir = Path.Combine(savesDir, "MyWorld");
        WriteFile(Path.Combine(worldDir, "level.dat"), "level-data");
        WriteFile(Path.Combine(worldDir, "region", "r.0.0.mca"), "region-data");
        Directory.CreateDirectory(Path.Combine(worldDir, "empty-folder"));

        var savePack = Assert.Single(_content.List(ContentKind.Saves, instanceDir));
        var zipPath = Path.Combine(_root, "exports", "backup.zip");

        var count = await _content.ExportSaveZipAsync(instanceDir, savePack, zipPath);

        Assert.Equal(2, count);
        Assert.True(File.Exists(zipPath));

        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("MyWorld/level.dat", names);
        Assert.Contains("MyWorld/region/r.0.0.mca", names);
        Assert.Contains("MyWorld/empty-folder/", names);

        // 拒绝打包到存档文件夹自身内部
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _content.ExportSaveZipAsync(instanceDir, savePack, Path.Combine(worldDir, "inside.zip")));

        // 文件名清洗
        var suggested = ContentManager.BuildSaveArchiveFileName("我的:世界/测试?", "MyWorld");
        Assert.EndsWith(".zip", suggested);
        Assert.DoesNotContain(':', suggested);
        Assert.DoesNotContain('/', suggested);
        Assert.DoesNotContain('?', suggested);
    }

    [Fact]
    public async Task ImportSaveZipSupportsWrappedFlatAndRejectsInvalidArchives()
    {
        var instanceDir = Path.Combine(_paths.DefaultMinecraft, "versions", "1.21.4");
        var savesDir = _content.GetContentDirectory(ContentKind.Saves, instanceDir);

        // 1. 标准带根目录存档 ZIP（与 ExportSaveZipAsync 产出格式一致）
        var wrappedZip = Path.Combine(_root, "wrapped.zip");
        using (var zip = ZipFile.Open(wrappedZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "MyExportedWorld/level.dat", "dat-wrapped");
            WriteZipEntry(zip, "MyExportedWorld/region/r.0.0.mca", "mca-data");
            WriteZipEntry(zip, "__MACOSX/._MyExportedWorld", "junk");
        }

        Assert.True(_content.CanImport(ContentKind.Saves, wrappedZip, out _));
        Assert.Equal("MyExportedWorld", _content.TryResolveSaveZipFolderName(wrappedZip));

        await _content.ImportAsync(ContentKind.Saves, instanceDir, wrappedZip, overwrite: false);
        Assert.Equal("dat-wrapped", ReadFile(Path.Combine(savesDir, "MyExportedWorld", "level.dat")));
        Assert.Equal("mca-data", ReadFile(Path.Combine(savesDir, "MyExportedWorld", "region", "r.0.0.mca")));
        Assert.False(Directory.Exists(Path.Combine(savesDir, "MyExportedWorld", "__MACOSX")));

        // 同名且未开启覆盖时抛 IOException
        await Assert.ThrowsAsync<IOException>(
            () => _content.ImportAsync(ContentKind.Saves, instanceDir, wrappedZip, overwrite: false));

        // 2. 扁平结构 ZIP（level.dat 直接位于根目录）
        var flatZip = Path.Combine(_root, "FlatWorld.zip");
        using (var zip = ZipFile.Open(flatZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "level.dat", "dat-flat");
        }

        Assert.True(_content.CanImport(ContentKind.Saves, flatZip, out _));
        Assert.Equal("FlatWorld", _content.TryResolveSaveZipFolderName(flatZip));
        await _content.ImportAsync(ContentKind.Saves, instanceDir, flatZip, overwrite: false);
        Assert.Equal("dat-flat", ReadFile(Path.Combine(savesDir, "FlatWorld", "level.dat")));

        // 3. 缺少 level.dat 的普通 ZIP 被拒绝
        var badZip = Path.Combine(_root, "not-a-world.zip");
        using (var zip = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "readme.txt", "hi");
        }

        Assert.False(_content.CanImport(ContentKind.Saves, badZip, out var badError));
        Assert.Contains("level.dat", badError);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _content.ImportAsync(ContentKind.Saves, instanceDir, badZip, overwrite: false));

        // 4. Zip-Slip 路径穿越防御
        var slipZip = Path.Combine(_root, "slip.zip");
        using (var zip = ZipFile.Open(slipZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "SafeWorld/level.dat", "dat");
            WriteZipEntry(zip, "SafeWorld/../../escaped.txt", "evil");
        }

        await Assert.ThrowsAsync<InvalidDataException>(
            () => _content.ImportAsync(ContentKind.Saves, instanceDir, slipZip, overwrite: true));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(savesDir)!, "escaped.txt")));
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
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
