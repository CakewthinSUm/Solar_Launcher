using Solar.Mcp.Runtime;
using Xunit;

namespace Solar.Mcp.Tests;

public sealed class GameConfigEditorTests : IDisposable
{
    private readonly string _root;
    private readonly string _gameDir;
    private readonly string _backupDir;
    private readonly GameConfigEditor _editor = new();

    public GameConfigEditorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SolarConfigTest_" + Guid.NewGuid().ToString("N")[..8]);
        _gameDir = Path.Combine(_root, "game");
        _backupDir = Path.Combine(_root, "backups");
        Directory.CreateDirectory(Path.Combine(_gameDir, "config"));
        File.WriteAllText(Path.Combine(_gameDir, "options.txt"), "lang:zh_cn\nmaxFps:120\n");
        File.WriteAllText(Path.Combine(_gameDir, "config", "sodium.json"), "{\"enable_vsync\": true}");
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
        }
    }

    [Fact]
    public async Task WriteAndRestoreConfig_CreatesBackupAndRollsBackCleanly()
    {
        var files = _editor.ListConfigs(_gameDir);
        Assert.Contains(files, f => f.RelativePath == "options.txt");
        Assert.Contains(files, f => f.RelativePath == "config/sodium.json");

        var (backupId, rel, _) = await _editor.WriteConfigAsync(
            _gameDir,
            _backupDir,
            "options.txt",
            newContent: null,
            findText: "maxFps:120",
            replaceText: "maxFps:240",
            replaceAll: false);

        Assert.False(string.IsNullOrWhiteSpace(backupId));
        Assert.Equal("options.txt", rel);

        var (updated, _) = await _editor.ReadConfigAsync(_gameDir, "options.txt");
        Assert.Contains("maxFps:240", updated);

        var backups = _editor.ListBackups(_backupDir);
        Assert.Single(backups);
        Assert.Equal(backupId, backups[0].BackupId);

        await _editor.RestoreBackupAsync(_gameDir, _backupDir, backupId);
        var (restored, _) = await _editor.ReadConfigAsync(_gameDir, "options.txt");
        Assert.Contains("maxFps:120", restored);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("config/../../secret.txt")]
    [InlineData("mods/evil.jar")]
    [InlineData("saves/world/level.dat")]
    [InlineData("config/script.exe")]
    [InlineData("C:\\Windows\\win.ini")]
    public async Task ReadConfig_RejectsUnsafeOrDisallowedPaths(string badPath)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _editor.ReadConfigAsync(_gameDir, badPath));
    }
}
