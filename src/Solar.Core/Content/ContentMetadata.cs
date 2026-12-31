using System.Text.RegularExpressions;
using Solar.Core.Mods;
using Solar.Core.Versions;

namespace Solar.Core.Content;

/// <summary>
/// 从本地内容条目（mod jar / 资源包 / 光影包 / 存档）里读取到的元数据。
/// 所有字段都是尽力解析，缺失或文件损坏时保持为 null / 空列表。
/// </summary>
public sealed partial record ContentMetadata
{
    public static ContentMetadata Empty { get; } = new();

    /// <summary>资源自身声明的名称（如 fabric.mod.json 的 name、mods.toml 的 displayName、存档的 LevelName）。</summary>
    public string? Name { get; init; }

    public string? Version { get; init; }

    public string? Description { get; init; }

    public IReadOnlyList<string> Authors { get; init; } = [];

    public string? ModId { get; init; }

    /// <summary>本地识别到的加载器名（Fabric / Quilt / NeoForge / Forge / LiteLoader）。</summary>
    public string? Loader { get; init; }

    /// <summary>本地清单声明的适用 Minecraft 版本（经规范化，如 <c>1.21.5</c>、<c>1.20.1+</c>、<c>1.21.4–1.21.5</c>）。</summary>
    public string? MinecraftVersion { get; init; }

    public string? License { get; init; }

    public string? HomepageUrl { get; init; }

    public string? SourceUrl { get; init; }

    public string? IssuesUrl { get; init; }

    /// <summary>本地提取或目录内已有的图标文件路径（仅保留 WIC 原生支持的安全格式）。</summary>
    public string? IconPath { get; init; }

    /// <summary>文件的小写十六进制 SHA-1（目录或未计算时为 null）。</summary>
    public string? Sha1 { get; init; }

    /// <summary>资源包 / 光影包的格式信息，或存档对应的 Minecraft 版本。</summary>
    public string? FormatInfo { get; init; }

    /// <summary>存档的游玩摘要（如「生存模式 · 普通 · 极限模式」）。</summary>
    public string? GameInfo { get; init; }

    /// <summary>存档种子（仅存档）。</summary>
    public string? WorldSeed { get; init; }

    /// <summary>存档内 datapacks 数量（仅存档）。</summary>
    public int? DatapackCount { get; init; }

    /// <summary>存档最近游玩时间（仅存档）。</summary>
    public DateTimeOffset? LastPlayedAt { get; init; }

    /// <summary>Mod 声明的依赖 ID 列表。</summary>
    public IReadOnlyList<string> Dependencies { get; init; } = [];

    /// <summary>元数据来源文件名（如 <c>fabric.mod.json</c>、<c>META-INF/neoforge.mods.toml</c>、<c>level.dat</c>）。</summary>
    public string? MetadataSource { get; init; }

    public bool HasIcon => !string.IsNullOrWhiteSpace(IconPath);

    /// <summary>
    /// 没有清单名称时使用的文件名兜底展示：去掉 <c>.disabled</c> 以及常见的 <c>.jar</c> / <c>.zip</c> 扩展名。
    /// 完整文件名始终保留在 <see cref="ContentPack.Name"/> 并展示于详情页。
    /// </summary>
    public static string CleanFileNameTitle(string name, bool isDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        var trimmed = name.Trim();
        if (!isDirectory)
        {
            if (trimmed.EndsWith(ContentPack.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^ContentPack.DisabledSuffix.Length];
            }

            var ext = Path.GetExtension(trimmed);
            if (ext.Equals(".jar", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^ext.Length];
            }
        }

        var stripped = StripMinecraftFormatting(trimmed);
        return string.IsNullOrWhiteSpace(stripped) ? name : stripped;
    }

    /// <summary>
    /// 提取用于占位图标的首字母：跳过开头的 <c>[标签]</c> 与符号（如 <c>[高品质光影]BSL</c> → <c>B</c>）。
    /// </summary>
    public static string PickInitial(string? title)
    {
        var stripped = StripMinecraftFormatting(title);
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return "?";
        }

