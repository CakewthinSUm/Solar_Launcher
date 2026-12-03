using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Solar.Core.Json;
using Solar.Core.Models;
using Solar.Core.Paths;

namespace Solar.Core.Versions;

/// <summary>在 MC 文件夹里发现的一个版本（<c>versions/&lt;id&gt;/&lt;id&gt;.json</c>）。</summary>
public sealed record ScannedVersion(
    string VersionId,
    ModLoader Loader,
    string? LoaderVersion,
    string MinecraftVersion,
    string? Type = null,
    string? Directory = null);

public interface IVersionScanner
{
    /// <summary>列出 MC 文件夹里可用的全部版本；目录不存在时返回空列表。</summary>
    IReadOnlyList<ScannedVersion> Scan(CancellationToken ct = default);
}

/// <summary>
/// 扫描 <c>versions/</c>，把里面的版本识别成原版 / 某个加载器。
/// <para>
/// 与 PCL 一致：版本文件夹就是版本，不需要额外的导入或索引。
/// </para>
/// </summary>
public sealed partial class VersionScanner(MinecraftPaths paths, ILogger<VersionScanner> logger) : IVersionScanner
{
    public IReadOnlyList<ScannedVersion> Scan(CancellationToken ct = default)
    {
        var result = new List<ScannedVersion>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var directory in EnumerateVersionDirectories(paths.Versions, ct))
        {
            ct.ThrowIfCancellationRequested();

            var versionId = Path.GetFileName(directory);
            var jsonPath = Path.Combine(directory, versionId + ".json");

            // 目录存在但没有 JSON 的不算版本：加载器安装器会先建目录再补齐
            if (!File.Exists(jsonPath) || !seen.Add(versionId))
            {
                continue;
            }

            if (TryRead(jsonPath, out var detail))
            {
                result.Add(Classify(versionId, detail, directory));
            }
            else
            {
                logger.LogWarning("跳过无法解析的版本 JSON: {Path}", jsonPath);
            }
        }

        // 新版本排前面；同一游戏版本下原版在前，加载器版本随后
        return result
            .OrderByDescending(v => v.MinecraftVersion, VersionComparer.Instance)
            .ThenBy(v => v.Loader == ModLoader.Vanilla ? 0 : 1)
            .ThenBy(v => v.VersionId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<string> EnumerateVersionDirectories(string root, CancellationToken ct)
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录被占用或没有权限时按"没有版本"处理，不让启动器打不开
            yield break;
        }

