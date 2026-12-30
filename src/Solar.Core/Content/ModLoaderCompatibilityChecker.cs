using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Solar.Core.Versions;

namespace Solar.Core.Content;

public sealed record LoaderCompatibilityResult(bool IsCompatible, string? Reason = null);

/// <summary>
/// 在更新 Mod 落盘替换旧文件之前，检查新 jar 内声明的加载器版本下限/区间是否满足当前实例的 <see cref="GameVersion.LoaderVersion"/>。
/// 解析异常或缺少声明时保守放行，避免误拦正常更新。
/// </summary>
public static partial class ModLoaderCompatibilityChecker
{
    private const int MaxManifestBytes = 1 * 1024 * 1024;

    private static readonly JsonDocumentOptions RelaxedJson = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static LoaderCompatibilityResult Check(string modJarPath, GameVersion targetVersion)
    {
        if (string.IsNullOrWhiteSpace(modJarPath)
            || !File.Exists(modJarPath)
            || targetVersion.Loader == ModLoader.Vanilla
            || string.IsNullOrWhiteSpace(targetVersion.LoaderVersion))
        {
            return new LoaderCompatibilityResult(true);
        }

        try
        {
            using var zip = ZipFile.OpenRead(modJarPath);
            if (targetVersion.Loader is ModLoader.Fabric or ModLoader.Quilt)
            {
                return CheckFabricJar(zip, targetVersion);
            }

            if (targetVersion.Loader is ModLoader.NeoForge or ModLoader.Forge)
            {
                return CheckForgeFamilyJar(zip, targetVersion);
            }
        }
        catch
        {
            // 保守放行：损坏或非标准包交给后续流程处理
        }

        return new LoaderCompatibilityResult(true);
    }

    private static LoaderCompatibilityResult CheckFabricJar(ZipArchive zip, GameVersion targetVersion)
    {
        var text = ReadEntryText(zip, "fabric.mod.json");
        if (string.IsNullOrWhiteSpace(text))
        {
            return new LoaderCompatibilityResult(true);
        }

        using var doc = JsonDocument.Parse(text, RelaxedJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !TryGetPropertyIgnoreCase(root, "depends", out var depends)
            || depends.ValueKind != JsonValueKind.Object
            || !TryGetPropertyIgnoreCase(depends, "fabricloader", out var depEl))
        {
            return new LoaderCompatibilityResult(true);
        }

        var current = targetVersion.LoaderVersion!.Trim();
        var options = new List<string>();
        if (depEl.ValueKind == JsonValueKind.String && depEl.GetString() is { Length: > 0 } single)
        {
            options.Add(single.Trim());
        }
        else if (depEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in depEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                {
                    options.Add(s.Trim());
                }
            }
        }

        if (options.Count == 0 || options.Any(opt => SatisfiesFabricRange(current, opt)))
        {
            return new LoaderCompatibilityResult(true);
        }

