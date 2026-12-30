using System.Text.RegularExpressions;

namespace Solar.Core.Content;

public enum ModDuplicateKind
{
    None,
    MultipleVersions,
    EnabledConflict,
}

public sealed record ModDuplicateGroup<T>(
    string GroupKey,
    IReadOnlyList<T> Items,
    T NewestItem,
    bool HasEnabledConflict);

/// <summary>
/// 按 ModId 与在线项目 ID 进行精准身份识别与版本比较，绝不做文件名模糊匹配以免误伤附属模组。
/// </summary>
public static partial class ModIdentityMatcher
{
    private static readonly HashSet<string> IgnoredModIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "examplemod",
        "modid",
        "minecraft",
        "java",
        "forge",
        "neoforge",
        "fabricloader",
        "fabric-loader",
        "quilt_loader",
    };

    public static string? NormalizeModId(string? modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return null;
        }

        var trimmed = modId.Trim();
        if (trimmed.Contains("${", StringComparison.Ordinal) || IgnoredModIds.Contains(trimmed))
        {
            return null;
        }

        return trimmed.ToLowerInvariant();
    }

    public static IReadOnlyList<string> GetIdentityKeys(ContentMetadata? metadata, ContentOnlineMatch? onlineMatch)
    {
        var keys = new List<string>(2);
        if (NormalizeModId(metadata?.ModId) is { } modId)
        {
            keys.Add($"mod:{modId}");
        }

        if (!string.IsNullOrWhiteSpace(onlineMatch?.Project.Id))
        {
            keys.Add($"proj:{onlineMatch.Project.Source}:{onlineMatch.Project.Id.Trim().ToLowerInvariant()}");
        }

        return keys;
    }

    /// <summary>
    /// 比较两个版本的新旧（返回 &gt; 0 表示 A 更新，&lt; 0 表示 B 更新，0 表示相等）。
    /// 优先使用发布时间，其次按自然/语义化版本号比较，最后以文件修改时间兜底。
    /// </summary>
    public static int CompareVersions(
        string? versionA,
        DateTimeOffset? publishedA,
        DateTimeOffset modifiedA,
        string? versionB,
        DateTimeOffset? publishedB,
        DateTimeOffset modifiedB)
    {
        if (publishedA is { } pa && publishedB is { } pb && pa != pb)
        {
            return pa.CompareTo(pb);
        }

        if (!string.IsNullOrWhiteSpace(versionA) && !string.IsNullOrWhiteSpace(versionB))
        {
            var verCmp = CompareVersionStrings(versionA, versionB);
            if (verCmp != 0)
            {
                return verCmp;
            }
        }

        return modifiedA.CompareTo(modifiedB);
    }

    public static IReadOnlyList<ModDuplicateGroup<T>> GroupDuplicates<T>(
        IReadOnlyList<T> items,
        Func<T, ContentPack> getPack,
        Func<T, ContentMetadata?> getMetadata,
        Func<T, ContentOnlineMatch?> getOnlineMatch)
    {
        if (items.Count < 2)
        {
            return [];
        }

        var parent = Enumerable.Range(0, items.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb)
            {
                parent[rb] = ra;
            }
        }

        var keyOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var keysByIndex = new IReadOnlyList<string>[items.Count];

        for (var i = 0; i < items.Count; i++)
        {
            if (getPack(items[i]).IsDirectory)
            {
                keysByIndex[i] = [];
                continue;
            }

            var keys = GetIdentityKeys(getMetadata(items[i]), getOnlineMatch(items[i]));
            keysByIndex[i] = keys;
            foreach (var key in keys)
            {
                if (keyOwner.TryGetValue(key, out var existingIndex))
                {
                    Union(i, existingIndex);
                }
                else
                {
                    keyOwner[key] = i;
                }
            }
        }

        var clusters = new Dictionary<int, List<int>>();
        for (var i = 0; i < items.Count; i++)
        {
            if (keysByIndex[i].Count == 0)
            {
                continue;
            }

            var root = Find(i);
            if (!clusters.TryGetValue(root, out var list))
            {
                list = [];
                clusters[root] = list;
            }

            list.Add(i);
        }

        var groups = new List<ModDuplicateGroup<T>>();
        foreach (var indices in clusters.Values)
        {
            if (indices.Count < 2)
            {
                continue;
            }

            var groupItems = indices.Select(idx => items[idx]).ToList();
            var groupKey = keysByIndex[indices[0]][0];
            var hasEnabledConflict = groupItems.Count(x => getPack(x).IsEnabled) >= 2;

            var candidates = hasEnabledConflict
                ? groupItems.Where(x => getPack(x).IsEnabled).ToList()
                : groupItems;

            var newest = candidates[0];
            for (var i = 1; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                var cmp = CompareItems(candidate, newest, getPack, getMetadata, getOnlineMatch);
                if (cmp > 0)
                {
                    newest = candidate;
                }
            }

            groups.Add(new ModDuplicateGroup<T>(groupKey, groupItems, newest, hasEnabledConflict));
        }

        return groups;
    }

    public static IReadOnlyList<ContentPack> FindSameModFilesInDirectory(
        string directory,
        IContentMetadataReader metadataReader,
        string? targetModId,
        string? excludeFullPath)
    {
        var normalizedTarget = NormalizeModId(targetModId);
        if (normalizedTarget is null || string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        var excluded = string.IsNullOrWhiteSpace(excludeFullPath) ? null : Path.GetFullPath(excludeFullPath);
        var result = new List<ContentPack>();

        foreach (var path in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(name)
                || name.StartsWith('.')
                || name.StartsWith('_')
                || name.EndsWith(ContentPack.BackupSuffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stripped = name.EndsWith(ContentPack.DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                ? name[..^ContentPack.DisabledSuffix.Length]
                : name;
            var ext = Path.GetExtension(stripped).ToLowerInvariant();
            if (ext is not (".jar" or ".zip"))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(path);
            if (excluded is not null && string.Equals(fullPath, excluded, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long size = 0;
            var modified = DateTimeOffset.MinValue;
            try
            {
                var info = new FileInfo(fullPath);
                size = info.Exists ? info.Length : 0;
                modified = info.Exists ? info.LastWriteTimeUtc : DateTimeOffset.MinValue;
            }
            catch (IOException)
            {
            }

            var pack = new ContentPack(name, fullPath, IsDirectory: false, size, modified);
            var metadata = metadataReader.Read(ContentKind.Mods, pack, computeHash: false);
            if (string.Equals(NormalizeModId(metadata.ModId), normalizedTarget, StringComparison.Ordinal))
            {
                result.Add(pack);
            }
        }

        return result;
    }

    private static int CompareItems<T>(
        T a,
        T b,
        Func<T, ContentPack> getPack,
        Func<T, ContentMetadata?> getMetadata,
        Func<T, ContentOnlineMatch?> getOnlineMatch)
    {
        var packA = getPack(a);
        var packB = getPack(b);
        var metaA = getMetadata(a);
        var metaB = getMetadata(b);
        var matchA = getOnlineMatch(a);
        var matchB = getOnlineMatch(b);

        if (matchA?.PublishedAt is { } pa && matchB?.PublishedAt is { } pb && pa != pb)
        {
            return pa.CompareTo(pb);
        }

        var verA = FirstNonEmpty(metaA?.Version, matchA?.VersionNumber);
        var verB = FirstNonEmpty(metaB?.Version, matchB?.VersionNumber);
        if (!string.IsNullOrWhiteSpace(verA) && !string.IsNullOrWhiteSpace(verB))
        {
            var verCmp = CompareVersionStrings(verA, verB);
            if (verCmp != 0)
            {
                return verCmp;
            }
        }

        // 版本相同（或无法比较）时，优先保留当前已启用的副本，避免禁用时改过修改时间的旧副本反客为主
        var enabledCmp = packA.IsEnabled.CompareTo(packB.IsEnabled);
        if (enabledCmp != 0)
        {
            return enabledCmp;
        }

        return packA.ModifiedAt.CompareTo(packB.ModifiedAt);
    }

    private static int CompareVersionStrings(string a, string b)
    {
        var pa = ParseVersion(a);
        var pb = ParseVersion(b);

        var maxLen = Math.Max(pa.Segments.Count, pb.Segments.Count);
        for (var i = 0; i < maxLen; i++)
        {
            var sa = i < pa.Segments.Count ? pa.Segments[i] : 0;
            var sb = i < pb.Segments.Count ? pb.Segments[i] : 0;
            if (sa != sb)
            {
                return sa.CompareTo(sb);
            }
        }

        if (pa.ChannelRank != pb.ChannelRank)
        {
            return pa.ChannelRank.CompareTo(pb.ChannelRank);
        }

        if (!string.IsNullOrEmpty(pa.PreRelease) && !string.IsNullOrEmpty(pb.PreRelease))
        {
            var preCmp = CompareNaturalText(pa.PreRelease, pb.PreRelease);
            if (preCmp != 0)
            {
                return preCmp;
            }
        }

        return CompareNaturalText(a, b);
    }

    private static ParsedVersion ParseVersion(string raw)
    {
        var cleaned = raw.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        // 剥掉形如 "mc1.21.4-" 的 MC 版本前缀，或 "+mc1.21.4" 的构建后缀
        cleaned = LeadingMcPrefixRegex().Replace(cleaned, "");
        var plusIdx = cleaned.IndexOf('+');
        if (plusIdx > 0)
        {
            cleaned = cleaned[..plusIdx];
        }

        var channelRank = 3; // release
        var preRelease = "";
        var corePart = cleaned;

        var preMatch = PreReleaseRegex().Match(cleaned);
        if (preMatch.Success)
        {
            corePart = cleaned[..preMatch.Index];
            preRelease = cleaned[(preMatch.Index + 1)..];
            var tag = preMatch.Groups["tag"].Value.ToLowerInvariant();
            channelRank = tag switch
            {
                "rc" => 2,
                "beta" or "b" or "pre" => 1,
                _ => 0, // alpha / snapshot / dev
            };
        }

        var segments = new List<int>();
        foreach (Match m in NumberTokenRegex().Matches(corePart))
        {
            if (int.TryParse(m.Value, out var value))
            {
                segments.Add(value);
            }
        }

        return new ParsedVersion(segments, channelRank, preRelease);
    }

    private static int CompareNaturalText(string a, string b)
    {
        var tokensA = NaturalTokenRegex().Matches(a);
        var tokensB = NaturalTokenRegex().Matches(b);
        var count = Math.Min(tokensA.Count, tokensB.Count);

        for (var i = 0; i < count; i++)
        {
            var ta = tokensA[i].Value;
            var tb = tokensB[i].Value;
            var aIsNum = int.TryParse(ta, out var na);
            var bIsNum = int.TryParse(tb, out var nb);
            if (aIsNum && bIsNum)
            {
                if (na != nb)
                {
                    return na.CompareTo(nb);
                }
            }
            else
            {
                var cmp = StringComparer.OrdinalIgnoreCase.Compare(ta, tb);
                if (cmp != 0)
                {
                    return cmp;
                }
            }
        }

        return tokensA.Count.CompareTo(tokensB.Count);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v.Trim();
            }
        }

        return null;
    }

    private sealed record ParsedVersion(IReadOnlyList<int> Segments, int ChannelRank, string PreRelease);

    [GeneratedRegex(@"^mc\d+(?:\.\d+)+[-_]", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingMcPrefixRegex();

    [GeneratedRegex(@"[-_.](?<tag>alpha|beta|rc|pre|snapshot|dev|b)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PreReleaseRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberTokenRegex();

    [GeneratedRegex(@"\d+|\D+")]
    private static partial Regex NaturalTokenRegex();
}
