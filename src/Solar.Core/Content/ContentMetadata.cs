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