        foreach (var directory in directories)
        {
            ct.ThrowIfCancellationRequested();
            yield return directory;
        }
    }

    public static bool TryRead(string jsonPath, out VersionDetail detail)
    {
        try
        {
            var json = File.ReadAllText(jsonPath);
            var parsed = JsonSerializer.Deserialize<VersionDetail>(json, SolarJson.Options);

            // 空对象或纯数组之类的文件不是版本 JSON
            if (parsed is not null && (!string.IsNullOrWhiteSpace(parsed.MainClass)
                                       || !string.IsNullOrWhiteSpace(parsed.InheritsFrom)
                                       || !string.IsNullOrWhiteSpace(parsed.MinecraftArguments)
                                       || parsed.Libraries.Count > 0))
            {
                detail = parsed;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // 落到下面的 false
        }

        detail = null!;
        return false;
    }

    /// <summary>
    /// 从版本 JSON 判断它是原版还是某个加载器，并取出版本号。
    /// 优先看 <c>inheritsFrom</c>（加载器版本都会写它），
    /// 再看 id 里的关键字——个别第三方整合包不写 inheritsFrom。
    /// </summary>
    public static ScannedVersion Classify(string versionId, VersionDetail detail, string? directory = null)
    {
        var loader = DetectLoader(versionId, detail);
        var minecraftVersion = DetectMinecraftVersion(versionId, detail, loader);
        var loaderVersion = loader == ModLoader.Vanilla
            ? null
            : ExtractLoaderVersion(versionId, loader, minecraftVersion);

        return new ScannedVersion(versionId, loader, loaderVersion, minecraftVersion,
            detail.Type, directory);
    }

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static ModLoader DetectLoader(string versionId, VersionDetail detail)
    {
        // 先看 JSON 里的结构化信息（MainClass + Libraries），这样重命名后的 Forge/NeoForge 1.17+
        // （MainClass 为 BootstrapLauncher）也能被准确识别，不会误判成原版。
        var structured = string.Join('\n',
            detail.MainClass?.ToLowerInvariant() ?? "",
            string.Join('\n', detail.Libraries.Select(l => l.Name.ToLowerInvariant())));

        if (structured.Contains("neoforged") || structured.Contains("neoforge"))
        {
            return ModLoader.NeoForge;
        }

        if (structured.Contains("minecraftforge") || structured.Contains("forge"))
        {
            return ModLoader.Forge;
        }

        if (structured.Contains("quiltmc") || structured.Contains("quilt"))
        {
            return ModLoader.Quilt;
        }

        if (structured.Contains("fabricmc") || structured.Contains("fabric"))
        {
            return ModLoader.Fabric;
        }

        // 回退到 id / inheritsFrom 关键字（兼容无库列表的简化版本 JSON）
        var haystack = string.Join('\n',
            versionId.ToLowerInvariant(),
            detail.InheritsFrom?.ToLowerInvariant() ?? "");

        // NeoForge 必须排在 Forge 前面：它的 id 里也含 "forge"
        if (haystack.Contains("neoforge"))
        {
            return ModLoader.NeoForge;
        }

        if (haystack.Contains("forge"))
        {
            return ModLoader.Forge;
        }

        if (haystack.Contains("quilt"))
        {
            return ModLoader.Quilt;
        }

        if (haystack.Contains("fabric"))
        {
            return ModLoader.Fabric;
        }

        return ModLoader.Vanilla;
    }

    private static string DetectMinecraftVersion(string versionId, VersionDetail detail, ModLoader loader)
    {
        if (!string.IsNullOrWhiteSpace(detail.InheritsFrom))
        {
            return detail.InheritsFrom!;
        }

        if (loader == ModLoader.Vanilla)
        {
            return versionId;
        }

        // 没有 inheritsFrom 的整合包：从 id 里截出形如 1.20.1 的那一段
        var match = MinecraftVersionPattern().Match(versionId);
        return match.Success ? match.Value : versionId;
    }

    /// <summary>
    /// 从版本 id 里取加载器自己的版本号：
    /// <c>1.20.1-forge-47.2.0</c> → <c>47.2.0</c>；
    /// <c>fabric-loader-0.16.9-1.21.4</c> → <c>0.16.9</c>（末尾的游戏版本要剥掉）。
    /// </summary>
    public static string? ExtractLoaderVersion(string versionId, ModLoader loader, string minecraftVersion)
    {
        foreach (var marker in GetVersionMarkers(loader))
        {
            var index = versionId.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                continue;
            }

            var remainder = versionId[(index + marker.Length)..];

            // 1.7.10-Forge10.13.4 这种没有分隔符，先剥掉可选的前缀 v
            remainder = remainder.TrimStart('-', '_', ' ', '.');
            if (remainder.Length > 1 && (remainder[0] is 'v' or 'V') && char.IsDigit(remainder[1]))
            {
                remainder = remainder[1..];
            }

            // fabric-loader-0.16.9-1.21.4：把结尾的游戏版本去掉
            var suffix = "-" + minecraftVersion;
            if (!string.IsNullOrEmpty(minecraftVersion)
                && remainder.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                remainder = remainder[..^suffix.Length];
            }

            remainder = remainder.TrimEnd('-', '_', ' ', '.');

            if (remainder.Length > 0 && char.IsDigit(remainder[0]))
            {
                return remainder;
            }
        }

        return null;
    }

    /// <summary>
    /// 每个加载器可能的 id 片段，按从具体到宽泛排列。
    /// Fabric/Quilt 先试带 <c>-loader</c> 的完整片段，否则会把 "loader" 当成版本号。
    /// </summary>
    private static IReadOnlyList<string> GetVersionMarkers(ModLoader loader) => loader switch
    {
        ModLoader.Fabric => ["fabric-loader", "fabric"],
        ModLoader.Quilt => ["quilt-loader", "quilt"],
        ModLoader.NeoForge => ["neoforge"],
        ModLoader.Forge => ["forge"],
        _ => [],
    };

    /// <summary>
    /// 自动生成的版本名重名时，依次追加 <c>#2</c>、<c>#3</c>…，返回第一个没被占用的 id。
    /// <paramref name="exists"/> 由调用方按实际版本目录判断。
    /// </summary>
    public static string BuildUniqueId(string name, Func<string, bool> exists)
    {
        var baseId = BuildId(name);
        if (!exists(baseId))
        {
            return baseId;
        }

        for (var index = 2; ; index++)
        {
            var suffix = "#" + index;

            // 留出后缀的长度，否则 BuildId 截断后候选又会变回原名
            var stem = baseId.Length + suffix.Length > 64
                ? baseId[..(64 - suffix.Length)]
                : baseId;

            var candidate = BuildId(stem + suffix);
            if (!exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>版本号会被用作目录名，去掉 Windows 不允许的字符并限长。</summary>
    public static string BuildId(string versionId)
    {
        var builder = new StringBuilder(versionId.Length);
        foreach (var ch in versionId)
        {
            builder.Append(Array.IndexOf(InvalidFileNameChars, ch) >= 0 ? '_' : ch);
        }

        var id = builder.ToString().Trim().TrimEnd('.');
        if (id.Length > 64)
        {
            id = id[..64].Trim().TrimEnd('.');
        }

        if (id.Length == 0 || id is "." or "..")
        {
            return Guid.NewGuid().ToString("N")[..12];
        }

        var stem = Path.GetFileNameWithoutExtension(id);
        if (ReservedDeviceNames.Contains(stem))
        {
            id = "_" + id;
        }

        return id;
    }

    [GeneratedRegex(@"\d+\.\d+(?:\.\d+)?")]
    private static partial Regex MinecraftVersionPattern();

    /// <summary>
    /// 版本号比较：按点分段，数字段按数值比，非数字段按字符串比。
    /// 这样 1.21.10 才会排在 1.21.9 前面（纯字符串比较会反过来）。
    /// </summary>
    private sealed class VersionComparer : IComparer<string>
    {
        public static readonly VersionComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var left = x.Split('.', '-', '_');
            var right = y.Split('.', '-', '_');
            var length = Math.Min(left.Length, right.Length);

            for (var i = 0; i < length; i++)
            {
                var result = CompareSegment(left[i], right[i]);
                if (result != 0)
                {
                    return result;
                }
            }

            if (left.Length == right.Length)
            {
                return 0;
            }

            // 共同前缀相同时：若较长一方多出的是非数字段（如 1.21.4-pre1 / 1.21.4-rc1），
            // 正式版（较短一方，1.21.4）应更新；若多出的是数字段（如 1.21.1 vs 1.21），较长一方更新。
            var extraSegment = left.Length > right.Length ? left[length] : right[length];
            var extraIsNumber = int.TryParse(extraSegment, out _);
            return left.Length > right.Length
                ? (extraIsNumber ? 1 : -1)
                : (extraIsNumber ? -1 : 1);
        }

        private static int CompareSegment(string left, string right)
        {
            var leftIsNumber = int.TryParse(left, out var leftNumber);
            var rightIsNumber = int.TryParse(right, out var rightNumber);

            return (leftIsNumber, rightIsNumber) switch
            {
                (true, true) => leftNumber.CompareTo(rightNumber),

                // 正式版比同号的预发布版新（1.21.4 与 1.21.4-pre1）
                (true, false) => 1,
                (false, true) => -1,
                _ => string.Compare(left, right, StringComparison.OrdinalIgnoreCase),
            };
        }
    }
}