        var candidate = LeadingBracketTagRegex().Replace(stripped, "").Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = stripped;
        }

        foreach (var ch in candidate)
        {
            if (char.IsLetterOrDigit(ch))
            {
                return char.ToUpperInvariant(ch).ToString();
            }
        }

        return char.ToUpperInvariant(candidate[0]).ToString();
    }

    /// <summary>
    /// 为详情页的在线搜索栏生成更干净的初始关键词（去掉文件名常见的加载器与版本号尾巴）。
    /// 如果已经有清单名称或在线项目标题，优先直接使用它。
    /// </summary>
    public static string SuggestSearchQuery(string? preferredTitle, string rawName, bool isDirectory = false)
    {
        if (!string.IsNullOrWhiteSpace(preferredTitle))
        {
            return preferredTitle.Trim();
        }

        var cleaned = CleanFileNameTitle(rawName, isDirectory);
        cleaned = VersionSuffixRegex().Replace(cleaned, "");
        cleaned = SeparatorRegex().Replace(cleaned, " ").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? CleanFileNameTitle(rawName, isDirectory) : cleaned;
    }

    /// <summary>移除 Minecraft 格式化代码（如 <c>§a</c>、<c>§l</c>、<c>§x§r§r§g§g§b§b</c>）。</summary>
    public static string StripMinecraftFormatting(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var stripped = FormattingCodeRegex().Replace(text, "");
        stripped = stripped.Replace("\r\n", "\n").Replace('\r', '\n');
        return stripped.Trim();
    }

    /// <summary>仅放行 http / https 绝对链接，避免清单里写入异常协议。</summary>
    public static string? SanitizeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.ToString()
            : null;
    }

    /// <summary>
    /// 规范化清单中声明的 Minecraft 版本范围（SemVer / Maven 语法），返回适合表格展示的紧凑文案。
    /// 例如：<c>&gt;=1.21.5- &lt;=1.21.5</c> → <c>1.21.5</c>、<c>~1.21.5</c> → <c>1.21.5+</c>、<c>[1.20.1,1.21)</c> → <c>1.20.1+</c>。
    /// </summary>
    public static string? NormalizeMcVersionSpec(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (text is "*" or ">=0" or ">=0.0" or ">=0.0.0")
        {
            return null;
        }

        // 处理逗号分隔的精确版本列表（例如 Fabric JSON 数组展开后的 "1.21, 1.21.1"）
        if (!text.StartsWith('[') && !text.StartsWith('(') && text.Contains(','))
        {
            var items = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(NormalizeMcVersionSpec)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (items.Count == 0)
            {
                return null;
            }

            if (items.Count == 1)
            {
                return items[0];
            }

            var plainVersions = items.Where(i => ExactMcVersionRegex().IsMatch(i!)).Select(i => i!).ToList();
            return plainVersions.Count == items.Count
                ? FormatMcVersions(plainVersions)
                : string.Join(", ", items.Take(2));
        }

        // Maven 区间语法：[1.21.4,1.21.5]、[1.20.1,1.21)、[1.20.1,)
        var maven = MavenRangeRegex().Match(text);
        if (maven.Success)
        {
            var lowInc = maven.Groups["lowB"].Value == "[";
            var highInc = maven.Groups["highB"].Value == "]";
            var low = CleanMcToken(maven.Groups["low"].Value);
            var high = CleanMcToken(maven.Groups["high"].Value);

            if (low is null && high is null)
            {
                return null;
            }

            if (low is not null && high is null)
            {
                return $"{low}+";
            }

            if (low is null && high is not null)
            {
                return $"≤{high}";
            }

            if (string.Equals(low, high, StringComparison.OrdinalIgnoreCase))
            {
                return low;
            }

            if (lowInc && highInc)
            {
                return $"{low}–{high}";
            }

            if (lowInc && !highInc)
            {
                return $"{low}+";
            }

            return $"{low}–{high}";
        }

        // SemVer 上下界：>=1.21.5- <=1.21.5 或 >=1.21.4 <1.21.6
        var geMatch = LowerBoundRegex().Match(text);
        var leMatch = UpperBoundRegex().Match(text);
        if (geMatch.Success && leMatch.Success)
        {
            var low = CleanMcToken(geMatch.Groups["ver"].Value);
            var high = CleanMcToken(leMatch.Groups["ver"].Value);
            var highOp = leMatch.Groups["op"].Value;

            if (low is not null && high is not null)
            {
                if (string.Equals(low, high, StringComparison.OrdinalIgnoreCase))
                {
                    return low;
                }

                return highOp == "<=" ? $"{low}–{high}" : $"{low}+";
            }
        }

        if (geMatch.Success && !leMatch.Success)
        {
            var low = CleanMcToken(geMatch.Groups["ver"].Value);
            return low is null ? null : $"{low}+";
        }

        if (leMatch.Success && !geMatch.Success)
        {
            var high = CleanMcToken(leMatch.Groups["ver"].Value);
            return high is null ? null : $"≤{high}";
        }

        // ~1.21.5 / ^1.21.5
        if (text.StartsWith('~') || text.StartsWith('^'))
        {
            var cleaned = CleanMcToken(text[1..]);
            return cleaned is null ? null : $"{cleaned}+";
        }

        // =1.21.5
        if (text.StartsWith('='))
        {
            return CleanMcToken(text[1..]);
        }

        // 1.21.x
        var wild = WildcardMcRegex().Match(text);
        if (wild.Success)
        {
            return wild.Groups["ver"].Value.ToLowerInvariant();
        }

        // 单个精确版本 1.21.11
        var exact = CleanMcToken(text);
        return exact ?? (text.Length <= 16 ? text : null);
    }

    /// <summary>将在线匹配到的 <c>GameVersions</c> 列表格式化为简洁的区间或单版本文本。</summary>
    public static string FormatMcVersions(IReadOnlyList<string>? versions)
    {
        if (versions is null || versions.Count == 0)
        {
            return "";
        }

        var cleaned = versions
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (cleaned.Count == 0)
        {
            return "";
        }

        var releases = cleaned.Where(v => ReleaseMcVersionRegex().IsMatch(v)).ToList();
        var pool = releases.Count > 0 ? releases : cleaned;
        pool.Sort(CompareMcVersionStrings);

        return pool.Count == 1 ? pool[0] : $"{pool[0]}–{pool[^1]}";
    }

    /// <summary>从文件名或模组版本号中尽力提取 Minecraft 版本（避免把 <c>v1.12.0</c> 之类模组版本误认作 MC 版本）。</summary>
    public static string? TryExtractMcVersionFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = McVersionInTextRegex().Match(text);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>从规范化文本或原始字符串中提取全部 <c>1.x</c> / <c>1.x.y</c> 版本号用于筛选下拉列表。</summary>
    public static IReadOnlyList<string> ExtractMcVersionTokens(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return [];
        }

        var matches = McVersionTokenRegex().Matches(spec);
        var list = new List<string>(matches.Count);
        foreach (Match match in matches)
        {
            var token = match.Groups[1].Value;
            if (!list.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(token);
            }
        }

        return list;
    }

    public static int CompareMcVersionStrings(string? a, string? b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.IsNullOrWhiteSpace(a))
        {
            return 1;
        }

        if (string.IsNullOrWhiteSpace(b))
        {
            return -1;
        }

        var pa = ParseMcVersionParts(a);
        var pb = ParseMcVersionParts(b);
        var len = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < len; i++)
        {
            var va = i < pa.Length ? pa[i] : 0;
            var vb = i < pb.Length ? pb[i] : 0;
            if (va != vb)
            {
                return va.CompareTo(vb);
            }
        }

        return StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }

    private static int[] ParseMcVersionParts(string version)
    {
        var token = McVersionTokenRegex().Match(version);
        var raw = token.Success ? token.Groups[1].Value : version;
        var segments = raw.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var nums = new int[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            int.TryParse(segments[i], out nums[i]);
        }

        return nums;
    }

    private static string? CleanMcToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().TrimEnd('-');
        if (trimmed.Length == 0 || trimmed == "*")
        {
            return null;
        }

        var m = McVersionTokenRegex().Match(trimmed);
        return m.Success ? m.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^(?<lowB>[\[\(])\s*(?<low>[^,\s\)\]]*)\s*,\s*(?<high>[^,\s\)\]]*)\s*(?<highB>[\]\)])$")]
    private static partial Regex MavenRangeRegex();

    [GeneratedRegex(@">=\s*(?<ver>\d+\.\d+(?:\.\d+)?-?)")]
    private static partial Regex LowerBoundRegex();

    [GeneratedRegex(@"(?<op><=|<)\s*(?<ver>\d+\.\d+(?:\.\d+)?-?)")]
    private static partial Regex UpperBoundRegex();

    [GeneratedRegex(@"^(?<ver>1\.\d+\.[xX])$")]
    private static partial Regex WildcardMcRegex();

    [GeneratedRegex(@"^1\.\d+(?:\.\d+)?$")]
    private static partial Regex ExactMcVersionRegex();

    [GeneratedRegex(@"^1\.\d+(?:\.\d+)?$")]
    private static partial Regex ReleaseMcVersionRegex();

    [GeneratedRegex(@"(1\.\d+(?:\.\d+)?)")]
    private static partial Regex McVersionTokenRegex();

    [GeneratedRegex(@"(?:^|[-_+.\s\[\(])(?:mc)?(1\.(?:7\.10|8\.9|12\.2|1[6-9](?:\.\d{1,2})?|2\d(?:\.\d{1,2})?))(?=$|[-_+.\s\]\)]|(?:fabric|forge|neoforge|quilt))", RegexOptions.IgnoreCase)]
    private static partial Regex McVersionInTextRegex();

    [GeneratedRegex(@"§(?:x(?:§[0-9a-fA-F]){6}|[0-9a-fA-Fk-oK-OrR])")]
    private static partial Regex FormattingCodeRegex();

    [GeneratedRegex(@"(?:[-_+ ]+(?:mc)?v?\d+(?:\.\d+)+(?:[-+_.]?(?:fabric|forge|neoforge|quilt|alpha|beta|rc|pre|release|snapshot|b|build)\d*)*|[-_+ ]+(?:fabric|forge|neoforge|quilt))+$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionSuffixRegex();

    [GeneratedRegex(@"[_]+")]
    private static partial Regex SeparatorRegex();

    [GeneratedRegex(@"^(?:\[[^\]]*\]\s*)+")]
    private static partial Regex LeadingBracketTagRegex();
}

/// <summary>通过文件 SHA-1 在线匹配到的项目与版本信息。</summary>
public sealed record ContentOnlineMatch(
    ModProject Project,
    string? VersionId = null,
    string? VersionNumber = null,
    string? VersionName = null,
    IReadOnlyList<string>? GameVersions = null,
    IReadOnlyList<ModLoader>? Loaders = null,
    DateTimeOffset? PublishedAt = null,
    ModReleaseType? ReleaseType = null);
