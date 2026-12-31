using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Solar.Core.Content;

public interface IKeybindVaultService
{
    /// <summary>读取 <c>options.txt</c> 中所有 <c>key_*</c> 行并增量合并保存到 <c>.solar/keybind-vault.json</c>。</summary>
    int CaptureFromOptions(string gameDirectory);

    /// <summary>将保险库中存在但当前 <c>options.txt</c> 缺失的 <c>key_*</c> 行补回（绝不覆盖已有按键）。</summary>
    int RestoreMissingToOptions(string gameDirectory);

    /// <summary>启动游戏前同步：先捕获最新修改，再补回缺失的 Mod 专属快捷键。</summary>
    void SyncBeforeLaunch(string gameDirectory);
}

/// <summary>
/// 轻量快捷键保险库：避免未隔离环境下切换 Mod 集进游戏后，
/// 原版 MC 保存 <c>options.txt</c> 时把未加载 Mod 的 <c>key_*</c> 行静默抹掉。
/// </summary>
public sealed class KeybindVaultService(ILogger<KeybindVaultService>? logger = null) : IKeybindVaultService
{
    private const string VaultFileName = "keybind-vault.json";
    private const string OptionsFileName = "options.txt";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly object _sync = new();

    public static string GetVaultPath(string gameDirectory) =>
        Path.Combine(gameDirectory, ".solar", VaultFileName);

    public int CaptureFromOptions(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return 0;
        }

        var optionsPath = Path.Combine(gameDirectory, OptionsFileName);
        if (!File.Exists(optionsPath))
        {
            return 0;
        }

        lock (_sync)
        {
            try
            {
                var vault = LoadVaultUnsafe(gameDirectory);
                var captured = 0;

                foreach (var line in File.ReadLines(optionsPath))
                {
                    if (!TryParseKeyLine(line, out var key, out var value))
                    {
                        continue;
                    }

                    if (!vault.TryGetValue(key, out var existing) || !string.Equals(existing, value, StringComparison.Ordinal))
                    {
                        vault[key] = value;
                    }

                    captured++;
                }

                if (captured > 0)
                {
                    SaveVaultUnsafe(gameDirectory, vault);
                }

                return captured;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger?.LogWarning(ex, "捕获 options.txt 快捷键快照失败: {Dir}", gameDirectory);
                return 0;
            }
        }
    }

    public int RestoreMissingToOptions(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return 0;
        }

        var optionsPath = Path.Combine(gameDirectory, OptionsFileName);
        var vaultPath = GetVaultPath(gameDirectory);
        if (!File.Exists(optionsPath) || !File.Exists(vaultPath))
        {
            return 0;
        }

        lock (_sync)
        {
            try
            {
                var vault = LoadVaultUnsafe(gameDirectory);
                if (vault.Count == 0)
                {
                    return 0;
                }

                var lines = File.ReadAllLines(optionsPath).ToList();
                var existingKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var line in lines)
                {
                    if (TryParseKeyLine(line, out var key, out _))
                    {
                        existingKeys.Add(key);
                    }
                }

                var restored = 0;
                foreach (var (key, value) in vault.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (existingKeys.Contains(key))
                    {
                        continue;
                    }

                    lines.Add($"{key}:{value}");
                    restored++;
                }

                if (restored > 0)
                {
                    var tempPath = $"{optionsPath}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.WriteAllLines(tempPath, lines);
                        File.Move(tempPath, optionsPath, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(tempPath))
                        {
                            try
                            {
                                File.Delete(tempPath);
                            }
                            catch (IOException)
                            {
                            }
                        }
                    }
                }

                return restored;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger?.LogWarning(ex, "回填 options.txt 缺失快捷键失败: {Dir}", gameDirectory);
                return 0;
            }
        }
    }

    public void SyncBeforeLaunch(string gameDirectory)
    {
        CaptureFromOptions(gameDirectory);
        RestoreMissingToOptions(gameDirectory);
    }

    private static Dictionary<string, string> LoadVaultUnsafe(string gameDirectory)
    {
        var path = GetVaultPath(gameDirectory);
        if (!File.Exists(path))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var json = File.ReadAllText(path);
        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
        return parsed is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(parsed, StringComparer.Ordinal);
    }

    private static void SaveVaultUnsafe(string gameDirectory, Dictionary<string, string> vault)
    {
        var path = GetVaultPath(gameDirectory);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(vault, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static bool TryParseKeyLine(string line, out string key, out string value)
    {
        key = "";
        value = "";
        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        var sep = line.IndexOf(':');
        if (sep <= 0)
        {
            return false;
        }

        var candidate = line[..sep].Trim();
        if (!candidate.StartsWith("key_", StringComparison.Ordinal))
        {
            return false;
        }

        key = candidate;
        value = line[(sep + 1)..].TrimEnd('\r');
        return true;
    }
}