        var display = string.Join(" 或 ", options);
        return new LoaderCompatibilityResult(
            false,
            $"该更新需要 {targetVersion.Loader} {display}（当前版本为 {current}），已取消替换以避免游戏无法启动。");
    }

    private static LoaderCompatibilityResult CheckForgeFamilyJar(ZipArchive zip, GameVersion targetVersion)
    {
        var entryName = targetVersion.Loader == ModLoader.NeoForge
            ? "META-INF/neoforge.mods.toml"
            : "META-INF/mods.toml";
        var text = ReadEntryText(zip, entryName);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new LoaderCompatibilityResult(true);
        }

        var current = targetVersion.LoaderVersion!.Trim();
        var loaderId = targetVersion.Loader == ModLoader.NeoForge ? "neoforge" : "forge";

        // 优先检查 [[dependencies.*]] 中针对 forge/neoforge 的 versionRange
        var range = FindTomlDependencyRange(text, loaderId);
        if (string.IsNullOrWhiteSpace(range))
        {
            var topMatch = TopLevelLoaderVersionRegex().Match(text);
            if (topMatch.Success)
            {
                range = topMatch.Groups[1].Value.Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(range) || SatisfiesMavenRange(current, range))
        {
            return new LoaderCompatibilityResult(true);
        }

        return new LoaderCompatibilityResult(
            false,
            $"该更新需要 {targetVersion.Loader} {range}（当前版本为 {current}），已取消替换以避免游戏无法启动。");
    }

    internal static bool SatisfiesFabricRange(string currentVersion, string constraint)
    {
        if (string.IsNullOrWhiteSpace(constraint) || constraint.Trim() == "*")
        {
            return true;
        }

        var current = ParseSimpleVersion(currentVersion);
        if (current is null)
        {
            return true;
        }

        var clauses = constraint.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var clause in clauses)
        {
            if (clause == "*")
            {
                continue;
            }

            if (clause.StartsWith(">=", StringComparison.Ordinal))
            {
                var target = ParseSimpleVersion(clause[2..]);
                if (target is not null && CompareSimpleVersions(current, target) < 0)
                {
                    return false;
                }
            }
            else if (clause.StartsWith("<=", StringComparison.Ordinal))
            {
                var target = ParseSimpleVersion(clause[2..]);
                if (target is not null && CompareSimpleVersions(current, target) > 0)
                {
                    return false;
                }
            }
            else if (clause.StartsWith(">", StringComparison.Ordinal))
            {
                var target = ParseSimpleVersion(clause[1..]);
                if (target is not null && CompareSimpleVersions(current, target) <= 0)
                {
                    return false;
                }
            }
            else if (clause.StartsWith("<", StringComparison.Ordinal))
            {
                var target = ParseSimpleVersion(clause[1..]);
                if (target is not null && CompareSimpleVersions(current, target) >= 0)
                {
                    return false;
                }
            }
            else if (clause.StartsWith("=", StringComparison.Ordinal))
            {
                var target = ParseSimpleVersion(clause[1..]);
                if (target is not null && CompareSimpleVersions(current, target) != 0)
                {
                    return false;
                }
            }
            else if (clause.StartsWith("^", StringComparison.Ordinal))
            {
                var target = ParseSimpleVersion(clause[1..]);
                if (target is not null)
                {
                    var upper = target.Major > 0
                        ? new SimpleVersion(target.Major + 1, 0, 0)
                        : target.Minor > 0
                            ? new SimpleVersion(0, target.Minor + 1, 0)
                            : new SimpleVersion(0, 0, target.Patch + 1);
                    if (CompareSimpleVersions(current, target) < 0 || CompareSimpleVersions(current, upper) >= 0)
                    {
                        return false;
                    }
                }
            }
            else if (clause.StartsWith("~", StringComparison.Ordinal))
            {
                var target = ParseSimpleVersion(clause[1..]);
                if (target is not null)
                {
                    var upper = new SimpleVersion(target.Major, target.Minor + 1, 0);
                    if (CompareSimpleVersions(current, target) < 0 || CompareSimpleVersions(current, upper) >= 0)
                    {
                        return false;
                    }
                }
            }
            else
            {
                var target = ParseSimpleVersion(clause);
                if (target is not null && CompareSimpleVersions(current, target) != 0)
                {
                    return false;
                }
            }
        }

        return true;
    }

    internal static bool SatisfiesMavenRange(string currentVersion, string rangeSpec)
    {
        var current = ParseSimpleVersion(currentVersion);
        if (current is null)
        {
            return true;
        }

        var trimmed = rangeSpec.Trim();
        if (trimmed.Length == 0 || trimmed == "*")
        {
            return true;
        }

        // 支持简单的多段逗号区间，例如 [21.0,22.0) 或 [21.1.0,)
        var match = MavenRangeRegex().Match(trimmed);
        if (!match.Success)
        {
            var min = ParseSimpleVersion(trimmed);
            return min is null || CompareSimpleVersions(current, min) >= 0;
        }

        var lowerInclusive = match.Groups["lb"].Value == "[";
        var upperInclusive = match.Groups["ub"].Value == "]";
        var lowerRaw = match.Groups["lo"].Value.Trim();
        var upperRaw = match.Groups["hi"].Value.Trim();

        // 单值精确区间 [1.0.0]
        if (!match.Groups["comma"].Success)
        {
            var exact = ParseSimpleVersion(lowerRaw);
            return exact is null || CompareSimpleVersions(current, exact) == 0;
        }

        if (!string.IsNullOrEmpty(lowerRaw))
        {
            var lower = ParseSimpleVersion(lowerRaw);
            if (lower is not null)
            {
                var cmp = CompareSimpleVersions(current, lower);
                if (lowerInclusive ? cmp < 0 : cmp <= 0)
                {
                    return false;
                }
            }
        }

        if (!string.IsNullOrEmpty(upperRaw))
        {
            var upper = ParseSimpleVersion(upperRaw);
            if (upper is not null)
            {
                var cmp = CompareSimpleVersions(current, upper);
                if (upperInclusive ? cmp > 0 : cmp >= 0)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static string? FindTomlDependencyRange(string toml, string loaderId)
    {
        var sections = toml.Split("[[dependencies.", StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < sections.Length; i++)
        {
            var section = sections[i];
            var endIdx = section.IndexOf("[[", StringComparison.Ordinal);
            var body = endIdx >= 0 ? section[..endIdx] : section;

            var modIdMatch = TomlModIdRegex().Match(body);
            if (!modIdMatch.Success || !string.Equals(modIdMatch.Groups[1].Value.Trim(), loaderId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rangeMatch = TomlVersionRangeRegex().Match(body);
            if (rangeMatch.Success)
            {
                return rangeMatch.Groups[1].Value.Trim();
            }
        }

        return null;
    }

    private static string? ReadEntryText(ZipArchive zip, string entryPath)
    {
        var entry = zip.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), entryPath, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Length > MaxManifestBytes)
        {
            return null;
        }

        using var stream = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxManifestBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        var text = Encoding.UTF8.GetString(ms.ToArray());
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static SimpleVersion? ParseSimpleVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var match = SimpleVersionRegex().Match(cleaned);
        if (!match.Success)
        {
            return null;
        }

        var major = int.Parse(match.Groups[1].Value);
        var minor = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
        var patch = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
        return new SimpleVersion(major, minor, patch);
    }

    private static int CompareSimpleVersions(SimpleVersion a, SimpleVersion b)
    {
        var cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.Minor.CompareTo(b.Minor);
        return cmp != 0 ? cmp : a.Patch.CompareTo(b.Patch);
    }

    private sealed record SimpleVersion(int Major, int Minor, int Patch);

    [GeneratedRegex(@"^(\d+)(?:\.(\d+))?(?:\.(\d+))?")]
    private static partial Regex SimpleVersionRegex();

    [GeneratedRegex(@"^\s*(?<lb>[\[\(])\s*(?<lo>[^,\[\]\(\)]*)(?<comma>,)?\s*(?<hi>[^,\[\]\(\)]*)\s*(?<ub>[\]\)])\s*$")]
    private static partial Regex MavenRangeRegex();

    [GeneratedRegex(@"^\s*loaderVersion\s*=\s*""([^""]+)""", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex TopLevelLoaderVersionRegex();

    [GeneratedRegex(@"^\s*modId\s*=\s*""([^""]+)""", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex TomlModIdRegex();

    [GeneratedRegex(@"^\s*versionRange\s*=\s*""([^""]+)""", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex TomlVersionRangeRegex();
}
